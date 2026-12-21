using System.Runtime.InteropServices;
using DKDrive;
using Fsp.Interop;

internal static class OfflineChangeChecks
{
    public static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("dk-offline-changes-");
        try { Verify(temp); }
        finally { temp.Delete(true); }
    }

    static void Verify(DirectoryInfo temp)
    {
        static void Check(bool ok, string step)
        {
            if (!ok) throw new IOException(step);
        }
        const int total = 10000, replaced = 3000, resized = 4000;
        const string prefix = @"\A\sub\", probe = prefix + "probe";
        byte version = 1;
        bool offline = false;
        var events = new List<NotifyInfo>();
        Entry[] List(string dir) => dir switch
        {
            "" when offline => throw new IOException("root offline"),
            "" => version == 0 ? [] : [new("A", true, 0)],
            "A" => [new("sub", true, 0)],
            @"A\sub" when version == 3 => [new("probe", false, 1, 42)],
            @"A\sub" => Enumerable.Range(0, total - 1).Select(i => new Entry(
                (version == 2 && i < replaced ? "new" : "item") + i, false,
                version == 2 && i >= replaced && i < replaced + resized ? 2 : 1, 42))
                .Append(new Entry("probe", false, 1, 42)).ToArray(),
            _ => throw new InvalidOperationException("unexpected listing")
        };
        var profile = new Profile { DirTime = 120 };
        var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
            temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
            List, (_, _, _) => throw new InvalidOperationException("unexpected disk read"), profile)
        {
            ReportChanges = events.AddRange,
            FetchSmall = (_, _) => [version]
        };
        void Refresh(bool disconnected)
        {
            offline = disconnected;
            fs.RefreshListing();
            byte[] security = null;
            int status = fs.GetSecurityByName(probe, out _, ref security);
            Check(fs.Offline == offline && (status == 0) == (!offline && version != 0), "wrong listing state");
            if (offline) Check(events.Count == 0, "outage reported as a deletion");
        }
        static byte Read(PcDrive.EditVolume volume, object node, object handle)
        {
            var buffer = Marshal.AllocHGlobal(1);
            try
            {
                Check(volume.Read(node, handle, buffer, 0, 1, out uint count) == 0 && count == 1, "short read");
                return Marshal.ReadByte(buffer);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        void ReadCurrent()
        {
            Check(fs.Open(probe, 0, 1, out var node, out var handle, out _, out _) == 0, "reopen");
            try { Check(Read(fs, node, handle) == version, "stale bytes"); }
            finally { fs.Close(node, handle); }
        }

        fs.LoadRoot();
        Check(fs.Open(probe, 0, 1, out var old, out var prior, out _, out _) == 0, "first open");
        try
        {
            Check(Read(fs, old, prior) == 1, "initial bytes");
            Refresh(true);
            version = 2;
            Refresh(false);
            int listed = events.Count;
            ReadCurrent();
            Check(Read(fs, old, prior) == 1, "old handle changed after reconnect");
            Check(listed == 2 * replaced + resized && events.Count == listed + 1,
                $"offline changes: listing={listed}, content={events.Count - listed}");
            Check(events[^1] is { FileName: probe, Action: NotifyAction.Modified, Filter: NotifyFilter.ChangeLastWrite },
                "same metadata change was not reported after reading");
            Check(events.FindLastIndex(e => e.Action == NotifyAction.Removed) <
                events.FindIndex(e => e.Action == NotifyAction.Added), "addition before removal");
            var changes = events.ToDictionary(e => e.FileName, StringComparer.Ordinal);
            for (int i = 0; i < replaced; i++)
            {
                Check(changes[prefix + "item" + i].Action == NotifyAction.Removed, "missed removal");
                Check(changes[prefix + "new" + i].Action == NotifyAction.Added, "missed addition");
            }
            for (int i = replaced; i < replaced + resized; i++)
            {
                var item = changes[prefix + "item" + i];
                Check(item.Action == NotifyAction.Modified && (item.Filter & NotifyFilter.ChangeSize) != 0, "missed resize");
            }
        }
        finally { fs.Close(old, prior); }

        events.Clear();
        Refresh(false);
        ReadCurrent();
        Check(events.Count == 0, "duplicate notification");
        Refresh(true);
        version = 0;
        Refresh(false);
        Check(events is [{ FileName: @"\A", Action: NotifyAction.Removed }], "parent removal");
        events.Clear();
        version = 3;
        Refresh(false);
        ReadCurrent();
        Check(events is [{ FileName: @"\A", Action: NotifyAction.Added }], "old subtree leaked into new folder");
        Check(fs.TryReserveReconnect(), "leaked handle");
        Console.WriteLine("PASS offline nested changes: 3000 removals, 3000 additions, 4000 resizes, one content change and clean reappearance");
    }
}
