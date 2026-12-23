using System.Diagnostics;
using System.Security.Cryptography;
using DKDrive;
using Fsp;
using Microsoft.Win32;

// The guest supervisor owns the timeout. Keep the WinFsp dispatcher in a
// different process from the thread issuing blocking Windows filesystem calls.
internal static class ReplaceChecks
{
    const string Worker = "DK_VM_REPLACE_WORKER";
    const int Interrupted = 73;
    const string Target = "report.txt", Draft = "draft.tmp", Backup = "report.bak";

    static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    static string LocalFolder(string path)
    {
        Check(Path.IsPathFullyQualified(path) && char.IsAsciiLetter(path[0]) && path[1] == ':', "local path required");
        path = Path.GetFullPath(path);
        var disk = new DriveInfo(Path.GetPathRoot(path));
        Check(disk.DriveType == DriveType.Fixed && disk.DriveFormat == "NTFS", "fixed NTFS required");
        RecoveryItem.CheckWorkPath(disk.RootDirectory.FullName, path);
        Check(Directory.Exists(path), "missing directory");
        return path;
    }

    static StreamWriter NewLog(string path) => new(new FileStream(path, FileMode.CreateNew,
        FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough)) { AutoFlush = true };

    // A call may return after the supervisor has declared a hang. Do not
    // unwind a held handle or send "stop" to the dispatcher in that case.
    static void Guard(string evidence)
    {
        try { _ = File.GetAttributes(Path.Combine(evidence, "stop.flag")); }
        catch (FileNotFoundException) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Environment.Exit(2);
    }

    internal static int Run(string[] args)
    {
        StreamWriter log = null;
        void Log(string text)
        {
            string line = $"{DateTime.UtcNow:O} {text}";
            log?.WriteLine(line);
            Console.WriteLine(line);
        }
        try
        {
            Check(args is ["--vm-replace", "ntfs" or "edit",
                "plain" or "ignore" or "backup" or "backup-ignore" or "locked" or "backup-locked" or
                "source-locked" or "backup-source-locked" or "controls" or "restart", _], "invalid case");
            Check(Environment.GetEnvironmentVariable("DK_VM_REPLACE") == "isolated" &&
                Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "SystemManufacturer", null)
                    is string maker && maker.StartsWith("VMware", StringComparison.OrdinalIgnoreCase), "isolated VMware guest required");
            string evidence = LocalFolder(args[3]);
            Guard(evidence);
            string temp = LocalFolder(Path.GetTempPath());
            if (Environment.GetEnvironmentVariable(Worker) is string id)
            {
                Check(args[1] == "edit" && Console.IsInputRedirected, "invalid worker");
                return Host(Guid.ParseExact(id, "N"), temp, evidence, args[2] == "restart");
            }
            log = NewLog(Path.Combine(evidence, "log.txt"));
            Check(!Path.Exists(Path.Combine(evidence, "before")) && !Path.Exists(Path.Combine(evidence, "after")),
                "evidence directory already used");
            Log($"pid={Environment.ProcessId} {args[1]} {args[2]} runtime={Environment.Version} os={Environment.OSVersion.Version}");
            var profile = TestProfile(Guid.NewGuid());
            var plan = Plan(temp, profile.Id);
            Check(!Path.Exists(plan.Root), "work directory already exists");
            Log($"session={profile.Id:N}");
            if (args[1] == "ntfs")
            {
                Directory.CreateDirectory(plan.Root);
                Exercise(args[2], evidence, plan.Root, plan, null, Log);
            }
            else
            {
                var command = new ProcessStartInfo(Environment.ProcessPath)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true
                };
                if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    command.ArgumentList.Add(typeof(ReplaceChecks).Assembly.Location);
                foreach (var arg in args) command.ArgumentList.Add(arg);
                command.Environment[Worker] = profile.Id.ToString("N");
                Mounted(false);
                if (args[2] == "restart") Mounted(true);

                void Mounted(bool restore)
                {
                    Guard(evidence);
                    using var child = Process.Start(command);
                    Log($"host pid={child.Id}");
                    child.StandardInput.WriteLine(restore ? "restore" : "fresh");
                    string ready = child.StandardOutput.ReadLine();
                    Check(ready is { Length: 8 } && ready.StartsWith("READY ") && ready[6] is >= 'D' and <= 'Z' &&
                        ready[7] == ':', "host failed to mount");
                    profile = profile with { Drive = ready[6..] };
                    string root = profile.Drive + @"\";
                    Log($"mounted {profile.Drive}");
                    bool interrupt = false;
                    try
                    {
                        if (restore)
                        {
                            Check(new DriveInfo(root).VolumeLabel == profile.Name, "wrong restored volume");
                            foreach (string name in new[] { Target, Draft })
                            {
                                Guard(evidence);
                                Check(File.ReadAllBytes(Path.Combine(root, name)).SequenceEqual(
                                    File.ReadAllBytes(Path.Combine(evidence, "before", "visible", name))), "restore mismatch");
                            }
                            Check(!File.Exists(Path.Combine(root, Backup)), "unexpected restored backup");
                            Log("verified restart and both file contents");
                        }
                        else
                        {
                            Exercise(args[2], evidence, root, plan, profile, Log);
                            interrupt = args[2] == "restart";
                        }
                    }
                    finally
                    {
                        Guard(evidence);
                        Log(interrupt ? "begin simulated host exit" : "begin detach");
                        child.StandardInput.WriteLine(interrupt ? "interrupt" : "stop");
                        child.WaitForExit();
                        Guard(evidence);
                        if (interrupt) Check(child.ExitCode == Interrupted, "unexpected host exit");
                        else Check(child.ExitCode == 0 && child.StandardOutput.ReadLine() == "STOPPED", "host did not stop cleanly");
                        Check(SpinWait.SpinUntil(() => !Environment.GetLogicalDrives().Contains(root,
                            StringComparer.OrdinalIgnoreCase), TimeSpan.FromSeconds(3)), "drive still mounted");
                        Log("detached, no drive letter remains");
                    }
                }
            }
            Log("PASS");
            return 0;
        }
        catch (Exception error)
        {
            Log($"FAIL {error.GetType().Name} hr=0x{error.HResult:X8}" +
                (error is InvalidOperationException ? " " + error.Message : ""));
            return 1;
        }
        finally { log?.Dispose(); }
    }

    static MountPlan Plan(string temp, Guid id) => new("", Path.Combine(temp, $"dk-vm-{id:N}"), "");
    static Profile TestProfile(Guid id) => new()
    {
        Id = id, Name = "DK-" + id.ToString("N")[..16], Host = "test.invalid", User = "test"
    };

    static int Host(Guid id, string temp, string evidence, bool restart)
    {
        string start = Console.ReadLine();
        bool restore = start == "restore" && restart;
        Check(restore || start == "fresh", "invalid worker start");
        using var trace = NewLog(Path.Combine(evidence, restore ? "restored.txt" : "callbacks.txt"));
        void Trace(string text) { lock (trace) trace.WriteLine($"{DateTime.UtcNow:O} {text}"); }
        var plan = Plan(temp, id);
        Check(Path.Exists(plan.Root) == restore, "unexpected worker directory");
        var occupied = Environment.GetLogicalDrives();
        string drive = Enumerable.Range('D', 23).Reverse().Select(c => (char)c + ":")
            .First(d => !occupied.Contains(d + @"\", StringComparer.OrdinalIgnoreCase));
        var p = TestProfile(id) with { Drive = drive };
        string state = plan.CachePath(p);
        var receipts = new Receipts(state, id) { BeforeCommit = name => Trace("seal " + name) };
        var volume = new PcDrive.EditVolume(Directory.CreateDirectory(Path.Combine(state, "stage")).FullName,
            Directory.CreateDirectory(Path.Combine(state, "history")).FullName, receipts,
            dir => { Trace("list " + dir); return []; }, (_, _, _) => throw new IOException("unexpected fetch"), p)
        {
            TraceOpen = (name, options, rights, status) =>
                Trace($"open {name} opts={options:X8} rights={rights:X8} status={status:X8}"),
            ReportChanges = changes => Trace($"changes {changes.Length}"),
            ReportRename = (from, to) => Trace($"rename {from} -> {to}")
        };
        if (restore)
        {
            var items = PendingCache.ForReview(plan.WriteRoot(p), state);
            Check(items.Count == 2 && PcDrive.CanResume(plan, p, items), "restart cannot resume");
            volume.RestoreLocal(items);
        }
        volume.LoadRoot();
        Guard(evidence);
        using var host = new FileSystemHost(volume)
        {
            SectorSize = 512, SectorsPerAllocationUnit = 8, FileInfoTimeout = 0,
            CasePreservedNames = true, FlushAndPurgeOnCleanup = true, FileSystemName = "DK-Drive"
        };
        Check(host.Mount(drive, null, false, 0) >= 0, "mount failed");
        Console.WriteLine("READY " + drive);
        // An unexpected parent exit is not permission to send an unmount
        // to a potentially wedged volume. Wait for guest containment.
        string end = Console.ReadLine();
        if (end == "interrupt" && restart && !restore)
        {
            Guard(evidence);
            Trace("exit without unmount");
            Environment.Exit(Interrupted);
        }
        if (end != "stop") Thread.Sleep(Timeout.Infinite);
        Guard(evidence);
        Check(volume.BeginStop(), "open writer");
        Guard(evidence);
        host.Unmount();
        volume.ReleaseReads();
        Check(!volume.Failed, "callback failure");
        Console.WriteLine("STOPPED");
        return 0;
    }

    static void Exercise(string mode, string evidence, string root, MountPlan plan, Profile p, Action<string> log)
    {
        void CheckVolume()
        {
            Guard(evidence);
            if (p != null) Check(new DriveInfo(root).VolumeLabel == p.Name, "unexpected volume");
        }
        string At(string name) => Path.Combine(root, name);
        string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
        byte[] original = "original DK-Drive report"u8.ToArray(), replacement = "new draft bytes"u8.ToArray();
        void Create(string name, byte[] bytes)
        {
            Guard(evidence);
            using var file = File.Open(At(name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Guard(evidence);
            file.Write(bytes);
            Guard(evidence);
            file.Flush(true);
            Guard(evidence);
        }
        CheckVolume();
        Check(!Directory.EnumerateFileSystemEntries(root).Any(), "test directory must be empty");
        Create(Target, original);
        Create(Draft, replacement);
        var initial = new Dictionary<string, string> { [Target] = Digest(original), [Draft] = Digest(replacement) };
        bool backup = mode.StartsWith("backup"), locked = mode.EndsWith("locked");
        bool ignore = mode is "ignore" or "backup-ignore";

        const string moved = "renamed.tmp";
        Dictionary<string, string> Capture(string phase, string folder, string group)
        {
            Guard(evidence);
            var result = new Dictionary<string, string>();
            string destination = Directory.CreateDirectory(Path.Combine(evidence, phase, group)).FullName;
            foreach (string path in Directory.GetFiles(folder, "*", group == "history" ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
            {
                Guard(evidence);
                string name = Path.GetRelativePath(folder, path);
                if (group == "visible") Check(name is Target or Draft or Backup ||
                    (mode == "controls" && phase == "after" && name == moved), "unexpected visible file");
                byte[] bytes = File.ReadAllBytes(path);
                string copy = Path.Combine(destination, name);
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                using (var output = File.Open(copy, FileMode.CreateNew, FileAccess.Write)) output.Write(bytes);
                string hash = Digest(bytes);
                result.Add(name, hash);
                log($"{phase} {group} {name} bytes={bytes.Length} SHA256={hash}");
            }
            log($"{phase} {group} count={result.Count}");
            return result;
        }
        static bool Equal(Dictionary<string, string> a, Dictionary<string, string> b) =>
            a.Count == b.Count && a.All(pair => b.GetValueOrDefault(pair.Key) == pair.Value);
        Dictionary<string, string> Proof(string phase, Dictionary<string, string> visible)
        {
            if (p == null) return [];
            string state = plan.CachePath(p);
            var stage = Capture(phase, Path.Combine(state, "stage"), "stage");
            var records = Capture(phase, Path.Combine(state, "receipts"), "receipts");
            var history = Capture(phase, Path.Combine(state, "history"), "history");
            var items = PendingCache.ForReview(plan.WriteRoot(p), state);
            Check(Equal(stage, visible) && items.Count == visible.Count && PcDrive.CanResume(plan, p, items),
                "staged bytes or receipts differ from visible files");
            foreach (var pair in history) records.Add("history/" + pair.Key, pair.Value);
            return records;
        }

        var before = Capture("before", root, "visible");
        Check(Equal(before, initial), "invalid starting files");
        var proof = Proof("before", before);
        CheckVolume();
        if (mode == "controls")
        {
            byte[] direct = "direct save"u8.ToArray();
            log("CALL move and direct save");
            File.Move(At(Draft), At(moved));
            Guard(evidence);
            File.WriteAllBytes(At(Target), direct);
            Guard(evidence);
            var saved = Capture("after", root, "visible");
            Check(Equal(saved, new() { [Target] = Digest(direct), [moved] = Digest(replacement) }),
                "move or save mismatch");
            Proof("after", saved);
            if (p != null)
                Check(Directory.EnumerateFiles(Path.Combine(evidence, "after", "history"), "*",
                    SearchOption.AllDirectories).Any(path => File.ReadAllBytes(path).SequenceEqual(original)), "missing history");
            log("verified move and direct save");
            return;
        }
        int code = 0;
        bool source = mode.EndsWith("source-locked", StringComparison.Ordinal);
        using (var held = locked ? File.OpenRead(At(source ? Draft : Target)) : null)
        {
            Guard(evidence);
            log($"CALL File.Replace backup={backup} ignoreMetadataErrors={ignore} lockedTarget={locked && !source} lockedSource={source}");
            try { File.Replace(At(Draft), At(Target), backup ? At(Backup) : null, ignore); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                code = e.HResult;
                log($"RETURN File.Replace {e.GetType().Name} hr=0x{code:X8} win32={code & 65535}");
            }
            finally { Guard(evidence); }
            if (code == 0) log("RETURN File.Replace success");
        }
        CheckVolume();
        var after = Capture("after", root, "visible");
        var finalProof = Proof("after", after);
        if (code == 0)
        {
            var expected = new Dictionary<string, string> { [Target] = Digest(replacement) };
            if (backup) expected.Add(Backup, Digest(original));
            Check(!locked && Equal(after, expected), "unexpected successful replacement state");
            log("verified replacement");
        }
        else
        {
            Check(p != null || locked, "NTFS baseline failed");
            Check(code is unchecked((int)0x80070005) or unchecked((int)0x80070020) &&
                Equal(after, initial) && Equal(finalProof, proof), "unsafe or unexpected replacement failure");
            log("verified safe rejection");
        }
        foreach (var pair in after)
        {
            Guard(evidence);
            Check(Digest(File.ReadAllBytes(At(pair.Key))) == pair.Value, "follow-up read mismatch");
        }
        log("follow-up reads verified");
    }
}
