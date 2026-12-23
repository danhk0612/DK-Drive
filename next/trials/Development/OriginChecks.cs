using System.Security.Cryptography;
using DKDrive;

internal static class OriginChecks
{
    public static void Run()
    {
        CheckCaseChange();
        foreach (string change in new[] { "steady", "missing", "case", "file" })
        {
            var temp = Directory.CreateTempSubdirectory("dk-origins-");
            try { CheckFolder(temp.FullName, change); }
            finally { temp.Delete(true); }
        }
        Console.WriteLine("PASS offline and replaced ancestors preserve only valid local and sibling baselines");
    }

    static void CheckCaseChange()
    {
        var temp = Directory.CreateTempSubdirectory("dk-case-");
        try
        {
            string folder = "A";
            var profile = new Profile { DirTime = 120 };
            var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
                temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
                dir => dir.Length == 0 ? [new(folder, true, 0)] : [new("x", false, 1)],
                (_, _, _) => throw new InvalidOperationException("unexpected disk read"), profile)
            {
                ReportChanges = _ => { },
                FetchSmall = (name, _) => [name == @"A\x" ? (byte)1 : (byte)2]
            };
            if (fs.Open(@"\A\x", 0, 1, out var old, out var first, out _, out _) != 0)
                throw new IOException("initial read");
            try
            {
                folder = "a";
                fs.RefreshListing();
                byte[] security = null;
                if (fs.GetSecurityByName(@"\a", out _, ref security) != 0 ||
                    fs.OriginFolderCount != 0 || fs.NodeCount != 0)
                    throw new IOException("case change retained the previous subtree");
                if (fs.Open(@"\A\x", 0, 1, out var current, out var second, out _, out var spelling) != 0)
                    throw new IOException("reopen");
                try
                {
                    if (spelling != @"\a\x" || first is not byte[] a || a.Single() != 1 ||
                        second is not byte[] b || b.Single() != 2 || fs.OriginCount != 1)
                        throw new IOException("wrong spelling, content or baseline");
                }
                finally { fs.Close(current, second); }
            }
            finally { fs.Close(old, first); }
            Console.WriteLine("PASS case-only folder replacement releases old nodes and preserves open bytes");
        }
        finally { temp.Delete(true); }
    }

    static void CheckFolder(string root, string change)
    {
        void Check(bool ok, string step)
        {
            if (!ok) throw new IOException($"{change}: {step}");
        }
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test", DirTime = 120 };
        var plan = new MountPlan("", root, "");
        var state = plan.CachePath(profile);
        string Area(string name) => Directory.CreateDirectory(Path.Combine(state, name)).FullName;
        List<RecoveryItem> Review() => PendingCache.ForReview(plan.WriteRoot(profile), state);
        string phase = "steady";
        Entry[] List(string dir) => dir switch
        {
            "" when phase == "offline" => throw new IOException("offline"),
            "" when phase == "missing" => [new("AB", true, 0)],
            "" => [new(phase == "case" ? "a" : "A", phase != "file", 0), new("AB", true, 0)],
            "A" => [new("x", false, 1), new("y", false, 1)],
            "AB" => [new("x", false, 1)],
            _ => throw new InvalidOperationException("unexpected listing")
        };
        static byte Value(string name) => name switch { @"A\x" => 11, @"A\y" => 22, @"AB\x" => 33,
            _ => throw new InvalidOperationException("unexpected read") };
        PcDrive.EditVolume Volume() => new(Area("stage"), Area("history"), new Receipts(state, profile.Id),
            List, (_, _, _) => throw new InvalidOperationException("unexpected disk read"), profile)
            { ReportChanges = _ => { }, FetchSmall = (name, _) => [Value(name)] };
        var fs = Volume();
        void Read(string name, bool preview = false)
        {
            string path = @"\" + name;
            Check(fs.Open(path, 0, preview ? 3u : 1u, out var node, out var file, out _, out _) == 0, path);
            try
            {
                Check((file is byte[] data ? data.Single() : ((FileStream)file).ReadByte()) == Value(name), "wrong version");
                fs.Cleanup(node, file, path, 0);
            }
            finally { fs.Close(node, file); }
        }
        void Replace(string name, string from = null)
        {
            string target = @"\" + name;
            string source = from == null ? Path.Combine(Path.GetDirectoryName(target), "new.tmp") : @"\" + from;
            object node, file;
            int status = from == null
                ? fs.Create(source, 0, 3, 0, null, 0, out node, out file, out _, out _)
                : fs.Open(source, 0, 0x110080, out node, out file, out _, out _);
            Check(status == 0, source);
            try
            {
                Check(fs.Rename(node, file, source, target, true) == 0, target);
                fs.Cleanup(node, file, target, 0);
            }
            finally { fs.Close(node, file); }
        }
        fs.LoadRoot();
        Read(@"A\x");
        Replace(@"A\x");
        Replace(@"A\local");
        var saved = Review();
        Check(PcDrive.CanResume(plan, profile, saved), "resume");
        fs = Volume();
        fs.RestoreLocal(saved);
        fs.LoadRoot();
        Read(@"A\y");
        Read(@"A\y", preview: true);
        Read(@"AB\x");

        phase = "offline";
        fs.RefreshListing();
        byte[] security = null;
        Check(fs.GetSecurityByName(@"\AB\x", out _, ref security) < 0 && fs.Offline, "offline");
        phase = change;
        fs.RefreshListing();
        Read(@"AB\x");
        Check(!fs.Offline, "reconnect");
        phase = "steady";
        fs.RefreshListing();
        Read(@"A\y");
        // Reseal the restored edits, then expose the server file behind a moved overlay.
        Replace(@"A\x");
        Replace(@"A\local");
        Replace(@"A\y");
        Replace(@"AB\x");
        Replace(@"AB\moved", @"AB\x");
        Replace(@"AB\x");
        var items = Review();
        Check(items.Count == 5 && PcDrive.CanResume(plan, profile, items), "final edits");
        foreach (string name in new[] { @"A\x", @"A\local", @"A\y", @"AB\x", @"AB\moved" })
        {
            bool known = name is @"A\x" or @"AB\x" || name == @"A\y" && change == "steady";
            string expected = known ? Convert.ToHexString(SHA256.HashData(new byte[] { Value(name) })) : null;
            Check(items.Single(i => i.Name == name).Receipt.Baseline == expected, "baseline " + name);
        }
    }
}
