using System.Security.Cryptography;
using DKDrive;

internal static class CacheCycleChecks
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("dk-cycles-");
        try
        {
            const int cycles = 20, small = 128, mib = 1024 * 1024;
            var listing = Enumerable.Range(0, small + 2)
                .Select(i => new Entry($"f{i}", false, i < small ? 4096 : (i - small + 1) * mib)).ToArray();
            string reads = root.CreateSubdirectory("reads").FullName;
            var payload = new byte[2 * mib];
            int fetched = 0;
            var volume = new PcDrive.EditVolume(root.CreateSubdirectory("stage").FullName,
                root.CreateSubdirectory("history").FullName, null, _ => listing,
                (name, length, _) =>
                {
                    string path = Path.Combine(reads, (++fetched).ToString());
                    var data = payload.AsSpan(0, (int)length);
                    data[0] = byte.Parse(name.AsSpan(1));
                    File.WriteAllBytes(path, data);
                    return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
                }, new Profile { DirTime = 600 })
                { CacheLimit = small * 4096L + 3 * mib, ReportChanges = _ => { } };
            volume.LoadRoot();
            var samples = new List<long>();
            for (int round = 1; round <= cycles; round++)
            {
                // Same names and lengths. Only the content changes on refresh.
                payload[1] = (byte)round;
                if (round > 1) volume.RefreshListing();
                for (int i = 0; i < listing.Length; i++)
                {
                    if (volume.Open($@"\f{i}", 0, 1, out var n, out var d, out _, out _) != 0)
                        throw new IOException($"Cycle {round} open f{i}");
                    try
                    {
                        bool fresh = d is byte[] bytes
                            ? bytes.Length == listing[i].Size && bytes[0] == i && bytes[1] == round
                            : d is Stream s && s.Length == listing[i].Size && s.ReadByte() == i && s.ReadByte() == round;
                        if (!fresh) throw new IOException($"Cycle {round} stale f{i}");
                    }
                    finally { volume.Close(n, d); }
                }
                if (fetched != round * listing.Length || Directory.EnumerateFiles(reads).Count() != listing.Length)
                    throw new IOException($"Cycle {round} cache count");
                if (round == 1 || round % 5 == 0) samples.Add(GC.GetTotalMemory(true));
            }
            volume.ReleaseReads();
            int remaining = Directory.EnumerateFiles(reads).Count();
            if (remaining != 0) throw new IOException($"Cycle leftovers {remaining}");
            long after = GC.GetTotalMemory(true);
            GC.KeepAlive(volume);
            Console.WriteLine($"PASS cycles={cycles} fetched={fetched} remaining={remaining} " +
                $"managedAt1_5_10_15_20={string.Join(",", samples)} managedAfter={after}");
        }
        finally { root.Delete(true); }
    }
}
