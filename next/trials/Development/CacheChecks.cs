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

    internal static void Batches()
    {
        foreach (string mode in new[] { "refresh", "stop", "detach" }) Batch(mode);
    }

    static void Batch(string mode)
    {
        using var store = new Store(1);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var limit = TimeSpan.FromSeconds(10);
        const int count = 257;
        bool removed = false;
        int batches = 0;
        var fs = new PcDrive.EditVolume(store.Area("stage"), store.Area("history"), null,
            _ => removed ? [] : Enumerable.Range(1, count).Select(i => new Entry($"f{i}", false, 1)).ToArray(),
            (_, _, _) =>
            {
                string path = store.PathOf(++store.Fetches);
                File.WriteAllBytes(path, [42]);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(new byte[] { 42 })));
            }, new Profile { DirTime = 600 })
        {
            CacheLimit = count * 4096L, ReportChanges = _ => { },
            BeforeRetiredHash = () =>
            {
                if (++batches != 1) return;
                entered.Set();
                if (!release.Wait(limit)) throw new TimeoutException("batch not released");
            }
        };
        fs.LoadRoot();
        for (int i = 1; i <= count; i++)
        {
            Check(fs.Open($@"\f{i}", 0, 1, out var n, out var d, out _, out _) == 0, "batch open");
            fs.Close(n, d);
        }
        void Lookup()
        {
            byte[] sd = null;
            Check(fs.GetSecurityByName(@"\f1", out _, ref sd) < 0, "stale batch listing");
        }
        string changed = store.PathOf(1), reused = store.PathOf(2), locked = store.PathOf(3);
        void ReplaceFiles()
        {
            var stamp = File.GetLastWriteTimeUtc(changed);
            File.WriteAllBytes(changed, [99]);
            File.SetLastWriteTimeUtc(changed, stamp);
            File.Move(reused, reused + ".old");
            File.WriteAllBytes(reused, [42]);
            File.Delete(store.PathOf(4));
        }
        if (mode == "detach") ReplaceFiles();
        else
        {
            using var held = File.OpenRead(locked);
            removed = true;
            fs.RefreshListing();
            var task = Task.Run(Lookup);
            try
            {
                Check(entered.Wait(limit), "batch not started");
                Task.Run(Lookup).WaitAsync(limit).GetAwaiter().GetResult();
                try { fs.ReserveQuit(); throw new InvalidOperationException("quit during batch"); }
                catch (IOException e) when (e.Message == PcDrive.PendingOperation) { }
                ReplaceFiles();
                if (mode == "stop") Check(fs.BeginStop(), "batch stop");
                else fs.RefreshListing();
            }
            finally
            {
                release.Set();
                task.WaitAsync(limit).GetAwaiter().GetResult();
            }
            Check(File.Exists(locked) && held.ReadByte() == 42, "locked batch file");
            Check(mode == "stop" ? batches == 1 : batches >= 2, "batch continuation");
        }
        fs.ReleaseReads();
        Check(Directory.GetFiles(store.Area("reads")).Length == 3 &&
            File.ReadAllBytes(changed).Single() == 99 && File.ReadAllBytes(reused).Single() == 42 &&
            File.ReadAllBytes(reused + ".old").Single() == 42, "batch ownership");
        Console.WriteLine($"PASS batch {mode}");
    }

    internal static void Reclaim()
    {
        const int mib = 1024 * 1024;
        ReclaimRound(Enumerable.Repeat(4096, 64).ToArray(), 64 * 4096, true);
        foreach (int request in new[] { 2, 5, 13 })
            ReclaimRound([12 * mib, mib, 4 * mib, 2 * mib], request * mib, false);
        CloseDuringRetry();
    }

    static void CloseDuringRetry()
    {
        using var store = new Store(1);
        bool removed = false;
        Action release = null;
        var fs = new PcDrive.EditVolume(store.Area("stage"), store.Area("history"), null,
            _ => removed ? [new Entry("new", false, 2 * Slot)] :
                [new Entry("one", false, Size), new Entry("two", false, Size)],
            (_, length, _) =>
            {
                var bytes = new byte[length];
                string path = store.PathOf(++store.Fetches);
                File.WriteAllBytes(path, bytes);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(bytes)));
            }, new Profile { DirTime = 600 })
        {
            CacheLimit = 2 * Slot, ReportChanges = _ => { },
            BeforeRetiredHash = () => Interlocked.Exchange(ref release, null)?.Invoke()
        };
        fs.LoadRoot();
        Check(fs.Open(@"\one", 0, 1, out var node, out var held, out _, out _) == 0, "held open");
        Check(fs.Open(@"\two", 0, 1, out var other, out var file, out _, out _) == 0, "second open");
        fs.Close(other, file);
        using (File.OpenRead(store.PathOf(1)))
        using (File.OpenRead(store.PathOf(2)))
        {
            removed = true;
            fs.RefreshListing();
            byte[] sd = null;
            Check(fs.GetSecurityByName(@"\new", out _, ref sd) == 0, "detach two locked copies");
        }
        release = () => fs.Close(node, held);
        int status = fs.Open(@"\new", 0, 1, out var next, out var result, out _, out _);
        release?.Invoke();
        Check(release == null && status == 0 && store.Fetches == 3, $"close during retry {status:X}");
        fs.Close(next, result);
        fs.ReleaseReads();
        Check(!Directory.EnumerateFiles(store.Area("reads")).Any(), "retry leftovers");
        Console.WriteLine("PASS reclaim close during retry");
    }

    internal static void Fit()
    {
        const int unit = 256 * 1024;
        ReclaimRound([19 * unit, 16 * unit, 18 * unit], 18 * unit, false);
        ReclaimRound([16 * unit, 19 * unit, 18 * unit], 18 * unit, false);
        ReclaimRound([19 * unit, 18 * unit, 17 * unit], 16 * unit, false, 17 * unit);
        ReclaimRound([16 * unit, 19 * unit], 18 * unit, false, 19 * unit);
        ReclaimRound([19 * unit, 17 * unit, unit], 18 * unit, false);
        ReclaimRound([17 * unit, 32 * unit], 18 * unit, false, 32 * unit);
        ReclaimRound([3 * unit, unit, 2 * unit], 2 * unit, false);
        ReclaimRound([3 * unit, 4096, 4096], 8192, false);
        ReclaimRound([12288, 4096], 8192, false, 12288);
        ReclaimRound([20 * unit, 17 * unit], 18 * unit, false, 20 * unit);
        ReclaimRound([19 * unit, 16 * unit, 18 * unit - 1], 18 * unit - 100, false, detached: true);
    }

    static void ReclaimRound(int[] sizes, int request, bool locked, int? expected = null, bool detached = false)
    {
        static int Charge(int length) => (length + 4095) / 4096 * 4096;
        using var store = new Store(1);
        var data = new byte[Math.Max(sizes.Max(), request)];
        var attempts = new int[sizes.Length];
        string reads = store.Area("reads");
        bool removed = false;
        Entry[] List(string dir) => dir switch
        {
            "" when removed => [new Entry("new", true, 0)],
            "" => [new Entry("old", true, 0), new Entry("new", true, 0)],
            "old" => sizes.Select((s, i) => new Entry($"f{i}", false, s)).ToArray(),
            _ => [new Entry("target", false, request)]
        };
        var fs = new PcDrive.EditVolume(store.Area("stage"), store.Area("history"), null, List,
            (_, length, _) =>
            {
                string path = Path.Combine(reads, (++store.Fetches).ToString());
                var bytes = data.AsSpan(0, (int)length);
                File.WriteAllBytes(path, bytes);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(bytes)));
            }, new Profile { DirTime = 600 })
        {
            CacheLimit = sizes.Sum(Charge), ReportChanges = _ => { },
            BeforeRemoveRead = path =>
            {
                int index = int.Parse(Path.GetFileName(path)) - 1;
                if (index < attempts.Length) Interlocked.Increment(ref attempts[index]);
            }
        };
        int Read(string path)
        {
            int status = fs.Open(path, 0, 1, out var n, out var d, out _, out _);
            if (status == 0) fs.Close(n, d);
            return status;
        }
        fs.LoadRoot();
        for (int i = 0; i < sizes.Length; i++) Check(Read($@"\old\f{i}") == 0, "reclaim seed");
        fs.RefreshListing();
        if (detached)
        {
            var handles = new List<FileStream>();
            try
            {
                for (int i = 1; i <= sizes.Length; i++) handles.Add(File.OpenRead(store.PathOf(i)));
                removed = true;
                byte[] sd = null;
                Check(fs.GetSecurityByName(@"\new", out _, ref sd) == 0 &&
                    attempts.All(n => n == 1), "detach before size selection");
            }
            finally { foreach (var handle in handles) handle.Dispose(); }
        }
        if (locked)
        {
            var handles = new List<FileStream>();
            try
            {
                for (int i = 1; i <= sizes.Length; i++) handles.Add(File.OpenRead(store.PathOf(i)));
                for (int round = 1; round <= 2; round++)
                {
                    Array.Clear(attempts);
                    long start = Stopwatch.GetTimestamp();
                    Check(Read(@"\new\target") == Full && store.Fetches == sizes.Length, "locked copies uncharged");
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Check(attempts.All(n => n == 1), "duplicate locked removal");
                    Console.WriteLine($"locked round={round} attempts={attempts.Sum()} ms={elapsed:F2}");
                }
                for (int i = 0; i < handles.Count; i += 2) handles[i].Dispose();
                Array.Clear(attempts);
                fs.RefreshListing();
                Check(Read(@"\new\target") == Full && store.Fetches == sizes.Length &&
                    attempts.All(n => n == 1) && Directory.GetFiles(reads).Length == sizes.Length / 2,
                    "partial unlock after refresh");
            }
            finally { foreach (var handle in handles) handle.Dispose(); }
        }
        Array.Clear(attempts);
        long before = Stopwatch.GetTimestamp();
        Check(Read(@"\new\target") == 0 && store.Fetches == sizes.Length + 1, "reclaim download");
        double ms = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
        int freed = sizes.Where((_, i) => !File.Exists(store.PathOf(i + 1))).Sum(Charge);
        Check(freed == (expected ?? Charge(request)) && attempts.All(n => n <= 1),
            $"wrong reclaim size or repeated attempt: request={request} freed={freed}");
        if (locked) Check(attempts.Sum() == sizes.Length / 2, "unlocked copies not retried");
        Console.WriteLine($"PASS reclaim request={request} freed={freed} attempts={attempts.Sum()} ms={ms:F2}");
        fs.ReleaseReads();
        Check(!Directory.EnumerateFiles(reads).Any(), "reclaim leftovers");
    }

    internal static void Pressure()
    {
        foreach (string mode in new[] { "normal", "locked", "stop", "refresh" }) PressureRound(mode);
    }

    static void PressureRound(string mode)
    {
        using var store = new Store(1);
        const int count = 256, size = count * 4096;
        var data = new byte[size];
        var reads = store.Area("reads");
        int passes = 0;
        PcDrive.EditVolume fs = null;
        Entry[] List(string dir) => dir switch
        {
            "" => [new Entry("old", true, 0), new Entry("new", true, 0)],
            "old" => Enumerable.Range(0, count).Select(i => new Entry($"f{i}", false, 4096)).ToArray(),
            _ => [new Entry("large", false, size)]
        };
        fs = new PcDrive.EditVolume(store.Area("stage"), store.Area("history"), null, List,
            (_, length, _) =>
            {
                string path = Path.Combine(reads, (++store.Fetches).ToString());
                var bytes = data.AsSpan(0, (int)length);
                File.WriteAllBytes(path, bytes);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(bytes)));
            }, new Profile { DirTime = 600 })
        {
            CacheLimit = size, ReportChanges = _ => { },
            BeforeRetiredHash = () =>
            {
                if (++passes != 1) return;
                if (mode == "stop") Check(fs.BeginStop(), "pressure stop");
                if (mode == "refresh") fs.RefreshListing();
            }
        };
        int Read(string path)
        {
            int status = fs.Open(path, 0, 1, out var n, out var d, out _, out _);
            if (status == 0) fs.Close(n, d);
            return status;
        }
        fs.LoadRoot();
        for (int i = 0; i < count; i++) Check(Read($@"\old\f{i}") == 0, "pressure seed");
        fs.RefreshListing();
        long start = Stopwatch.GetTimestamp();
        if (mode == "locked")
        {
            using var held = File.OpenRead(store.PathOf(1));
            Check(Read(@"\new\large") == Full && store.Fetches == count && held.Length == 4096, "locked quota");
        }
        int result = Read(@"\new\large");
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (mode == "stop") Check(result < 0 && store.Fetches == count && passes == 1 &&
            Directory.GetFiles(reads).Length == count / 2, "continued past stop");
        else Check(result == 0 && store.Fetches == count + 1 && Directory.GetFiles(reads).Length == 1, "pressure retry");
        if (mode == "normal") Check(passes == 2, "pressure not batched");
        fs.ReleaseReads();
        Check(!Directory.EnumerateFiles(reads).Any(), "pressure leftovers");
        Console.WriteLine($"PASS pressure {mode} passes={passes} ms={ms:F2}");
    }

    internal static void Large()
    {
        LargeRound(32, 65536 * 2);
        for (int i = 0; i < 3; i++)
        {
            LargeRound(256, 2 * 1024 * 1024);
            LargeRound(0, 2 * 1024 * 1024);
        }
    }

    static void LargeRound(int small, int size)
    {
        using var store = new Store(1);
        const int big = 40;
        int requests = small == 0 ? 0 : 32;
        string reads = store.Area("reads");
        byte[] data = new byte[size];
        data[^1] = 71;
        string largeHash = Convert.ToHexString(SHA256.HashData(data));
        string tinyHash = Convert.ToHexString(SHA256.HashData(data.AsSpan(0, 4096)));
        int count = 0;
        long start = 0;
        bool removed = false;
        var waits = new List<double>(requests);
        Entry[] List(string dir)
        {
            if (removed) return [];
            if (dir == "") return [new Entry("old", true, 0), new Entry("new", true, 0)];
            bool fresh = dir == "new";
            return Enumerable.Range(0, fresh ? requests : small + big).Select(i =>
                new Entry($"f{i}", false, (fresh ? i % 2 == 0 : i >= small) ? size : 4096)).ToArray();
        }
        var fs = new PcDrive.EditVolume(store.Area("stage"), store.Area("history"), null, List,
            (_, length, _) =>
            {
                if (start != 0) waits.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                string path = Path.Combine(reads, (++count).ToString());
                File.WriteAllBytes(path, data.AsSpan(0, (int)length));
                return new Downloaded(path, length == size ? largeHash : tinyHash);
            }, new Profile { DirTime = 600 }) { CacheLimit = small * 4096L + big * size, ReportChanges = _ => { } };
        void Read(string name)
        {
            Check(fs.Open(name, 0, 1, out var n, out var d, out _, out _) == 0, "large open");
            fs.Close(n, d);
        }
        fs.LoadRoot();
        for (int i = 0; i < small + big; i++) Read($@"\old\f{i}");
        fs.RefreshListing();
        for (int i = 0; i < requests; i++)
        {
            start = Stopwatch.GetTimestamp();
            Read($@"\new\f{i}");
        }
        var files = new DirectoryInfo(reads).GetFiles();
        long used = files.Sum(f => f.Length);
        Check(waits.Count == requests && used <= fs.CacheLimit && used > fs.CacheLimit - size, "large capacity");
        int remaining = files.Count(f => f.Length == size);
        if (size >= 1024 * 1024)
            Check(remaining == big && files.Length == big + small && used == fs.CacheLimit, "wrong eviction size");
        removed = true;
        fs.RefreshListing();
        byte[] sd = null;
        long allocated = GC.GetTotalAllocatedBytes(true);
        long cleanup = Stopwatch.GetTimestamp();
        Check(fs.GetSecurityByName(@"\old", out _, ref sd) < 0, "large listing");
        double elapsed = Stopwatch.GetElapsedTime(cleanup).TotalMilliseconds;
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        Check(!Directory.EnumerateFiles(reads).Any(), "large leftovers");
        fs.ReleaseReads();
        string timing = requests == 0 ? "cleanup only" :
            $"firstMs={waits[0]:F2} p95Ms={waits.Order().ElementAt(30):F2} maxMs={waits.Max():F2} totalMs={waits.Sum():F2}";
        Console.WriteLine($"PASS size={size} {timing} remaining={remaining}/{files.Length} expireMs={elapsed:F2} allocated={allocated}");
    }

    internal static void FirstRead()
    {
        foreach (int length in new[] { 4096, Size })
            foreach (string mode in new[] { "missing", "writer", "replaced" }) FirstReadRound(length, mode);
    }

    static void FirstReadRound(int length, string mode)
    {
        using var store = new Store(1);
        var bytes = new byte[length];
        string original = store.PathOf(1);
        FileStream writer = null;
        var fs = new PcDrive.EditVolume(store.Area("stage"), store.Area("history"), null,
            _ => [new Entry("data", false, length)], (_, _, _) =>
            {
                var path = store.PathOf(++store.Fetches);
                File.WriteAllBytes(path, bytes);
                if (store.Fetches == 1)
                {
                    if (mode == "missing") File.Delete(path);
                    else writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                }
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(bytes)));
            }, new Profile { DirTime = 600 }) { CacheLimit = length == Size ? Slot : length, ReportChanges = _ => { } };
        fs.LoadRoot();
        int Read()
        {
            int status = fs.Open(@"\data", 0, 1, out var n, out var d, out _, out _);
            if (status == 0) fs.Close(n, d);
            return status;
        }
        try { Check(Read() < 0 && store.Fetches == 1, "unsafe first read"); }
        finally { writer?.Dispose(); }
        if (mode == "replaced")
        {
            File.Move(original, original + ".old");
            File.WriteAllBytes(original, bytes);
            Check(Read() == Full && store.Fetches == 1, "replaced copy uncharged");
        }
        else Check(Read() == 0 && store.Fetches == 2, "failed first read leaked capacity: " + mode);
        fs.ReleaseReads();
        if (mode == "replaced")
            Check(File.ReadAllBytes(original).SequenceEqual(bytes) && File.Exists(original + ".old"), "replacement removed");
        else Check(!Directory.EnumerateFiles(store.Area("reads")).Any(), "first read leftovers");
        Console.WriteLine($"PASS first read {length} {mode}");
    }

    internal static void CandidateCost()
    {
        CandidateRound(256, 256);
        for (int run = 0; run < 3; run++)
        {
            CandidateRound(16384, 2);
            CandidateRound(16384, 16384);
            CandidateRound(16384, 16384, true);
        }
    }

    static void CandidateRound(int count, int sizes, bool miss = false)
    {
        // Same two-reference payload as a disk read. Exclude the records and
        // their strings from the index measurements.
        var items = Enumerable.Range(0, count).Select(i => new Downloaded(i.ToString(), "")).ToArray();
        long ChargeAt(int i) => (1L + (i * 7919 % sizes)) * 4096;
        long before = GC.GetTotalMemory(true);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        var index = new TrialDrive.Candidates<KeyValuePair<string, Downloaded>>();
        for (int i = 0; i < count; i++) index.Add(new(items[i].Path, items[i]), ChargeAt(i));
        if (miss)
        {
            var first = index.Take(1);
            Check(ReferenceEquals(first.Value, items[0]), "wrong smallest size");
            index.Add(first, ChargeAt(0));
        }
        double build = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        long retained = GC.GetTotalMemory(true) - before;
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            var item = index.Take(ChargeAt(i));
            Check(ReferenceEquals(items[i], item.Value), "wrong size or FIFO order");
            if (i % 16 == 0) index.Hold(item, ChargeAt(i));
        }
        Check(index.Count == 0, "held candidates still active");
        index.RestoreHeld();
        for (int i = 0; i < count; i += 16)
            Check(ReferenceEquals(index.Take(ChargeAt(i)).Value, items[i]), "held candidate lost");
        Check(index.Count == 0, "candidate leftovers");
        double take = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine($"PASS candidates={count} sizes={sizes} miss={miss} allocated={bytes} retained={retained} " +
            $"buildMs={build:F2} drainMs={take:F2}");
    }

    internal static void ProfileCache()
    {
        BulkRound(16, 16, true);
        BulkRound(512, 512, false);
        BulkRound(512, 512, true);
    }

    internal static void Bulk(bool mixed)
    {
        BulkRound(16, 16, mixed);
        for (int i = 0; i < 3; i++) BulkRound(512, 512, mixed);
    }

    static void BulkRound(int folders, int replacements, bool mixed)
    {
        using var store = new Store(1);
        string reads = store.Area("reads");
        int count = 0, files = folders * 8;
        long start = 0, waiting = 0, fetching = 0;
        int large = mixed ? folders / 4 : 1;
        bool removed = false;
        Entry[] List(string dir)
        {
            if (removed) return [];
            if (dir == "") return Enumerable.Range(0, folders + 1).Select(i => new Entry($"d{i}", true, 0)).ToArray();
            int entries = dir == $"d{folders}" ? replacements : 8;
            bool hasLarge = dir == "d0" || (mixed && dir != $"d{folders}" && int.Parse(dir.AsSpan(1)) % 4 == 0);
            return Enumerable.Range(0, entries).Select(i => new Entry($"f{i}", false,
                hasLarge && i == 0 ? Size : mixed && i % 8 == 7 ? 4096 : 1)).ToArray();
        }
        var fs = new PcDrive.EditVolume(store.Area("stage"), store.Area("history"), null, List,
            (name, length, _) =>
            {
                long entered = Stopwatch.GetTimestamp();
                string path = Path.Combine(reads, (++count).ToString());
                byte[] bytes = new byte[length];
                bytes[0] = name.StartsWith($"d{folders}\\") ? (byte)91 : (byte)42;
                File.WriteAllBytes(path, bytes);
                var result = new Downloaded(path, Convert.ToHexString(SHA256.HashData(bytes)));
                if (start != 0)
                {
                    waiting += entered - start;
                    fetching += Stopwatch.GetTimestamp() - entered;
                }
                return result;
            }, new Profile { DirTime = 600 }) { CacheLimit = (files - large) * 4096L + large * Slot, ReportChanges = _ => { } };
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
        int evicted;
        long pressureBytes;
        using (var locked = File.OpenRead(store.PathOf(2)))
        {
            fs.RefreshListing();
            for (int i = 0; i < replacements; i++)
            {
                start = Stopwatch.GetTimestamp();
                Read(folders, i, 91);
            }
            pressure = timer.Elapsed.TotalMilliseconds;
            pressureBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            int remaining = Directory.GetFiles(reads).Length;
            evicted = count - remaining;
            Check(count == files + replacements && remaining >= files && remaining < files + replacements, "bulk quota");
            if (!mixed) Check(remaining == files, "bulk single-slot quota");
            long charged = Directory.EnumerateFiles(reads).Sum(p => new FileInfo(p).Length == Size ? Slot : 4096L);
            Check(charged <= fs.CacheLimit && charged > fs.CacheLimit - Slot, "bulk byte quota");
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
        Console.WriteLine($"PASS bulk {files} large={large} replacements={replacements} allocated={pressureBytes} " +
            $"evicted={evicted} waitMs={Stopwatch.GetElapsedTime(0, waiting).TotalMilliseconds:F2} " +
            $"fetchMs={Stopwatch.GetElapsedTime(0, fetching).TotalMilliseconds:F2} " +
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
