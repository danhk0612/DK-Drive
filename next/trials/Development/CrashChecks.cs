using System.Diagnostics;
using System.Runtime.InteropServices;
using DKDrive;

// No mount or server. Only the worker exits without unwinding its stack.
internal static class CrashChecks
{
    const string Name = "report.bin", PathOnVolume = @"\report.bin";
    const int Interrupted = 73;
    static readonly string[] Phases = ["history", "flushed", "before-commit", "same-bytes", "committed"];

    static void Check(bool ok, string step)
    {
        if (!ok) throw new IOException("Crash check: " + step);
    }

    static Profile TestProfile(Guid id) => new() { Id = id, Drive = "U:", Host = "test.invalid", User = "test" };

    static MountPlan Plan(DirectoryInfo root) => new("", Path.Combine(root.FullName, "store"), "");

    internal static async Task<int> Run(string[] args)
    {
        if (args is ["--crash-worker", var phase] && Phases.Contains(phase) && Console.IsInputRedirected &&
            Guid.TryParseExact(Console.ReadLine(), "N", out var id))
        {
            var dir = new DirectoryInfo(Environment.CurrentDirectory);
            Check(dir.Name.StartsWith($"dk-crash-{id:N}-", StringComparison.Ordinal) &&
                string.Equals(dir.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                    StringComparison.OrdinalIgnoreCase), "unexpected worker directory");
            RecoveryItem.CheckWorkPath(Path.GetTempPath(), dir.FullName);
            Worker(Plan(dir), TestProfile(id), phase);
            throw new IOException("Missed interruption point");
        }
        if (args is not ["--verify-crash"]) return 1;
        foreach (string step in Phases) await Verify(step);
        return 0;
    }

    static void Worker(MountPlan plan, Profile profile, string phase)
    {
        string state = plan.CachePath(profile);
        var items = PendingCache.ForReview(plan.WriteRoot(profile), state);
        Check(items.Count == 1 && PcDrive.CanResume(plan, profile, items), "initial review");
        var receipts = new Receipts(state, profile.Id);
        var fs = new PcDrive.EditVolume(Path.Combine(state, "stage"), Path.Combine(state, "history"),
            receipts, _ => [], (_, _, _) => throw new IOException("unexpected download"), profile)
        {
            ReportChanges = _ => { },
            BeforeHistoryFlush = () => { if (phase == "history") Environment.Exit(Interrupted); }
        };
        fs.RestoreLocal(items);
        fs.LoadRoot();
        Check(fs.Open(PathOnVolume, 0, 3, out var node, out var file, out _, out _) == 0, "open");
        if (phase is "before-commit" or "same-bytes")
            receipts.BeforeCommit = _ => Environment.Exit(Interrupted);
        var data = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(data, phase == "same-bytes" ? (byte)77 : (byte)99);
            Check(fs.Write(node, file, data, 0, 1, false, false, out uint written, out _) == 0 && written == 1, "edit");
        }
        finally { Marshal.FreeHGlobal(data); }
        Check(fs.Flush(node, file, out _) == 0, "flush");
        if (phase == "flushed") Environment.Exit(Interrupted);
        fs.Cleanup(node, file, PathOnVolume, 0);
        if (phase == "committed") Environment.Exit(Interrupted);
    }

    static async Task Verify(string phase)
    {
        var profile = TestProfile(Guid.NewGuid());
        var root = Directory.CreateTempSubdirectory($"dk-crash-{profile.Id:N}-");
        var plan = Plan(root);
        bool running = false;
        try
        {
            string state = plan.CachePath(profile);
            string stage = Directory.CreateDirectory(Path.Combine(state, "stage")).FullName;
            string history = Directory.CreateDirectory(Path.Combine(state, "history")).FullName;
            var receipts = new Receipts(state, profile.Id);
            string record = receipts.Record(Name);
            string previous = record + StageReceipt.PreviousSuffix;
            string path = Path.Combine(stage, Name);
            byte[] original = new byte[65537];
            original[0] = 77;
            original[^1] = 42;
            using (var file = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
            {
                file.Write(original);
                receipts.Seal(Name, file, null);
            }
            byte[] proof = File.ReadAllBytes(record);
            var command = new ProcessStartInfo(Environment.ProcessPath)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root.FullName,
                RedirectStandardInput = true
            };
            if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                command.ArgumentList.Add(typeof(CrashChecks).Assembly.Location);
            command.ArgumentList.Add("--crash-worker");
            command.ArgumentList.Add(phase);
            using var child = Process.Start(command);
            running = true;
            child.StandardInput.WriteLine(profile.Id.ToString("N"));
            child.StandardInput.Close();
            running = !child.WaitForExit(30000);
            Check(!running && child.ExitCode == Interrupted, phase + " worker exit");

            var items = PendingCache.ForReview(plan.WriteRoot(profile), state);
            bool confirmed = phase is "history" or "committed";
            Check(PcDrive.CanResume(plan, profile, items) == confirmed, phase + " resume");
            var snapshots = Directory.GetFiles(history, "*", SearchOption.AllDirectories);
            if (phase == "history")
                Check(snapshots.Length == 0 && !File.Exists(previous) &&
                    File.ReadAllBytes(record).SequenceEqual(proof), "incomplete snapshot");
            else
                Check(File.ReadAllBytes(snapshots.Single()).SequenceEqual(original) &&
                    File.ReadAllBytes(previous).SequenceEqual(proof), "previous version");
            var current = original.ToArray();
            if (phase is not ("history" or "same-bytes")) current[0] = 99;
            Check(File.ReadAllBytes(path).SequenceEqual(current), phase + " staged contents");
            if (confirmed)
            {
                Check(items.Single().PathOnDisk == path && File.Exists(record), "missing confirmed edit");
                var restored = new PcDrive.EditVolume(stage, history, new Receipts(state, profile.Id),
                    _ => [], (_, _, _) => throw new IOException("unexpected download"), profile)
                    { ReportChanges = _ => { } };
                restored.RestoreLocal(items);
                restored.LoadRoot();
                Check(restored.Open(PathOnVolume, 0, 1, out var node, out var file, out _, out _) == 0, "reopen");
                try
                {
                    var stream = (Stream)file;
                    byte[] data = new byte[current.Length];
                    stream.ReadExactly(data);
                    Check(stream.ReadByte() == -1 && data.SequenceEqual(current), "restored bytes");
                }
                finally { restored.Close(node, file); }
                restored.ReleaseReads();
            }
            else
            {
                Check(!File.Exists(record) && items.Count == 2 &&
                    items.Single(i => i.PreviousEdit).PathOnDisk == snapshots.Single() &&
                    items.Single(i => i.UnconfirmedStage(plan, profile)).PathOnDisk == path, "unconfirmed edit");
                string last = Path.Combine(root.FullName, "last.bin"), edit = Path.Combine(root.FullName, "edit.bin");
                var inspected = await items.Single(i => i.UnconfirmedStage(plan, profile)).InspectStage(plan, profile, default);
                await items.Single(i => i.PreviousEdit).CopyTo(last);
                await inspected.ExportStage(plan, profile, edit, default);
                Check(File.ReadAllBytes(last).SequenceEqual(original) && File.ReadAllBytes(edit).SequenceEqual(current)
                    && !PcDrive.CanResume(plan, profile, PendingCache.ForReview(plan.WriteRoot(profile), state)),
                    "export changed bytes or enabled resume");

                // A stale inspection must fail even when the size and write time still match.
                var stamp = File.GetLastWriteTimeUtc(path);
                var changed = current.ToArray();
                changed[changed.Length / 2] ^= 1;
                File.WriteAllBytes(path, changed);
                File.SetLastWriteTimeUtc(path, stamp);
                string retry = Path.Combine(root.FullName, "retry.bin");
                try
                {
                    await inspected.ExportStage(plan, profile, retry, default);
                    throw new InvalidOperationException("stale inspection accepted");
                }
                catch (RecoveryChanged) { }
                Check(!File.Exists(retry) && File.GetLastWriteTimeUtc(path) == stamp &&
                    File.ReadAllBytes(path).SequenceEqual(changed) && File.ReadAllBytes(edit).SequenceEqual(current) &&
                    File.ReadAllBytes(snapshots.Single()).SequenceEqual(original) &&
                    File.ReadAllBytes(previous).SequenceEqual(proof), "stale export changed recovery data");
                var reviewed = PendingCache.ForReview(plan.WriteRoot(profile), state);
                Check(!PcDrive.CanResume(plan, profile, reviewed) &&
                    reviewed.Single(i => i.PreviousEdit).PathOnDisk == snapshots.Single(), "lost previous edit");
                var fresh = await reviewed.Single(i => i.UnconfirmedStage(plan, profile)).InspectStage(plan, profile, default);
                await fresh.ExportStage(plan, profile, retry, default);
                Check(File.ReadAllBytes(retry).SequenceEqual(changed), "reinspection exported stale bytes");
            }
            Console.WriteLine($"PASS crash {phase} resume={confirmed}");
        }
        finally
        {
            if (!running) root.Delete(true);
        }
    }
}
