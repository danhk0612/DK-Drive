using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DKDrive;

internal static class CacheCycleChecks
{
    internal static void History()
    {
        const string edit = @"\local.txt";
        const int cycles = 6, files = 32;
        var root = Directory.CreateTempSubdirectory("dk-cycle-history-");
        try
        {
            var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test", DirTime = 600 };
            var plan = new MountPlan("", root.FullName, "");
            string state = plan.CachePath(profile);
            string Area(string name) => Directory.CreateDirectory(Path.Combine(state, name)).FullName;
            string reads = Area("reads");
            var listing = Enumerable.Range(0, files).Select(i => new Entry($"f{i}", false, 4096)).ToArray();
            var payload = new byte[4096];
            int fetched = 0;
            var volume = new PcDrive.EditVolume(Area("stage"), Area("history"), new Receipts(state, profile.Id),
                _ => listing, (_, _, _) =>
                {
                    string path = Path.Combine(reads, (++fetched).ToString());
                    File.WriteAllBytes(path, payload);
                    return new Downloaded(path, Convert.ToHexString(SHA256.HashData(payload)));
                }, profile)
            {
                CacheLimit = (files + cycles - 1) * 4096L, ReportChanges = _ => { }
            };
            volume.LoadRoot();
            void Verify(int round)
            {
                var items = PendingCache.ForReview(plan.WriteRoot(profile), state);
                if (!PcDrive.CanResume(plan, profile, items) || items.Count != 1 ||
                    items[0].Name != "local.txt" || File.ReadAllBytes(items[0].PathOnDisk).Single() != round)
                    throw new IOException($"Cycle {round} confirmed edit");
                // Several saves may share a timestamp. Compare every version by content.
                var versions = items[0].History(plan, profile, default)
                    .Select(item => (int)File.ReadAllBytes(item.PathOnDisk).Single()).Order();
                if (!versions.SequenceEqual(Enumerable.Range(1, round - 1)))
                    throw new IOException($"Cycle {round} history mismatch");
            }
            for (int round = 1; round <= cycles; round++)
            {
                if (round > 1) volume.RefreshListing();
                payload[0] = (byte)round;
                for (int i = 0; i < files; i++)
                {
                    if (volume.Open($@"\f{i}", 0, 1, out var n, out var d, out _, out _) != 0)
                        throw new IOException($"Cycle {round} cache open");
                    try
                    {
                        if ((d is byte[] bytes ? bytes[0] : ((Stream)d).ReadByte()) != round)
                            throw new IOException($"Cycle {round} stale read");
                    }
                    finally { volume.Close(n, d); }
                }
                if (fetched != round * files || Directory.EnumerateFiles(reads).Count() != files)
                    throw new IOException($"Cycle {round} cache count with history");
                if (round > 1) Verify(round - 1);
                int status = round == 1
                    ? volume.Create(edit, 0, 3, 0, null, 0, out var node, out var handle, out _, out _)
                    : volume.Open(edit, 0, 3, out node, out handle, out _, out _);
                if (status != 0) throw new IOException($"Cycle {round} edit open");
                var data = Marshal.AllocHGlobal(1);
                try
                {
                    Marshal.WriteByte(data, (byte)round);
                    if (volume.Write(node, handle, data, 0, 1, false, false, out var written, out _) != 0 ||
                        written != 1 || volume.Flush(node, handle, out _) != 0)
                        throw new IOException($"Cycle {round} save");
                    volume.Cleanup(node, handle, edit, 0);
                }
                finally { Marshal.FreeHGlobal(data); volume.Close(node, handle); }
                Verify(round);
            }
            volume.ReleaseReads();
            if (Directory.EnumerateFiles(reads).Any()) throw new IOException("History cycle leftovers");
            Verify(cycles);
            Console.WriteLine($"PASS history cycles={cycles} fetched={fetched} previous={cycles - 1}");
        }
        finally { root.Delete(true); }
    }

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
