using DKDrive;
using Xunit;
using Review = DKDrive.SftpPublishTrial.Review;

public class SftpRecheckTests
{
    sealed class FileVersion(string bytes)
    {
        public string Bytes = bytes;
        public int Mode = 420;
    }

    // The old writer holds the same object even after its name becomes "backup".
    sealed class Trial
    {
        public readonly FileVersion Writer = new("initial");
        public readonly FileVersion Edit = new("pending");
        public readonly Dictionary<string, FileVersion> Files = [];
        public int Moves;

        public Trial(bool published = false)
        {
            Files["backup"] = Writer;
            Files[published ? "target" : "upload"] = Edit;
        }

        public Review Check(bool restore = false, Action<int>? duringEditRead = null, Action<int>? duringBackupRead = null)
        {
            int reads = 0, backups = 0;
            return SftpPublishTrial.RecheckExisting("target", "upload", "backup", restore, Files.ContainsKey,
                name =>
                {
                    if (name == "backup") duringBackupRead?.Invoke(++backups);
                    return Files.GetValueOrDefault(name) is { Bytes: "initial", Mode: 420 };
                },
                name =>
                {
                    duringEditRead?.Invoke(++reads);
                    return Files.GetValueOrDefault(name) is { Bytes: "pending", Mode: 420 };
                },
                () => true, (from, to) =>
                {
                    Moves++;
                    if (!Files.TryAdd(to, Files[from]))
                        throw new Renci.SshNet.Common.SshException("destination occupied");
                    Files.Remove(from);
                });
        }
    }

    [Fact]
    public void StablePublicationAndExplicitRecovery()
    {
        var published = new Trial(true);
        Assert.Equal(Review.Published, published.Check(restore: true));
        Assert.Equal(0, published.Moves);
        var interrupted = new Trial();
        Assert.Equal(Review.CanRestore, interrupted.Check());
        Assert.Equal(0, interrupted.Moves);
        Assert.Equal(Review.Restored, interrupted.Check(restore: true));
        Assert.Equal(1, interrupted.Moves);
        Assert.Same(interrupted.Writer, interrupted.Files["target"]);
        Assert.Same(interrupted.Edit, interrupted.Files["upload"]);
        Assert.False(interrupted.Files.ContainsKey("backup"));
    }

    [Fact]
    public void LateSaveDuringTargetReadBlocksPublication()
    {
        var trial = new Trial(true);
        Assert.Equal(Review.BackupChanged, trial.Check(duringEditRead: _ => trial.Writer.Bytes = "outside"));
        Assert.Equal("outside", trial.Files["backup"].Bytes);
        Assert.Equal("pending", trial.Files["target"].Bytes);
        Assert.Equal(0, trial.Moves);
    }

    [Fact]
    public void LateModeChangeDuringTargetReadBlocksPublication()
    {
        var trial = new Trial(true);
        Assert.Equal(Review.BackupChanged, trial.Check(duringEditRead: _ => trial.Writer.Mode = 384));
        Assert.Equal(384, trial.Files["backup"].Mode);
        Assert.Same(trial.Edit, trial.Files["target"]);
        Assert.Equal(0, trial.Moves);
    }

    [Fact]
    public void LateSaveDuringUploadReadBlocksRecoveryOffer()
    {
        var trial = new Trial();
        Assert.Equal(Review.BackupChanged, trial.Check(duringEditRead: _ => trial.Writer.Bytes = "outside"));
        Assert.Equal(0, trial.Moves);
    }

    [Fact]
    public void LateSaveBeforeRestoreKeepsBothFilesInPlace()
    {
        var trial = new Trial();
        var result = trial.Check(true, read => { if (read == 2) trial.Writer.Bytes = "outside"; });
        Assert.Equal(0, trial.Moves);
        Assert.Equal(Review.BackupChanged, result);
        Assert.Equal("outside", trial.Files["backup"].Bytes);
        Assert.Equal("pending", trial.Files["upload"].Bytes);
        Assert.False(trial.Files.ContainsKey("target"));
    }

    [Fact]
    public void LateModeChangeBeforeRestoreKeepsBothFilesInPlace()
    {
        var trial = new Trial();
        var result = trial.Check(true, read => { if (read == 2) trial.Writer.Mode = 384; });
        Assert.Equal(0, trial.Moves);
        Assert.Equal(Review.BackupChanged, result);
        Assert.Equal(384, trial.Files["backup"].Mode);
        Assert.Same(trial.Edit, trial.Files["upload"]);
        Assert.False(trial.Files.ContainsKey("target"));
    }

    [Fact]
    public void NewArrivalDuringLastUploadReadBlocksRestore()
    {
        var trial = new Trial();
        var result = trial.Check(true, read => { if (read == 2) trial.Files.Add("target", new("outside")); });
        Assert.Equal(Review.TargetChanged, result);
        Assert.Equal(0, trial.Moves);
        Assert.Equal("outside", trial.Files["target"].Bytes);
        Assert.Same(trial.Writer, trial.Files["backup"]);
        Assert.Same(trial.Edit, trial.Files["upload"]);
    }

    [Fact]
    public void MissingEditDuringBackupReadCannotConfirmOrRestore()
    {
        foreach (bool published in new[] { false, true })
        {
            var trial = new Trial(published);
            var result = trial.Check(true, duringBackupRead: read =>
            {
                if (read == 2) trial.Files.Remove(published ? "target" : "upload");
            });
            Assert.Equal(Review.Unverified, result);
            Assert.Equal(0, trial.Moves);
            Assert.Same(trial.Writer, trial.Files["backup"]);
        }
    }

    [Fact]
    public void IncompletePublicationRemainsUnverified()
    {
        var trial = new Trial(true);
        trial.Files.Add("upload", new("pending"));
        Assert.Equal(Review.Unverified, trial.Check(true));
        trial.Files.Remove("upload");
        trial.Files.Remove("backup");
        Assert.Equal(Review.Unverified, trial.Check(true));
        Assert.Equal(0, trial.Moves);
    }
}
