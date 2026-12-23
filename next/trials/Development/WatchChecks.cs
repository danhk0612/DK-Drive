using System.Diagnostics;
using DKDrive;

internal static class WatchChecks
{
    public static void Run()
    {
        foreach (int seconds in new[] { 0, 5 })
        {
            var temp = Directory.CreateTempSubdirectory("dk-nav-");
            try { CheckNavigation(temp, seconds); }
            finally { temp.Delete(true); }
        }
        foreach (int lifetime in new[] { 0, 120 })
        {
            var temp = Directory.CreateTempSubdirectory("dk-watch-");
            try { Measure(temp, lifetime); }
            finally { temp.Delete(true); }
        }
        foreach (string outcome in new[] { "refresh", "refresh-failure", "cancel", "close", "close-failure", "failure", "stop" })
        {
            var temp = Directory.CreateTempSubdirectory("dk-watch-race-");
            try { CheckDelayed(temp, outcome); }
            finally { temp.Delete(true); }
        }
        var root = Directory.CreateTempSubdirectory("dk-watch-busy-");
        try { CheckForegroundRefresh(root); }
        finally { root.Delete(true); }
        var tree = Directory.CreateTempSubdirectory("dk-watch-tree-");
        try { CheckTree(tree); }
        finally { tree.Delete(true); }
    }

    static void CheckNavigation(DirectoryInfo temp, int seconds)
    {
        var profile = new Profile { DirTime = seconds };
        int calls = 0, revision = 1;
        bool removed = false;
        Entry[] List(string dir)
        {
            calls++;
            return dir switch
            {
                "" => [new("sub", true, 0)],
                "sub" => removed ? [] : [new("a", true, 0), new("b", true, 0)],
                @"sub\a" or @"sub\b" => [new("item", false, revision)],
                _ => throw new IOException("unexpected folder")
            };
        }
        var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
            temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id), List,
            (_, _, _) => throw new IOException("listing read file contents"), profile)
            { ReportChanges = _ => { } };
        void Visit(string path)
        {
            Check(fs.Open(path, 0, 1, out var node, out var file, out _, out _) == 0, "folder open");
            try
            {
                object cursor = null;
                int sorted = fs.ListingBuilds;
                Check(fs.GetDirInfoByName(node, file, "ITEM", out var exact, out var hit) == 0 &&
                    exact == "item" && hit.FileSize == (ulong)revision, "exact lookup mismatch");
                Check(fs.GetDirInfoByName(node, file, "desktop.ini", out _, out _) != 0 &&
                    fs.ListingBuilds == sorted, "missing entry sorted siblings");
                Check(fs.ReadDirectoryEntry(node, file, "*", null, ref cursor, out var name, out var info)
                    && name == "item" && info.FileSize == (ulong)revision, "listing mismatch");
            }
            finally { fs.Close(node, file); }
        }
        for (int i = 0; i < 6; i++) { Visit(@"\sub\a"); Visit(@"\sub\b"); }
        Check(seconds == 0 ? calls >= 36 : calls == 4, "wrong navigation request count");
        Console.WriteLine($"PASS 12 folder visits, seconds={seconds}, listing requests={calls}");
        revision++;
        fs.RefreshListing();
        Visit(@"\sub\a");
        Check(fs.Open(@"\sub\a", 0, 1, out var parent, out var handle, out _, out _) == 0, "parent open");
        removed = true;
        fs.RefreshListing();
        try
        {
            Check(fs.GetDirInfoByName(parent, handle, "item", out _, out _) != 0, "stale child");
        }
        finally { fs.Close(parent, handle); }
    }

    public static void Repeat(int rounds)
    {
        var temp = Directory.CreateTempSubdirectory("dk-watch-repeat-");
        try { Measure(temp, 0, rounds); }
        finally { temp.Delete(true); }
    }

    static void CheckTree(DirectoryInfo temp)
    {
        var profile = new Profile { DirTime = 0 };
        var calls = new List<string>();
        int phase = 0;
        Entry[] List(string dir)
        {
            calls.Add(dir);
            if (dir != "") return [];
            return phase switch
            {
                0 => [new("A", true, 0)],
                1 => [],
                2 => [new("A", false, 1)],
                3 => [new("a", true, 0)],
                4 => [new("A", true, 0), new("a", true, 0)],
                _ => Reader.ParseListing(new MemoryStream(
                    """{"list":[{"Name":"\uD800","Path":"x","IsDir":false,"Size":1}]}"""u8.ToArray()), "")
            };
        }
        var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
            temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id), List,
            (_, _, _) => throw new InvalidOperationException("unexpected download"), profile)
            { ReportChanges = _ => { } };
        Check(fs.Open(@"\", 0, 1, out var root, out var rootFile, out _, out _) == 0, "root watcher");
        Check(fs.Open(@"\A", 0, 1, out var a, out var first, out _, out _) == 0, "folder watcher");
        Check(fs.Open(@"\a", 0, 1, out var alias, out var second, out _, out _) == 0, "alias watcher");
        fs.Close(alias, second);
        try
        {
            for (phase = 0; phase <= 5; phase++)
            {
                calls.Clear();
                Check(fs.PollDirectories() == (phase < 4), "invalid listing accepted or missing folder rejected");
                Check(phase switch
                {
                    0 => calls is ["", "A"],
                    3 => calls is ["", "a"],
                    _ => calls is [""]
                }, "queried a stale name or duplicate watch");
            }
        }
        finally { fs.Close(a, first); fs.Close(root, rootFile); }
        Console.WriteLine("PASS root, shared watcher, removal, type and case changes, invalid listings");
    }

    static void CheckForegroundRefresh(DirectoryInfo temp)
    {
        var profile = new Profile { DirTime = 0 };
        int size = 1;
        var events = new List<Fsp.Interop.NotifyInfo>();
        PcDrive.EditVolume fs = null;
        Entry[] List(string path)
        {
            if (path == "") return [new("a", true, 0), new("b", true, 0)];
            if (path == "a" && size > 1)
            {
                // A foreground lookup starts a new generation each time.
                byte[] descriptor = null;
                Check(fs.GetSecurityByName(@"\b", out _, ref descriptor) == 0, "foreground lookup");
                throw new HttpRequestException("obsolete response");
            }
            return [new("file", false, size)];
        }
        fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
            temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id), List,
            (_, _, _) => throw new InvalidOperationException("unexpected download"), profile)
            { ReportChanges = events.AddRange };
        Check(fs.Open(@"\a", 0, 1, out var a, out var first, out _, out _) == 0, "first watch");
        Check(fs.Open(@"\b", 0, 1, out var b, out var last, out _, out _) == 0, "last watch");
        try
        {
            Check(fs.PollDirectories(), "initial poll");
            for (size = 2; size <= 4; size++)
            {
                events.Clear();
                Check(fs.PollDirectories() && !fs.Offline && events is [{ FileName: @"\b\file" }],
                    "foreground access starved the second watcher");
            }
        }
        finally { fs.Close(a, first); fs.Close(b, last); }
        Console.WriteLine("PASS later watched folders progress during foreground refresh");
    }

    static void Check(bool ok, string step)
    {
        if (!ok) throw new IOException(step);
    }

    static void CheckDelayed(DirectoryInfo temp, string outcome)
    {
        var profile = new Profile { DirTime = 120 };
        var events = new List<Fsp.Interop.NotifyInfo>();
        using var session = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var limit = TimeSpan.FromSeconds(10);
        int size = 1;
        Entry[] List(string path)
        {
            if (path == "") return [new("watched", true, 0)];
            int response = size;
            if (response == 2)
            {
                started.Set();
                Check(finish.Wait(limit), "poll stalled");
                if (outcome.EndsWith("failure", StringComparison.Ordinal)) throw new HttpRequestException("offline");
            }
            return [new("data", false, response)];
        }
        var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
            temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id), List,
            (_, _, _) => throw new InvalidOperationException("unexpected download"), profile)
            { ReportChanges = events.AddRange };
        Check(fs.Open(@"\watched", 0, 1, out var node, out var file, out _, out _) == 0, "watch open");
        bool closed = false;
        try
        {
            Check(fs.PollDirectories(), "initial watch");
            size = 2;
            fs.RefreshListing();
            var poll = Task.Run(() => fs.PollDirectories(session.Token));
            try
            {
                Check(started.Wait(limit), "poll did not start");
                Check(!fs.TryReserveReconnect() && !fs.WatchDue, "poll not reserved");
                try { fs.ReserveQuit(); throw new IOException("quit ignored pending poll"); }
                catch (IOException e) when (e.Message == PcDrive.PendingOperation) { }
                // Hold the network response until another callback can complete.
                Check(fs.GetFileInfo(node, file, out _) == 0 && !poll.IsCompleted, "blocked local callback");
                switch (outcome)
                {
                    case "refresh" or "refresh-failure": fs.RefreshListing(); break;
                    case "cancel": session.Cancel(); break;
                    case "stop": Check(fs.BeginStop(), "stop rejected"); break;
                    case "close" or "close-failure": fs.Close(node, file); closed = true; break;
                }
            }
            finally { finish.Set(); }
            bool success = poll.WaitAsync(limit).GetAwaiter().GetResult();
            Check(success == (outcome is not ("cancel" or "failure")) && events.Count == 0,
                $"late response accepted: {outcome}");
            if (outcome == "failure") Check(fs.Offline, "failed poll did not pause remote reads");
            if (outcome is "refresh" or "refresh-failure") Check(fs.WatchDue, "superseded poll not rescheduled");
            if (!closed && outcome != "stop")
            {
                size = 3;
                fs.RefreshListing();
                Check(fs.PollDirectories() && !fs.Offline &&
                    events is [{ FileName: @"\watched\data", Action: Fsp.Interop.NotifyAction.Modified }],
                    "missed fresh response");
            }
        }
        finally { if (!closed) fs.Close(node, file); }
        Check(!fs.WaitingForClose && !fs.WatchDue, "poll still pending");
        Console.WriteLine($"PASS delayed watch {outcome}");
    }

    static void Measure(DirectoryInfo temp, int lifetime, int repeat = 0)
    {
        const int count = 100;
        var profile = new Profile { DirTime = lifetime };
        var calls = new Dictionary<string, int>(StringComparer.Ordinal);
        var events = new List<Fsp.Interop.NotifyInfo>();
        int round = 0;
        Entry[] List(string path)
        {
            calls[path] = calls.GetValueOrDefault(path) + 1;
            return path switch
            {
                "" => [new("상위", true, 0)],
                "상위" => Enumerable.Range(0, count).Select(i => new Entry($"sub{i}", true, 0)).ToArray(),
                _ => [new("first", false, round), new("last", false, 1)]
            };
        }
        var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
            temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id), List,
            (_, _, _) => throw new InvalidOperationException("unexpected download"), profile)
            { ReportChanges = events.AddRange };
        var handles = new List<(object Node, object File)>();
        try
        {
            for (int i = 0; i < count; i++)
            {
                Check(fs.Open($@"\상위\sub{i}", 0, 1, out var node, out var file, out _, out _) == 0, "open watcher");
                handles.Add((node, file));
            }
            using var process = Process.GetCurrentProcess();
            var timer = Stopwatch.StartNew();
            var cpu = process.TotalProcessorTime;
            var times = new double[repeat == 0 ? 7 : repeat];
            for (round = 0; round <= times.Length; round++)
            {
                calls.Clear();
                events.Clear();
                if (repeat == 0 || round % 100 == 0) fs.RefreshListing();
                int builds = fs.ListingBuilds;
                long start = Stopwatch.GetTimestamp();
                Check(fs.PollDirectories(), "directory poll");
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Check(calls.Count == count + 2 && calls.Values.All(x => x == 1) && fs.ListingBuilds == builds,
                    "duplicate request or unnecessary sorting");
                if (round == 0) continue;
                times[round - 1] = elapsed;
                Check(events.Count == count && events.All(x => x.Action == Fsp.Interop.NotifyAction.Modified) &&
                    events.Select(x => x.FileName).Distinct().Count() == count, "missed or duplicate changes");
                if (repeat > 0)
                {
                    if (round == 50 || round % 500 == 0 || round == repeat)
                    {
                        long managed = GC.GetTotalMemory(true);
                        process.Refresh();
                        Console.WriteLine($"round={round} managed={managed} private={process.PrivateMemorySize64} " +
                            $"handles={process.HandleCount} elapsed={timer.Elapsed.TotalSeconds:F1}s cpu={(process.TotalProcessorTime - cpu).TotalSeconds:F2}s");
                    }
                    Thread.Sleep(40);
                }
                if (round == times.Length)
                {
                    Array.Sort(times);
                    Console.WriteLine(FormattableString.Invariant(
                        $"PASS watch dirTime={lifetime} root={calls[""]} parent={calls["상위"]} total={calls.Values.Sum()} sorted={fs.ListingBuilds - builds} median={(times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2:F3} max={times[^1]:F3}ms"));
                }
            }
            calls.Clear();
            Check(fs.WatchDue == (lifetime == 0) && fs.PollDirectories(), "watch deadline");
            Check(calls.Values.Sum() == (lifetime == 0 ? count + 2 : 0), "watch ignored listing lifetime");
            calls.Clear();
            byte[] descriptor = null;
            Check(fs.GetSecurityByName(@"\상위\sub0\first", out _, ref descriptor) == 0 &&
                calls.Count == (lifetime == 0 ? 3 : 0), "poll changed ordinary listing lifetime");
        }
        finally { foreach (var (node, file) in handles) fs.Close(node, file); }
        Check(!fs.WatchDue && fs.TryReserveReconnect(), "watcher retained");
    }
}
