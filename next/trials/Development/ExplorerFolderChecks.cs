using DKDrive;

internal static class ExplorerFolderChecks
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new IOException(message);
    }

    internal static void Run()
    {
        foreach (var mode in new[] { "readonly", "manual", "create", "move", "delete", "failed", "cancel", "pending", "zero", "zero-delete", "changed", "cached", "before-delete", "during-delete", "transmitting" })
        {
            var temp = Directory.CreateTempSubdirectory("dk-folders-");
            try { Run(temp.FullName, mode); }
            finally { temp.Delete(true); }
            Console.WriteLine("PASS folder " + mode);
        }
    }

    static void Run(string root, string mode)
    {
        var p = new Profile { Drive = "U:", Host = "test.invalid", User = "test", ReadOnly = mode == "readonly", DirTime = mode.StartsWith("zero") ? 0 : 60 };
        var state = new MountPlan("", root, "").CachePath(p);
        string Area(string name) => Directory.CreateDirectory(Path.Combine(state, name)).FullName;
        var tree = new HashSet<string> { "one", "two", @"one\sub" };
        var calls = 0;
        ulong stamp = 0;
        const string folder = @"\one", child = @"\one\sub", empty = @"\two";
        Entry[] List(string dir) => tree.Where(x => Path.GetDirectoryName(x) == dir)
            .Select(x => new Entry(Path.GetFileName(x), true, 0, stamp)).ToArray();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool Apply(SftpFolderActions.Request request, CancellationToken token)
        {
            var (from, to, openedStamp, checkOnly) = request;
            if (openedStamp != stamp) return false;
            if (checkOnly) return true;
            calls++;
            if (mode == "failed") return false;
            if (mode is "move" or "zero")
            {
                started.Set();
                if (!release.Wait(5000)) throw new IOException("move timeout");
            }
            if (from != null && !tree.Remove(from)) return false;
            if (to != null && !tree.Add(to)) return false;
            if (from == "one" && tree.Remove(@"one\sub")) tree.Add(to + @"\sub");
            return true;
        }
        var fs = new PcDrive.EditVolume(Area("stage"), Area("history"), new Receipts(state, p.Id), List,
            (_, _, _) => throw new IOException("unexpected read"), p)
        {
            ReportChanges = _ => { },
            Publish = mode == "manual" ? null : (_, _, _, _) =>
            {
                if (mode == "transmitting")
                {
                    started.Set();
                    release.Wait(5000);
                }
                return false;
            },
            ChangeFolder = Apply,
            CacheLimit = 1 << 20
        };
        fs.CountExistingCopies(Area("reads"), Area("preview"));
        fs.LoadRoot();
        try
        {
            if (mode is "create" or "manual" or "readonly")
            {
                Check((fs.Create(@"\one\new", 1, 1, 16, null, 0, out var created, out var handle, out _, out _) == 0) == (mode == "create"), "create policy");
                if (mode == "create")
                {
                    fs.Close(created, handle);
                    Check(tree.Contains(@"one\new") && calls == 1, "missing directory");
                    Check(fs.Create(@"\one\new", 1, 1, 16, null, 0, out _, out _, out _, out _) != 0 && calls == 1, "creation collision");
                }
                else Check(calls == 0, "unapproved creation");
                return;
            }
            if (mode is "before-delete" or "during-delete" or "transmitting")
            {
                Check(fs.Open(empty, 1, 1, out var dir, out var d, out _, out _) == 0, "open candidate");
                if (mode == "transmitting")
                {
                    Check(fs.Create(@"\one\local", 0, 3, 0, null, 0, out var file, out var f, out _, out _) == 0, "start upload");
                    fs.Cleanup(file, f, @"\one\local", 0);
                    fs.Close(file, f);
                    try
                    {
                        Check(started.Wait(5000), "publisher did not start");
                        Check(fs.CanDelete(dir, d, empty) != 0, "approved delete during upload");
                    }
                    finally { release.Set(); }
                    Check(SpinWait.SpinUntil(() => !fs.WaitingForClose, 5000), "upload did not drain");
                }
                else if (mode == "before-delete")
                {
                    stamp++;
                    Check(fs.CanDelete(dir, d, empty) != 0, "approved replacement deletion");
                }
                else
                {
                    Check(fs.CanDelete(dir, d, empty) == 0, "initial delete");
                    stamp++;
                    fs.Cleanup(dir, d, empty, 1);
                    Check(fs.ExplorerStatus.Contains("확인 필요"), "lost late conflict");
                }
                fs.Close(dir, d);
                Check(calls == 0 && tree.Contains("two"), "deleted replacement");
                return;
            }
            if (mode == "zero-delete") mode = "delete";
            if (mode is "delete" or "failed" or "cancel")
            {
                Check(fs.Open(empty, 1, 1, out var dir, out var d, out _, out _) == 0, "open empty");
                Check(fs.CanDelete(dir, d, empty) == 0 && calls == 0, "early delete");
                fs.Cleanup(dir, d, empty, mode == "cancel" ? 0u : 1u);
                fs.Close(dir, d);
                Check(calls == (mode == "cancel" ? 0 : 1) && tree.Contains("two") == (mode != "delete"), "commit");
                if (mode == "failed") Check(fs.ExplorerStatus.Contains("확인 필요"), "lost failure");
                return;
            }
            Check(fs.Open(folder, 1, 1, out var parent, out var ph, out _, out _) == 0, "open folder");
            if (mode is "changed" or "cached")
            {
                stamp++;
                if (mode == "changed") fs.RequestRefresh();
                Check(fs.Rename(parent, ph, folder, @"\other", false) != 0 && calls == 0, "changed folder moved");
                fs.Close(parent, ph);
                return;
            }
            Check(fs.CanDelete(parent, ph, folder) != 0, "nonempty delete");
            if (mode == "pending")
            {
                Check(fs.Create(@"\one\local", 0, 3, 0, null, 0, out var file, out var f, out _, out _) == 0, "create pending");
                fs.Cleanup(file, f, @"\one\local", 0);
                fs.Close(file, f);
                Check(SpinWait.SpinUntil(() => !fs.WaitingForClose, 5000), "pending timeout");
                Check(fs.Rename(parent, ph, folder, @"\other", false) != 0 && calls == 0, "pending child moved");
                fs.Close(parent, ph);
                return;
            }
            Check(fs.Open(child, 1, 1, out var nested, out var nh, out _, out _) == 0, "open nested");
            Check(fs.Rename(parent, ph, folder, @"\other", false) != 0 && calls == 0, "open child moved");
            fs.Close(nested, nh);
            Check(fs.Rename(parent, ph, folder, empty, true) != 0 && calls == 0, "overwrote existing");
            Check(fs.Rename(parent, ph, folder, @"\one\loop", false) != 0 && calls == 0, "recursive move");
            var move = Task.Run(() => fs.Rename(parent, ph, folder, @"\two\other", true));
            try
            {
                Check(started.Wait(5000), "move not started");
                Check(fs.Open(child, 1, 1, out _, out _, out _, out _) != 0 && !fs.BeginStop(), "reservation bypass");
            }
            finally { release.Set(); }
            Check(move.GetAwaiter().GetResult() == 0 && calls == 1, "move");
            fs.Close(parent, ph);
            Check(fs.Open(child, 1, 1, out _, out _, out _, out _) != 0, "old path survived");
            Check(fs.Open(@"\two\other\sub", 1, 1, out nested, out nh, out _, out _) == 0, "new path missing");
            fs.Close(nested, nh);
        }
        finally { fs.ReleaseReads(); }
    }
}
