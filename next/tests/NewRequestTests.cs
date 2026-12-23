using System.Security.Cryptography;
using DKDrive;
using Xunit;

public class NewRequestTests
{
    [Fact]
    public async Task ConcurrentScratchChecksRequireEveryAbsence()
    {
        var pending = new Dictionary<string, TaskCompletionSource<bool>>();
        Task<bool> Exists(string path, CancellationToken token)
        {
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add(path, reply);
            return reply.Task;
        }
        var result = NewFileObservation.CheckPaths("/p", "/target", Exists, default);
        Assert.Equal(5, pending.Count);
        pending["/target"].SetResult(true);
        pending["/p.upload"].SetResult(false);
        pending["/p.b"].SetResult(true);
        pending["/p.a"].SetResult(false);
        Assert.False(result.IsCompleted);
        pending["/p.original"].SetResult(false);
        Assert.False(await result);
        Assert.False(await NewFileObservation.CheckPaths("/p", "/target", (_, _) => Task.FromResult(false), default));
        Assert.True(await NewFileObservation.CheckPaths("/p", "/target", (name, _) => Task.FromResult(name == "/target"), default));
        await Assert.ThrowsAsync<IOException>(() => NewFileObservation.CheckPaths("/p", "/target",
            (name, _) => name == "/p.a" ? throw new IOException() : Task.FromResult(false), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NewFileObservation.CheckPaths("/p", "/target", Exists, new CancellationToken(true)));
    }

    [Fact]
    public async Task ProbeNamesMustBothBeFreeBeforeCreation()
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = NewFileObservation.CheckPaths("/p", null,
            (name, _) => name == "/p.a" ? throw new IOException() : pending.Task, default);
        Assert.False(result.IsCompleted);
        pending.SetResult(false);
        await Assert.ThrowsAsync<IOException>(() => result);
        foreach (var occupied in new[] { "/p.a", "/p.b", "" })
            Assert.Equal(occupied == "", await NewFileObservation.CheckPaths("/p", null,
                (name, _) => Task.FromResult(name == occupied), default));
    }

    [Fact]
    public async Task ParentRecheckIsBoundedAndDrainedAfterListing()
    {
        var sequence = new List<string>();
        Assert.False(SftpCreate.CheckDirectory("/a/b", path => { sequence.Add(path); return true; },
            () => { sequence.Add("list"); return true; },
            paths => { sequence.AddRange(paths); return false; }));
        Assert.Equal(new[] { "/a", "/a/b", "list", "/a", "/a/b" }, sequence);
        Assert.False(SftpCreate.CheckDirectory("/a/b", path => path != "/a",
            () => throw new IOException(), _ => throw new IOException()));

        string[] parents = ["/a", "/a/b", "/a/b/c", "/a/b/c/d", "/a/b/c/d/e"];
        var pending = new Dictionary<string, TaskCompletionSource<bool>>();
        var check = SftpCreate.RecheckParents(parents, (path, _) =>
        {
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add(path, reply);
            return reply.Task;
        }, default);
        Assert.Equal(4, pending.Count);
        foreach (var path in parents.Take(3)) pending[path].SetResult(path != "/a/b");
        Assert.False(check.IsCompleted);
        pending[parents[3]].SetResult(true);
        Assert.False(await check);
        Assert.Equal(4, pending.Count);
        Assert.True(await SftpCreate.RecheckParents(parents, (_, _) => Task.FromResult(true), default));
        var last = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = SftpCreate.RecheckParents(parents,
            (path, _) => path == "/a" ? throw new IOException() : last.Task, default);
        Assert.False(failed.IsCompleted);
        last.SetResult(true);
        await Assert.ThrowsAsync<IOException>(() => failed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SftpCreate.RecheckParents(parents, (_, _) => throw new IOException(), new CancellationToken(true)));
    }

    [Fact]
    public void UploadListingChecksBothNames()
    {
        static SftpCreate.NameState Check(params string[] names) =>
            SftpCreate.InspectNames(names, ".upload", missingLeaf: "file.txt");
        Assert.Equal(SftpCreate.NameState.Exact, Check(".upload", "other"));
        Assert.Equal(SftpCreate.NameState.Missing, Check("other"));
        Assert.Equal(SftpCreate.NameState.Conflict, Check(".upload", ".UPLOAD"));
        foreach (var name in new[] { "file.txt", "FILE.txt", "file.txt. " })
        {
            Assert.Equal(SftpCreate.NameState.Conflict, Check(name, ".upload"));
            Assert.Equal(SftpCreate.NameState.Conflict, Check(".upload", name));
        }
    }

    [Fact]
    public void BatchSeparatesSessionsAndExpiresAtFileLimit()
    {
        using var batch = new NewFileObservation.Batch();
        Assert.NotSame(batch.Writer, batch.Reader);
        Assert.NotSame(batch.Reader, batch.Verifier);
        Assert.NotSame(batch.Writer, batch.Verifier);
        batch.BeginFile();
        var owner = new Profile();
        batch.Writer.Owner = batch.Reader.Owner = batch.Verifier.Owner = owner;
        for (int i = 1; i < 64; i++) batch.BeginFile();
        Assert.Same(owner, batch.Reader.Owner);
        batch.BeginFile();
        Assert.Null(batch.Writer.Owner);
        Assert.Null(batch.Reader.Owner);
        Assert.Null(batch.Verifier.Owner);
        batch.Writer.Owner = owner;
        batch.Reset();
        Assert.Null(batch.Writer.Owner);
    }

    [Fact]
    public void TransferScanKeepsEverySourceAndDestinationConflict()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string source = @"자료\a.txt", destination = @"자료\b.txt";
            const string dirty = """{"Size":1,"Dirty":true,"Rs":[{"Pos":0,"Size":1}]}""";
            void Write(string relative, string text = "a")
            {
                string path = Path.Combine(root.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
            Write("current/stage/자료/a.txt");
            Write("current/vfs/stage1/자료/a.txt");
            Write("current/vfsMeta/stage1/자료/a.txt", dirty.Replace("true", "false"));
            Write("current/vfs/session/자료/B.txt");
            Write("current/vfsMeta/session/자료/B.txt", dirty);
            // Different spellings in the two trees remain separate, unresolved candidates.
            Write("previous/vfs/session/자료/a.txt");
            Write("previous/vfsMeta/session/자료/A.txt", dirty);
            root.CreateSubdirectory("previous/stage/자료/B.txt");
            Write("previous/stage/other/a.txt");
            Write("current/vfs/session/other/b.txt");
            Write("current/vfsMeta/session/other/b.txt", dirty);
            for (int i = 0; i < 256; i++) Write($"current/stage/자료/{i}.txt");

            var all = PendingCache.Inspect(root.FullName);
            var matches = PendingCache.InspectForTransfer(root.FullName, source, destination, default);
            Assert.Equal(5, matches.Count);
            Assert.Equal(2, matches.Count(item => item.Complete));
            Assert.Single(matches, item => item.EmptyFolder);
            var expected = all.Where(item => item.Name.Equals(source, StringComparison.OrdinalIgnoreCase) ||
                item.Name.Equals(destination, StringComparison.OrdinalIgnoreCase));
            foreach (var item in expected)
            {
                var actual = Assert.Single(matches, match => match.PathOnDisk == item.PathOnDisk);
                Assert.Equal(item.InspectedHash, actual.InspectedHash);
                Assert.Equal(item, actual with { InspectedHash = item.InspectedHash });
            }
            Assert.Equal(3, PendingCache.InspectForTransfer(root.FullName, source, source, default).Count);
            Assert.Equal(all.Count, PendingCache.CountPending(root.FullName));
            Assert.Throws<OperationCanceledException>(() =>
                PendingCache.InspectForTransfer(root.FullName, source, destination, new(true)));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewUploadRetainsSelectedVersion(bool baseline)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var home = root.CreateSubdirectory("app").FullName;
            var p = new Profile { Drive = "T:", Host = "localhost", User = "test", ReadOnly = false };
            var plan = new MountPlan("unused.exe", home, ServerIdentity.TrustFile(home, p));
            var pin = new ServerIdentity("ssh-ed25519", Convert.ToBase64String(
                [0, 0, 0, 11, .. "ssh-ed25519"u8, 0, 0, 0, 32, .. RandomNumberGenerator.GetBytes(32)]));
            pin.Save(home, p);
            var store = new NewFileRequest(plan, p);
            const string name = @"폴더\file.txt";
            string destination = baseline ? @"폴더\별도 사본.txt" : name;
            MountTests.WriteStageReceipt(plan, p, name, baseline);
            var item = Assert.Single(PendingCache.ForReview(plan.WriteRoot(p), plan.CachePath(p)));
            Assert.True(SftpCreate.FolderConflicts(plan, p, "폴더", default));
            Assert.True(SftpCreate.FolderConflicts(plan, p, "폴더/FILE.txt/하위", default));
            Assert.False(SftpCreate.FolderConflicts(plan, p, "폴더2", default));
            Assert.Throws<RecoveryChanged>(() => SftpSend.Submit(plan, p with { ReadOnly = true }, "", item, destination, default));
            Assert.Throws<SftpCreate.Rejected>(() => SftpCreate.Create(plan, p with { ReadOnly = true }, "", "dir", true, default));
            Assert.Throws<OperationCanceledException>(() => SftpSend.Submit(plan, p, "", item, destination, new(true)));
            Assert.ThrowsAny<IOException>(() => store.HoldCurrent(item, @"다른\file.txt"));
            Assert.ThrowsAny<IOException>(() => store.HoldCurrent(item, @"폴더\..\file.txt"));
            Assert.ThrowsAny<IOException>(() => store.HoldCurrent(item, "폴더/file.txt"));
            MountTests.WriteStageReceipt(plan, p, @"폴더\busy.txt", false);
            Assert.Throws<SftpCreate.Rejected>(() => store.HoldCurrent(item, @"폴더\BUSY.txt"));
            File.Delete(Path.Combine(plan.CachePath(p), "stage", @"폴더\busy.txt"));
            if (baseline)
            {
                Assert.Throws<SftpCreate.Rejected>(() => store.HoldCurrent(item, @"폴더\FILE.txt"));
                Assert.Throws<RecoveryChanged>(() => store.HoldCurrent(item with { Receipt = new StageReceipt(null) }));
            }
            Assert.Empty(store.Pending());
            var entry = new NewFileRequest.Entry(Guid.NewGuid(), destination, store.Target(destination, "/home"),
                Convert.ToHexString(item.InspectedHash!), pin.Fingerprint) { Source = name };
            string copy;
            using (var source = store.HoldCurrent(item, destination))
            {
                await Assert.ThrowsAnyAsync<IOException>(() =>
                    store.BeginWithSnapshot(entry with { Digest = new string('0', 64) }, source, default));
                Assert.Empty(store.Pending());
                var canceled = entry with { Id = Guid.NewGuid() };
                using (var unsent = await store.BeginWithSnapshot(canceled, source, default))
                {
                    Assert.Throws<RecoveryChanged>(() => store.ArchiveUnsent(entry, unsent));
                    store.ArchiveUnsent(canceled, unsent);
                }
                Assert.Empty(store.Pending());
                using var request = await store.BeginWithSnapshot(entry, source, default);
                await Assert.ThrowsAsync<SftpCreate.Rejected>(() =>
                    store.BeginWithSnapshot(entry with { Id = Guid.NewGuid() }, source, default));
                using var snapshot = store.OpenSnapshot(entry, default);
                copy = snapshot.Name;
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(copy, "changed"));
                using var proof = store.Prepare(entry, new(10, 20, 420));
                Assert.Throws<RecoveryChanged>(() => store.ArchiveUnsent(entry, request));
            }
            File.WriteAllText(item.PathOnDisk, "next");
            var restarted = new NewFileRequest(plan with { }, p with { });
            var row = Assert.Single(restarted.Review((saved, _) =>
            {
                Assert.Equal(entry, saved);
                return SftpCreate.Confirmation.Confirmed;
            }));
            Assert.Equal(destination, row.Name);
            Assert.Equal(SftpCreate.Confirmation.Confirmed, row.Status);
            var output = Path.Combine(root.FullName, "export.txt");
            await restarted.RecoverLocal(row, output);
            Assert.Equal("local", File.ReadAllText(output));
            Assert.Equal("next", File.ReadAllText(item.PathOnDisk));
            File.Delete(item.PathOnDisk);
            Directory.Delete(Path.GetDirectoryName(item.PathOnDisk)!);
            Assert.False(PendingCache.HasPending(plan.WriteRoot(p)));
            Assert.True(SftpCreate.FolderConflicts(plan, p, destination, default));
            Assert.False(SftpCreate.FolderConflicts(plan, p, "다른 폴더", default));
            Assert.Throws<SftpCreate.Rejected>(() => SftpCreate.Create(plan, p, "", "dir", true, default));
            File.WriteAllText(copy, "damaged");
            Assert.Throws<RecoveryChanged>(() => store.OpenSnapshot(entry, default));
            Assert.False(restarted.FinishVerified(row, (_, _) => throw new InvalidOperationException()));
            Assert.Single(restarted.Pending());
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("saved")]
    [InlineData("intent")]
    [InlineData("orphan")]
    [InlineData("broken")]
    [InlineData("locked")]
    [InlineData("wrong-id")]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("pin")]
    [InlineData("server-down")]
    [InlineData("conflict")]
    [InlineData("published")]
    public async Task RestartNeverReplays(string scenario)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var p = new Profile { Drive = "T:", Host = "localhost", User = "test", ReadOnly = false, Folder = "자료" };
            var home = root.CreateSubdirectory("app").FullName;
            var plan = new MountPlan("unused.exe", home, ServerIdentity.TrustFile(home, p));
            var store = new NewFileRequest(plan, p);
            const string name = @"하위\신규.txt";
            MountTests.WriteStageReceipt(plan, p, name, false);
            var item = Assert.Single(PendingCache.ForReview(plan.WriteRoot(p), plan.CachePath(p)));
            var pin = new ServerIdentity("ssh-ed25519", Convert.ToBase64String(
                [0, 0, 0, 11, .. "ssh-ed25519"u8, 0, 0, 0, 32, .. RandomNumberGenerator.GetBytes(32)]));
            pin.Save(home, p);
            var path = store.Target(name, "/home/test");
            Assert.Equal("/home/test/자료/하위/신규.txt", path);
            var entry = new NewFileRequest.Entry(Guid.NewGuid(), name, path,
                Convert.ToHexString(item.InspectedHash!), pin.Fingerprint);
            using (store.HoldCurrent(item)) { }
            Assert.Empty(store.Review((_, _) => throw new InvalidOperationException()));
            if (scenario == "saved")
            {
                Assert.Throws<RecoveryChanged>(() => store.HoldCurrent(item with { PreviousEdit = true }));
                Assert.Throws<RecoveryChanged>(() => store.HoldCurrent(item with { Variant = "후보" }));
                Assert.Throws<RecoveryChanged>(() => new NewFileRequest(plan, p with { Folder = "/" }).HoldCurrent(item));
                MountTests.WriteStageReceipt(plan, p, name, true);
                Assert.Throws<RecoveryChanged>(() => store.HoldCurrent(item));
                return;
            }

            string request;
            using (var held = store.Begin(entry)) request = held.Name;
            Assert.ThrowsAny<IOException>(() => store.Begin(entry with { Id = Guid.NewGuid() }));
            Assert.Single(PendingCache.Inspect(plan.WriteRoot(p)));
            if (scenario != "intent")
            {
                var expected = scenario == "wrong-id" ? entry with { Id = Guid.NewGuid() } : entry;
                using var ready = store.Prepare(expected, new(10, 20, 420));
            }
            if (scenario == "orphan") File.Delete(request);
            if (scenario == "broken") File.WriteAllBytes(request, [1, 2]);
            if (scenario == "missing") File.Delete(item.PathOnDisk);
            if (scenario == "changed") File.WriteAllText(item.PathOnDisk, "other");
            if (scenario == "pin") File.WriteAllText(plan.KnownHosts, "");
            using var locked = scenario == "locked" ? File.Open(request, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
            var afterRestart = new NewFileRequest(plan with { }, p with { });
            int calls = 0;
            var result = Assert.Single(afterRestart.Review((r, a) =>
            {
                calls++;
                Assert.Equal(entry, r);
                Assert.Equal(new NewFileRequest.Permissions(10, 20, 420), a);
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(item.PathOnDisk, "late"));
                Assert.ThrowsAny<IOException>(() => File.Delete(request));
                if (scenario == "server-down") throw new IOException();
                return scenario == "conflict" ? SftpCreate.Confirmation.Changed : SftpCreate.Confirmation.Confirmed;
            }));
            Assert.Equal(scenario is "published" or "conflict" or "server-down" ? 1 : 0, calls);
            Assert.Equal(scenario switch
            {
                "published" => SftpCreate.Confirmation.Confirmed,
                "conflict" => SftpCreate.Confirmation.Changed,
                _ => SftpCreate.Confirmation.Unverified
            }, result.Status);
            if (scenario is not ("broken" or "locked" or "orphan")) Assert.Equal(entry.Id, result.Id);
            var export = Path.Combine(root.FullName, "복구.txt");
            if (scenario is "intent" or "server-down" or "conflict" or "published")
            {
                await Assert.ThrowsAsync<RecoveryChanged>(() => afterRestart.RecoverLocal(
                    result with { Id = Guid.NewGuid() }, export));
                await Assert.ThrowsAsync<IOException>(() => afterRestart.RecoverLocal(
                    result, Path.Combine(home, "internal.txt")));
                await afterRestart.RecoverLocal(result, export);
                Assert.Equal("local", File.ReadAllText(export));
                File.WriteAllText(export, "external");
                await Assert.ThrowsAsync<IOException>(() => afterRestart.RecoverLocal(result, export));
                Assert.Equal("external", File.ReadAllText(export));
            }
            else if (scenario is "changed" or "missing" or "broken" or "orphan" or "locked")
            {
                await Assert.ThrowsAnyAsync<IOException>(() => afterRestart.RecoverLocal(result, export));
                Assert.False(File.Exists(export));
            }
            Assert.Equal(scenario != "orphan", File.Exists(request));
            Assert.Equal(scenario != "missing", File.Exists(item.PathOnDisk));
            if (File.Exists(item.PathOnDisk))
                Assert.Equal(scenario == "changed" ? "other" : "local", File.ReadAllText(item.PathOnDisk));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("stale")]
    [InlineData("cancel")]
    [InlineData("changed")]
    [InlineData("unknown")]
    [InlineData("local")]
    [InlineData("permission")]
    [InlineData("busy")]
    [InlineData("interrupted")]
    [InlineData("overlap")]
    public void FinishRequiresCurrentProof(string scenario)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var p = new Profile { Drive = "T:", Host = "localhost", User = "test", ReadOnly = false, Folder = "/" };
            var plan = new MountPlan("unused.exe", root.FullName, ServerIdentity.TrustFile(root.FullName, p));
            var store = new NewFileRequest(plan, p);
            const string name = "draft.txt";
            MountTests.WriteStageReceipt(plan, p, name, false);
            var item = Assert.Single(PendingCache.ForReview(plan.WriteRoot(p), plan.CachePath(p)));
            var pin = new ServerIdentity("ssh-ed25519", Convert.ToBase64String(
                [0, 0, 0, 11, .. "ssh-ed25519"u8, 0, 0, 0, 32, .. RandomNumberGenerator.GetBytes(32)]));
            pin.Save(root.FullName, p);
            var entry = new NewFileRequest.Entry(Guid.NewGuid(), name, "/draft.txt",
                Convert.ToHexString(item.InspectedHash!), pin.Fingerprint);
            string request, ready;
            using (var held = store.Begin(entry)) request = held.Name;
            using (var held = store.Prepare(entry, new(1, 2, 420))) ready = held.Name;
            var bytes = File.ReadAllBytes(request);
            var proof = File.ReadAllBytes(ready);
            var selected = Assert.Single(store.Pending());
            Assert.False(store.FinishVerified(selected, (_, _) => throw new InvalidOperationException()));
            var confirmed = Assert.Single(store.Review((_, _) => SftpCreate.Confirmation.Confirmed));
            if (scenario == "local") File.WriteAllText(item.PathOnDisk, "other");
            if (scenario == "stale") confirmed = confirmed with { Id = Guid.NewGuid() };
            if (scenario == "permission") File.WriteAllText(plan.KnownHosts, "");
            using var cancel = new CancellationTokenSource();
            int checks = 0;
            SftpCreate.Confirmation Observe(NewFileRequest.Entry current, NewFileRequest.Permissions access)
            {
                checks++;
                Assert.Equal(entry, current);
                if (scenario == "cancel") cancel.Cancel();
                if (scenario == "overlap")
                {
                    Assert.ThrowsAny<IOException>(() => store.Begin(entry with { Id = Guid.NewGuid() }));
                    Assert.ThrowsAny<IOException>(() => File.Delete(item.PathOnDisk));
                }
                return scenario switch
                {
                    "changed" => SftpCreate.Confirmation.Changed,
                    "unknown" => SftpCreate.Confirmation.Unverified,
                    _ => SftpCreate.Confirmation.Confirmed
                };
            }
            if (scenario == "cancel")
                Assert.Throws<OperationCanceledException>(() => store.FinishVerified(confirmed, Observe, cancel.Token));
            else
            {
                using var busy = scenario == "busy" ? File.OpenRead(ready)
                    : scenario == "interrupted" ? File.OpenRead(request) : null;
                Assert.Equal(scenario is "success" or "overlap", store.FinishVerified(confirmed, Observe));
            }
            Assert.Equal(scenario is "stale" or "local" or "permission" ? 0 : 1, checks);
            var restarted = new NewFileRequest(plan, p);
            var archive = Path.Combine(Path.GetDirectoryName(request)!, "completed", entry.Id.ToString("N"));
            if (scenario == "interrupted")
            {
                Assert.False(File.Exists(ready));
                Assert.Equal(entry.Id, Assert.Single(restarted.Pending()).Id);
                Assert.ThrowsAny<IOException>(() => restarted.Begin(entry with { Id = Guid.NewGuid() }));
                Assert.True(restarted.FinishVerified(confirmed, Observe));
                Assert.Equal(2, checks);
            }
            if (scenario is "success" or "overlap" or "interrupted")
            {
                Assert.Empty(restarted.Pending());
                Assert.False(restarted.HasPending());
                Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(archive, Path.GetFileName(request))));
                Assert.Equal(proof, File.ReadAllBytes(Path.Combine(archive, Path.GetFileName(ready))));
                Assert.Equal("local", File.ReadAllText(item.PathOnDisk));
                Assert.Throws<RecoveryChanged>(() => restarted.Begin(entry));
                var next = entry with { Id = Guid.NewGuid() };
                using (restarted.Begin(next)) { }
                using (restarted.Prepare(next, new(1, 2, 420))) { }
                Assert.False(restarted.FinishVerified(confirmed, (_, _) => throw new InvalidOperationException()));
                Assert.Equal(next.Id, Assert.Single(restarted.Pending()).Id);
            }
            else
            {
                Assert.Equal(bytes, File.ReadAllBytes(request));
                Assert.Equal(proof, File.ReadAllBytes(ready));
                Assert.Equal(entry.Id, Assert.Single(restarted.Pending()).Id);
            }
        }
        finally { root.Delete(true); }
    }
}
