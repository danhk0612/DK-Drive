using DKDrive;
using Fsp;
using Microsoft.Win32;
using System.Net.NetworkInformation;
using System.Security.Cryptography;

// Interactive guest-only trial. Drive the shell before opening the real recovery dialog.
internal static class ReviewChecks
{
    static void Check(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException(step);
    }

    public static void Run(bool listOnly)
    {
        Check(Environment.GetEnvironmentVariable("DK_VM_REVIEW") == "isolated", "isolation flag required");
        Check(Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "SystemManufacturer", null)
            is string maker && maker.StartsWith("VMware", StringComparison.OrdinalIgnoreCase), "VMware guest required");
        // Hidden WAN miniports can report Up even with the guest NIC disabled.
        Check(!NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => !System.Net.IPAddress.IsLoopback(a.Address)),
            "non-loopback address");
        var trial = Directory.CreateTempSubdirectory("dk-review-");
        string root = trial.FullName;
        Check(new DriveInfo(trial.Root.FullName).DriveType == DriveType.Fixed, "local temp required");
        Console.WriteLine(root);
        string folder = Directory.CreateDirectory(Path.Combine(root, "exports")).FullName;
        var plan = new MountPlan("", Path.Combine(root, "data"), "");
        if (listOnly)
        {
            ReviewList(root, folder, plan);
            return;
        }
        var occupied = Environment.GetLogicalDrives();
        var p = new Profile
        {
            Drive = Enumerable.Range('D', 23).Reverse().Select(c => (char)c + ":")
                .First(d => !occupied.Contains(d + @"\", StringComparer.OrdinalIgnoreCase)),
            Name = "DK-Review", Host = "test.invalid", User = "test"
        };
        string state = plan.CachePath(p);
        var receipts = new Receipts(state, p.Id);
        var volume = new PcDrive.EditVolume(Directory.CreateDirectory(Path.Combine(state, "stage")).FullName,
            Directory.CreateDirectory(Path.Combine(state, "history")).FullName, receipts,
            _ => [], (_, _, _) => throw new IOException("unexpected fetch"), p)
        {
            ReportChanges = _ => { }, ReportRename = (_, _) => { },
            TraceOpen = (name, options, rights, status) =>
            {
                if ((rights & 0x10000) != 0 || (options & 0x1000) != 0)
                    Console.WriteLine($"open {name} opts={options:X8} rights={rights:X8} status={status:X8}");
            }
        };
        volume.LoadRoot();
        string mount = p.Drive + @"\";
        using (var host = new FileSystemHost(volume)
        {
            SectorSize = 512, SectorsPerAllocationUnit = 8, FileInfoTimeout = 0,
            CasePreservedNames = true, FlushAndPurgeOnCleanup = true, FileSystemName = "DK-Drive"
        })
        {
            Check(host.Mount(p.Drive, null, false, 0) >= 0, "mount");
            try
            {
                Check(new DriveInfo(mount).VolumeLabel == p.Name, "wrong drive");
                File.WriteAllText(mount + "report.txt", "history-01");
                File.WriteAllText(mount + "report.txt", "current-02");
                File.WriteAllText(mount + "paused.txt", "receipt-03");
                File.WriteAllText(mount + "draft.tmp", "partial-04");
                Console.WriteLine("READY " + p.Drive);
                Check(SpinWait.SpinUntil(() => File.Exists(Path.Combine(root, "review.flag")),
                    TimeSpan.FromMinutes(15)), "review timeout");
            }
            finally
            {
                Check(volume.BeginStop(), "open writer");
                host.Unmount();
                volume.ReleaseReads();
            }
        }
        Check(!volume.Failed && SpinWait.SpinUntil(() => !Environment.GetLogicalDrives().Contains(mount,
            StringComparer.OrdinalIgnoreCase), 3000), "detach");
        List<RecoveryItem> Review() => PendingCache.ForReview(plan.WriteRoot(p), state);
        var items = Review();
        Check(PcDrive.CanResume(plan, p, items), "cannot resume");
        // Interrupt only the offline callback. Never inject exceptions into a live WinFsp dispatcher.
        var resumed = new PcDrive.EditVolume(Path.Combine(state, "stage"), Path.Combine(state, "history"),
            receipts, _ => [], (_, _, _) => throw new IOException("unexpected fetch"), p)
            { ReportChanges = _ => { } };
        resumed.RestoreLocal(items);
        resumed.LoadRoot();
        receipts.BeforeCommit = _ => throw new OperationCanceledException();
        const string draft = @"\draft.tmp";
        Check(resumed.Open(draft, 0x200020, 0x110080, out var n, out var d, out _, out _) == 0, "open draft");
        try
        {
            resumed.Rename(n, d, draft, @"\paused.txt", true);
            throw new InvalidOperationException("missed interruption");
        }
        catch (OperationCanceledException) { }
        finally { resumed.Close(n, d); resumed.ReleaseReads(); }
        items = Review();
        Check(items.Count(i => i.PreviousEdit) == 1 && items.Count(i => i.UnconfirmedStage(plan, p)) == 1 &&
            !PcDrive.CanResume(plan, p, items), "missing interrupted pair");
        var thread = new Thread(() =>
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            using var dialog = new RecoveryDialog(p, Path.Combine(root, "archive"), items, plan, null);
            dialog.ShowDialog();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Check(!PcDrive.CanResume(plan, p, Review()), "export enabled resume");
        foreach (var (file, expected) in new[] { ("report.txt", "current-02"), ("report (이전 사본).txt", "history-01"),
            ("paused (이전 저장본).txt", "receipt-03"), ("paused (미확인).txt", "partial-04") })
            Check(File.ReadAllBytes(Path.Combine(folder, file)).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(expected)),
                "wrong export " + file);
        Console.WriteLine("PASS four recovery exports, resume still blocked");
    }

    static void ReviewList(string root, string folder, MountPlan plan)
    {
        string archive = Path.Combine(root, "archive");
        string profile = Path.Combine(archive, Guid.NewGuid().ToString("N"));
        string name = "공통_" + string.Concat(Enumerable.Repeat("가나다라마바사_", 13)) + "끝.txt";
        byte[] Content(int n) => System.Text.Encoding.UTF8.GetBytes($"copy-{n:D4}");
        string Add(int n)
        {
            byte[] data = Content(n);
            string version = Path.Combine(profile, n.ToString("X64"), Convert.ToHexString(SHA256.HashData(data)));
            Directory.CreateDirectory(version);
            string path = Path.Combine(version, name);
            File.WriteAllBytes(path, data);
            return path;
        }
        const int count = 1000;
        for (int i = 1; i < count; i++) Add(i);
        string target = Add(count);
        Console.WriteLine($"path length={target.Length}");
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                RecoveryItem retry = null;
                for (int pass = 0; pass < 2; pass++)
                {
                    if (pass == 1) Add(0);
                    using var held = pass == 0 ? File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None) : null;
                    List<RecoveryItem> items = [];
                    RecoveryItem.AppendSavedCopies(archive, [], items);
                    Check(items.Count == count + pass && items[^1].PathOnDisk == target, "archive order");
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    using var dialog = new RecoveryDialog(null, archive, items, plan, null, retryItem: retry);
                    var list = dialog.Controls.OfType<ComboBox>().Single();
                    int initial = -1;
                    dialog.Shown += (_, _) =>
                    {
                        initial = list.SelectedIndex;
                        Console.WriteLine($"READY dpi={dialog.DeviceDpi} rows={items.Count} " +
                            $"index={initial} ms={timer.ElapsedMilliseconds}");
                    };
                    var decision = dialog.ShowDialog();
                    Check(initial == (pass == 0 ? 0 : count), "initial selection after rescan");
                    retry = dialog.SelectedRecovery;
                    Check(ReferenceEquals(retry, items[^1]), "wrong selection");
                    Check(decision == (pass == 0 ? DialogResult.Retry : DialogResult.Cancel), "unexpected action");
                }
            }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new InvalidOperationException("list trial", failure);
        Check(File.ReadAllBytes(Path.Combine(folder, "target.txt")).SequenceEqual(Content(count)), "wrong export");
        Console.WriteLine("PASS retry and export");
    }
}
