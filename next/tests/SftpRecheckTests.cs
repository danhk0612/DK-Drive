using DKDrive;
using Xunit;
using Review = DKDrive.SftpPublishTrial.Review;

public class SftpRecheckTests
{
    [Fact]
    public void NewNameRechecksAncestorsAfterListing()
    {
        foreach (string fault in new[] { "none", "before", "ancestor", "parent", "occupied" })
        {
            int scans = 0;
            bool Check(string path)
            {
                if (fault == "before") return false;
                if (scans == 0) return true;
                return !(fault == "ancestor" && path == "/a" || fault == "parent" && path == "/a/b");
            }
            bool ok = SftpCreate.CheckDirectory("/a/b", Check, () =>
            {
                scans++;
                return fault != "occupied";
            });
            Assert.Equal(fault == "none", ok);
            Assert.Equal(fault == "before" ? 0 : 1, scans);
        }
        Assert.True(SftpCreate.CheckDirectory("/", _ => throw new InvalidOperationException(), () => true));
    }

    [Fact]
    public void NewNameRequiresOneExactWindowsName()
    {
        const string name = "문서.txt";
        Assert.True(SftpCreate.NameMatches([".", "..", "other"], name, false));
        Assert.True(SftpCreate.NameMatches(["other", name], name, true));
        Assert.False(SftpCreate.NameMatches([], name, true));
        foreach (string alias in new[] { "문서.TXT", "문서.txt.", "문서.txt ", "문서.TXT. " })
        {
            Assert.Equal(SftpCreate.NameState.Conflict, SftpCreate.InspectNames([alias], name));
            Assert.Equal(SftpCreate.NameState.Conflict, SftpCreate.InspectNames([name, alias], name));
            Assert.Equal(SftpCreate.NameState.Conflict, SftpCreate.InspectNames([alias, name], name));
            Assert.False(SftpCreate.NameMatches([alias], name, false));
            Assert.False(SftpCreate.NameMatches([alias], name, true));
            Assert.False(SftpCreate.NameMatches([name, alias], name, true));
        }
        Assert.False(SftpCreate.NameMatches([name, name], name, true));
        Assert.Throws<OperationCanceledException>(() => SftpCreate.NameMatches([], name, false, new(true)));
    }

    [Fact]
    public void NewUploadRequiresTwoFreshReads()
    {
        foreach (string fault in new[] { "none", "bytes", "mode", "missing", "alias", "upload", "backup" })
        {
            var current = new FileVersion("pending");
            var names = new List<string> { "target" };
            int reads = 0;
            var result = SftpCreate.ConfirmNew(
                () => SftpCreate.NameMatches(names, "target", true) &&
                    !names.Contains("upload") && !names.Contains("backup"),
                () =>
                {
                    var opened = current;
                    if (++reads == 1)
                    {
                        if (fault == "bytes") current = new("outside");
                        if (fault == "mode") current = new("pending") { Mode = 384 };
                        if (fault == "missing") names.Clear();
                        if (fault == "alias") names.Add("Target");
                    }
                    else if (fault is "upload" or "backup") names.Add(fault);
                    return opened is { Bytes: "pending", Mode: 420 };
                });
            Assert.Equal(fault switch
            {
                "none" => SftpCreate.Confirmation.Confirmed,
                "bytes" or "mode" => SftpCreate.Confirmation.Changed,
                _ => SftpCreate.Confirmation.Unverified
            }, result);
            Assert.Equal(fault is "missing" or "alias" ? 1 : 2, reads);
        }
    }

    [Fact]
    public void NewUploadStopsOnLateAlias()
    {
        var names = new List<string> { "upload" };
        Assert.False(SftpPublishTrial.TryPublishNames("target", "upload", "backup", false, names.Contains,
            _ => throw new InvalidOperationException(), () => true, (_, _) => throw new InvalidOperationException(),
            null, () => names.Add("TARGET"), () => SftpCreate.NameMatches(names, "target", false)));
        Assert.Equal(new[] { "upload", "TARGET" }, names);
    }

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

        public Review Check(bool restore = false, Action<int>? duringEditRead = null,
            Action<int>? duringBackupRead = null, Action? afterRename = null)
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
                    afterRename?.Invoke();
                });
        }
    }

    [Fact]
    public void RestoreRequiresVerifiedFinalNamesAndVersions()
    {
        foreach (string fault in new[] { "backup", "missing", "bytes", "mode", "target" })
        {
            var trial = new Trial();
            var result = trial.Check(true, afterRename: () =>
            {
                switch (fault)
                {
                    case "backup": trial.Files.Add("backup", new("outside")); break;
                    case "missing": trial.Files.Remove("upload"); break;
                    case "bytes": trial.Edit.Bytes = "outside"; break;
                    case "mode": trial.Edit.Mode = 384; break;
                    case "target": trial.Writer.Bytes = "outside"; break;
                }
            });
            Assert.Equal(Review.Unverified, result);
            Assert.Equal(1, trial.Moves);
            Assert.Same(trial.Writer, trial.Files["target"]);
        }
    }

    [Fact]
    public void ChangedEditDuringBackupReadBlocksConfirmation()
    {
        foreach (bool published in new[] { false, true })
        {
            var trial = new Trial(published);
            var result = trial.Check(duringBackupRead: read =>
            {
                if (read == 2) trial.Edit.Bytes = "outside";
            });
            Assert.Equal(published ? Review.TargetChanged : Review.Unverified, result);
            Assert.Equal(0, trial.Moves);
        }
    }

    [Fact]
    public void UploadModeChangeDuringRestoreCheckPreventsMove()
    {
        // The first backup read precedes the pairs. Read 4 follows the rename probe.
        foreach (int changeAt in new[] { 2, 3, 4 })
        {
            var trial = new Trial();
            var result = trial.Check(true, duringBackupRead: read =>
            {
                if (read == changeAt) trial.Edit.Mode = 384;
            });
            Assert.Equal(0, trial.Moves);
            Assert.Equal(Review.Unverified, result);
        }
    }

    [Fact]
    public void NameConflictDuringOriginalReadPreventsBackupMove()
    {
        foreach (bool occupied in new[] { false, true })
        {
            var names = new HashSet<string> { "target", "upload" };
            bool published = SftpPublishTrial.TryPublishNames("target", "upload", "backup", true,
                names.Contains, path =>
                {
                    if (occupied) names.Add("backup");
                    else names.Remove("upload");
                    return true;
                }, () => names.Contains("upload"), (_, _) => throw new IOException("unsafe rename"), null, null);
            Assert.False(published);
            Assert.Contains("target", names);
        }

        // The upload can also vanish while the already moved original is being read.
        var files = new HashSet<string> { "target", "upload" };
        int backupReads = 0;
        Assert.False(SftpPublishTrial.TryPublishNames("target", "upload", "backup", true,
            files.Contains, path =>
            {
                if (path == "backup" && ++backupReads == 2) files.Remove("upload");
                return true;
            }, () => files.Contains("upload"), (from, to) =>
            {
                Assert.Equal("target", from);
                Assert.True(files.Remove(from));
                Assert.True(files.Add(to));
            }, null, null));
        Assert.Equal("backup", Assert.Single(files));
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
        foreach (int arrival in new[] { 1, 2, 3, 4 })
        {
            var trial = new Trial();
            var result = trial.Check(true, read => { if (read == arrival) trial.Files.Add("target", new("outside")); });
            Assert.Equal(Review.TargetChanged, result);
            Assert.Equal(0, trial.Moves);
            Assert.Equal("outside", trial.Files["target"].Bytes);
            Assert.Same(trial.Writer, trial.Files["backup"]);
            Assert.Same(trial.Edit, trial.Files["upload"]);
        }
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

    [Fact]
    public void EditDuringFinalBackupReadDoesNotConfirm()
    {
        foreach (var (published, restore, at) in new[] { (true, false, 3), (false, false, 3), (false, true, 5) })
        {
            var trial = new Trial(published);
            var result = trial.Check(restore, duringBackupRead: read =>
            {
                if (read == at) trial.Edit.Bytes = "outside";
            });
            Assert.Equal(published ? Review.TargetChanged : Review.Unverified, result);
            Assert.Equal(0, trial.Moves);
        }
    }

    [Fact]
    public void ChangedUploadDuringFinalBackupReadDoesNotPublish()
    {
        var files = new Dictionary<string, string> { ["target"] = "initial", ["upload"] = "edited" };
        int reads = 0;
        bool published = SftpPublishTrial.TryPublishNames("target", "upload", "backup", true, files.ContainsKey,
            path =>
            {
                if (path == "backup" && ++reads == 2) files["upload"] = "outside";
                return files[path] == "initial";
            }, () => files.GetValueOrDefault("upload") == "edited", (from, to) =>
            {
                files.Add(to, files[from]);
                files.Remove(from);
            }, null, null);
        Assert.False(published);
        Assert.Equal("outside", files["upload"]);
        Assert.Equal("initial", files["backup"]);
        Assert.False(files.ContainsKey("target"));
    }

    [Fact]
    public void LosingWriterDoesNotRetryMissingSource()
    {
        var files = new HashSet<string> { "target", "upload" };
        int moves = 0;
        Assert.False(SftpPublishTrial.TryPublishNames("target", "upload", "backup", true,
            files.Contains, files.Contains, () => files.Contains("upload"), (from, to) =>
            {
                moves++;
                Assert.Equal("target", from);
                Assert.True(files.Remove(from));
                throw new Renci.SshNet.Common.SftpPathNotFoundException("another writer moved the source");
            }, null, null));
        Assert.Equal(1, moves);
        Assert.Equal("upload", Assert.Single(files));
    }

    [Fact]
    public void AliasBlocksRecoveryAndPublication()
    {
        foreach (bool published in new[] { false, true })
        foreach (string alias in new[] { "backup", "upload", "target" })
        {
            var trial = new Trial(published);
            var result = SftpPublishTrial.RecheckExisting("target", "upload", "backup", true,
                trial.Files.ContainsKey, _ => true, _ => true, () => true,
                (_, _) => throw new InvalidOperationException(), (name, present) => name != alias);
            Assert.Equal(Review.Unverified, result);
            Assert.Same(trial.Writer, trial.Files["backup"]);
        }
    }

    [Fact]
    public void LateCopyRequiresTwoMatchingReadsAndFreshDestination()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var destination = Path.Combine(root.FullName, "late.txt");
            var original = System.Security.Cryptography.SHA256.HashData("original"u8);
            var expected = System.Security.Cryptography.SHA256.HashData("outside"u8);
            bool Save(string text, Func<byte[], bool> verify, CancellationToken token = default)
            {
                using var source = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
                return SftpPublishTrial.SaveCandidate(source, original, destination, verify, token);
            }
            Assert.False(Save("original", _ => throw new InvalidOperationException()));
            Assert.False(Save("mixed", hash => hash.SequenceEqual(expected)));
            using var cancel = new CancellationTokenSource();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                Save("outside", _ => { cancel.Cancel(); return true; }, cancel.Token));
            Assert.Throws<IOException>(() => Save("outside", _ => throw new IOException()));
            Assert.Empty(root.GetFileSystemInfos());
            Assert.True(Save("outside", hash => hash.SequenceEqual(expected)));
            Assert.ThrowsAny<IOException>(() => Save("newer", _ => true));
            Assert.Single(root.GetFiles());
            Assert.Equal("outside", File.ReadAllText(destination));
        }
        finally { root.Delete(true); }
    }
}
