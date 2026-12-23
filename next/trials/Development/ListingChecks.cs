using System.Diagnostics;
using System.Text.Json;
using DKDrive;

internal static class ListingChecks
{
    public static void Run()
    {
        CheckOverlappingHandles();
        foreach (int count in new[] { 1000, 10000 })
        {
            var temp = Directory.CreateTempSubdirectory("dk-list-");
            try { Measure(temp, count); }
            finally { temp.Delete(true); }
        }
        CheckRepeatedContent();
    }

    // A fresh listing supplies new strings even for unchanged files. Read in
    // batches below the memory cache limit and retire each generation in turn.
    static void CheckRepeatedContent()
    {
        var temp = Directory.CreateTempSubdirectory("dk-list-content-");
        try
        {
            const int count = 10000, batch = 1000;
            var profile = new Profile { DirTime = 120 };
            int downloads = 0, changes = 0;
            byte version = 1;
            var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
                temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
                _ => Enumerable.Range(0, count).Select(i => new Entry($"file{i:D5}", false, 1, 42)).ToArray(),
                (_, _, _) => throw new InvalidOperationException("unexpected disk read"), profile)
            {
                ReportChanges = events =>
                {
                    if (events is not [{ FileName: @"\file00000", Action: Fsp.Interop.NotifyAction.Modified }])
                        throw new IOException("unexpected notification");
                    changes++;
                },
                FetchInSession = (_, _, _) => { downloads++; return [version]; }
            };
            void Refresh()
            {
                fs.RefreshListing();
                byte[] security = null;
                if (fs.GetSecurityByName(@"\file00000", out _, ref security) != 0 || fs.NodeCount != 0)
                    throw new IOException("failed to retire previous generation");
            }
            void Read(int i)
            {
                if (fs.Open($@"\file{i:D5}", 0, 1, out var node, out var file, out _, out _) != 0)
                    throw new IOException("content open failed");
                try
                {
                    if (file is not byte[] bytes || bytes.Length != 1 || bytes[0] != version)
                        throw new IOException("stale content");
                }
                finally { fs.Close(node, file); }
            }
            Refresh();
            Console.WriteLine($"content before={GC.GetTotalMemory(true)}");
            for (int pass = 1; pass <= 3; pass++)
            {
                for (int offset = 0; offset < count; offset += batch)
                {
                    for (int i = offset; i < offset + batch; i++) Read(i);
                    Refresh();
                }
                if (fs.OriginCount != count || changes != 0 || downloads != count * pass)
                    throw new IOException("incorrect baseline, download count or notification");
                Console.WriteLine($"content pass={pass} managed={GC.GetTotalMemory(true)} origins={fs.OriginCount}");
            }
            version++;
            Read(0);
            if (changes != 1 || fs.OriginCount != count - 1 || !fs.TryReserveReconnect())
                throw new IOException("changed file retained original baseline");
            Console.WriteLine("PASS 10000 reread files, same-size modification invalidates one baseline");
        }
        finally { temp.Delete(true); }
    }

    static void CheckOverlappingHandles()
    {
        var temp = Directory.CreateTempSubdirectory("dk-list-handles-");
        try
        {
            int size = 1, downloads = 0;
            var profile = new Profile { DirTime = 120 };
            var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
                temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
                _ => [new Entry("a.txt", false, size)],
                (_, _, _) => throw new InvalidOperationException("unexpected disk read"), profile)
            {
                ReportChanges = _ => { },
                FetchInSession = (_, _, _) => { downloads++; return [1, 2]; }
            };
            (object Node, object Handle) Open(uint access)
            {
                if (fs.Open(@"\A.txt", 0, access, out var node, out var handle, out var info, out var normal) != 0 ||
                    info.FileSize != (ulong)size || normal != @"\a.txt")
                    throw new IOException("incorrect alias or size");
                return (node, handle);
            }
            var old = Open(0x80);
            var alias = Open(0x20000);
            fs.Close(alias.Node, alias.Handle);
            if (fs.NodeCount != 1 || alias.Node != old.Node) throw new IOException("lost shared metadata");
            size = 2;
            fs.RefreshListing();
            var current = Open(0x80);
            if (fs.GetFileInfo(old.Node, old.Handle, out var prior) != 0 || prior.FileSize != 1)
                throw new IOException("old attributes changed");
            fs.Close(old.Node, old.Handle);
            if (fs.NodeCount != 1 || downloads != 0) throw new IOException("stale close removed current node");
            var content = Open(1);
            fs.Close(current.Node, current.Handle);
            if (fs.NodeCount != 1 || content.Node != current.Node || content.Handle is not byte[] { Length: 2 } ||
                downloads != 1) throw new IOException("lost data open");
            fs.Close(content.Node, content.Handle);
            if (!fs.TryReserveReconnect()) throw new IOException("leaked shared handle");
            Console.WriteLine("PASS overlapping metadata, refresh and data handles");
        }
        finally { temp.Delete(true); }
    }

    static void Measure(DirectoryInfo temp, int count)
    {
        var names = Enumerable.Range(0, count).Select(i => $"한글-{i:D5}.txt").ToArray();
        long Size(int i) => i == 0 ? 0 : (1L << 32) + i;
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            list = Enumerable.Range(0, count).Reverse().Select(i => new
            {
                Name = names[i], Path = names[i], Size = Size(i), IsDir = false, ModTime = "2026-01-01T00:00:00Z"
            })
        });
        var profile = new Profile { DirTime = 120 };
        var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
            temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
            _ => Reader.ParseListing(new MemoryStream(data, false), ""),
            (_, _, _) => throw new InvalidOperationException("unexpected download"), profile)
        {
            ReportChanges = _ => throw new IOException("unchanged listing reported changes")
        };
        if (fs.Open(@"\", 0, 1, out var root, out var directory, out _, out _) != 0)
            throw new IOException("open root");
        void Enumerate(int start = 0)
        {
            object cursor = null;
            string marker = start == 0 ? null : names[start - 1].ToUpperInvariant();
            int i = start;
            while (fs.ReadDirectoryEntry(root, directory, null, marker, ref cursor, out string leaf, out var info))
            {
                if (i >= count || leaf != names[i] || info.FileSize != (ulong)Size(i) || info.LastWriteTime == 0)
                    throw new IOException("wrong directory entry");
                i++;
            }
            if (i != count) throw new IOException("incomplete directory");
        }
        void Attributes()
        {
            for (int i = 0; i < count; i++)
            {
                string path = @"\" + names[i];
                if (fs.Open(path, 0, 0x80, out var node, out var file, out var info, out var normalized) != 0)
                    throw new IOException("open attributes");
                try
                {
                    if (normalized != path || info.FileSize != (ulong)Size(i) || info.LastWriteTime == 0)
                        throw new IOException("wrong file attributes");
                }
                finally { fs.Close(node, file); }
            }
        }
        void Refresh() { fs.RefreshListing(); Enumerate(); }
        const int rounds = 20;
        void Sample(string operation, Action run)
        {
            var times = new double[rounds];
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < rounds; i++)
            {
                long start = Stopwatch.GetTimestamp();
                run();
                times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            allocated = (GC.GetAllocatedBytesForCurrentThread() - allocated) / rounds;
            Array.Sort(times);
            Console.WriteLine(FormattableString.Invariant(
                $"{count} {operation} bytes/pass={allocated} ms median={(times[9] + times[10]) / 2:F3} p95={times[18]:F3} max={times[^1]:F3}"));
        }
        try
        {
            int lastIndex = count - 1;
            if (fs.GetDirInfoByName(root, directory, names[lastIndex].ToUpperInvariant(), out var actual, out var info) != 0 ||
                actual != names[lastIndex] || info.FileSize != (ulong)Size(lastIndex) || info.LastWriteTime == 0)
                throw new IOException("single entry mismatch");
            foreach (string missing in new[] { "desktop.ini", @"..\other", ".", "*", names[0] + " " })
                if (fs.GetDirInfoByName(root, directory, missing, out _, out _) == 0)
                    throw new IOException("unexpected single entry");
            if (fs.ListingBuilds != 0 || fs.MetadataRequests != 1)
                throw new IOException("single entry built a listing or repeated a request");
            Enumerate();
            Enumerate(count / 2);
            Refresh();
            Sample("cached", () => Enumerate());
            Sample("refresh", Refresh);
            long baseline = GC.GetTotalMemory(true);
            int initial = fs.NodeCount;
            Attributes();
            long first = GC.GetTotalMemory(true);
            Sample("attributes", Attributes);
            long last = GC.GetTotalMemory(true);
            Console.WriteLine($"{count} managed={baseline}/{first}/{last} nodes={initial}/{fs.NodeCount}");
            if (fs.NodeCount != initial) throw new IOException("closed attribute nodes retained");
            if (fs.MetadataRequests != rounds + 2 || fs.ListingBuilds != rounds + 2 || fs.OriginCount != 0)
                throw new IOException("unexpected listing rebuild or file read");
        }
        finally { fs.Close(root, directory); }
        if (!fs.TryReserveReconnect()) throw new IOException("leaked file handle");
        Console.WriteLine($"PASS {count} persistent entries, marker, attributes, repeated refresh");
    }
}
