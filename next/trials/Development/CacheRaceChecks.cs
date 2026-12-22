using System.Security.Cryptography;
using DKDrive;

internal static class CacheRaceChecks
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    static void Check(bool ok, string step)
    {
        if (!ok) throw new IOException("Cache race: " + step);
    }

    internal static void Run()
    {
        foreach (string mode in new[] { "unlock", "retry", "removed" }) Round(mode);
    }

    static void Round(string mode)
    {
        const int count = 64, unit = 4096, size = count * unit / 2;
        const int full = unchecked((int)0xC000007F), missing = unchecked((int)0xC0000034);
        var root = Directory.CreateTempSubdirectory("dk-race-");
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var leftListed = new ManualResetEventSlim();
        using var rightListed = new ManualResetEventSlim();
        var locks = new List<FileStream>();
        var tasks = new List<Task>();
        try
        {
            int phase = 0, fetched = 0, batches = 0;
            string reads = root.CreateSubdirectory("reads").FullName;
            Entry[] List(string dir)
            {
                int generation = Volatile.Read(ref phase);
                if (generation == 0)
                    return Enumerable.Range(0, count).Select(i => new Entry($"old{i}", false, unit)).ToArray();
                if (dir == "") return [new Entry("left", true, 0), new Entry("right", true, 0)];
                if (generation == 1) (dir == "left" ? leftListed : rightListed).Set();
                if (generation == 2 && mode == "removed" && dir == "left") return [];
                return [new Entry("data", false, size)];
            }
            var fs = new PcDrive.EditVolume(root.CreateSubdirectory("stage").FullName,
                root.CreateSubdirectory("history").FullName, null, List, (name, length, _) =>
                {
                    string path = Path.Combine(reads, Interlocked.Increment(ref fetched).ToString());
                    var bytes = new byte[length];
                    bytes[0] = (byte)Volatile.Read(ref phase);
                    bytes[^1] = name == @"left\data" ? (byte)1 : (byte)2;
                    File.WriteAllBytes(path, bytes);
                    return new Downloaded(path, Convert.ToHexString(SHA256.HashData(bytes)));
                }, new Profile { DirTime = 600 })
            {
                CacheLimit = count * unit, ReportChanges = _ => { },
                BeforeRetiredHash = () =>
                {
                    if (Interlocked.Increment(ref batches) != 1) return;
                    paused.Set();
                    if (!resume.Wait(Limit)) throw new TimeoutException("cleanup held");
                }
            };
            int Read(string path)
            {
                int status = fs.Open(path, 0, 1, out var n, out var d, out _, out _);
                if (status != 0) return status;
                try
                {
                    if (path.EndsWith(@"\data", StringComparison.Ordinal))
                    {
                        var stream = (Stream)d;
                        Check(stream.Length == size && stream.ReadByte() == 2, "stale generation");
                        stream.Position = size - 1;
                        Check(stream.ReadByte() == (path == @"\left\data" ? 1 : 2), "wrong file");
                    }
                }
                finally { fs.Close(n, d); }
                return status;
            }
            void Lookup()
            {
                byte[] sd = null;
                Check(fs.GetSecurityByName(@"\right", out _, ref sd) == 0, "folder unavailable");
            }
            fs.LoadRoot();
            for (int i = 0; i < count; i++) Check(Read($@"\old{i}") == 0, "seed");
            for (int i = 1; i <= count / 2; i++)
                locks.Add(File.OpenRead(Path.Combine(reads, i.ToString())));
            Volatile.Write(ref phase, 1);
            fs.RefreshListing();
            tasks.Add(Task.Run(Lookup));
            Check(paused.Wait(Limit), "cleanup not started");
            var left = Task.Run(() => Read(@"\left\data"));
            var right = Task.Run(() => Read(@"\right\data"));
            tasks.Add(left);
            tasks.Add(right);
            Check(leftListed.Wait(Limit) && rightListed.Wait(Limit), "readers not listed");
            // Acquiring the volume gate after both listings confirms both opens
            // yielded to cleanup. No scheduling delay is used as a barrier.
            var barrier = Task.Run(Lookup);
            tasks.Add(barrier);
            barrier.WaitAsync(Limit).GetAwaiter().GetResult();
            Check(!left.IsCompleted && !right.IsCompleted && fetched == count, "premature fetch");
            Volatile.Write(ref phase, 2);
            fs.RefreshListing();
            if (mode == "unlock") foreach (var handle in locks) handle.Dispose();
            resume.Set();
            Task.WhenAll(tasks).WaitAsync(Limit).GetAwaiter().GetResult();
            if (mode == "retry")
            {
                Check(((left.Result == full && right.Result == 0) || (right.Result == full && left.Result == 0))
                    && fetched == count + 1, "locked capacity");
                foreach (var handle in locks) handle.Dispose();
                Check(Read(left.Result == full ? @"\left\data" : @"\right\data") == 0, "retry");
            }
            else Check(left.Result == (mode == "removed" ? missing : 0) && right.Result == 0, "refresh result");
            Check(fetched == count + (mode == "removed" ? 1 : 2), "unexpected download count");
            foreach (var handle in locks) handle.Dispose();
            fs.ReleaseReads();
            Check(!Directory.EnumerateFiles(reads).Any(), "leftovers");
            Console.WriteLine($"PASS cache race {mode}");
        }
        finally
        {
            resume.Set();
            foreach (var handle in locks) handle.Dispose();
            if (tasks.Any(t => !t.IsCompleted))
                Task.WhenAll(tasks).WaitAsync(Limit).GetAwaiter().GetResult();
            root.Delete(true);
        }
    }
}
