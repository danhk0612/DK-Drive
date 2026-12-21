using DKDrive;
using Xunit;

public class MountTests
{
    // Encode the existing trial format independently of the app's reader.
    internal static string WriteStageReceipt(MountPlan plan, Profile profile, string name, bool baseline)
    {
        var target = plan.CachePath(profile);
        var path = Path.Combine(target, "stage", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "local");
        var binding = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{profile.Id:N}\0{Path.GetFileName(target)}\0{name}"));
        var digest = System.Security.Cryptography.SHA256.HashData("local"u8);
        if (baseline) digest = [.. digest, .. System.Security.Cryptography.SHA256.HashData("first"u8)];
        var bytes = System.Security.Cryptography.ProtectedData.Protect(digest, binding,
            System.Security.Cryptography.DataProtectionScope.CurrentUser);
        var records = Directory.CreateDirectory(Path.Combine(target, "receipts"));
        var record = Path.Combine(records.FullName, Convert.ToHexString(binding));
        File.WriteAllBytes(record, bytes);
        return record;
    }

    [Fact]
    public async Task ProtectedStageReceiptOnlyAuthorizesRecovery()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var profile = new Profile { Drive = "T:", ReadOnly = false };
            var other = profile with { Folder = "other" };
            var writeRoot = plan.WriteRoot(profile);
            var state = plan.CachePath(profile);
            const string name = @"문서\편집.txt";
            var record = WriteStageReceipt(plan, profile, name, true);
            var proof = File.ReadAllBytes(record);
            RecoveryItem Read() => Assert.Single(PendingCache.ForReview(writeRoot, state));
            var item = Read();
            Assert.True(item.Complete);
            Assert.Equal("문서/편집.txt", plan.ComparisonPath(profile, item));
            Assert.Null(plan.ComparisonPath(other, item));
            Assert.False(Assert.Single(PendingCache.Inspect(writeRoot)).Complete);
            Assert.Equal(1, PendingCache.CountPending(writeRoot));
            Assert.True(PendingCache.HasPending(writeRoot));
            await Assert.ThrowsAsync<PendingCache>(() => plan.Prepare(profile, "", false));
            var removed = Assert.Single(PendingCache.FromRemovedProfiles(root.FullName, []));
            Assert.True(removed.Complete);
            Assert.Null(plan.ComparisonPath(profile, removed));
            var copy = await removed.Preserve(Path.Combine(root.FullName, "backup"), profile.Id);
            Assert.Equal("local", File.ReadAllText(copy));
            using (File.Open(record, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.False(Read().Complete);
            File.WriteAllBytes(record, new byte[4097]);
            Assert.False(Read().Complete);
            File.WriteAllBytes(record, proof);
            File.WriteAllText(item.PathOnDisk, "other");
            Assert.False(Read().Complete);
            await Assert.ThrowsAsync<RecoveryChanged>(() => item.Preserve(Path.Combine(root.FullName, "backup"), profile.Id));
            Assert.Equal("local", File.ReadAllText(copy));
            var history = Directory.CreateDirectory(Path.Combine(state, "history", Path.GetFileName(record)));
            var previous = Path.Combine(history.FullName, Guid.NewGuid().ToString("N"));
            File.WriteAllText(previous + ".partial", "local");
            File.WriteAllText(previous, "wrong");
            Assert.False(Read().Complete);
            File.WriteAllText(previous, "local");
            var review = PendingCache.ForReview(writeRoot, state);
            Assert.Equal(2, review.Count);
            var prior = Assert.Single(review, x => x.Complete);
            Assert.Equal(previous, prior.PathOnDisk);
            var named = await prior.Preserve(Path.Combine(root.FullName, "backup"), profile.Id);
            Assert.Equal("편집.txt", Path.GetFileName(named));
            Assert.Null(plan.ComparisonPath(profile, prior));
            Assert.Equal(item.PathOnDisk, Assert.Single(review, x => !x.Complete).PathOnDisk);
            Assert.Equal(1, PendingCache.CountPending(writeRoot));
            Assert.False(Assert.Single(PendingCache.Inspect(writeRoot)).Complete);
            var export = Path.Combine(root.FullName, "previous.txt");
            await prior.CopyTo(export);
            Assert.Equal("local", File.ReadAllText(export));
            File.WriteAllText(previous, "other");
            await Assert.ThrowsAsync<RecoveryChanged>(() => prior.CopyTo(export + ".changed"));
            Assert.False(File.Exists(export + ".changed"));
            Assert.False(Read().Complete);
            File.WriteAllText(item.PathOnDisk, "local");
            foreach (var moved in new[] { other, profile with { Id = Guid.NewGuid() } })
            {
                var misplaced = WriteStageReceipt(plan, moved, name, true);
                File.WriteAllBytes(misplaced, proof);
                var items = PendingCache.ForReview(plan.WriteRoot(moved), plan.CachePath(moved));
                Assert.False(items.Single(x => x.PathOnDisk.StartsWith(plan.CachePath(moved))).Complete);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task EmptyStageDirectoryRequiresReview()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var p = new Profile { Drive = "X:", ReadOnly = false };
            var profile = plan.WriteRoot(p);
            var stage = Directory.CreateDirectory(Path.Combine(plan.CachePath(p), "stage"));
            Assert.False(PendingCache.HasPending(profile));
            var leaf = stage.CreateSubdirectory(@"자료\빈 폴더");
            Assert.True(PendingCache.HasPending(profile));
            Assert.Equal(1, PendingCache.CountPending(profile));
            var item = Assert.Single(PendingCache.ForReview(profile, plan.CachePath(p)));
            Assert.Equal(leaf.FullName, item.PathOnDisk);
            Assert.False(item.Complete);
            Assert.Contains("빈 폴더", item.Reason);
            Assert.Null(plan.ComparisonPath(p, item));
            await Assert.ThrowsAsync<PendingCache>(() => plan.PrepareLocalStage(p, ""));
            Assert.True(Directory.Exists(leaf.FullName));
            File.WriteAllText(Path.Combine(leaf.FullName, "a.txt"), "local");
            Assert.Equal("a.txt", Path.GetFileName(Assert.Single(PendingCache.Inspect(profile)).PathOnDisk));
            Assert.Equal(1, PendingCache.CountPending(profile));
        }
        finally { root.Delete(true); }
    }
    readonly MountPlan plan = new("rclone.exe", Path.GetTempPath(), "known_hosts");

    [Theory]
    [InlineData(0, 5000)]
    [InlineData(1, 15000)]
    [InlineData(2, 30000)]
    [InlineData(3, 60000)]
    public void RetryDeadlinesUseElapsedMilliseconds(int attempt, int delay)
    {
        const long now = (long)int.MaxValue + 123;
        Assert.Equal(now + delay, MainWindow.RetryDeadline(attempt, now));
    }

    [Fact]
    public void RetryBudgetSurvivesBriefConnectionsAndRestartsTimingAfterFailure()
    {
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            var started = MainWindow.ObserveRetry((attempt, null), true, 100);
            Assert.Equal(attempt, started.Attempt);
            Assert.Equal(started, MainWindow.ObserveRetry(started, true, 60099));
            var interrupted = MainWindow.ObserveRetry(started, false, 60100);
            Assert.Null(interrupted.OnlineSince);
            Assert.Equal(attempt, interrupted.Attempt);
            var resumed = MainWindow.ObserveRetry(interrupted, true, 80000);
            Assert.Equal(attempt, MainWindow.ObserveRetry(resumed, true, 139999).Attempt);
            Assert.Equal(0, MainWindow.ObserveRetry(resumed, true, 140000).Attempt);
        }
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("/한글 폴더")]
    [InlineData("")]
    public void Sftp(string path)
    {
        var p = new Profile { Drive = "X:", Folder = path, Host = "localhost", Port = 2022, Key = "test.pem" };
        var cmd = plan.Build(p, "mask");
        Assert.Equal($"dk{p.Id:N}:{path}", cmd.ArgumentList[1]);
        Assert.Contains("--read-only", cmd.ArgumentList);
        Assert.Contains("NUL", cmd.ArgumentList);
        Assert.DoesNotContain("mask", cmd.ArgumentList);
        Assert.Contains(cmd.Environment, e => e.Key.EndsWith("_KEY_FILE_PASS") && e.Value == "mask");
        Assert.Contains(cmd.Environment, e => e.Key.EndsWith("_KNOWN_HOSTS_FILE") && e.Value == "known_hosts");
    }

    [Theory]
    [InlineData(true, "개인 NAS", @"\\DK-X\개인 NAS")]
    [InlineData(false, "개인 NAS", "개인 NAS")]
    [InlineData(true, "내/서버:1. ", @"\\DK-X\내_서버_1")]
    [InlineData(true, "123456789012345678901234😀끝", @"\\DK-X\123456789012345678901234")]
    [InlineData(false, "123456789012345678901234567890123", "12345678901234567890123456789012")]
    [InlineData(true, ".........................끝", @"\\DK-X\DK-Drive")]
    public void VolumeName(bool network, string name, string expected)
    {
        var p = new Profile { Drive = "X:", Name = name, Network = network };
        var args = plan.Build(p, "").ArgumentList;
        Assert.Equal(expected, args[args.IndexOf("--volname") + 1]);
    }

    [Theory]
    [InlineData("--read-only")]
    [InlineData("--contimeout")]
    public void VolumeLabelsAreNotMountOptions(string label)
    {
        var p = new Profile { Name = label, Network = false, Drive = "X:", ReadOnly = false, Timeout = 30 };
        var writable = plan.Build(p, "", false);
        Assert.Equal(-1, Mount.OptionIndex(writable, "--read-only"));
        Assert.DoesNotContain("--sftp-concurrency", writable.ArgumentList);
        var tuned = plan.Build(p with { SftpRequests = 2 }, "");
        Assert.Equal("2", tuned.ArgumentList[Mount.OptionIndex(tuned, "--sftp-concurrency") + 1]);
        Assert.Equal("30s", writable.ArgumentList[Mount.OptionIndex(writable, "--contimeout") + 1]);
        var readOnly = plan.Build(p, "");
        Assert.True(Mount.OptionIndex(readOnly, "--read-only") > readOnly.ArgumentList.IndexOf("--volname") + 1);
    }

    [Theory]
    [InlineData("SFTP")]
    [InlineData("WebDAV")]
    public void WorkComparisonTracksVerifiedPathAcrossRestart(string protocol)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            var p = new Profile { Protocol = protocol, Host = "test.invalid", Folder = "docs" };
            const string name = "한글/작업.txt";
            string first = new('A', 64), edit = new('B', 64), other = new('C', 64);
            Assert.Equal(MountPlan.Comparison.Different, plan.ClassifyWork(p, name, edit, first));
            Assert.Empty(temp.GetFileSystemInfos());
            Assert.Equal(MountPlan.Comparison.Same, plan.ClassifyWork(p, name, first, first));
            var reopened = new MountPlan("unused.exe", temp.FullName, "");
            Assert.Equal(MountPlan.Comparison.LocalChanged, reopened.ClassifyWork(p, name, edit, first));
            Assert.Equal(MountPlan.Comparison.ServerChanged, reopened.ClassifyWork(p, name, first, other));
            Assert.Equal(MountPlan.Comparison.BothChanged, reopened.ClassifyWork(p, name, edit, other));
            Assert.Equal(MountPlan.Comparison.LocalChanged, reopened.ClassifyWork(p with { Drive = "W:", Name = "변경" }, name, edit, first));
            foreach (var changed in new[] { p with { Id = Guid.NewGuid() }, p with { Folder = "new" },
                p with { Host = "other.invalid" }, p with { User = "other" }, p with { Port = 1234 } })
                Assert.Equal(MountPlan.Comparison.Different, reopened.ClassifyWork(changed, name, edit, first));
            Assert.Equal(MountPlan.Comparison.Different, reopened.ClassifyWork(p, "한글/작업.TXT", edit, first));
            Assert.Equal(MountPlan.Comparison.Same, reopened.ClassifyWork(p, name, other, other));
            Assert.Equal(MountPlan.Comparison.LocalChanged, reopened.ClassifyWork(p, name, first, other));
            Assert.Empty(reopened.PreviousFiles([]));
            Assert.Empty(reopened.WorkCopies(p));
            Assert.Equal(0, PendingCache.CountPending(plan.WriteRoot(p)));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("locked")]
    [InlineData("swapped")]
    [InlineData("linked")]
    public void WorkComparisonDoesNotTrustUnreadableHistory(string kind)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            var p = new Profile();
            string first = new('A', 64), edit = new('B', 64);
            plan.ClassifyWork(p, "a", first, first);
            var dir = Path.Combine(temp.FullName, "work-history");
            var file = Assert.Single(Directory.GetFiles(dir));
            if (kind == "corrupt") File.WriteAllText(file, "bad data");
            if (kind == "swapped")
            {
                plan.ClassifyWork(p, "b", edit, edit);
                File.Copy(Directory.GetFiles(dir).Single(f => f != file), file, true);
            }
            if (kind == "linked")
            {
                File.Move(file, file + ".saved");
                File.CreateSymbolicLink(file, file + ".saved");
            }
            var bytes = File.ReadAllBytes(file);
            using (var held = kind == "locked" ? File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                Assert.Equal(MountPlan.Comparison.Different, plan.ClassifyWork(p, "a", edit, first));
                Assert.Equal(MountPlan.Comparison.Same, plan.ClassifyWork(p, "a", edit, edit));
            }
            Assert.Equal(bytes, File.ReadAllBytes(file));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("name")]
    [InlineData("source")]
    [InlineData("existing")]
    [InlineData("network")]
    [InlineData("link")]
    [InlineData("stream")]
    [InlineData("mounted")]
    [InlineData("missingFolder")]
    [InlineData("folder")]
    [InlineData("cancel")]
    public async Task ServerCopyRejectsUnsafeTargetBeforeReading(string kind)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var p = new Profile { Drive = "Z:", Protocol = "WebDAV", Port = 443 };
            var test = new MountPlan("unused.exe", root.FullName, "");
            var original = p;
            var work = Directory.CreateDirectory(test.WorkRoot(p));
            string file = Path.Combine(work.FullName, "원본.txt");
            File.WriteAllText(file, "local");
            var selected = Assert.Single(test.WorkCopies(p));
            var version = new MountPlan.ServerVersion(test.WorkRoot(p), selected.Name, new string('A', 64));
            string destination = Path.Combine(root.FullName, "new.txt");
            switch (kind)
            {
                case "profile": p = p with { Id = Guid.NewGuid() }; break;
                case "name": version = version with { Path = "other.txt" }; break;
                case "source": destination = file; break;
                case "existing": File.WriteAllText(destination, "keep"); break;
                case "network": destination = @"\\example.invalid\share\file.txt"; break;
                case "link":
                    var link = Path.Combine(root.FullName, "redirect");
                    Directory.CreateSymbolicLink(link, work.FullName);
                    destination = Path.Combine(link, "new.txt");
                    break;
                case "stream": destination = file + ":stream"; break;
                case "mounted": p = p with { Drive = destination[..2] }; break;
                case "missingFolder": destination = Path.Combine(root.FullName, "missing", "copy.txt"); break;
                case "folder": destination = work.FullName; break;
            }
            if (kind is "profile" or "name" or "cancel")
                Assert.Equal(destination, MountPlan.CheckServerDestination(p, destination));
            else
                Assert.Throws<IOException>(() => MountPlan.CheckServerDestination(p, destination));
            var task = test.SaveServerVersion(p, "", selected, version, destination, new CancellationToken(kind == "cancel"));
            if (kind == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            else await Assert.ThrowsAsync<IOException>(() => task);
            Assert.Equal("local", File.ReadAllText(file));
            if (kind == "existing") Assert.Equal("keep", File.ReadAllText(destination));
            Assert.Empty(root.GetFiles("*.partial"));
            Assert.Single(test.WorkCopies(original));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ComparisonMessagesFitResultLabel()
    {
        using var font = new Font("Segoe UI", 11);
        var results = Enum.GetValues<MountPlan.Comparison>();
        Assert.Equal(results.Length, results.Select(RecoveryDialog.ComparisonText).Distinct().Count());
        foreach (var result in results)
        {
            string text = RecoveryDialog.ComparisonText(result);
            Assert.True(TextRenderer.MeasureText(text, font).Width <= 476, text);
        }
    }

    [Fact]
    public async Task RefreshDoesNotStackTimedOutProbes()
    {
        using var mount = new Mount();
        var stalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        Task<bool> Probe()
        {
            starts++;
            return starts == 1 ? stalled.Task : Task.FromResult(false);
        }

        await Assert.ThrowsAsync<TimeoutException>(() => mount.ProbeAccess(Probe, TimeSpan.Zero));
        for (int i = 0; i < 4; i++)
            Assert.False(await mount.ProbeAccess(Probe, TimeSpan.Zero));
        Assert.Equal(1, starts);

        using var replacement = new Mount();
        Assert.True(await replacement.ProbeAccess(() => Task.FromResult(true), TimeSpan.Zero));
        stalled.SetResult(true);
        Assert.False(await mount.ProbeAccess(Probe, TimeSpan.Zero));
        Assert.Equal(2, starts);
        Assert.True(await mount.ProbeAccess(() => Task.FromResult(true), TimeSpan.Zero));
    }

    [Theory]
    [InlineData("knownhosts: key mismatch")]
    [InlineData("ssh: no common algorithm for host key")]
    [InlineData("401 Unauthorized")]
    [InlineData("x509: certificate has expired")]
    public async Task StartupTrustFailureInterruptsRootProbe(string line)
    {
        using var mount = new Mount();
        var probe = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = mount.WaitForRoot(probe.Task, exited.Task, deadline.Task, TimeSpan.FromSeconds(30));
        try
        {
            mount.ReadErrorLine("connection reset");
            Assert.False(waiting.IsCompleted);
            mount.ReadErrorLine(line);
            var failure = await Assert.ThrowsAsync<IOException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal(mount.TrustFailure, failure.Message);
            Assert.False(probe.Task.IsCompleted);
            Assert.False(exited.Task.IsCompleted);
            Assert.False(deadline.Task.IsCompleted);
        }
        finally { probe.SetResult(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MismatchSurvivesInconclusiveKeyCheck(bool fromLog)
    {
        using var mount = new Mount();
        mount.MarkHostKeyUnavailable();
        if (fromLog) mount.ReadErrorLine("knownhosts: key mismatch");
        else mount.MarkHostKeyMismatch();
        var mismatch = mount.TrustFailure;
        Assert.True(mismatch!.Contains("다릅니다") || mismatch.Contains("불일치"));
        int observed = mount.FailureVersion;
        mount.ReadErrorLine("knownhosts: key is unknown");
        Assert.Equal(mismatch, mount.TrustFailure);
        Assert.Equal(mismatch, mount.MarkHostKeyUnavailable());
        Assert.False(mount.TryClearFailure(observed, hostKeyMatched: true));
        Assert.False(mount.TryClearFailure(mount.FailureVersion));
        Assert.True(mount.TryClearFailure(mount.FailureVersion, hostKeyMatched: true));
        Assert.Contains("미확인", mount.MarkHostKeyUnavailable());
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("empty", true)]
    [InlineData("file", true)]
    [InlineData("directory", true)]
    public void StartupRootRequiresReadableListing(string kind, bool expected)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string root = Path.Combine(temp.FullName, "연결 확인");
            if (kind != "missing") Directory.CreateDirectory(root);
            string child = Path.Combine(root, "자료");
            if (kind == "file") File.WriteAllText(child, "first");
            if (kind == "directory") Directory.CreateDirectory(child);
            Assert.Equal(expected, Mount.CheckRoot(root));
            if (kind != "missing") Directory.Move(root, root + "-moved");
            Assert.False(Mount.CheckRoot(root));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task StartupStopsWaitingForRootOnDeadlineOrExit()
    {
        using var mount = new Mount();
        var probe = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(30);
        var waiting = mount.WaitForRoot(probe.Task, exited.Task, deadline.Task, limit);
        deadline.SetResult();
        await Assert.ThrowsAsync<TimeoutException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(waiting.IsCompleted);
        Assert.False(probe.Task.IsCompleted);
        Assert.False(await mount.WaitForRoot(probe.Task, Task.CompletedTask, exited.Task, limit));
        probe.SetResult(true);
        await Assert.ThrowsAsync<TimeoutException>(() => mount.WaitForRoot(probe.Task, exited.Task, deadline.Task, limit));
        Assert.True(await mount.WaitForRoot(probe.Task, exited.Task, new TaskCompletionSource().Task, limit));
        string warning = mount.MarkHostKeyMismatch();
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            mount.WaitForRoot(probe.Task, exited.Task, deadline.Task, limit));
        Assert.Equal(warning, failure.Message);
    }

    [Theory]
    [InlineData("authenticate.txt")]
    [InlineData("certificates/report.pdf")]
    [InlineData("host key.txt")]
    [InlineData("knownhosts.bak")]
    [InlineData("knownhosts")]
    [InlineData("연결/401 Unauthorized.txt")]
    [InlineData("notes/connection reset.txt")]
    [InlineData("403 Forbidden.txt")]
    public void FileNamesDoNotRejectMountedSession(string name)
    {
        using var mount = new Mount();
        int version = mount.FailureVersion;
        mount.ReadErrorLine($"ERROR : {name}: Failed to open: file not found");
        Assert.Null(mount.TrustFailure);
        Assert.False(mount.CredentialRejected);
        Assert.False(mount.HostKeyReview);
        Assert.Equal(version, mount.FailureVersion);
        mount.ReadErrorLine($"ERROR : {name}: Failed to open: 401 Unauthorized");
        Assert.True(mount.CredentialRejected);
        Assert.Equal(Mount.CredentialFailure, mount.TrustFailure);
    }

    [Theory]
    [InlineData("sftp: \"Permission denied\" (SSH_FX_PERMISSION_DENIED)")]
    [InlineData("SSH_FX_PERMISSION_DENIED")]
    [InlineData("permission denied")]
    public void OnlyRootPermissionDenialStopsAutomaticChecks(string error)
    {
        using var mount = new Mount();
        int observed = mount.FailureVersion;
        mount.ReadErrorLine($"ERROR : file.txt: Failed to open: {error}");
        Assert.Null(mount.TrustFailure);
        Assert.Equal(observed, mount.FailureVersion);

        var response = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            result = new Dictionary<string, string> { [""] = error }
        });
        Assert.False(mount.CheckRootRefresh(response));
        Assert.Contains("접근이 거부", mount.TrustFailure);
        Assert.False(mount.CredentialRejected);
        Assert.False(mount.HostKeyReview);
        Assert.False(mount.NetworkFailure);
        Assert.False(mount.TryClearFailure(observed));
        Assert.True(mount.TryClearFailure(mount.FailureVersion));
    }

    [Theory]
    [InlineData("KNOWNHOSTS: KEY IS UNKNOWN", "지문")]
    [InlineData("ssh: NO COMMON ALGORITHM FOR HOST KEY", "지문")]
    [InlineData("knownhosts: key is revoked", "지문")]
    [InlineData("Host key verification failed", "지문")]
    [InlineData("x509: CERTIFICATE HAS EXPIRED", "인증서")]
    [InlineData("certificate signed by unknown authority", "인증서")]
    [InlineData("ERROR : file: Failed to open: knownhosts: key mismatch", "등록한 서버 지문")]
    [InlineData("tls: failed to verify certificate", "인증서")]
    [InlineData("403 FORBIDDEN", "접근")]
    [InlineData("failed to read private key file: permission denied", "개인키 파일")]
    [InlineData("401 UNAUTHORIZED", "인증에 실패")]
    [InlineData("SSH: UNABLE TO AUTHENTICATE", "인증에 실패")]
    [InlineData("failed to parse private key file: x509: decryption password incorrect", "인증에 실패")]
    [InlineData("failed to parse private key file: ssh: this private key is passphrase protected", "인증에 실패")]
    public void MountDiagnosticRetainsReason(string line, string reason)
    {
        using var mount = new Mount();
        mount.ReadErrorLine(line);
        Assert.Contains(reason, mount.TrustFailure);
        Assert.Equal(reason.Contains("지문"), mount.HostKeyReview);
        Assert.Equal(reason == "인증에 실패", mount.CredentialRejected);
    }

    [Theory]
    [InlineData("ssh: no common algorithm for host key")]
    [InlineData("knownhosts: key is unknown")]
    public void UnavailableHostKeyRequiresFingerprintReview(string error)
    {
        using var session = new Mount();
        var version = session.FailureVersion;
        session.ReadErrorLine(error);
        Assert.Contains("지문 미확인", session.TrustFailure);
        Assert.Equal("지문 확인", MainWindow.ConnectionAction("처리 실패 · " + session.TrustFailure));
        Assert.DoesNotContain("불일치", session.TrustFailure);
        Assert.False(session.TryClearFailure(version));
        Assert.False(session.NetworkFailure);
    }

    [Theory]
    [InlineData("401 Unauthorized")]
    [InlineData("ssh: unable to authenticate")]
    [InlineData("failed to parse private key file: decryption password incorrect")]
    public async Task RecoveryReadRecognizesRejectedLogin(string error)
    {
        foreach (int offset in new[] { 0, 4094, 8187 })
        {
            using var log = new StringReader(new string('a', offset) + error + new string('b', 8192));
            Assert.Equal(MountPlan.ReadIssue.Credentials, await MountPlan.ReadDiagnostic(log, true));
            Assert.Equal(-1, log.Peek());
        }
    }

    [Theory]
    [InlineData("401 Unauthorized.txt", "file not found", false, "None")]
    [InlineData("401 Unauthorized.txt", "permission denied", true, "None")]
    [InlineData("decryption password incorrect.txt", "permission denied", true, "None")]
    [InlineData("no common algorithm for host key.txt", "401 Unauthorized", true, "Credentials")]
    [InlineData("401 Unauthorized.txt", "knownhosts: key mismatch", true, "KeyMismatch")]
    [InlineData("401 Unauthorized.txt", "knownhosts: key is unknown", true, "KeyUnknown")]
    [InlineData("file.txt", "permission denied\nERROR : ssh: unable to authenticate", true, "Credentials")]
    public async Task ReaderSeparatesFileNameFromFailure(string name, string error, bool sftp, string expected)
    {
        foreach (int pad in new[] { 0, 4085, 8180, 32000 })
        {
            string line = $"ERROR : {new string('a', pad)}{name}: Failed to open: {error}";
            foreach (string end in new[] { "", "\r\n" })
            {
                using var log = new StringReader("NOTICE: checking\n" + line + end);
                Assert.Equal(expected, (await MountPlan.ReadDiagnostic(log, sftp)).ToString());
                Assert.Equal(-1, log.Peek());
            }
        }
    }

    [Fact]
    public async Task LongReadDiagnosticStillDrains()
    {
        using var log = new StringReader(new string('x', 65530) + "knownhosts: key mismatch" +
            new string('x', 150000) + "\nERROR : 401 Unauthorized.txt: Failed to open: missing");
        Assert.Equal(MountPlan.ReadIssue.KeyMismatch, await MountPlan.ReadDiagnostic(log, true));
        Assert.Equal(-1, log.Peek());
    }

    [Theory]
    [InlineData("403 Forbidden")]
    [InlineData("permission denied")]
    [InlineData("knownhosts: key mismatch")]
    [InlineData("i/o timeout")]
    [InlineData("authenticate.txt")]
    public async Task OtherReadFailuresKeepLogin(string error)
    {
        using var log = new StringReader(error);
        Assert.Equal(MountPlan.ReadIssue.None, await MountPlan.ReadDiagnostic(log, false));
    }

    [Theory]
    [InlineData("knownhosts: key mismatch", "KeyMismatch")]
    [InlineData("KNOWNHOSTS: KEY IS UNKNOWN", "KeyUnknown")]
    [InlineData("ssh: no common algorithm for host key", "KeyUnknown")]
    [InlineData("401 Unauthorized\nknownhosts: key mismatch\nknownhosts: key is unknown", "KeyMismatch")]
    [InlineData("knownhosts: key is unknown\nssh: unable to authenticate", "KeyUnknown")]
    [InlineData("host key.txt", "None")]
    public async Task RecoveryReadChecksSftpKey(string error, string expected)
    {
        for (int split = 1; split < error.Length; split++)
        {
            using var log = new StringReader(new string('x', 4096 - split) + error + new string('y', 8192));
            Assert.Equal(expected, (await MountPlan.ReadDiagnostic(log, true)).ToString());
            Assert.Equal(-1, log.Peek());
        }
    }

    [Theory]
    [InlineData("401 Unauthorized")]
    [InlineData("ssh: unable to authenticate")]
    [InlineData("failed to parse private key file: decryption password incorrect")]
    public void RejectedCredentialSurvivesLaterWarningsAndRefresh(string error)
    {
        using var session = new Mount();
        session.ReadErrorLine(error);
        Assert.True(session.CredentialRejected);
        session.ReadErrorLine("403 Forbidden");
        Assert.NotEqual(Mount.CredentialFailure, session.TrustFailure);
        Assert.True(session.CredentialRejected);
        Assert.True(session.TryClearFailure(session.FailureVersion));
        Assert.Null(session.TrustFailure);
        Assert.True(session.CredentialRejected);
        using var other = new Mount();
        other.ReadErrorLine("403 Forbidden");
        Assert.False(other.CredentialRejected);
    }

    [Fact]
    public void RefreshCannotDismissNewOrRepeatedHostKeyWarning()
    {
        using var session = new Mount();
        int initial = session.FailureVersion;
        string warning = session.MarkHostKeyMismatch();
        Assert.False(session.TryClearFailure(initial));
        Assert.Equal(warning, session.TrustFailure);

        int retry = session.FailureVersion;
        Assert.Equal(warning, session.MarkHostKeyMismatch());
        Assert.False(session.TryClearFailure(retry));
        Assert.Equal(warning, session.TrustFailure);

        Assert.False(session.TryClearFailure(session.FailureVersion));
        Assert.False(session.TryClearFailure(retry, hostKeyMatched: true));
        Assert.True(session.TryClearFailure(session.FailureVersion, hostKeyMatched: true));
        Assert.Null(session.TrustFailure);
        Assert.False(session.HostKeyReview);
    }

    [Theory]
    [InlineData("knownhosts: key mismatch")]
    [InlineData("knownhosts: key is unknown")]
    [InlineData("ssh: no common algorithm for host key")]
    public void LaterLoginFailureCannotReplaceHostKeyReview(string line)
    {
        using var session = new Mount();
        session.ReadErrorLine(line);
        var warning = session.TrustFailure;
        Assert.True(session.HostKeyReview);
        int before = session.FailureVersion;
        session.ReadErrorLine("ssh: unable to authenticate");
        Assert.True(session.CredentialRejected);
        Assert.Equal(warning, session.TrustFailure);
        Assert.False(session.TryClearFailure(before, hostKeyMatched: true));
        Assert.False(session.TryClearFailure(session.FailureVersion));
        Assert.True(session.TryClearFailure(session.FailureVersion, hostKeyMatched: true));
        Assert.True(session.CredentialRejected);
    }

    [Theory]
    [InlineData("base64")]
    [InlineData("algorithm")]
    [InlineData("truncated")]
    [InlineData("length")]
    [InlineData("extra")]
    [InlineData("split")]
    public async Task InvalidHostKeyStopsBeforeConnection(string fault)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var p = new Profile { Drive = "X:", Host = "127.0.0.1", Port = 1, Obscured = "unused" };
            string path = ServerIdentity.TrustFile(root.FullName, p);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] blob = [0, 0, 0, 11, .. "ssh-ed25519"u8, 0, 0, 0, 32, .. new byte[32]];
            if (fault == "length") blob[15] = 255;
            if (fault == "truncated") blob = blob[..^1];
            if (fault == "extra") blob = [.. blob, 0];
            string algorithm = fault == "algorithm" ? "ssh-rsa" : "ssh-ed25519";
            string key = fault == "base64" ? "invalid!" : Convert.ToBase64String(blob);
            string separator = fault == "split" ? "\n" : " ";
            string saved = $"{ServerIdentity.Address(p)} {algorithm}{separator}{key}\n";
            File.WriteAllText(path, saved);
            var plan = new MountPlan("unavailable.exe", root.FullName, path);
            var error = await Assert.ThrowsAsync<IOException>(() => plan.Prepare(p, ""));
            Assert.Contains("등록된 서버 지문", error.Message);
            var readError = await Assert.ThrowsAsync<IOException>(() => plan.ReadCommand(p with { Drive = "" }, "", true));
            Assert.Equal(error.Message, readError.Message);
            Assert.Null(await ServerIdentity.CompareSavedKey(root.FullName, p));
            using var mount = new Mount();
            var observed = mount.FailureVersion;
            Assert.Contains("미확인", mount.MarkHostKeyUnavailable());
            Assert.False(mount.TryClearFailure(observed));
            Assert.DoesNotContain("불일치", mount.TrustFailure);
            Assert.Equal(saved, File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("", 22)]
    [InlineData("sftp", 22)]
    [InlineData("WebDAV ", 443)]
    [InlineData("FTP", 21)]
    [InlineData("SFTP", 0)]
    [InlineData("SFTP", 65536)]
    [InlineData("WebDAV", -1)]
    [InlineData("WebDAV", 0)]
    [InlineData("WebDAV", 65536)]
    public async Task InvalidEndpointStopsBeforeCommand(string protocol, int port)
    {
        var p = new Profile { Drive = "X:", Protocol = protocol, Port = port, Host = "nas.example.com",
            User = "test", Auto = true, Https = false };
        var unavailable = new MountPlan("unused.exe", Path.GetTempPath(), "missing.hosts");
        var failure = Assert.Throws<IOException>(() => unavailable.Build(p, ""));
        Assert.Contains(protocol is "SFTP" or "WebDAV" ? "포트" : "프로토콜", failure.Message);
        var prepare = await Assert.ThrowsAsync<IOException>(() => unavailable.Prepare(p, ""));
        Assert.Equal(failure.Message, prepare.Message);
        foreach (bool hash in new[] { true, false })
        {
            var read = await Assert.ThrowsAsync<IOException>(() => unavailable.ReadCommand(p, "", hash));
            Assert.Equal(failure.Message, read.Message);
        }
    }

    [Theory]
    [InlineData("SFTP", 1)]
    [InlineData("SFTP", 65535)]
    [InlineData("WebDAV", 1)]
    [InlineData("WebDAV", 65535)]
    public void EndpointAcceptsValidPortLimits(string protocol, int port)
    {
        var p = new Profile { Protocol = protocol, Port = port, Host = "nas.example.com", Drive = "X:" };
        var command = plan.Build(p, "");
        string prefix = $"RCLONE_CONFIG_DK{p.Id:N}_".ToUpperInvariant();
        Assert.Equal(protocol.ToLowerInvariant(), command.Environment[prefix + "TYPE"]);
        if (protocol == "SFTP") Assert.Equal(port.ToString(), command.Environment[prefix + "PORT"]);
        else Assert.Equal(port, new Uri(command.Environment[prefix + "URL"]!).Port);
        Assert.Contains("--read-only", command.ArgumentList);
    }

    [Fact]
    public void WebDav()
    {
        var p = new Profile
        {
            Drive = "X:",
            Protocol = "WebDAV",
            Host = "example.com",
            Port = 5006,
            Folder = "/한 글/a#b/",
            ReadOnly = false,
            SftpRequests = 2,
            Bandwidth = 12,
            Timeout = 5,
            Transfers = 2,
            Network = false
        };
        var cmd = plan.Build(p, "mask");
        Assert.Contains(cmd.Environment, e => e.Key.EndsWith("_URL") &&
            e.Value == "https://example.com:5006/%ED%95%9C%20%EA%B8%80/a%23b/");
        Assert.DoesNotContain("--network-mode", cmd.ArgumentList);
        Assert.Contains("--read-only", cmd.ArgumentList);
        Assert.DoesNotContain("--sftp-concurrency", cmd.ArgumentList);
        Assert.Contains("12M", cmd.ArgumentList);
        Assert.Contains("5s", cmd.ArgumentList);
        Assert.DoesNotContain("--read-only", plan.Build(p, "mask", false).ArgumentList);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"diskCache":{"outOfSpace":false}}""")]
    [InlineData("""{"diskCache":{"path":"\uDC00","outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""")]
    [InlineData("""{"\uD800":0,"diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""")]
    [InlineData("""{"diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":-1,"uploadsInProgress":0}}""")]
    [InlineData("""{"diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":"0","uploadsInProgress":0}}""")]
    [InlineData("""{"diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":1,"uploadsQueued":0,"uploadsInProgress":0}}""")]
    [InlineData("""{"diskCache":{"outOfSpace":true},"diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""")]
    [InlineData("""{"error":"stats unavailable","diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""")]
    [InlineData("""{"diskCache":{"path":123,"outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""")]
    [InlineData("""{"diskCache":{"path":"  ","outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""")]
    public void UnknownTransferState(string response)
    {
        Assert.Equal("전송 상태 미확인", Mount.ParseTransferStatus(System.Text.Encoding.UTF8.GetBytes(response)));
    }

    [Theory]
    [InlineData(0, 0, 0, "준비")]
    [InlineData(0, 0, 2, "전송 대기")]
    [InlineData(0, 1, 2, "전송 중")]
    [InlineData(1, 1, 2, "전송 실패")]
    public void TransferState(int errors, int active, int queued, string expected)
    {
        var response = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            diskCache = new { outOfSpace = false, erroredFiles = errors, uploadsInProgress = active, uploadsQueued = queued }
        });
        Assert.Equal(expected, Mount.ParseTransferStatus(response));
    }

    [Theory]
    [InlineData("{\"queue\":null}", true)]
    [InlineData("{\"queue\":[]}", true)]
    [InlineData("{\"queue\":[{\"uploading\":true}]}", false)]
    [InlineData("{\"queue\":[{\"uploading\":false}]}", false)]
    [InlineData("{\"queue\":[null]}", false)]
    [InlineData("{\"queue\":{}}", false)]
    [InlineData("{\"queue\":[{}],\"queue\":[]}", false)]
    [InlineData("{}", false)]
    [InlineData("null", false)]
    [InlineData("{", false)]
    [InlineData("""{"\uD800":0,"queue":[]}""", false)]
    [InlineData("""{"error":"queue unavailable","queue":[]}""", false)]
    [InlineData("""{"error":"queue unavailable","queue":null}""", false)]
    public void OnlyExplicitlyEmptyQueuePermitsStop(string response, bool empty)
    {
        Assert.Equal(empty, Mount.QueueIsEmpty(System.Text.Encoding.UTF8.GetBytes(response)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("{\"queue\":{}}")]
    [InlineData("{\"queue\":[null,{}]}")]
    [InlineData("""{"queue":[{"name":"\uD800"}]}""")]
    [InlineData("""{"\uDC00":null,"queue":[]}""")]
    public void MissingQueueKeepsKnownPendingFile(string? response)
    {
        using var mount = new Mount();
        var files = mount.UploadFiles(response == null ? null : System.Text.Encoding.UTF8.GetBytes(response),
            [new("cache", "open.txt", false, "캐시 상태 미확인")]);
        Assert.Equal("캐시 상태 미확인    open.txt", Assert.Single(files));
    }

    [Fact]
    public void BrokenUtf8QueueEntryKeepsUnicodeNeighborsAndPendingCache()
    {
        using var mount = new Mount();
        byte[] reply = """{"queue":[{"name":"한글/저장.txt","uploading":true},{"name":"?"},{"name":"\uD83D\uDCC1.txt","uploading":false,"tries":0}]}"""u8.ToArray();
        reply[Array.IndexOf(reply, (byte)'?')] = 0xff;
        Assert.False(Mount.QueueIsEmpty(reply));
        var files = mount.UploadFiles(reply, [new("cache", "편집.txt", false, "캐시 상태 미확인")]);
        Assert.Equal(new[] { @"업로드 중    한글\저장.txt", "업로드 대기    \U0001F4C1.txt", "캐시 상태 미확인    편집.txt" }, files);
    }

    [Fact]
    public void HoldListsQueuedAndOpenFilesOnceEvenWithMalformedNeighbor()
    {
        using var mount = new Mount();
        var files = mount.UploadFiles("""{"queue":[null,{"name":"\uD800"},{"name":"dir/retry.txt","uploading":false,"tries":2}]}"""u8.ToArray(),
            [new(@"D:\cache\dir\retry.txt", @"dir\retry.txt", true, "미전송"), new("other", "open.txt", false, "캐시 상태 미확인")], @"D:\cache");
        Assert.Equal(new[] { @"재시도 대기    dir\retry.txt", "캐시 상태 미확인    open.txt" }, files);
    }

    [Theory]
    [InlineData(@"\\?\D:\vfs\remote\home", @"dir\file.txt")]
    [InlineData(@"D:\vfs\remote\home\", @"dir\file.txt")]
    [InlineData(@"D:\vfs\remote\hom", @"home\dir\file.txt")]
    [InlineData(null, @"home\dir\file.txt")]
    public void HoldNameUsesOnlyTheMatchingRoot(string? root, string expected)
    {
        var item = new RecoveryItem(@"D:\vfs\remote\home\dir\file.txt", @"home\dir\file.txt", false, "");
        Assert.Equal(expected, Mount.HoldName(item, root));
        Assert.Equal(@"home\dir\file.txt", item.Name);
    }

    [Fact]
    public void QueueDoesNotHideEarlierCachesWithTheSameName()
    {
        using var mount = new Mount();
        var queue = """{"queue":[{"name":"edit.txt","uploading":true}]}"""u8.ToArray();
        var current = new RecoveryItem(@"D:\cache\active\edit.txt", "edit.txt", true, "미전송");
        var failed = """{"error":"queue unavailable","queue":[{"name":"edit.txt","uploading":true}]}"""u8.ToArray();
        Assert.Equal("미전송    edit.txt", Assert.Single(mount.UploadFiles(failed, [current], @"D:\cache\active")));
        var prior = current with { PathOnDisk = @"D:\cache\old\edit.txt" };
        var other = current with { PathOnDisk = @"D:\cache\active2\edit.txt" };
        var files = mount.UploadFiles(queue, [current, prior, other], @"D:\cache\active");
        Assert.Equal(new[] { "업로드 중    edit.txt", "PC 후보 1/2 · 미전송    edit.txt",
            "PC 후보 2/2 · 미전송    edit.txt" }, files);
        Assert.Equal(new[] { "업로드 중    edit.txt", "PC 캐시 · 미전송    edit.txt" },
            mount.UploadFiles(queue, [current]));
        Assert.Equal(2, mount.UploadFiles(null, [prior, other]).Length);
        Assert.Equal(2, mount.UploadFiles(queue, [current with { PathOnDisk = @"D:\cache\active\EDIT.txt" }],
            @"D:\cache\active").Length);
    }

    [Fact]
    public void CacheIdentity()
    {
        var p = new Profile();
        Assert.Equal(plan.CachePath(p), plan.CachePath(p with { Name = "새 이름", Drive = "Q:" }));
        Assert.NotEqual(plan.CachePath(p), plan.CachePath(p with { User = "other" }));
        Assert.NotEqual(plan.CachePath(p), plan.CachePath(p with { Folder = "other" }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task HashReplyRequiresExactPath(string ending)
    {
        string path = "하위 [01]/문서 #1😀.txt";
        string hash = new string('a', 64);
        byte[] data = System.Text.Encoding.UTF8.GetBytes(hash + "  " + path + ending);
        using var stream = new MemoryStream(data);
        Assert.Equal(hash.ToUpperInvariant(), await MountPlan.ReadHashReply(stream, path, default));
        stream.Position = 0;
        Assert.Null(await MountPlan.ReadHashReply(stream, path.Normalize(System.Text.NormalizationForm.FormD), default));
    }

    [Fact]
    public async Task HashReplyRejectsAmbiguousBytes()
    {
        string path = "file\uFFFD";
        byte[] data = System.Text.Encoding.UTF8.GetBytes(new string('0', 64) + "  " + path);
        byte[] invalid = [.. data[..^3], 0xff];
        byte[][] replies = [invalid, [.. data, 10, 10], [.. data, 13], [.. data, 10, .. data],
            [.. data, 0], [], [(byte)'z', .. data[1..]], [.. data[..65], (byte)'*', .. data[66..]]];
        foreach (var reply in replies)
        {
            using var stream = new MemoryStream(reply);
            Assert.Null(await MountPlan.ReadHashReply(stream, path, default));
        }
    }

    [Fact]
    public async Task HashReplyStopsAtExtraByte()
    {
        using var oversized = new MemoryStream(new byte[8192]);
        Assert.Null(await MountPlan.ReadHashReply(oversized, "a", default));
        Assert.InRange(oversized.Position, 1, 64 + 2 + 1 + 2 + 1);
        oversized.Position = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MountPlan.ReadHashReply(oversized, "a", new CancellationToken(true)));
    }

    [Theory]
    [InlineData("../다른 파일.txt", false)]
    [InlineData("폴더/../다른 파일.txt", false)]
    [InlineData("폴더//파일.txt", false)]
    [InlineData("NUL.txt", false)]
    [InlineData("con", false)]
    [InlineData("PrN.tar.gz", false)]
    [InlineData("aux .txt", false)]
    [InlineData("LPT9/a.txt", false)]
    [InlineData("폴더/com1.dat", false)]
    [InlineData("CoM¹.txt", false)]
    [InlineData("lpt²", false)]
    [InlineData("com³.bin", false)]
    [InlineData("자료./파일.txt", false)]
    [InlineData("자료 /파일.txt", false)]
    [InlineData("문서.txt.", false)]
    [InlineData("파일 ", false)]
    [InlineData("LPT10/COM10.txt", true)]
    [InlineData("CONSOLE/NUL값.tar.gz", true)]
    [InlineData("한글 문서/.config", true)]
    [InlineData("COM1번/보고서 1.2.txt", true)]
    public void ComparisonRequiresUnambiguousWindowsNames(string name, bool allowed)
    {
        foreach (var protocol in new[] { "SFTP", "WebDAV" })
        {
            var p = new Profile { Protocol = protocol, Folder = "", Drive = "W:" };
            if (allowed) Assert.Equal(name.Replace('/', '\\'), MountPlan.WorkCopyName(p, "w:/" + name));
            else Assert.Throws<IOException>(() => MountPlan.WorkCopyName(p, "W:/" + name));
            foreach (var root in new[] { plan.WorkRoot(p), Path.Combine(plan.CachePath(p), "vfs", $"dk{p.Id:N}") })
            {
                var item = new RecoveryItem(Path.Combine(root, name), name, true, "");
                Assert.Equal(allowed ? name : null, plan.ComparisonPath(p, item));
            }
        }
    }

    [Theory]
    [InlineData("SFTP")]
    [InlineData("WebDAV")]
    public async Task CancelledWorkCopyDoesNotOpenMissingSource(string protocol)
    {
        var root = Directory.CreateTempSubdirectory("dk-cancel-copy-");
        try
        {
            var trial = plan with { Root = root.FullName };
            var profile = new Profile { Protocol = protocol, Drive = Path.GetPathRoot(root.FullName)![..2] };
            var token = new CancellationToken(true);
            var source = Path.Combine(root.FullName, "사라진 파일.txt");
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                trial.CreateWorkCopy(profile, "", source, token));
            Assert.Equal(token, error.CancellationToken);
            Assert.Empty(root.EnumerateFileSystemInfos());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RecoveryComparisonRequiresMatchingCacheName()
    {
        var p = new Profile { Folder = "home" };
        string remote = $"dk{p.Id:N}";
        string stage = $"stage{Guid.NewGuid():N}";
        string? Compare(string cache, string name) => plan.ComparisonPath(p,
            new RecoveryItem(Path.Combine(plan.CachePath(p), "vfs", cache, name), name, true, ""));
        Assert.Null(Compare(remote, "home/\uD800.txt"));
        Assert.Null(Compare(remote, "home/\uDC00.txt"));
        Assert.Equal("😀.txt", Compare(remote, "home/😀.txt"));
        Assert.Equal("\uFFFD.txt", Compare(remote, "home/\uFFFD.txt"));
        Assert.Equal("a.txt", Compare(remote + "{Ab_12}", "home/a.txt"));
        Assert.Equal("a.txt", Compare(stage, "a.txt"));
        Assert.Equal("a.txt", Compare(stage + "{Ab_12}", "a.txt"));
        Assert.Null(Compare(remote + "other", "home/a.txt"));
        Assert.Null(Compare(remote + "{}", "home/a.txt"));
        Assert.Null(Compare(remote + "{abcd}", "home/a.txt"));
        Assert.Null(Compare(remote + "{" + new string('a', 23) + "}", "home/a.txt"));
        Assert.Null(Compare(remote + "{a.bcd}", "home/a.txt"));
        Assert.Equal("a.txt", Compare(remote + "{ab-123}", "home/a.txt"));
        Assert.Null(Compare("stage-other", "a.txt"));
        Assert.Null(Compare(stage + "other", "a.txt"));
        Assert.Null(Compare(remote, "other/a.txt"));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("changed")]
    [InlineData("extra")]
    [InlineData("empty-directory")]
    [InlineData("renamed")]
    [InlineData("missing")]
    [InlineData("link")]
    [InlineData("parent-link")]
    [InlineData("locked")]
    [InlineData("partial")]
    [InlineData("no-hash")]
    public async Task StageSnapshotRequiresInspectedFiles(string change)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string At(string name) => Path.Combine(root.FullName, name);
            var stage = root.CreateSubdirectory("cache/target/stage");
            var folder = stage.CreateSubdirectory("자료");
            string local = Path.Combine(folder.FullName, "test.txt");
            File.WriteAllText(local, "first");
            var data = root.CreateSubdirectory("cache/target/vfs/stage1/자료");
            var meta = root.CreateSubdirectory("cache/target/vfsMeta/stage1/자료");
            File.WriteAllText(Path.Combine(data.FullName, "test.txt"), "first");
            File.WriteAllText(Path.Combine(meta.FullName, "test.txt"), """{"Size":5,"Dirty":false,"Rs":[{"Pos":0,"Size":5}]}""");
            var inspected = PendingCache.Inspect(At("cache"));
            var item = Assert.Single(inspected);
            Assert.True(item.Complete);
            Assert.NotNull(item.InspectedHash);
            switch (change)
            {
                case "unchanged":
                    var verified = await Mount.StageSnapshot(stage.FullName, inspected);
                    Assert.Equal(item.InspectedHash, verified[item.Name]);
                    return;
                case "changed":
                    var stamp = File.GetLastWriteTimeUtc(local);
                    File.WriteAllText(local, "other");
                    File.SetLastWriteTimeUtc(local, stamp);
                    break;
                case "extra": File.WriteAllText(Path.Combine(folder.FullName, "new.txt"), "first"); break;
                case "empty-directory": folder.CreateSubdirectory("새 폴더"); break;
                case "renamed": File.Move(local, Path.Combine(folder.FullName, "new.txt")); break;
                case "missing": File.Move(local, At("original")); break;
                case "link":
                    File.Move(local, At("original"));
                    File.CreateSymbolicLink(local, At("original"));
                    break;
                case "parent-link":
                    Directory.Move(folder.FullName, At("original"));
                    Directory.CreateSymbolicLink(folder.FullName, At("original"));
                    break;
                case "partial": inspected[0] = item with { Complete = false }; break;
                case "no-hash": inspected[0] = item with { InspectedHash = null }; break;
            }
            using var held = change == "locked" ? File.Open(local, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
            await Assert.ThrowsAsync<UploadHold>(() => Mount.StageSnapshot(stage.FullName, inspected));
            if (change == "changed") Assert.Equal("other", File.ReadAllText(local));
            if (change is "link" or "parent-link") Assert.Equal("first", File.ReadAllText(local));
        }
        finally { root.Delete(true); }
    }

    sealed class OrderedStagingStream(byte[] bytes, StringWriter request, CancellationTokenSource? stop = null) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Assert.Equal("자료.bin" + Environment.NewLine, request.ToString());
            Assert.Throws<ObjectDisposedException>(() => request.Write("extra"));
            stop?.Cancel();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(131073, true)]
    [InlineData(131073, false)]
    public async Task ComparisonSendsRequestBeforePrivateFileScan(int length, bool staged)
    {
        byte[] bytes = new byte[length];
        if (length > 0) bytes[^1] = 1;
        var expected = System.Security.Cryptography.SHA256.HashData(bytes);
        var hash = Convert.ToHexString(expected);
        using var request = new StringWriter();
        using var source = new OrderedStagingStream(bytes, request);
        using var reply = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(hash + "  자료.bin\n"));
        var (digest, remote) = await MountPlan.ReadComparison(request, reply, "자료.bin",
            new RecoveryItem("", "자료.bin", true, ""), staged ? null : expected, staged ? source : null, default);
        Assert.Equal(expected, digest);
        Assert.Equal(hash, remote);
        Assert.Equal(staged ? length : 0L, source.Position);
        Assert.Equal("자료.bin" + Environment.NewLine, request.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedPrivateScanNeverAcceptsServerReply(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        using var request = new StringWriter();
        using var source = new OrderedStagingStream([1], request, cancel ? stop : null);
        var expected = System.Security.Cryptography.SHA256.HashData(new byte[] { 2 });
        using var reply = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Convert.ToHexString(expected) + "  자료.bin\n"));
        var item = new RecoveryItem("", "자료.bin", true, "") { InspectedHash = expected };
        var read = MountPlan.ReadComparison(request, reply, "자료.bin", item, null, source, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        else await Assert.ThrowsAsync<RecoveryChanged>(() => read);
        Assert.Equal(0, reply.Position);
        Assert.Equal("자료.bin" + Environment.NewLine, request.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadWithoutMount(bool hash)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var protocol in new[] { "SFTP", "WebDAV" })
            {
                var p = new Profile { Name = "복구", Host = "nas.example.com", Port = protocol == "SFTP" ? 22 : 443,
                    Protocol = protocol, Folder = "/문서", Secret = "input", Obscured = "mask", Timeout = 5 };
                string file = ServerIdentity.TrustFile(root.FullName, p);
                if (protocol == "SFTP")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    byte[] blob = [0, 0, 0, 11, .. "ssh-ed25519"u8, 0, 0, 0, 32, .. new byte[32]];
                    File.WriteAllText(file, $"{ServerIdentity.Address(p)} ssh-ed25519 {Convert.ToBase64String(blob)}\n");
                }
                string destination = Path.Combine(root.FullName, "new.txt");
                Assert.Equal(destination, MountPlan.CheckServerDestination(p, destination));
                Assert.Throws<IOException>(() => MountPlan.CheckServerDestination(
                    p with { Drive = destination[..2].ToLowerInvariant() }, destination));
                var local = new MountPlan("unused.exe", root.FullName, file);
                var mount = local.Build(p with { Drive = "X:" }, p.Obscured, algorithms: "ssh-ed25519");
                foreach (var drive in new[] { "", root.FullName })
                {
                    var saved = p with { Drive = drive };
                    await Assert.ThrowsAsync<IOException>(() => local.Prepare(saved, p.Secret));
                    var read = await local.ReadCommand(saved, p.Secret, hash);
                    var args = read.ArgumentList;
                    Assert.Equal(hash ? "hashsum" : "cat", args[0]);
                    Assert.Equal(mount.ArgumentList[1], args[hash ? 2 : 1]);
                    Assert.DoesNotContain(drive, args);
                    Assert.DoesNotContain("--rc", args);
                    Assert.DoesNotContain("--cache-dir", args);
                    Assert.DoesNotContain(p.Secret, args);
                    Assert.DoesNotContain(p.Obscured, args);
                    Assert.Equal("5s", args[args.IndexOf("--contimeout") + 1]);
                    Assert.True(read.RedirectStandardInput);
                    Assert.False(read.Environment.ContainsKey("RCLONE_RC_PASS"));
                    foreach (var pair in mount.Environment.Where(x => x.Key.StartsWith("RCLONE_CONFIG_")))
                        Assert.Equal(pair.Value, read.Environment[pair.Key]);
                }
            }
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledReadSkipsCredentialPreparation(bool hash)
    {
        var unused = new MountPlan("unused.exe", Path.GetTempPath(), "missing.hosts");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            unused.ReadCommand(new Profile { Protocol = "SFTP" }, "", hash, new CancellationToken(true)));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task CancelledReadStopsWaitingForChild(bool cancel, bool cancelAfterExit)
    {
        var cmd = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sort.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource<System.Diagnostics.Process>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = MountPlan.RunReadProcess(cmd, stop.Token, async child =>
        {
            await child.StandardInput.WriteLineAsync("sample");
            await child.StandardInput.FlushAsync();
            if (!cancel) child.StandardInput.Close();
            var output = child.StandardOutput.ReadToEndAsync();
            started.SetResult(child);
            string value = (await output).Trim();
            if (cancelAfterExit)
            {
                await child.WaitForExitAsync();
                stop.Cancel();
            }
            return value;
        });
        var child = await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (cancelAfterExit)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(3)));
            return;
        }
        if (!cancel) { Assert.Equal("sample", await read.WaitAsync(TimeSpan.FromSeconds(3))); return; }
        using var observer = System.Diagnostics.Process.GetProcessById(child.Id);
        try
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(observer.HasExited);
        }
        finally
        {
            if (!observer.HasExited) observer.Kill();
            await observer.WaitForExitAsync();
        }
    }

    [Fact]
    public async Task ProcessExitIsNotConnected()
    {
        using var session = new Mount();
        var cmd = plan.Build(new Profile { Drive = "X:" }, "");
        cmd.FileName = Path.Combine(Environment.SystemDirectory, "where.exe");
        cmd.ArgumentList.Clear();
        cmd.ArgumentList.Add("/?");
        await Assert.ThrowsAsync<IOException>(() => session.Start(cmd, "C:"));
        Assert.Equal(Phase.Failed, session.State);
        Assert.False(session.Running);
    }
}
