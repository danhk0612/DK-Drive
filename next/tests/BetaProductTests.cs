using DKDrive;
using System.Text.Json;
using Xunit;

public class BetaProductTests
{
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
    }

    [Fact]
    public void ProductExcludesTrialHooks()
    {
        Assert.Equal("DK-Drive-Next", MainWindow.StartupValue);
        Assert.Equal("DK-Drive v1.0.0", MainWindow.AppTitle);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DK-Drive", "Next"), ProfileStore.Home);
        var assembly = typeof(Profile).Assembly;
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(assembly.Location);
        Assert.Equal("1.0.0.0", version.FileVersion);
        Assert.Equal("1.0.0", version.ProductVersion?.Split('+')[0]);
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
