using System.Security.Cryptography;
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
        foreach (string mode in new[] { "listing", "held", "locked", "stale", "refresh", "stop" })
            DuringCleanup(mode);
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
        string initial = mode == "stale" ? @"\other\peer" : @"\data";
        string next = mode == "stale" ? @"\data" : @"\other\peer";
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
            if (mode is "locked" or "stale") return Read();
            Lookup();
            return 0;
        });
        Task<int> waiting = null;
        try
        {
            Check(entered.Wait(limit), "cleanup did not start");
            Task.Run(Lookup).WaitAsync(limit).GetAwaiter().GetResult();
            try { fs.ReserveQuit(); throw new InvalidOperationException("quit during cleanup"); }
            catch (IOException e) when (e.Message == PcDrive.PendingOperation) { }
            if (mode == "refresh") fs.RefreshListing();
            if (mode == "stop") Check(fs.BeginStop(), "stop");
            else if (mode is not ("locked" or "stale"))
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
