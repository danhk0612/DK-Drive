using System.Security.Cryptography;
using System.Diagnostics;
using DKDrive;

static class CacheChecks
{
    const int Size = 65537, Slot = 69632, Full = unchecked((int)0xC000007F);

    static void Check(bool ok, string step)
    {
        if (!ok) throw new IOException(step);
    }

    internal static void Run()
    {
        foreach (string mode in new[] { "retry", "replaced", "fallback" }) Seed(mode);
        Concurrent();
    }

    internal static void Concurrent()
    {
        foreach (string mode in new[] { "listing", "held", "locked", "stale", "relist", "refresh", "stop" })
            DuringCleanup(mode);
    }

    internal static void Bulk()
    {
        BulkRound(16, 16);
        for (int i = 0; i < 3; i++) BulkRound(512, 512);
    }

    static void BulkRound(int folders, int replacements)
    {
        using var store = new Store(1);
        string reads = store.Area("reads");
        int count = 0, files = folders * 8;
        bool removed = false;
        Entry[] List(string dir)
        {
            if (removed) return [];
            if (dir == "") return Enumerable.Range(0, folders + 1).Select(i => new Entry($"d{i}", true, 0)).ToArray();
            int entries = dir == $"d{folders}" ? replacements : 8;
            return Enumerable.Range(0, entries).Select(i => new Entry($"f{i}", false, dir == "d0" && i == 0 ? Size : 1)).ToArray();
        }
        var fs = new PcDrive.EditVolume(store.Area("stage"), store.Area("history"), null, List,
            (name, length, _) =>
            {
                string path = Path.Combine(reads, (++count).ToString());
                byte[] bytes = new byte[length];
                bytes[0] = name.StartsWith($"d{folders}\\") ? (byte)91 : (byte)42;
                File.WriteAllBytes(path, bytes);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(bytes)));
            }, new Profile { DirTime = 600 }) { CacheLimit = (files - 1) * 4096L + Slot, ReportChanges = _ => { } };
        void Read(int folder, int item, byte expected)
        {
            Check(fs.Open($@"\d{folder}\f{item}", 0, 1, out var n, out var d, out _, out _) == 0, "bulk open");
            try { Check((d is byte[] bytes ? bytes[0] : ((Stream)d).ReadByte()) == expected, "bulk stale bytes"); }
            finally { fs.Close(n, d); }
        }
        fs.LoadRoot();
        for (int i = 0; i < files; i++) Read(i / 8, i % 8, 42);
        Check(count == files && Directory.GetFiles(reads).Length == files, "bulk not at capacity");
        // Use an actual disk handle, not the memory seed for a small file.
        Check(fs.Open(@"\d0\f0", 0, 1, out var old, out var prior, out _, out _) == 0 && prior is FileStream, "bulk held open");
        long before = GC.GetTotalMemory(true);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var timer = Stopwatch.StartNew();
        double pressure, expire;
        long pressureBytes;
        using (var locked = File.OpenRead(store.PathOf(2)))
        {
            fs.RefreshListing();
            for (int i = 0; i < replacements; i++) Read(folders, i, 91);
            pressure = timer.Elapsed.TotalMilliseconds;
            pressureBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Check(count == files + replacements && Directory.GetFiles(reads).Length == files, "bulk quota");
            Read(folders, 0, 91);
            Check(count == files + replacements, "fresh cache evicted");
            removed = true;
            timer.Restart();
            fs.RefreshListing();
            byte[] sd = null;
            Check(fs.GetSecurityByName(@"\d0", out _, ref sd) < 0, "removed folder visible");
            expire = timer.Elapsed.TotalMilliseconds;
            Check(locked.ReadByte() == 42 && ((Stream)prior).ReadByte() == 42,
                "held bytes lost");
        }
        fs.Close(old, prior);
        fs.ReleaseReads();
        Check(!Directory.EnumerateFiles(reads).Any(), "bulk cache not retired");
        long after = GC.GetTotalMemory(true);
        GC.KeepAlive(fs);
        Console.WriteLine($"PASS bulk {files} replacements={replacements} allocated={pressureBytes} " +
            $"pressureMs={pressure:F2} expireMs={expire:F2} managedBefore={before} managedAfter={after}");
    }

    sealed class Store(int slots) : IDisposable
    {
        readonly DirectoryInfo root = Directory.CreateTempSubdirectory("dk-quota-");
        public string Area(string name) => root.CreateSubdirectory(name).FullName;
        public string PathOf(int number) => Path.Combine(Area("reads"), number.ToString());
        public int Fetches;
        public readonly byte[] Bytes = new byte[Size];
        public PcDrive.EditVolume Create(Action beforeHash = null)
        {
            Bytes[^1] = 42;
            var profile = new Profile { DirTime = 120, Host = "test.invalid", User = "test" };
            var fs = new PcDrive.EditVolume(Area("stage"), Area("history"), new Receipts(root.FullName, profile.Id),
                dir => dir == "" ? [new Entry("data", false, Size), new Entry("other", true, 0)] :
                    [new Entry("peer", false, Size)], (_, _, _) =>
                {
                    string path = PathOf(++Fetches);
                    File.WriteAllBytes(path, Bytes);
                    return new Downloaded(path, Convert.ToHexString(SHA256.HashData(Bytes)));
                }, profile) { CacheLimit = slots * Slot, ReportChanges = _ => { }, BeforeRetiredHash = beforeHash };
            fs.LoadRoot();
            return fs;
        }
        public void Dispose() => root.Delete(true);
    }

    static void DuringCleanup(string mode)
    {
        using var store = new Store(1);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var limit = TimeSpan.FromSeconds(5);
        int checks = 0;
        var fs = store.Create(() =>
        {
            if (Interlocked.Increment(ref checks) != 1) return;
            entered.Set();
            if (!release.Wait(limit)) throw new TimeoutException("cleanup not released");
        });
        bool stale = mode is "stale" or "relist";
        string initial = stale ? @"\other\peer" : @"\data";
        string next = stale ? @"\data" : @"\other\peer";
        Check(fs.Open(initial, 0, 1, out var old, out var prior, out _, out _) == 0, "prime cache");
        if (mode != "held") fs.Close(old, prior);
        void Lookup()
        {
            byte[] security = null;
            Check(fs.GetSecurityByName(@"\other", out _, ref security) == 0, "folder lookup");
        }
        int Read()
        {
            int status = fs.Open(next, 0, 1, out var n, out var d, out _, out _);
            if (status == 0)
            {
                try { Check(SHA256.HashData((Stream)d).SequenceEqual(SHA256.HashData(store.Bytes)), "peer bytes"); }
                finally { fs.Close(n, d); }
            }
            return status;
        }
        fs.RefreshListing();
        if (mode == "locked")
        {
            using var locked = File.OpenRead(store.PathOf(1));
            Lookup();
            Check(Read() == Full && store.Fetches == 1, "locked read was not charged");
        }
        var cleanup = Task.Run(() =>
        {
            if (mode == "locked" || stale) return Read();
            Lookup();
            return 0;
        });
        Task<int> waiting = null;
        try
        {
            Check(entered.Wait(limit), "cleanup did not start");
            if (mode == "relist") fs.RefreshListing();
            Task.Run(Lookup).WaitAsync(limit).GetAwaiter().GetResult();
            try { fs.ReserveQuit(); throw new InvalidOperationException("quit during cleanup"); }
            catch (IOException e) when (e.Message == PcDrive.PendingOperation) { }
            if (mode == "refresh") fs.RefreshListing();
            if (mode == "stop") Check(fs.BeginStop(), "stop");
            else if (mode != "locked" && !stale)
            {
                using var started = new ManualResetEventSlim();
                waiting = Task.Run(() => { started.Set(); return Read(); });
                Check(started.Wait(limit) && !waiting.Wait(25), "read escaped cleanup");
            }
            Check(store.Fetches == 1, "exceeded one-copy limit");
        }
        finally
        {
            release.Set();
            Check(cleanup.WaitAsync(limit).GetAwaiter().GetResult() == 0, "cleanup read");
        }
        int result = waiting?.WaitAsync(limit).GetAwaiter().GetResult() ?? 0;
        if (mode == "held")
        {
            Check(result == Full && store.Fetches == 1 && ((Stream)prior).Length == Size, "held charge");
            fs.Close(old, prior);
            result = Read();
        }
        Check(result == 0 && store.Fetches == (mode == "stop" ? 1 : 2), "retry count");
        fs.ReleaseReads();
        Check(Directory.GetFiles(store.Area("reads")).Length == 0, "retained temporary file");
        Console.WriteLine($"PASS cache cleanup {mode}");
    }

    static void Seed(string mode)
    {
        using var store = new Store(mode == "fallback" ? 3 : 2);
        var fs = store.Create();
        Check(fs.Open(@"\data", 0, 3, out var n, out var d, out _, out _) == 0, "writer");
        string seed = store.PathOf(1);
        try
        {
            int Save() => fs.Overwrite(n, d, 0, false, 0, out _);
            if (mode == "retry")
            {
                using (File.OpenRead(seed))
                    Check(Save() == Full && fs.LastSpaceIssue == TrialDrive.SpaceIssue.Cache &&
                        ((Stream)d).Length == Size && File.ReadAllBytes(seed).SequenceEqual(store.Bytes), "locked seed");
                Check(Save() == 0 && fs.LastSpaceIssue == TrialDrive.SpaceIssue.None, "same handle retry");
            }
            else
            {
                File.Move(seed, seed + ".moved");
                File.WriteAllBytes(seed, store.Bytes);
                Check(Save() == (mode == "fallback" ? 0 : Full) && File.Exists(seed), "foreign seed moved");
            }
            var history = Directory.GetFiles(store.Area("history"), "*", SearchOption.AllDirectories);
            if (mode == "replaced")
                Check(history.Length == 0 && ((Stream)d).Length == Size, "failed overwrite changed data");
            else
                Check(File.ReadAllBytes(history.Single()).SequenceEqual(store.Bytes) && ((Stream)d).Length == 0,
                    "missing original history");
        }
        finally
        {
            fs.Cleanup(n, d, @"\data", 0);
            fs.Close(n, d);
            fs.ReleaseReads();
        }
        if (mode != "retry") Check(File.ReadAllBytes(seed).SequenceEqual(store.Bytes), "foreign seed deleted");
        Console.WriteLine($"PASS cache seed {mode}");
    }
}
