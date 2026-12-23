using System.Diagnostics;
using DKDrive;

internal static class FolderChecks
{
    public static void Run()
    {
        foreach (int folders in new[] { 10, 100, 1000 })
        {
            var temp = Directory.CreateTempSubdirectory("dk-many-");
            try { Measure(temp, folders); }
            finally { temp.Delete(true); }
        }
        var root = Directory.CreateTempSubdirectory("dk-local-folders-");
        try { CheckLocal(root); }
        finally { root.Delete(true); }
    }

    // Simulate the already reviewed input to RestoreLocal. No remote parent
    // is listed, so every nested directory must come from the local edits.
    static void CheckLocal(DirectoryInfo temp)
    {
        var profile = new Profile { DirTime = 120 };
        var stage = temp.CreateSubdirectory("stage");
        var fs = new PcDrive.EditVolume(stage.FullName, temp.CreateSubdirectory("history").FullName,
            new Receipts(temp.FullName, profile.Id), _ => [],
            (_, _, _) => throw new InvalidOperationException("unexpected download"), profile)
            { ReportChanges = _ => { } };
        var folders = Enumerable.Range(0, 100).Select(i => $@"d{i}\sub").ToArray();
        var edits = new List<RecoveryItem>();
        foreach (var folder in folders)
        {
            var dir = stage.CreateSubdirectory(folder);
            for (int i = 0; i < 5; i++)
            {
                string path = Path.Combine(dir.FullName, $"f{i}");
                File.WriteAllBytes(path, [(byte)i]);
                edits.Add(new RecoveryItem(path, $@"{folder}\f{i}", true, "") { Receipt = new StageReceipt(null) });
            }
        }
        fs.RestoreLocal(edits);
        void Refresh()
        {
            fs.RefreshListing();
            foreach (string folder in folders)
            {
                if (fs.Open(@"\" + folder, 0, 1, out var n, out var d, out _, out _) != 0)
                    throw new IOException("missing local ancestor");
                try
                {
                    object cursor = null;
                    int count = 0;
                    while (fs.ReadDirectoryEntry(n, d, null, null, ref cursor, out var name, out var info))
                        if (name != $"f{count++}" || info.FileSize != 1) throw new IOException("wrong local edit");
                    if (count != 5) throw new IOException("lost local edit");
                }
                finally { fs.Close(n, d); }
            }
        }
        string result = Sample(Refresh);
        if (fs.OriginCount != edits.Count) throw new IOException("lost local baseline records");
        Console.WriteLine($"PASS {edits.Count} restored edits {result}");
    }

    static string Sample(Action refresh)
    {
        refresh();
        var times = new double[7];
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            refresh();
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        allocated = (GC.GetAllocatedBytesForCurrentThread() - allocated) / times.Length;
        Array.Sort(times);
        return FormattableString.Invariant($"median={times[3]:F2} max={times[^1]:F2}ms allocated={allocated}");
    }

    static void Measure(DirectoryInfo temp, int folders)
    {
        const int total = 10000;
        int width = total / folders, downloads = 0;
        bool removed = false;
        string Folder(int i) => $"가-{i:D4}";
        string FileName(int i) => $"item-{i:D4}";
        var profile = new Profile { DirTime = 120 };
        var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
            temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
            dir => dir.Length == 0
                ? Enumerable.Range(0, removed ? 0 : folders).Select(i => new Entry(Folder(i), true, 0)).ToArray()
                : Enumerable.Range(0, width).Select(i => new Entry(FileName(i), false, 1, 42)).ToArray(),
            (_, _, _) => throw new InvalidOperationException("unexpected disk read"), profile)
        {
            ReportChanges = _ => { if (!removed) throw new IOException("unchanged folders reported changes"); },
            FetchInSession = (_, _, _) => { downloads++; return [42]; }
        };
        void Enumerate(int folder)
        {
            if (fs.Open(@"\" + Folder(folder), 0, 1, out var n, out var d, out _, out _) != 0)
                throw new IOException("missing folder");
            try
            {
                int i = 0;
                object context = null;
                while (fs.ReadDirectoryEntry(n, d, null, null, ref context, out var leaf, out var info))
                    if (leaf != FileName(i++) || info.FileSize != 1) throw new IOException("wrong child");
                if (i != width) throw new IOException("missing child");
            }
            finally { fs.Close(n, d); }
        }
        void Refresh()
        {
            int requests = fs.MetadataRequests, builds = fs.ListingBuilds;
            fs.RefreshListing();
            for (int i = 0; i < folders; i++) Enumerate(i);
            if (fs.MetadataRequests != requests + folders + 1 || fs.ListingBuilds != builds + folders)
                throw new IOException("unexpected directory reload");
        }
        void Report()
        {
            string result = Sample(Refresh);
            Console.WriteLine($"folders={folders} origins={fs.OriginCount} {result} managed={GC.GetTotalMemory(true)}");
        }
        Report();
        for (int i = 0; i < total; i++)
        {
            // A generation holds at most 1024 small downloads.
            if (i % 1000 == 0) fs.RefreshListing();
            string path = $@"\{Folder(i / width)}\{FileName(i % width)}";
            if (fs.Open(path, 0, 1, out var n, out var d, out _, out _) != 0)
                throw new IOException("missing content");
            try { if (d is not byte[] { Length: 1 } bytes || bytes[0] != 42) throw new IOException("wrong bytes"); }
            finally { fs.Close(n, d); }
        }
        Report();
        if (fs.OriginCount != total || fs.OriginFolderCount != folders + 1 || downloads != total)
            throw new IOException("lost baseline or duplicate request");
        removed = true;
        fs.RefreshListing();
        byte[] security = null;
        if (fs.GetSecurityByName(@"\" + Folder(0), out _, ref security) >= 0 ||
            fs.OriginCount != 0 || fs.OriginFolderCount != 0 || fs.NodeCount != 0 || !fs.TryReserveReconnect())
            throw new IOException("retained a removed subtree or handle");
        Console.WriteLine($"PASS {folders} folders, {total} files, managed after removal={GC.GetTotalMemory(true)}");
        GC.KeepAlive(fs);
    }
}
