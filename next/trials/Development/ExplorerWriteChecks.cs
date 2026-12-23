using DKDrive;
using System.Security.Cryptography;

internal static class ExplorerWriteChecks
{
    static void Check(bool ok, string reason)
    {
        if (!ok) throw new IOException(reason);
    }

    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("dk-archive-");
        try
        {
            var path = Path.Combine(temp.FullName, "edit");
            var archived = Path.Combine(temp.FullName, "archived");
            File.WriteAllBytes(path, [17]);
            var digest = SHA256.HashData(new byte[] { 17 });
            using var original = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            File.Move(path, path + ".old");
            File.WriteAllBytes(path, [17]);
            Check(!TrialDrive.ArchiveVerified(original, path, digest, archived, default), "different identity");
            using var current = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            File.WriteAllBytes(archived, [18]);
            Check(!TrialDrive.ArchiveVerified(current, path, digest, archived, default) &&
                File.ReadAllBytes(archived) is [18], "archive collision");
            Check(TrialDrive.ArchiveVerified(current, path, digest, archived + ".new", default) &&
                !File.Exists(path) && File.ReadAllBytes(archived + ".new") is [17], "verified archive");
            string deep = temp.FullName;
            while (deep.Length < 280) deep = Path.Combine(deep, "nested-folder");
            Directory.CreateDirectory(deep);
            var longer = Path.Combine(deep, "long.txt");
            Check(TrialDrive.ArchiveVerified(current, archived + ".new", digest, longer, default) &&
                File.ReadAllBytes(longer) is [17], "long verified archive");
        }
        finally { temp.Delete(true); }
        Console.WriteLine("PASS archive verified handle");
        ExplorerFolderChecks.Run();
        foreach (string mode in new[] { "manual", "complete", "conflict", "offline", "delete", "cancel", "move", "shell-move", "occupied", "failed-delete", "partial" })
        {
            var root = Directory.CreateTempSubdirectory("dk-explorer-");
            try { Verify(root.FullName, mode); }
            finally { root.Delete(true); }
            Console.WriteLine("PASS explorer " + mode);
        }
    }

    static void Verify(string root, string mode)
    {
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test", ReadOnly = false };
        var plan = new MountPlan("", root, "");
        var state = plan.CachePath(profile);
        string Area(string name) => Directory.CreateDirectory(Path.Combine(state, name)).FullName;
        var stage = Area("stage");
        var reads = Area("reads");
        var files = new Dictionary<string, byte[]> { ["one"] = [73] };
        const string shellTarget = @"\nested\one";
        if (mode == "occupied") files.Add(shellTarget[1..], [92]);
        const string source = @"\one", target = @"\nested\two";
        int calls = 0, previews = 0;
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var session = new CancellationTokenSource();
        Entry[] List(string dir) => files.Where(x => Path.GetDirectoryName(x.Key) == dir)
            .Select(x => new Entry(Path.GetFileName(x.Key), false, x.Value.Length))
            .Concat(dir == "" ? [new Entry("nested", true, 0)] : Array.Empty<Entry>()).ToArray();
        Downloaded Fetch(string name, long length, CancellationToken token)
        {
            string temp = Path.Combine(reads, Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(temp, files[name]);
            return new(temp, Convert.ToHexString(SHA256.HashData(files[name])));
        }
        bool Save(string name, byte[] digest, CancellationToken token, NewFileObservation.Batch batch)
        {
            calls++;
            started.Set();
            if (!release.Wait(5000) || mode == "conflict") return false;
            string file = Path.Combine(stage, name);
            var data = File.ReadAllBytes(file);
            if (!digest.SequenceEqual(SHA256.HashData(data))) return false;
            File.Move(file, Path.Combine(root, "verified"));
            files.Add(name, data);
            return true;
        }
        Func<bool> Prepare(string name, string destination, string hash, CancellationToken token)
        {
            previews++;
            Check(hash == Convert.ToHexString(SHA256.HashData(files[name])), "wrong source");
            return () =>
            {
                calls++;
                if (mode == "failed-delete") return false;
                var data = files[name];
                files.Remove(name);
                if (destination != null) files.Add(destination, data);
                return true;
            };
        }
        var volume = new PcDrive.EditVolume(stage, Area("history"), new Receipts(state, profile.Id), List, Fetch, profile)
        {
            ReportChanges = _ => { }, CacheLimit = 1024 * 1024,
            BeforeHistoryFlush = mode == "partial" ? () => throw new IOException("simulated history failure") : null,
            Publish = mode == "manual" ? null : Save,
            PrepareMove = mode == "manual" ? null : Prepare,
            ReadToken = () => session.Token
        };
        volume.CountExistingCopies(reads, Area("preview"));
        volume.LoadRoot();
        void Idle() => Check(SpinWait.SpinUntil(() => !volume.WaitingForClose, 5000), "write did not settle");
        if (mode is "manual" or "complete" or "conflict" or "offline" or "partial")
        {
            Check(volume.Create(target, 0, 3, 0, null, 0, out var n, out var d, out _, out _) == 0, "create");
            Check(volume.Open(target, 0, 3, out var other, out var writer, out _, out _) == 0, "second writer");
            if (mode == "partial")
            {
                Check(volume.SetFileSize(n, d, 1, false, out _) == 0 && volume.Flush(n, d, out _) == 0, "partial write");
                Check(volume.SetFileSize(n, d, 0, false, out _) != 0, "expected failure");
                release.Set();
            }
            volume.Cleanup(n, d, target, 0);
            volume.Cleanup(other, writer, target, 0);
            volume.Close(other, writer);
            Check(calls == 0, "sent before last close");
            if (mode == "offline") session.Cancel();
            volume.Close(n, d);
            if (mode is "complete" or "conflict")
            {
                try
                {
                    Check(started.Wait(5000) && !volume.BeginStop(), "detach during transfer");
                    Check(volume.Open(target, 0, 3, out _, out _, out _, out _) != 0, "concurrent edit");
                    Check(volume.Open(source, 0, 1, out n, out d, out _, out _) == 0, "unrelated read blocked");
                    volume.Close(n, d);
                }
                finally { release.Set(); }
            }
            Idle();
            Check(calls == (mode is "complete" or "conflict" ? 1 : 0), "unexpected submission");
            Check(PendingCache.HasPending(plan.WriteRoot(profile)) == (mode != "complete"), "wrong pending state");
            Check(files.ContainsKey(target[1..]) == (mode == "complete"), "wrong publication");
            if (mode == "partial")
                Check(!PendingCache.ForReview(plan.WriteRoot(profile), state).Single().Complete, "sealed partial write");
        }
        else
        {
            Check(volume.Open(source, 0, 0x110080, out var n, out var d, out _, out _) == 0, "source");
            Check(volume.Rename(n, d, source, target, true) != 0 && previews == 0, "replace bypass");
            if (mode is "shell-move" or "occupied")
            {
                Check(volume.Open(@"\nested", 0, 1, out var folder, out var handle, out _, out _) == 0, "folder");
                volume.Close(folder, handle);
                if (mode == "occupied")
                {
                    Check(volume.Open(shellTarget, 0, 1, out var other, out var reader, out _, out _) == 0, "occupied target");
                    volume.Close(other, reader);
                }
                Check((volume.Rename(n, d, source, shellTarget, true) == 0) == (mode == "shell-move"), "shell move");
            }
            else if (mode == "move")
                Check(volume.Rename(n, d, source, target, false) == 0, "rename");
            else
                Check(volume.CanDelete(n, d, source) == 0 && calls == 0, "premature removal");
            volume.Cleanup(n, d, source, mode is "delete" or "failed-delete" ? 1u : 0u);
            volume.Close(n, d);
            Idle();
            Check(previews == (mode == "occupied" ? 0 : 1) && calls == (mode is "cancel" or "occupied" ? 0 : 1), "unexpected replay");
            Check(files.ContainsKey("one") == (mode is "cancel" or "failed-delete" or "occupied"), "wrong removal");
            if (mode == "occupied") Check(files["one"] is [73] && files[shellTarget[1..]] is [92], "clobbered target");
            if (mode == "shell-move") Check(files[shellTarget[1..]] is [73], "lost move");
            Check(files.ContainsKey(target[1..]) == (mode == "move"), "wrong target");
        }
        Check((volume.ExplorerStatus?.Contains("확인 필요") == true) ==
            (mode is "failed-delete" or "conflict" or "offline" or "partial"), "wrong status");
        volume.ReleaseReads();
    }
}
