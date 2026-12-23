using DKDrive;
using System.Text.Json;
using Xunit;

public class BetaProductTests
{
    [Fact]
    public void StreamingPresetKeepsCustomZeroAndRecoveryDirect()
    {
        var p = new Profile { Usage = "일반 NAS", PresetVersion = 1, Cache = "writes", DirTime = 0,
            WriteBack = 2, BufferMB = 4, SftpRequests = 1, Transfers = 4, Timeout = 30 };
        Assert.True(Performance.StreamReadOnly(p, false));
        Assert.False(Performance.StreamReadOnly(p with { PresetVersion = 2 }, false));
        Assert.False(Performance.StreamReadOnly(p with { BufferMB = 8 }, false));
        var current = p with { PresetVersion = 2, DirTime = 5 };
        Assert.True(Performance.StreamReadOnly(current, false));
        Assert.False(Performance.StreamReadOnly(current, true));
        Assert.False(Performance.StreamReadOnly(current with { PcEditing = true }, false));
        Assert.False(Performance.StreamReadOnly(current with { Protocol = "WebDAV" }, false));
        Assert.False(Performance.StreamReadOnly(current with { Folder = "/[test]" }, false));
    }

    [Fact]
    public void RemoteHandleReusesSequentialResponseAndChecksRanges()
    {
        var stamp = DateTimeOffset.UnixEpoch;
        var requests = new List<long>();
        long skew = 0;
        HttpResponseMessage Open(long start)
        {
            requests.Add(start);
            var reply = new HttpResponseMessage(start == 0 ? System.Net.HttpStatusCode.OK :
                System.Net.HttpStatusCode.PartialContent)
                { Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 }, (int)start, 4 - (int)start) };
            reply.Content.Headers.LastModified = stamp;
            if (start > 0) reply.Content.Headers.ContentRange = new(start + skew, 3, 4);
            return reply;
        }
        using var file = new Reader.RemoteRead(Open, default);
        byte[] target = new byte[4];
        Assert.Equal(2, file.Read(0, target, 2));
        Assert.Equal(2, file.Read(2, target, 4));
        Assert.Equal(3, target[0]);
        Assert.Equal(0, file.Read(4, target, 1));
        Assert.Single(requests);
        Assert.Equal(1, file.Read(1, target, 1));
        Assert.Equal(2, target[0]);
        Assert.Equal(new long[] { 0, 1 }, requests);
        stamp = stamp.AddSeconds(1);
        Assert.Throws<Reader.RevisionChanged>(() => file.Read(0, target, 1));
        using var invalid = new Reader.RemoteRead(Open, default);
        skew = 1;
        Assert.Throws<Reader.RevisionChanged>(() => invalid.Read(1, target, 1));
        using var stop = new CancellationTokenSource();
        using var paused = new Reader.RemoteRead(Open, stop.Token);
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => paused.Read(0, target, 1));
    }

    [Fact]
    public void ExistingReadOnlyStaysReadOnly()
    {
        var profile = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(new
            { Id = Guid.NewGuid(), Protocol = "SFTP", Port = 22, ReadOnly = true }))!;
        Assert.True(profile.LocalReadOnly);
        Assert.False(profile.WritesOnConnect);
        Assert.True(new Profile().LocalReadOnly);
        var pc = profile with { PcEditing = true, ExplorerWrites = true };
        Assert.False(pc.LocalReadOnly);
        Assert.False(pc.AllowExplorerWrites(true, false, false, false));
    }

    [Fact]
    public void DirectReadPresetsKeepOnlyTransportWarm()
    {
        foreach (string usage in new[] { "개발 작업", "외부망" })
        {
            var options = Performance.For("SFTP", usage);
            var profile = new Profile { Name = "read", Usage = usage, Cache = "writes", DirTime = 0,
                Hours = options.Hours, WriteBack = options.WriteBack, BufferMB = options.BufferMB,
                Transfers = options.Transfers, Timeout = options.Timeout, SftpRequests = options.SftpRequests };
            string[] Args(Profile p, bool recovery = false)
            {
                var cmd = new System.Diagnostics.ProcessStartInfo();
                MountPlan.KeepReadSession(cmd, p, recovery);
                return cmd.ArgumentList.ToArray();
            }
            Assert.Equal(new[] { "--sftp-idle-timeout", "120s" }, Args(profile));
            Assert.Empty(Args(profile, true));
            Assert.Empty(Args(profile with { ReadOnly = false }));
            Assert.Empty(Args(profile with { PcEditing = true }));
            Assert.Empty(Args(profile with { Protocol = "WebDAV" }));
            Assert.Empty(Args(profile with { DirTime = 1 }));
            Assert.Empty(Args(profile with { Name = "" }));
        }
    }

    [Fact]
    public void ExplicitConnectionOnly()
    {
        var manual = new Profile { PcEditing = true, ReadOnly = false };
        Assert.False(manual.WritesOnConnect);
        Assert.True(manual.AllowExplorerWrites(true, false, false, false));
        var explorer = JsonSerializer.Deserialize<Profile>(
            JsonSerializer.Serialize(manual with { ExplorerWrites = true }))!;
        Assert.True(explorer.WritesOnConnect);
        Assert.True(explorer.AllowExplorerWrites(true, false, false, false));
        Assert.False(explorer.AllowExplorerWrites(false, false, false, false));
        Assert.False(explorer.AllowExplorerWrites(true, true, false, false));
        Assert.False(explorer.AllowExplorerWrites(true, false, true, false));
        Assert.False(explorer.AllowExplorerWrites(true, false, false, true));
        var dav = explorer with { Protocol = "WebDAV" };
        Assert.True(dav.LocalReadOnly);
        Assert.False(dav.WritesOnConnect);
        Assert.False(dav.AllowExplorerWrites(true, false, false, false));
        Assert.True(MainWindow.Priority("탐색기 반영 확인 필요 · 자동 전송 중지 · PC 사본 확인")
            > MainWindow.Priority("복구 확인 필요 · 1개 전송 보류"));
        var preset = explorer with { Usage = "일반 NAS", PresetVersion = 1, Cache = "writes",
            DirTime = 0, WriteBack = 2, BufferMB = 4, SftpRequests = 1, Transfers = 4, Timeout = 30 };
        var tuned = Performance.UpgradeOverlayPreset(preset);
        Assert.Equal(preset with { PresetVersion = 2, DirTime = 5, SftpRequests = 4 }, tuned);
        foreach (var unchanged in new[] { preset with { DirTime = 7 }, preset with { PresetVersion = 2 },
            preset with { ReadOnly = true, PcEditing = false }, preset with { Protocol = "WebDAV" },
            preset with { BufferMB = 19 }, preset with { Usage = "사용자 지정" } })
            Assert.Same(unchanged, Performance.UpgradeOverlayPreset(unchanged));
        Assert.False(MainWindow.BlockAction(busy: true, online: true, reading: true, disconnectQueued: false));
        Assert.True(MainWindow.BlockAction(busy: true, online: false, reading: true, disconnectQueued: false));
        Assert.True(MainWindow.BlockAction(busy: true, online: true, reading: false, disconnectQueued: false));
        Assert.True(MainWindow.BlockAction(busy: false, online: true, reading: false, disconnectQueued: true));
    }

    [Fact]
    public void ProductExcludesTrialHooks()
    {
        Assert.Equal("DK-Drive-Next", MainWindow.StartupValue);
        Assert.Equal("DK-Drive v1.1.0", MainWindow.AppTitle);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DK-Drive", "Next"), ProfileStore.Home);
        var assembly = typeof(Profile).Assembly;
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(assembly.Location);
        Assert.Equal("1.1.0.0", version.FileVersion);
        Assert.Equal("1.1.0", version.ProductVersion?.Split('+')[0]);
        Assert.Null(assembly.GetType("TrialDrive"));
        Assert.Null(assembly.GetType("Receipts", true)!.GetField("BeforeCommit"));
        Assert.Null(typeof(MountPlan).GetMethod("PrepareLocalStage",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance));
    }

    [Fact]
    public void RejectUnverifiedToolAndReleaseLock()
    {
        var path = Path.GetTempFileName();
        try
        {
            Assert.Throws<IOException>(() => BetaRuntime.OpenVerified(path));
            using var handle = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
        }
        finally { File.Delete(path); }
    }
}
