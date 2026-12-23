using DKDrive;
using Xunit;

public class Options
{
    static string? MountUrl(System.Diagnostics.ProcessStartInfo cmd)
    {
        // The runner can supply unrelated *_URL variables. Only inspect rclone's mount.
        var key = Assert.Single(cmd.Environment.Keys, name =>
            name.StartsWith("RCLONE_CONFIG_", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith("_URL", StringComparison.OrdinalIgnoreCase));
        Assert.Equal($"RCLONE_CONFIG_{cmd.ArgumentList[1].Split(':')[0].ToUpperInvariant()}_URL", key);
        return cmd.Environment[key];
    }

    sealed class StopAfterFirstBlock(byte[] bytes, CancellationTokenSource stop) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            stop.Cancel();
            return read;
        }
    }

    [Fact]
    public void PreviousDriveReviewStopsBetweenBlocks()
    {
        using var stop = new CancellationTokenSource();
        byte[] bytes = new byte[RecoveryItem.VerificationBufferSize * 3 + 7];
        bytes[^1] = 17;
        using var stream = new StopAfterFirstBlock(bytes, stop);
        var error = Assert.Throws<OperationCanceledException>(() => RecoveryItem.ReviewHash(stream, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(RecoveryItem.VerificationBufferSize, stream.Position);
        using var retry = new CancellationTokenSource();
        using var source = new MemoryStream(bytes);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(bytes), RecoveryItem.ReviewHash(source, retry.Token));
    }

    [Fact]
    public async Task PreviousDriveReviewCanRestartAfterCancellation()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var p = new Profile();
            string Item(string sub) => Path.Combine(Directory.CreateDirectory(
                Path.Combine(plan.CachePath(p), sub, "remote")).FullName, "문서.txt");
            var path = Item("vfs");
            File.WriteAllText(path, "first");
            File.WriteAllText(Item("vfsMeta"), """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""");
            var recovery = new ProfileStore(root.FullName).RecoveryRoot;
            var pending = Assert.Single(plan.PreviousFiles([]));
            string saved = await pending.Preserve(recovery, p.Id);
            var cancelled = new CancellationToken(true);
            Assert.Throws<OperationCanceledException>(() => plan.PreviousFiles([], cancelled));
            Assert.Throws<OperationCanceledException>(() => PendingCache.ForReview(plan.WriteRoot(p), null, cancellation: cancelled));
            Assert.Throws<OperationCanceledException>(() => RecoveryItem.AppendSavedCopies(recovery, [], [], cancelled));
            using var retry = new CancellationTokenSource();
            var again = Assert.Single(plan.PreviousFiles([], retry.Token));
            Assert.Equal(pending.InspectedHash, again.InspectedHash);
            Assert.Equal(saved, await again.FindCopy(recovery, p.Id));
            Assert.Equal("first", File.ReadAllText(path));
            Assert.Equal("first", File.ReadAllText(saved));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RecoveryReadsUseFreshServerDataWithoutChangingTheProfile()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var plan = new MountPlan("unused.exe", root, "");
        foreach (string protocol in new[] { "SFTP", "WebDAV" })
        {
            var saved = new Profile { Protocol = protocol, Drive = "T:", Host = "example.test",
                Port = protocol == "SFTP" ? 22 : 443, Cache = "full", DirTime = 180, ReadOnly = false };
            var view = MountPlan.RecoveryView(saved);
            Assert.Equal(saved with { ReadOnly = true, Cache = "writes", DirTime = 0 }, view);
            Assert.Equal(plan.CachePath(saved), plan.CachePath(view));
            var command = plan.Build(view, "", false);
            string Value(string key) => command.ArgumentList[Mount.OptionIndex(command, key) + 1];
            Assert.Contains("--read-only", command.ArgumentList);
            Assert.Equal("writes", Value("--vfs-cache-mode"));
            Assert.Equal("0s", Value("--dir-cache-time"));
            Assert.StartsWith(Path.Combine(root, "read-cache") + Path.DirectorySeparatorChar, Value("--cache-dir"));
            Assert.Equal("full", saved.Cache);
            Assert.Equal(180, saved.DirTime);
            Assert.False(saved.ReadOnly);
            Assert.Throws<IOException>(() => MountPlan.RecoveryView(saved with { DirTime = -1 }));
        }
    }

    [Fact]
    public void SimilarLabelsKeepExactNamesAndStableNumbers()
    {
        var first = new RecoveryItem("first", "한글.txt", true, "");
        var second = new RecoveryItem("second", first.Name.Normalize(System.Text.NormalizationForm.FormD), true, "");
        var single = new RecoveryItem("single", "다른 파일.txt", true, "");
        List<RecoveryItem> files = [first, second, single];
        List<RecoveryItem> reversed = [second, first];
        RecoveryItem.NumberSimilarNames(files);
        RecoveryItem.NumberSimilarNames(reversed);
        Assert.NotEqual(files[0].DisplayName.Normalize(), files[1].DisplayName.Normalize());
        Assert.Equal(first.Name, files[0].Name);
        Assert.Equal(second.Name, files[1].Name);
        Assert.Equal(files[0], reversed[1]);
        Assert.Equal(files[1], reversed[0]);
        Assert.Equal(single.Name, files[2].DisplayName);
    }

    [Theory]
    [InlineData("SFTP", "일반 NAS", 0, 2, 4, 4, 30, 1)]
    [InlineData("WebDAV", "일반 NAS", 0, 2, 32, 4, 30, 1)]
    [InlineData("SFTP", "개발 작업", 0, 1, 16, 4, 30, 1)]
    [InlineData("WebDAV", "개발 작업", 0, 1, 16, 4, 30, 1)]
    [InlineData("SFTP", "외부망", 0, 5, 16, 2, 60, 4)]
    [InlineData("WebDAV", "외부망", 0, 5, 16, 2, 60, 4)]
    public void Recommendation(string protocol, string usage, int dir, int wait, int buffer, int transfers, int timeout, int hours)
    {
        const string cache = "writes";
        var expected = new Performance(true, cache, 10, hours, wait, dir, buffer, transfers, 0, timeout,
            protocol == "SFTP" ? usage switch { "일반 NAS" => 1, "개발 작업" => 2, _ => 0 } : 0);
        Assert.Equal(expected, Performance.For(protocol, usage));
        Assert.Equal("캐시 용량    10 GiB → 34 GiB", expected.Changes(expected with { SizeGB = 34 }));
    }

    [Theory]
    [InlineData("Ask, Copy")]
    [InlineData("Copy, Copy")]
    [InlineData("Ask, Hold")]
    [InlineData("Hold\nCopy")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("+2")]
    [InlineData("")]
    public void AmbiguousRecoveryPolicyRequiresChoice(string text)
    {
        Assert.Equal(RecoveryPolicy.Ask, ProfileStore.ParsePolicy(text));
    }

    [Fact]
    public void RecoveryPolicyAcceptsSingleSavedNameWithLineEnding()
    {
        foreach (var policy in Enum.GetValues<RecoveryPolicy>())
            Assert.Equal(policy, ProfileStore.ParsePolicy($" {policy}\r\n"));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("profile")]
    [InlineData("path")]
    [InlineData("version")]
    public async Task OccupiedRecoveryDirectoryIsNotAnEmptyArchive(string level)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var id = Guid.NewGuid();
            var root = new ProfileStore(temp.FullName).RecoveryRoot;
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            string source = Path.Combine(temp.FullName, "원본.txt");
            File.WriteAllText(source, "local");
            var item = new RecoveryItem(source, "원본.txt", true, "미전송");
            Assert.Null(await item.FindCopy(root, id));
            Assert.Empty(plan.PreviousFiles([]));
            string saved = await item.Preserve(root, id);
            string version = Path.GetDirectoryName(saved)!;
            string blocked = level switch
            {
                "root" => root,
                "profile" => Path.Combine(root, id.ToString("N")),
                "path" => Path.GetDirectoryName(version)!,
                _ => version
            };
            string originalFolder = Path.Combine(temp.FullName, "archive");
            Directory.Move(blocked, originalFolder);
            File.WriteAllText(blocked, "keep");
            Assert.ThrowsAny<IOException>(() => plan.PreviousFiles([]));
            await Assert.ThrowsAnyAsync<IOException>(() => item.FindCopy(root, id));
            await Assert.ThrowsAnyAsync<IOException>(() => item.Preserve(root, id));
            Assert.Equal("keep", File.ReadAllText(blocked));
            Assert.Equal("local", File.ReadAllText(source));
            var other = new Profile();
            string work = Directory.CreateDirectory(plan.WorkRoot(other)).FullName;
            File.WriteAllText(Path.Combine(work, "편집.txt"), "work");
            string? second = level == "root" ? null : await item.Preserve(root, other.Id);
            bool incomplete = false;
            var partial = plan.PreviousFiles([], archiveUnavailable: () => incomplete = true);
            Assert.True(incomplete);
            Assert.Equal(second == null ? 1 : 2, partial.Count);
            var copy = Assert.Single(partial, x => x.PreviousWorkGroup != null);
            string export = Path.Combine(temp.FullName, "export.txt");
            await copy.CopyTo(export);
            Assert.Equal("work", File.ReadAllText(export));
            if (second != null) Assert.Contains(partial, x => x.PathOnDisk == second);
            File.Move(blocked, Path.Combine(temp.FullName, "kept.txt"));
            Directory.Move(originalFolder, blocked);
            incomplete = false;
            var restored = plan.PreviousFiles([other], archiveUnavailable: () => incomplete = true);
            Assert.False(incomplete);
            Assert.Equal(saved, Assert.Single(restored).PathOnDisk);
            Assert.Equal(saved, await item.FindCopy(root, id));
            Assert.Equal("local", File.ReadAllText(saved));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedDriveSavedCopyWithoutCache(bool sibling)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string At(string name) => Path.Combine(temp.FullName, name);
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            var deleted = new Profile { Drive = "X:" };
            var active = deleted with { Id = Guid.NewGuid() };
            string root = new ProfileStore(temp.FullName).RecoveryRoot;
            string file = At("문서.txt");
            File.WriteAllText(file, "first");
            var source = new RecoveryItem(file, "문서.txt", true, "");
            var saved = await source.Preserve(root, deleted.Id);
            if (sibling)
            {
                File.WriteAllText(saved, "edits");
                saved = await source.Preserve(root, deleted.Id);
            }
            await source.Preserve(root, active.Id);
            File.Move(file, At("moved"));
            var files = plan.PreviousFiles([active]);
            Assert.Equal(sibling ? 2 : 1, files.Count);
            Assert.Equal(files.Count, files.Select(x => x.DisplayName).Distinct().Count());
            var found = Assert.Single(files, x => x.PathOnDisk == saved);
            Assert.Equal(deleted.Id, found.RemovedProfileId);
            Assert.Contains("복구본", found.DisplayName);
            Assert.Null(plan.ComparisonPath(deleted, found));
            await found.CopyTo(At("export"));
            Assert.Equal("first", File.ReadAllText(At("export")));
            File.WriteAllText(saved, "other");
            await Assert.ThrowsAsync<RecoveryChanged>(() => found.CopyTo(At("stale")));
            Assert.False(File.Exists(At("stale")));
            Assert.Equal("other", File.ReadAllText(saved));
            Assert.Empty(plan.PreviousFiles([active, deleted]));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("locked")]
    [InlineData("renamed")]
    [InlineData("sibling")]
    public async Task RemovedCopyRequiresVerifiedDuplicate(string scenario)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            var p = new Profile();
            string Item(string sub) => Path.Combine(Directory.CreateDirectory(
                Path.Combine(plan.CachePath(p), sub, "remote")).FullName, "문서.txt");
            var cache = Item("vfs");
            File.WriteAllText(cache, "first");
            File.WriteAllText(Item("vfsMeta"), """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""");
            var pending = Assert.Single(plan.PreviousFiles([]));
            var root = new ProfileStore(temp.FullName).RecoveryRoot;
            var saved = await pending.Preserve(root, p.Id);
            if (scenario is "edited" or "sibling") File.WriteAllText(saved, "other");
            if (scenario == "renamed")
            {
                File.Move(saved, saved + ".moved");
                saved += ".moved";
            }
            if (scenario == "sibling") Assert.NotEqual(saved, await pending.Preserve(root, p.Id));
            using var held = scenario == "locked" ? File.Open(saved, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
            var items = plan.PreviousFiles([]);
            Assert.Equal(2, items.Count);
            Assert.Contains(items, x => x.PathOnDisk == cache);
            var copy = Assert.Single(items, x => x.PathOnDisk == saved);
            Assert.Equal(p.Id, copy.RemovedProfileId);
            Assert.Null(plan.ComparisonPath(p, copy));
            var output = Path.Combine(temp.FullName, "export.txt");
            if (scenario is "edited" or "sibling")
            {
                await Assert.ThrowsAsync<RecoveryChanged>(() => copy.CopyTo(output));
                Assert.False(File.Exists(output));
                Assert.Equal("other", File.ReadAllText(saved));
            }
            else if (scenario == "locked")
            {
                await Assert.ThrowsAsync<IOException>(() => copy.CopyTo(output));
                Assert.False(File.Exists(output));
                held!.Dispose();
                Assert.Equal(cache, Assert.Single(plan.PreviousFiles([])).PathOnDisk);
            }
            else
            {
                await copy.CopyTo(output);
                Assert.Equal("first", File.ReadAllText(output));
            }
            Assert.Equal("first", File.ReadAllText(cache));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task SavedCopyDoesNotDuplicatePendingOrFollowLinks()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            var p = new Profile();
            string Item(string sub) => Path.Combine(Directory.CreateDirectory(
                Path.Combine(plan.CachePath(p), sub, "remote")).FullName, "문서.txt");
            var path = Item("vfs");
            File.WriteAllText(path, "first");
            File.WriteAllText(Item("vfsMeta"), """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""");
            var pending = Assert.Single(plan.PreviousFiles([]));
            var saved = await pending.Preserve(new ProfileStore(temp.FullName).RecoveryRoot, p.Id);
            Assert.Equal(path, Assert.Single(plan.PreviousFiles([])).PathOnDisk);
            File.WriteAllText(path, "other");
            var old = Assert.Single(plan.PreviousFiles([]), x => x.PathOnDisk == saved);
            File.Move(saved, saved + ".moved");
            File.CreateSymbolicLink(saved, path);
            await Assert.ThrowsAsync<IOException>(() => old.CopyTo(Path.Combine(temp.FullName, "export")));
            Assert.DoesNotContain(plan.PreviousFiles([]), x => x.PathOnDisk == saved);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task LinkedRecoveryFileCannotHideVerifiedSibling()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = new ProfileStore(temp.FullName).RecoveryRoot;
            var id = Guid.NewGuid();
            var source = Path.Combine(temp.FullName, "문서.txt");
            File.WriteAllText(source, "local");
            var item = new RecoveryItem(source, "문서.txt", true, "미전송");
            var first = await item.Preserve(root, id);
            File.WriteAllText(first, "edited");
            var second = await item.Preserve(root, id);
            File.Move(first, first + ".edited");
            // Even identical bytes reached through a link must not count as a verified copy.
            File.CreateSymbolicLink(first, source);
            Assert.Equal(second, await item.FindCopy(root, id));
            Assert.Equal(second, await item.Preserve(root, id));
            File.Move(second, second + ".moved");
            await Assert.ThrowsAnyAsync<IOException>(() => item.FindCopy(root, id));
            await Assert.ThrowsAnyAsync<IOException>(() => item.Preserve(root, id));
            Assert.Equal("local", File.ReadAllText(source));
            Assert.Equal("edited", File.ReadAllText(first + ".edited"));
            Assert.Equal("local", File.ReadAllText(second + ".moved"));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task ConflictPolicyAndRecoveryCopies()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ProfileStore(dir.FullName);
            Assert.Equal(RecoveryPolicy.Ask, store.Policy);
            foreach (var policy in Enum.GetValues<RecoveryPolicy>())
            {
                store.Policy = policy;
                Assert.Equal(policy, new ProfileStore(dir.FullName).Policy);
            }
            var id = Guid.NewGuid();
            var path = Path.Combine(dir.FullName, "sample.txt");
            File.WriteAllText(path, "first");
            var item = new RecoveryItem(path, "sample.txt", true, "미전송");
            Assert.Null(await item.FindCopy(store.RecoveryRoot, id));
            Assert.False(Directory.Exists(store.RecoveryRoot));
            var copy = await item.Preserve(store.RecoveryRoot, id);
            Assert.Equal(copy, await item.FindCopy(store.RecoveryRoot, id));
            Assert.Null(await item.FindCopy(store.RecoveryRoot, Guid.NewGuid()));
            Assert.Equal(copy, await item.Preserve(store.RecoveryRoot, id));
            File.WriteAllText(path, "other");
            Assert.Null(await item.FindCopy(store.RecoveryRoot, id));
            var next = await item.Preserve(store.RecoveryRoot, id);
            Assert.NotEqual(copy, next);
            Assert.Equal("first", File.ReadAllText(copy));
            Assert.Equal("other", File.ReadAllText(next));
            await Assert.ThrowsAsync<IOException>(() => item.CopyTo(copy));
            Assert.Equal("first", File.ReadAllText(copy));
            Assert.Empty(Directory.EnumerateFiles(dir.FullName, "*.partial", SearchOption.AllDirectories));
            File.WriteAllText(next, "stale");
            await Assert.ThrowsAsync<IOException>(() => item.FindCopy(store.RecoveryRoot, id));
            var replacement = await item.Preserve(store.RecoveryRoot, id);
            Assert.NotEqual(next, replacement);
            Assert.Equal("stale", File.ReadAllText(next));
            Assert.Equal("other", File.ReadAllText(replacement));
            Assert.Equal(replacement, await item.FindCopy(store.RecoveryRoot, id));
            Assert.Equal(replacement, await item.Preserve(store.RecoveryRoot, id));
            using (File.Open(next, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(replacement, await item.FindCopy(store.RecoveryRoot, id));
                Assert.Equal(replacement, await item.Preserve(store.RecoveryRoot, id));
            }
            File.Move(next, next + ".edited");
            Assert.Equal(replacement, await item.FindCopy(store.RecoveryRoot, id));
            Assert.Equal(replacement, await item.Preserve(store.RecoveryRoot, id));
            Assert.Equal("other", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedAfterInspectionCannotBeRecoveredFromStaleSelection(bool staged)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string At(string name) => Path.Combine(dir.FullName, name);
            var data = Directory.CreateDirectory(At("cache/target/vfs/stage1"));
            var meta = Directory.CreateDirectory(At("cache/target/vfsMeta/stage1"));
            var source = Path.Combine(data.FullName, "file");
            File.WriteAllText(source, "first");
            File.WriteAllText(Path.Combine(meta.FullName, "file"),
                $$"""{"Size":5,"Dirty":{{(staged ? "false" : "true")}},"Rs":[{"Pos":0,"Size":5}]}""");
            if (staged)
            {
                Directory.CreateDirectory(At("cache/target/stage"));
                File.Copy(source, At("cache/target/stage/file"));
            }
            var item = Assert.Single(PendingCache.Inspect(At("cache")));
            Assert.True(item.Complete);
            var id = Guid.NewGuid();
            var copy = await item.Preserve(At("recovery"), id);
            var stamp = File.GetLastWriteTimeUtc(item.PathOnDisk);
            File.WriteAllText(item.PathOnDisk, "other");
            File.SetLastWriteTimeUtc(item.PathOnDisk, stamp);
            await Assert.ThrowsAsync<RecoveryChanged>(() => item.CopyTo(At("export")));
            await Assert.ThrowsAsync<RecoveryChanged>(() => item.Preserve(At("recovery"), id));
            await Assert.ThrowsAsync<RecoveryChanged>(() => item.FindCopy(At("recovery"), id));
            Assert.False(File.Exists(At("export")));
            Assert.Equal("first", File.ReadAllText(copy));
            Assert.Equal("other", File.ReadAllText(item.PathOnDisk));
            var current = Assert.Single(PendingCache.Inspect(At("cache")));
            Assert.Equal(!staged, current.Complete);
            if (!staged)
            {
                await current.CopyTo(At("export"));
                Assert.Equal("other", File.ReadAllText(At("export")));
            }
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    public async Task VerifiedCopyChecksLastByteAcrossBufferBoundary(int size)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "data.bin");
            string copy = Path.Combine(dir.FullName, "copy.bin");
            var bytes = new byte[size];
            bytes[^1] = 1;
            File.WriteAllBytes(path, bytes);
            var item = new RecoveryItem(path, "data.bin", true, "PC 작업 사본")
                { InspectedHash = System.Security.Cryptography.SHA256.HashData(bytes) };
            await item.CopyTo(copy);
            Assert.Equal(bytes, File.ReadAllBytes(copy));
            bytes[^1] = 2;
            File.WriteAllBytes(path, bytes);
            string other = Path.Combine(dir.FullName, "other.bin");
            await Assert.ThrowsAsync<RecoveryChanged>(() => item.CopyTo(other));
            Assert.False(File.Exists(other));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RecoveryExportCannotAddPendingFiles()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string cache = temp.CreateSubdirectory("cache").FullName;
            string stage = Directory.CreateDirectory(Path.Combine(cache, "stage")).FullName;
            string source = Path.Combine(stage, "original.txt");
            File.WriteAllText(source, "local");
            var item = new RecoveryItem(source, "original.txt", true, "이전 사본") { CacheBase = temp.FullName, ExportExcludedRoot = cache };
            string target = Path.Combine(temp.FullName, "CACHE", "stage", "..", "stage", "copy.txt");
            await Assert.ThrowsAsync<IOException>(() => item.CopyTo(target));
            Assert.Single(Directory.GetFiles(stage));
            string alias = Path.Combine(temp.FullName, "alias");
            Directory.CreateSymbolicLink(alias, stage);
            try
            {
                await Assert.ThrowsAsync<IOException>(() => item.CopyTo(Path.Combine(alias, "copy.txt")));
                Assert.Single(Directory.GetFiles(stage));
            }
            finally { Directory.Delete(alias); }
            string outside = Path.Combine(temp.CreateSubdirectory("cache-export").FullName, "copy.txt");
            await item.CopyTo(outside);
            Assert.Equal("local", File.ReadAllText(outside));
            Assert.Equal("local", File.ReadAllText(source));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task OccupiedExportStopsBeforeOpeningSource()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string existing = Path.Combine(dir.FullName, "saved.txt");
            File.WriteAllText(existing, "keep");
            string folder = dir.CreateSubdirectory("folder").FullName;
            string source = Path.Combine(dir.FullName, "missing.txt");
            var item = new RecoveryItem(source, "missing.txt", true, "미전송");
            // Opening the absent source first would throw FileNotFoundException.
            foreach (var destination in new[] { existing, folder })
                await Assert.ThrowsAsync<IOException>(() => item.CopyTo(destination));
            await Assert.ThrowsAsync<FileNotFoundException>(() => item.CopyTo(Path.Combine(dir.FullName, "new.txt")));
            Assert.Equal("keep", File.ReadAllText(existing));
            Assert.Empty(Directory.GetFileSystemEntries(folder));
            Assert.Empty(dir.GetFiles("*.partial"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ConcurrentExportsKeepOneCompleteFile()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string destination = Path.Combine(dir.FullName, "saved.bin");
            async Task<bool> Export(string path)
            {
                var item = new RecoveryItem(path, Path.GetFileName(path), true, "미전송");
                try { await item.CopyTo(destination); return true; }
                catch (IOException) { return false; }
            }
            var first = Path.Combine(dir.FullName, "one.bin");
            var second = Path.Combine(dir.FullName, "two.bin");
            var bytes = new byte[RecoveryItem.VerificationBufferSize + 1];
            File.WriteAllBytes(first, bytes);
            bytes[^1] = 1;
            File.WriteAllBytes(second, bytes);
            var results = await Task.WhenAll(Export(first), Export(second));
            Assert.NotEqual(results[0], results[1]);
            Assert.Equal(File.ReadAllBytes(results[0] ? first : second), File.ReadAllBytes(destination));
            Assert.Equal(bytes, File.ReadAllBytes(second));
            bytes[^1] = 0;
            Assert.Equal(bytes, File.ReadAllBytes(first));
            Assert.Empty(dir.GetFiles("*.partial"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task CancelledExportKeepsSourceAndDestination()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(dir.FullName, "source");
            string existing = Path.Combine(dir.FullName, "existing");
            string target = Path.Combine(dir.FullName, "target");
            File.WriteAllText(source, "pending");
            File.WriteAllText(existing, "saved");
            var item = new RecoveryItem(source, "source", true, "PC 작업 사본");
            foreach (string path in new[] { existing, target })
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => item.CopyTo(path, new CancellationToken(true)));
            Assert.Equal("pending", File.ReadAllText(source));
            Assert.Equal("saved", File.ReadAllText(existing));
            Assert.False(File.Exists(target));
            Assert.Empty(dir.GetFiles("*.partial"));
            await item.CopyTo(target);
            Assert.Equal("pending", File.ReadAllText(target));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("locked")]
    [InlineData("reading")]
    public async Task CancelledLookupReleasesRecoveryFiles(string state)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string file = Path.Combine(dir.FullName, "source.bin");
            string root = Path.Combine(dir.FullName, "recovery");
            using (var stream = File.Create(file)) stream.SetLength(state == "reading" ? 16 * 1024 * 1024 : 32);
            var item = new RecoveryItem(file, "source.bin", true, "");
            var id = Guid.NewGuid();
            using var cancel = new CancellationTokenSource();
            if (state == "missing")
            {
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => item.FindCopy(root, id, cancel.Token));
                Assert.False(Directory.Exists(root));
                return;
            }
            var copy = await item.Preserve(root, id);
            using (var held = state == "locked" ? File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            {
                if (held != null) cancel.Cancel();
                var lookup = item.FindCopy(root, id, cancel.Token);
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
            }
            using (var original = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var saved = File.Open(copy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Equal(original.Length, saved.Length);
            Assert.Equal(copy, await item.FindCopy(root, id));
            Assert.Single(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ConcurrentRecoveryReusesVerifiedCopy()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = Path.Combine(temp.FullName, "recovery");
            var id = Guid.NewGuid();
            string path = Path.Combine(temp.FullName, "동시.bin");
            File.WriteAllBytes(path, new byte[1024 * 1024]);
            var item = new RecoveryItem(path, "동시.bin", true, "미전송");
            var paths = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => item.Preserve(root, id)));
            var saved = Assert.Single(paths.Distinct());
            Assert.Equal(saved, Assert.Single(Directory.GetFiles(root, "*", SearchOption.AllDirectories)));
            Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(saved));
            await Assert.ThrowsAsync<IOException>(() => item.CopyTo(saved));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task RecoveryKeepsDirectoryAtOriginalDestination()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = Path.Combine(temp.FullName, "recovery");
            var id = Guid.NewGuid();
            string path = Path.Combine(temp.FullName, "사본.txt");
            File.WriteAllText(path, "original");
            var item = new RecoveryItem(path, "사본.txt", true, "미전송");
            var saved = await item.Preserve(root, id);
            File.Move(saved, saved + ".bak");
            Directory.CreateDirectory(saved);
            var userFile = Path.Combine(saved, "user.txt");
            File.WriteAllText(userFile, "keep");
            string sibling = await item.Preserve(root, id);
            Assert.Equal(sibling, await item.FindCopy(root, id));
            Assert.Equal(sibling, await item.Preserve(root, id));
            Assert.Equal("original", File.ReadAllText(sibling));
            Assert.Equal("original", File.ReadAllText(saved + ".bak"));
            Assert.Equal("keep", File.ReadAllText(userFile));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("root")]
    [InlineData("directory")]
    [InlineData("file")]
    [InlineData("source")]
    public async Task RecoveryRejectsRedirectedPathsAfterInspection(string location)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = Path.Combine(temp.FullName, "recovery");
            var id = Guid.NewGuid();
            var cache = temp.CreateSubdirectory("cache/profile");
            var source = Path.Combine(cache.CreateSubdirectory("target/vfs/remote").FullName, "file");
            var meta = Path.Combine(cache.CreateSubdirectory("target/vfsMeta/remote").FullName, "file");
            File.WriteAllText(source, "first");
            File.WriteAllText(meta, """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""");
            var item = Assert.Single(PendingCache.Inspect(cache.FullName));
            var saved = await item.Preserve(root, id);
            var outside = temp.CreateSubdirectory("outside");
            var other = Path.Combine(outside.FullName, "file");
            File.WriteAllText(other, "first");
            if (location is "root" or "directory")
            {
                string folder = location == "root" ? root : Path.GetDirectoryName(saved)!;
                Directory.Move(folder, folder + ".original");
                Directory.CreateSymbolicLink(folder, outside.FullName);
            }
            else
            {
                string file = location == "source" ? source : saved;
                File.Move(file, file + ".original");
                File.CreateSymbolicLink(file, other);
            }
            await Assert.ThrowsAsync<IOException>(() => item.FindCopy(root, id));
            await Assert.ThrowsAsync<IOException>(() => item.Preserve(root, id));
            if (location == "source")
                await Assert.ThrowsAsync<IOException>(() => item.CopyTo(Path.Combine(temp.FullName, "export")));
            Assert.Equal(other, Assert.Single(Directory.GetFileSystemEntries(outside.FullName)));
            Assert.Equal("first", File.ReadAllText(other));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task InterruptedPreservationIsNotListedAsASavedVersion()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            var root = new ProfileStore(temp.FullName).RecoveryRoot;
            var id = Guid.NewGuid();
            string source = Path.Combine(temp.FullName, "원본.partial");
            File.WriteAllText(source, "complete");
            var item = new RecoveryItem(source, Path.GetFileName(source), true, "미전송");
            // Create the full directory tree before watching the next preservation.
            string saved = await item.Preserve(root, id);
            File.Move(saved, Path.Combine(temp.FullName, "first"));
            var created = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName };
            watcher.Created += (_, e) =>
            {
                if (e.FullPath != saved && e.FullPath.EndsWith(".partial", StringComparison.Ordinal))
                    created.TrySetResult(e.FullPath);
            };
            watcher.EnableRaisingEvents = true;
            Assert.Equal(saved, await item.Preserve(root, id));
            string interrupted = await created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            watcher.EnableRaisingEvents = false;
            // Simulate the leftover bytes of an interrupted save at the observed staging path.
            Assert.False(File.Exists(interrupted));
            File.WriteAllText(interrupted, "unfinished");
            Assert.Equal(saved, Assert.Single(plan.PreviousFiles([])).PathOnDisk);
            Assert.Equal(saved, await item.FindCopy(root, id));
            Assert.Equal("complete", File.ReadAllText(saved));
            Assert.Equal("complete", File.ReadAllText(source));
            Assert.Equal("unfinished", File.ReadAllText(interrupted));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task LockedCopyDoesNotBlockOtherPendingFiles()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = Path.Combine(temp.FullName, "recovery");
            var id = Guid.NewGuid();
            RecoveryItem Item(string name)
            {
                string path = Path.Combine(temp.FullName, name);
                File.WriteAllText(path, name);
                return new(path, name, true, "미전송");
            }
            var first = Item("잠금.txt");
            var second = Item("정상.txt");
            var partial = Item("부분.txt") with { Complete = false };
            var saved = await first.Preserve(root, id);
            var interrupted = Path.Combine(Path.GetDirectoryName(saved)!, "unfinished.partial");
            File.WriteAllText(interrupted, "unfinished");
            using (File.Open(saved, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(1, await PendingCache.PreserveCopies([first, partial, second], root, id));
                Assert.Equal(second.Name, File.ReadAllText((await second.FindCopy(root, id))!));
            }
            Assert.Equal(0, await PendingCache.PreserveCopies([first, partial, second], root, id));
            Assert.Equal(saved, await first.FindCopy(root, id));
            Assert.Null(await partial.FindCopy(root, id));
            Assert.Equal("unfinished", File.ReadAllText(interrupted));
            Assert.Equal(3, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
            foreach (var item in new[] { first, second, partial })
                Assert.Equal(item.Name, File.ReadAllText(item.PathOnDisk));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("work")]
    [InlineData("profile")]
    [InlineData("target")]
    [InlineData("folder")]
    [InlineData("file")]
    public async Task WorkCopyRejectsRedirectedPaths(string location)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unavailable.exe", temp.FullName, "");
            var p = new Profile();
            string target = plan.WorkRoot(p);
            var folder = Directory.CreateDirectory(Path.Combine(target, "docs"));
            string path = Path.Combine(folder.FullName, "note.txt");
            File.WriteAllText(path, "local");
            var item = Assert.Single(plan.WorkCopies(p));
            var archived = Assert.Single(plan.PreviousFiles([]));
            string link = location switch
            {
                "work" => Path.Combine(temp.FullName, "work"),
                "profile" => Path.GetDirectoryName(target)!,
                "target" => target,
                "folder" => folder.FullName,
                _ => path
            };
            string outside = Path.Combine(temp.FullName, "outside");
            if (location == "file")
            {
                File.Move(path, outside);
                File.CreateSymbolicLink(path, outside);
            }
            else
            {
                Directory.Move(link, outside);
                Directory.CreateSymbolicLink(link, outside);
            }
            string export = Path.Combine(temp.FullName, "export.txt");
            await Assert.ThrowsAsync<IOException>(() => item.CopyTo(export));
            await Assert.ThrowsAsync<IOException>(() => archived.CopyTo(export));
            Assert.False(File.Exists(export));
            if (location is "file" or "folder") Assert.Empty(plan.WorkCopies(p));
            else
            {
                Assert.Throws<IOException>(() => plan.WorkCopies(p));
                Assert.Throws<IOException>(() => plan.PreviousFiles([]));
            }
            Assert.Equal("local", File.ReadAllText(path));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("//")]
    [InlineData("//팀/자료")]
    [InlineData("/팀/자료//")]
    [InlineData("/팀/<high>/자료")]
    [InlineData("/팀/자료<low>")]
    public void DavFolderMustKeepExactName(string template)
    {
        var folder = template.Replace("<high>", "\uD800").Replace("<low>", "\uDC00");
        var p = new Profile { Drive = "X:", Protocol = "WebDAV", Host = "nas.example.com", Port = 5006, Folder = folder };
        Assert.Null(DavAddress.Parse("https://nas.example.com:5006" + folder));
        Assert.False(DavAddress.ValidFolder(folder));
        Assert.Throws<IOException>(() => MountPlan.ValidateEndpoint(p));
        Assert.Throws<IOException>(() => new MountPlan("unused.exe", Path.GetTempPath(), "").Build(p, ""));
    }

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/팀%20자료/📁", "/팀 자료/📁/")]
    [InlineData("/팀//기록/", "/팀//기록/")]
    [InlineData("/%EF%BF%BD/%252F", "/�/%2F/")]
    public void DavSavedFolderReachesMount(string encoded, string expected)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var address = Assert.IsType<DavAddress>(DavAddress.Parse("https://nas.example.com:5006" + encoded));
            var store = new ProfileStore(root.FullName);
            var p = new Profile { Drive = "X:", Protocol = "WebDAV", Host = address.Host, Port = address.Port,
                Https = address.Https, Folder = address.Folder };
            store.Save([p]);
            var saved = Assert.Single(store.Load());
            Assert.Equal(p, saved);
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var cmd = plan.Build(saved, "");
            var url = MountUrl(cmd);
            Assert.Equal(new DavAddress("nas.example.com", 5006, true, expected), DavAddress.Parse(url!));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("/팀/../자료")]
    [InlineData("/팀/./자료")]
    [InlineData("/팀/%2E%2e/자료")]
    [InlineData("/팀/.%2e/자료")]
    [InlineData("/팀%2F자료")]
    [InlineData("/팀%2f자료")]
    [InlineData("/팀\\자료")]
    [InlineData("/팀\t자료")]
    [InlineData("/팀/%5c자료")]
    [InlineData("/팀/%00자료")]
    [InlineData("/팀/%FF")]
    [InlineData("/팀/%C0%AF")]
    [InlineData("/팀/%ED%A0%80")]
    [InlineData("/팀/%E2%82")]
    [InlineData("/팀/%80")]
    [InlineData("/팀/%F4%90%80%80")]
    [InlineData("/팀/%EF%BC%FF%20a")]
    public void DavUrlCannotChangeFolderBoundaries(string path)
    {
        Assert.Null(DavAddress.Parse("https://nas.example.com:5006" + path));
    }

    [Theory]
    [InlineData("팀/../자료")]
    [InlineData("/팀/./자료/")]
    [InlineData("팀\\자료")]
    [InlineData("팀\n자료")]
    public void DavFolderStopsBeforeConnection(string folder)
    {
        var plan = new MountPlan("unavailable.exe", Path.GetTempPath(), "");
        var p = new Profile { Drive = "X:", Protocol = "WebDAV", Host = "nas.example.com", Port = 5006, Folder = folder };
        Assert.Throws<IOException>(() => plan.Build(p, ""));
    }

    [Theory]
    [InlineData("https://nas.example.com", "/")]
    [InlineData("https://nas.example.com/%25FF/%25C0%25AF/", "/%FF/%C0%AF/")]
    [InlineData("https://nas.example.com/100%/한글%20%F0%9F%93%81", "/100%/한글 📁")]
    [InlineData("https://nas.example.com/%EB%AC%B8%EC%84%9C", "/문서")]
    [InlineData("https://nas.example.com/팀%20자료/%252e%252e/", "/팀 자료/%2e%2e/")]
    [InlineData("https://nas.example.com/팀%20", "/팀 ")]
    [InlineData("https://nas.example.com/a%2Bb/%23%3F%25", "/a+b/#?%")]
    public void DavFolderRoundTrip(string url, string folder)
    {
        var address = Assert.IsType<DavAddress>(DavAddress.Parse(url));
        Assert.Equal(folder, address.Folder);
        var p = new Profile { Drive = "X:", Protocol = "WebDAV", Host = address.Host, Port = address.Port,
            Https = address.Https, Folder = address.Folder };
        var plan = new MountPlan("unavailable.exe", Path.GetTempPath(), "");
        var cmd = plan.Build(p, "");
        var actual = MountUrl(cmd);
        Assert.Equal(folder.TrimEnd('/') + "/", DavAddress.Parse(actual!)?.Folder);
    }

    [Theory]
    [InlineData("SFTP")]
    [InlineData("WebDAV")]
    public async Task DuplicateRecoveryPathsKeepSeparateContents(string protocol)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var p = new Profile { Protocol = protocol };
            string Add(Profile target, string suffix, string text)
            {
                string Item(string folder) => Path.Combine(Directory.CreateDirectory(Path.Combine(
                    plan.CachePath(target), folder, $"dk{p.Id:N}{{{suffix}}}")).FullName, "문서.txt");
                string file = Item("vfs");
                File.WriteAllText(file, text);
                File.WriteAllText(Item("vfsMeta"), """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""");
                return file;
            }
            string second = Add(p, "zzzzz", "local");
            string first = Add(p, "aaaaa", "other");
            string prior = Add(p with { Host = "prior.example.com" }, "aaaaa", "prior");
            var items = PendingCache.ForReview(plan.WriteRoot(p), plan.CachePath(p));
            Assert.Equal(3, items.Count);
            Assert.Equal(first, items[0].PathOnDisk);
            Assert.Equal(second, items[1].PathOnDisk);
            Assert.Equal(prior, items[2].PathOnDisk);
            Assert.Equal("현재 대상  ·  후보 1/2  ·  문서.txt", items[0].DisplayName);
            Assert.Equal("현재 대상  ·  후보 2/2  ·  문서.txt", items[1].DisplayName);
            Assert.Equal("이전 대상 1  ·  문서.txt", items[2].DisplayName);
            Assert.Null(plan.ComparisonPath(p, items[2]));
            foreach (var item in items.Take(2))
            {
                Assert.Equal("문서.txt", plan.ComparisonPath(p, item));
                var copy = await item.Preserve(Path.Combine(root.FullName, "copies"), p.Id);
                Assert.Equal(File.ReadAllText(item.PathOnDisk), File.ReadAllText(copy));
            }
            var deleted = PendingCache.FromRemovedProfiles(root.FullName, []);
            Assert.Equal(3, deleted.Select(x => x.DisplayName).Distinct().Count());
            Assert.Equal(2, deleted.Select(x => x.PendingGroup).Distinct().Count());
            Assert.All(deleted, item => Assert.Null(plan.ComparisonPath(p, item)));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("cacheProfile")]
    [InlineData("cacheTarget")]
    [InlineData("work")]
    [InlineData("workProfile")]
    [InlineData("workTarget")]
    public async Task PreviousReviewKeepsOtherDrivesWhenOneFolderIsBlocked(string level)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            var blocked = new Profile();
            var healthy = new Profile();
            string occupied = level switch
            {
                "cache" => Path.Combine(temp.FullName, "cache"),
                "cacheProfile" => plan.WriteRoot(blocked),
                "cacheTarget" => plan.CachePath(blocked),
                "work" => Path.Combine(temp.FullName, "work"),
                "workProfile" => Path.GetDirectoryName(plan.WorkRoot(blocked))!,
                _ => plan.WorkRoot(blocked)
            };
            Directory.CreateDirectory(Path.GetDirectoryName(occupied)!);
            File.WriteAllText(occupied, "keep");
            string Put(string folder, string name)
            {
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, name);
                File.WriteAllText(path, name);
                return path;
            }
            var expected = new List<string>();
            if (level != "work") expected.Add(Put(plan.WorkRoot(healthy), "작업.txt"));
            string? unverified = null;
            if (level != "cache")
            {
                var cache = plan.CachePath(healthy);
                unverified = Put(Path.Combine(cache, "stage"), "부분.txt");
                expected.Add(unverified);
                var data = Put(Path.Combine(cache, "vfs", "remote"), "저장.txt");
                expected.Add(data);
                long size = new FileInfo(data).Length;
                string meta = Directory.CreateDirectory(Path.Combine(cache, "vfsMeta", "remote")).FullName;
                File.WriteAllText(Path.Combine(meta, "저장.txt"), System.Text.Json.JsonSerializer.Serialize(new
                    { Size = size, Dirty = true, Rs = new[] { new { Pos = 0, Size = size } } }));
            }
            string source = Put(temp.FullName, "원본.txt");
            expected.Add(await new RecoveryItem(source, "원본.txt", true, "").Preserve(
                new ProfileStore(temp.FullName).RecoveryRoot, healthy.Id));

            bool incomplete = false;
            var previous = plan.PreviousFiles([], archiveUnavailable: () => incomplete = true);
            Assert.True(incomplete);
            Assert.Equal(expected.Order(), previous.Select(x => x.PathOnDisk).Order());
            foreach (var item in previous)
            {
                Assert.Equal(healthy.Id, item.RemovedProfileId);
                Assert.Null(plan.ComparisonPath(healthy, item));
                var destination = Path.Combine(temp.FullName, "export-" + Path.GetFileName(item.PathOnDisk));
                if (item.PathOnDisk == unverified)
                {
                    Assert.False(item.Complete);
                    await Assert.ThrowsAsync<IOException>(() => item.CopyTo(destination));
                    Assert.False(File.Exists(destination));
                    continue;
                }
                await item.CopyTo(destination);
                Assert.Equal(Path.GetFileName(item.PathOnDisk), File.ReadAllText(destination));
            }
            Assert.Equal("keep", File.ReadAllText(occupied));
            Assert.ThrowsAny<IOException>(() => plan.ReviewChange(blocked, null));
            if (level.StartsWith("cache", StringComparison.Ordinal))
                Assert.ThrowsAny<IOException>(() => PendingCache.HasPending(plan.WriteRoot(blocked)));
            Assert.Throws<OperationCanceledException>(() =>
                plan.PreviousFiles([], new CancellationToken(true), () => throw new InvalidOperationException()));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("target")]
    [InlineData("stage")]
    [InlineData("vfs")]
    [InlineData("vfsMeta")]
    [InlineData("link")]
    public async Task RemovedProfileKeepsOtherTargets(string fault)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            var profile = new Profile();
            string bad = plan.CachePath(profile);
            string blocked = fault == "target" ? bad : Path.Combine(bad, fault);
            Directory.CreateDirectory(Path.GetDirectoryName(blocked)!);
            if (fault == "link")
            {
                var outside = temp.CreateSubdirectory("outside");
                File.WriteAllText(Path.Combine(outside.FullName, "ignored"), "keep");
                Directory.CreateSymbolicLink(Path.Combine(bad, "stage"), outside.FullName);
            }
            else File.WriteAllText(blocked, "keep");

            var expected = new Dictionary<string, string>();
            foreach (var value in new[] { "first", "later" })
            {
                var target = plan.CachePath(profile with { Folder = "/" + value });
                string Entry(string kind) => Path.Combine(
                    Directory.CreateDirectory(Path.Combine(target, kind, "remote")).FullName, "문서.txt");
                string data = Entry("vfs");
                File.WriteAllText(data, value);
                File.WriteAllText(Entry("vfsMeta"), """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""");
                expected.Add(data, value);
            }

            bool incomplete = false;
            var items = plan.PreviousFiles([], archiveUnavailable: () => incomplete = true);
            Assert.True(incomplete);
            Assert.Equal(2, items.Count);
            Assert.Equal(2, items.Select(i => i.DisplayName).Distinct().Count());
            foreach (var item in items)
            {
                Assert.Equal(profile.Id, item.RemovedProfileId);
                Assert.Null(plan.ComparisonPath(profile, item));
                var value = expected[item.PathOnDisk];
                var export = Path.Combine(temp.FullName, value + ".txt");
                await item.CopyTo(export);
                Assert.Equal(value, File.ReadAllText(export));
            }
            Assert.ThrowsAny<IOException>(() => PendingCache.Inspect(plan.WriteRoot(profile)));
            Assert.ThrowsAny<IOException>(() => PendingCache.ForReview(plan.WriteRoot(profile), plan.CachePath(profile)));
            Assert.ThrowsAny<IOException>(() => plan.ReviewChange(profile, null));
            Assert.Empty(plan.PreviousFiles([profile], archiveUnavailable: () => throw new InvalidOperationException()));
            Assert.Equal("keep", File.ReadAllText(fault == "link"
                ? Path.Combine(temp.FullName, "outside", "ignored") : blocked));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void InvalidWorkDirectoryBlocksRegistrationChange()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unavailable.exe", root.FullName, "");
            var current = new Profile();
            var changed = current with { Folder = "/other" };
            string target = plan.WorkRoot(current);
            string profile = Path.GetDirectoryName(target)!;
            foreach (var path in new[] { Path.GetDirectoryName(profile)!, profile, target })
            {
                Assert.Equal((0, 0), plan.ReviewChange(current, null));
                Assert.Empty(plan.PreviousFiles([]));
                File.WriteAllText(path, "keep");
                Assert.Throws<IOException>(() => plan.ReviewChange(current, null));
                Assert.Throws<IOException>(() => plan.ReviewChange(current, changed));
                Assert.Throws<IOException>(() => plan.PreviousFiles([]));
                Assert.Equal("keep", File.ReadAllText(path));
                File.Move(path, path + ".saved");
                Directory.CreateDirectory(path);
            }
            Assert.Empty(plan.PreviousFiles([]));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ReviewCountsNestedWorkFilesWithoutOpeningThem()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var p = new Profile();
            var folder = Directory.CreateDirectory(Path.Combine(plan.WorkRoot(p), "하위", "문서"));
            string original = Path.Combine(plan.WorkRoot(p), "작업.txt");
            File.WriteAllText(original, "keep");
            File.WriteAllText(Path.Combine(folder.FullName, "작업.txt"), "second");
            File.CreateSymbolicLink(Path.Combine(folder.FullName, "link.txt"), original);
            Directory.CreateSymbolicLink(Path.Combine(plan.WorkRoot(p), "redirect"), folder.FullName);
            using var held = File.Open(original, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(2, plan.WorkCopies(p).Count);
            Assert.Equal((0, 2), plan.ReviewChange(p, null));
            Assert.Equal((0, 2), plan.ReviewChange(p, p with { Folder = "/changed" }));
            Assert.Equal((0, 0), plan.ReviewChange(p, p with { Name = "이름 변경" }));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ReviewBeforeChangingTargetOrRemovingRegistration()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unavailable.exe", root.FullName, "");
            var current = new Profile { Drive = "X:", Host = "nas.example.com", User = "test" };
            var other = current with { Folder = "/other" };
            var copies = Directory.CreateDirectory(plan.WorkRoot(current));
            string local = Path.Combine(copies.FullName, "수정.txt");
            File.WriteAllText(local, "edited");
            string Pending(Profile p)
            {
                var data = Directory.CreateDirectory(Path.Combine(plan.CachePath(p), "vfs", "remote"));
                var path = Path.Combine(data.FullName, "pending");
                File.WriteAllText(path, "unknown");
                return path;
            }
            var first = Pending(current);
            var previous = Pending(current with { Folder = "/older" });
            var pending = PendingCache.ForReview(plan.WriteRoot(current), plan.CachePath(current));
            Assert.Equal(2, pending.Count);
            Assert.Equal(first, pending[0].PathOnDisk);
            Assert.Equal("현재 대상  ·  pending", pending[0].DisplayName);
            Assert.Equal(previous, pending[1].PathOnDisk);
            Assert.Equal("이전 대상 1  ·  pending", pending[1].DisplayName);
            Assert.All(pending, item =>
            {
                Assert.Equal("pending", item.Name);
                Assert.Null(item.RemovedProfileId);
                Assert.Null(item.PreviousWorkGroup);
            });
            var deleted = PendingCache.FromRemovedProfiles(root.FullName, []);
            Assert.Equal(2, deleted.Select(item => item.DisplayName).Distinct().Count());
            Assert.All(deleted, item => Assert.Equal(current.Id, item.RemovedProfileId));
            Assert.Equal((0, 0), plan.ReviewChange(current, current with { Drive = "W:", Name = "새 이름", BufferMB = 16 }));
            foreach (var candidate in new Profile?[] { other, current with { Host = "other.example.com" },
                current with { User = "other" }, current with { Port = 2222 }, current with { Protocol = "WebDAV" }, null })
                Assert.Equal((2, 1), plan.ReviewChange(current, candidate));
            Assert.Equal("edited", File.ReadAllText(local));
            Assert.Equal("unknown", File.ReadAllText(first));
            Assert.Equal("unknown", File.ReadAllText(previous));
            Assert.False(Directory.Exists(plan.WorkRoot(other)));
            Assert.Equal(3, plan.PreviousFiles([]).Count);
            Assert.Single(plan.PreviousFiles([other]));
            File.WriteAllText(Path.Combine(plan.CachePath(current), "stage"), "occupied");
            Assert.Throws<IOException>(() => plan.ReviewChange(current, null));
            Assert.Throws<IOException>(() => plan.ReviewChange(current, other));
            Assert.Equal((0, 0), plan.ReviewChange(current, current with { Name = "이름만" }));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void DavUrl()
    {
        var address = DavAddress.Parse("https://nas.example.com:5006/a%20b/한글%23%25/");
        Assert.Equal(new DavAddress("nas.example.com", 5006, true, "/a b/한글#%/"), address);
        Assert.Null(DavAddress.Parse("https://user@nas.example.com/"));
        Assert.Null(DavAddress.Parse("https://nas.example.com/?token"));
        Assert.Null(DavAddress.Parse("ftp://nas.example.com/"));
        foreach (string authority in new[] { "@nas.example.com", "nas.example.com:", "[fe80::1%255]", "\u00ad.example", "a\u200b.example" })
            Assert.Null(DavAddress.Parse($"https://{authority}/"));
        var plan = new MountPlan("unused.exe", Path.GetTempPath(), "");
        var p = new Profile { Protocol = "WebDAV", Drive = "X:", Port = 5006, Https = true };
        foreach (string host in new[] { "", "nas.example.com/path", "nas.example.com@other.invalid",
            "nas.example.com:9000", "nas.example.com?x", "nas.example.com#x", "fe80::1%5", "\u00ad.example" })
            Assert.Throws<IOException>(() => plan.Build(p with { Host = host }, ""));
        foreach (string host in new[] { "한글.example", "127.0.0.1", "[::1]", "::1" })
        {
            var cmd = plan.Build(p with { Host = host }, "");
            var url = MountUrl(cmd);
            var parsed = Assert.IsType<DavAddress>(DavAddress.Parse(url!));
            Assert.Equal(5006, parsed.Port);
            Assert.Equal(new UriBuilder("https", host).Uri.IdnHost, parsed.Host);
        }
    }

    [Theory]
    [InlineData("""{"Size":5,"Dirty":true,"Dirty":false,"Rs":[{"Pos":0,"Size":5}]}""")]
    [InlineData("""{"Size":5,"Dirty":false,"dirty":true,"Rs":[{"Pos":0,"Size":5}]}""")]
    [InlineData("""{"Size":5,"DIRTY":true,"Dirty":false,"Rs":[{"Pos":0,"Size":5}]}""")]
    [InlineData("""{"Size":5,"sIze":8,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""")]
    [InlineData("""{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}],"rs":[]}""")]
    [InlineData("""{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"pos":1,"Size":5}]}""")]
    [InlineData("""{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5,"SIZE":2}]}""")]
    [InlineData("""{"Size":8,"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""")]
    [InlineData("""{"Size":5,"Dirty":true,"Rs":[],"Rs":[{"Pos":0,"Size":5}]}""")]
    [InlineData("""{"Size":5,"Dirty":true,"Rs":[{"Pos":1,"Pos":0,"Size":5}]}""")]
    [InlineData("""{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":2,"Size":5}]}""")]
    [InlineData("""{"Size":5,"Dirty":false,"Rs":{}}""")]
    [InlineData("""{"Size":5,"Dirty":false,"Rs":[{"Pos":-1,"Size":2}]}""")]
    [InlineData("""{"Size":5,"Dirty":false,"Rs":[{"Pos":1,"Size":-1}]}""")]
    [InlineData("""{"Size":5,"Dirty":false,"Rs":[{"Pos":1,"Size":0}]}""")]
    [InlineData("""{"Size":5,"Dirty":false,"Rs":[{"Pos":0,"Size":3},{"Pos":2,"Size":3}]}""")]
    [InlineData("""{"Size":5,"Dirty":false,"Rs":[{"Pos":4,"Size":2}]}""")]
    [InlineData("""{"Size":8,"Dirty":false,"Rs":[{"Pos":4,"Size":2}]}""")]
    [InlineData("""{"Size":4,"Dirty":false,"Rs":[{"Pos":0,"Size":4}]}""")]
    [InlineData("""{"Size":9223372036854775807,"Dirty":false,"Rs":[{"Pos":2,"Size":9223372036854775807}]}""")]
    public async Task AmbiguousCacheRequiresReview(string metadata)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unavailable.exe", root.FullName, "");
            var profile = new Profile { Drive = "X:", ReadOnly = false, Protocol = "WebDAV" };
            string Item(string folder) => Path.Combine(Directory.CreateDirectory(
                Path.Combine(plan.CachePath(profile), folder, "remote")).FullName, "문서.txt");
            var file = Item("vfs");
            var meta = Item("vfsMeta");
            File.WriteAllText(file, "local");
            File.WriteAllText(meta, metadata);
            Assert.True(PendingCache.HasPending(plan.WriteRoot(profile)));
            Assert.Equal(1, PendingCache.CountPending(plan.WriteRoot(profile)));
            var item = Assert.Single(PendingCache.Inspect(plan.WriteRoot(profile)));
            Assert.False(item.Complete);
            Assert.Equal("캐시 상태 미확인", item.Reason);
            await Assert.ThrowsAsync<PendingCache>(() => plan.Prepare(profile, "", false));
            await Assert.ThrowsAsync<IOException>(() => item.CopyTo(Path.Combine(root.FullName, "export")));
            Assert.Equal("local", File.ReadAllText(file));
            Assert.Equal(metadata, File.ReadAllText(meta));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""[{"Pos":1,"Size":2},{"Pos":4,"Size":1}]""")]
    [InlineData("""[{"Pos":0,"Size":5}]""")]
    public void ValidCleanRangesDoNotPromptForRecovery(string ranges)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var p = new Profile();
            string Item(string folder) => Path.Combine(Directory.CreateDirectory(
                Path.Combine(plan.CachePath(p), folder, "remote")).FullName, "local.txt");
            File.WriteAllText(Item("vfs"), "local");
            File.WriteAllText(Item("vfsMeta"), $$"""{"Size":8,"Dirty":false,"Rs":{{ranges}}}""");
            Assert.Empty(PendingCache.Inspect(plan.WriteRoot(p)));
            Assert.False(PendingCache.HasPending(plan.WriteRoot(p)));
            Assert.Equal(0, PendingCache.CountPending(plan.WriteRoot(p)));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("null", true)]
    [InlineData("[]", true)]
    [InlineData("""[{"Pos":0,"Size":0}]""", true)]
    [InlineData("""[{"Pos":0,"Size":1}]""", false)]
    [InlineData("""[{"Pos":1,"Size":0}]""", false)]
    [InlineData("""[{"Pos":0,"Size":-1}]""", false)]
    [InlineData("[{}]", false)]
    [InlineData("false", false)]
    [InlineData("{}", false)]
    public async Task EmptyCacheRequiresConsistentRanges(string ranges, bool valid)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var p = new Profile { Drive = "X:", Protocol = "WebDAV", ReadOnly = false };
            string Item(string folder) => Path.Combine(Directory.CreateDirectory(
                Path.Combine(plan.CachePath(p), folder, "remote")).FullName, "empty.txt");
            var file = Item("vfs");
            var meta = Item("vfsMeta");
            File.WriteAllBytes(file, []);
            File.WriteAllText(meta, $$"""{"Size":0,"Dirty":true,"Rs":{{ranges}}}""");
            var item = Assert.Single(PendingCache.Inspect(plan.WriteRoot(p)));
            Assert.Equal(1, PendingCache.CountPending(plan.WriteRoot(p)));
            Assert.Equal(valid, item.Complete);
            if (valid) Assert.NotNull(item.InspectedHash);
            await Assert.ThrowsAsync<PendingCache>(() => plan.Prepare(p, "", false));
            string export = Path.Combine(root.FullName, "export");
            if (valid)
            {
                await item.CopyTo(export);
                Assert.Empty(File.ReadAllBytes(export));
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(() => item.CopyTo(export));
                Assert.False(File.Exists(export));
            }
            File.WriteAllText(meta, $$"""{"Size":0,"Dirty":false,"Rs":{{ranges}}}""");
            var clean = PendingCache.Inspect(plan.WriteRoot(p));
            Assert.Equal(clean.Count, PendingCache.CountPending(plan.WriteRoot(p)));
            if (valid) Assert.Empty(clean);
            else Assert.False(Assert.Single(clean).Complete);
            File.WriteAllText(file, "edit");
            Assert.False(Assert.Single(PendingCache.Inspect(plan.WriteRoot(p))).Complete);
            Assert.Equal("edit", File.ReadAllText(file));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("profile")]
    [InlineData("target")]
    [InlineData("vfs")]
    [InlineData("vfsMeta")]
    [InlineData("stage")]
    public async Task InvalidCacheDirectoryStopsPreparation(string location)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unavailable.exe", root.FullName, "");
            var p = new Profile { ReadOnly = false, Protocol = "WebDAV", Host = "nas.example.com", Drive = "X:", Obscured = "test" };
            Assert.Empty(PendingCache.Inspect(plan.WriteRoot(p)));
            var occupied = location switch
            {
                "cache" => Path.Combine(root.FullName, "cache"),
                "profile" => plan.WriteRoot(p),
                "target" => plan.CachePath(p),
                _ => Path.Combine(plan.CachePath(p), location)
            };
            Directory.CreateDirectory(Path.GetDirectoryName(occupied)!);
            File.WriteAllText(occupied, "keep");
            await Assert.ThrowsAsync<IOException>(() => plan.Prepare(p, "", false));
            Assert.Equal("keep", File.ReadAllText(occupied));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("target")]
    [InlineData("stage")]
    [InlineData("nested")]
    [InlineData("file")]
    public async Task LinkedCacheStopsPreparation(string location)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unavailable.exe", root.FullName, "");
            var p = new Profile { ReadOnly = false, Protocol = "WebDAV", Host = "nas.example.com", Drive = "X:", Obscured = "test" };
            var outside = root.CreateSubdirectory("outside");
            var file = Path.Combine(outside.FullName, "user.txt");
            File.WriteAllText(file, "keep");
            string target = plan.CachePath(p);
            string link = location switch
            {
                "target" => target,
                "stage" => Path.Combine(target, "stage"),
                "nested" => Path.Combine(target, "vfs", "remote", "sub"),
                _ => Path.Combine(target, "vfsMeta", "remote", "user.txt")
            };
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            if (location == "file") File.CreateSymbolicLink(link, file);
            else Directory.CreateSymbolicLink(link, outside.FullName);
            Assert.Throws<IOException>(() => PendingCache.Inspect(plan.WriteRoot(p)));
            Assert.Throws<IOException>(() => PendingCache.HasPending(plan.WriteRoot(p)));
            Assert.Throws<IOException>(() => PendingCache.CountPending(plan.WriteRoot(p)));
            await Assert.ThrowsAsync<IOException>(() => plan.Prepare(p, "", false));
            Assert.Equal("keep", File.ReadAllText(file));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("stage1/Folder/report.txt", false, false)]
    [InlineData("stage1/folder/Report.txt", true, false)]
    [InlineData("Stage1/folder/report.txt", false, false)]
    [InlineData("stage1/folder/Report.txt", false, true)]
    public async Task CachePairRequiresExactRelativeName(string variant, bool dirty, bool staged)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var p = new Profile { Drive = "X:", ReadOnly = false };
            string profile = plan.WriteRoot(p);
            string Save(string folder, string relative, string contents)
            {
                var path = Path.Combine(plan.CachePath(p), folder, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, contents);
                return Path.GetFullPath(path);
            }
            const string original = "stage1/folder/report.txt";
            string json = $$"""{"Size":5,"Dirty":{{(dirty ? "true" : "false")}},"Rs":[{"Pos":0,"Size":5}]}""";
            string data = Save("vfs", original, "local");
            string meta = Save("vfsMeta", staged ? original : variant, json);
            string? saved = staged ? Save("stage", variant.Split('/', 2)[1], "local") : null;
            Assert.Equal(staged ? 1 : 2, PendingCache.CountPending(profile));
            var items = PendingCache.ForReview(profile, plan.CachePath(p));
            Assert.Equal(staged ? 1 : 2, items.Count);
            Assert.Contains(items, x => x.PathOnDisk == (saved ?? data));
            if (!staged) Assert.Contains(items, x => x.PathOnDisk == meta);
            foreach (var item in items)
            {
                Assert.False(item.Complete);
                Assert.Null(plan.ComparisonPath(p, item));
                await Assert.ThrowsAsync<IOException>(() => item.CopyTo(Path.Combine(root.FullName, "output")));
            }
            await Assert.ThrowsAsync<PendingCache>(() => plan.Prepare(p, "", false));
            Assert.Equal("local", File.ReadAllText(data));
            Assert.Equal(json, File.ReadAllText(meta));
            if (saved != null) Assert.Equal("local", File.ReadAllText(saved));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true, false, "")]
    [InlineData(false, false, "")]
    [InlineData(true, false, "saved")]
    [InlineData(true, false, "first")]
    [InlineData(true, true, "second")]
    [InlineData(false, true, "second")]
    [InlineData(false, true, "")]
    [InlineData(true, true, "saved")]
    public void StagedCountMatchesFullInspection(bool match, bool multiple, string locked)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string Save(string path, string text)
            {
                var file = Path.Combine(root.FullName, "target", path, "item.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
                return file;
            }
            const string meta = """{"Size":5,"Dirty":false,"Rs":[{"Pos":0,"Size":5}]}""";
            var saved = Save("stage", "local");
            var first = Save("vfs/stage1", match ? "local" : "other");
            Save("vfsMeta/stage1", meta);
            if (multiple)
            {
                Save("vfs/stage2", "local");
                Save("vfsMeta/stage2", meta);
            }
            string? path = locked switch
            {
                "first" => first, "saved" => saved,
                "second" => Path.Combine(root.FullName, "target/vfs/stage2/item.txt"),
                _ => null
            };
            using var held = path == null ? null : File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(PendingCache.HasPending(root.FullName));
            int count = PendingCache.CountPending(root.FullName);
            var items = PendingCache.Inspect(root.FullName);
            Assert.NotEmpty(items);
            Assert.Equal(items.Count, count);
            var item = Assert.Single(items, x => x.PathOnDisk == saved);
            Assert.Equal(locked != "saved" && ((match && locked != "first") || (multiple && locked != "second")), item.Complete);
            Assert.Equal(item.Complete, item.InspectedHash != null);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void UnpairedCacheBlocksAutomaticConnectionWithoutHidingOtherFiles(bool dataOnly, bool metaOnly)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unused.exe", root.FullName, "");
            var p = new Profile();
            var profile = plan.WriteRoot(p);
            var data = Directory.CreateDirectory(Path.Combine(plan.CachePath(p), "vfs", "remote"));
            var meta = Directory.CreateDirectory(Path.Combine(plan.CachePath(p), "vfsMeta", "remote"));
            const string clean = """{"Size":5,"Dirty":false,"Rs":[{"Pos":0,"Size":5}]}""";
            File.WriteAllText(Path.Combine(data.FullName, "정상"), "clean");
            File.WriteAllText(Path.Combine(meta.FullName, "정상"), clean);
            if (dataOnly) File.WriteAllText(Path.Combine(data.FullName, "본문"), "local");
            if (metaOnly) File.WriteAllText(Path.Combine(meta.FullName, "정보"), clean);
            Assert.True(PendingCache.HasPending(profile));
            File.WriteAllText(Path.Combine(data.FullName, "수정"), "dirty");
            File.WriteAllText(Path.Combine(meta.FullName, "수정"), clean.Replace("false", "true"));
            var items = PendingCache.ForReview(profile, plan.CachePath(p));
            Assert.Equal(dataOnly && metaOnly ? 3 : 2, items.Count);
            Assert.Equal(items.Count, PendingCache.CountPending(profile));
            Assert.Equal("수정", Assert.Single(items, item => item.Complete).Name);
            if (dataOnly) Assert.Contains(items, item => item.Name == "본문" && !item.Complete);
            if (metaOnly) Assert.Contains(items, item => item.Name == "정보" && !item.Complete);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void AutomaticHoldDoesNotReplaceFullRecoveryInspection()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string cache = Path.Combine(root.FullName, "cache");
            string FileAt(string target, string tree, string name) =>
                Path.Combine(Directory.CreateDirectory(Path.Combine(cache, target, tree, "remote")).FullName, name);
            Assert.False(PendingCache.HasPending(cache));
            string clean = """{"Size":5,"Dirty":false,"Rs":[{"Pos":0,"Size":5}]}""";
            string dirty = clean.Replace("false", "true");
            File.WriteAllText(FileAt("a", "vfs", "a"), "clean");
            File.WriteAllText(FileAt("a", "vfsMeta", "a"), clean);
            Assert.False(PendingCache.HasPending(cache));
            string data = FileAt("b", "vfs", "b");
            File.WriteAllText(data, "first");
            Assert.True(PendingCache.HasPending(cache));
            File.WriteAllText(FileAt("b", "vfsMeta", "b"), dirty);
            using (File.Open(data, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(PendingCache.HasPending(cache));
                Assert.Equal(1, PendingCache.CountPending(cache));
                Assert.False(Assert.Single(PendingCache.Inspect(cache)).Complete);
            }
            Assert.True(PendingCache.HasPending(cache));
            File.WriteAllText(data, "later");
            File.WriteAllText(FileAt("b", "vfsMeta", "missing"), dirty);
            File.WriteAllText(FileAt("a", "stage", "copy"), "local");
            Assert.Equal(3, PendingCache.CountPending(cache));
            var items = PendingCache.Inspect(cache);
            Assert.Equal(3, items.Count);
            var current = Assert.Single(items, x => x.Complete);
            Assert.Equal(data, current.PathOnDisk);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData("later"u8), current.InspectedHash);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task UnknownOrPartialCacheCannotBeExportedOrReplayed()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var plan = new MountPlan("unavailable.exe", dir.FullName, "");
            var p = new Profile { Drive = "X:", ReadOnly = false };
            var data = Directory.CreateDirectory(Path.Combine(plan.CachePath(p), "vfs", "test"));
            var meta = Directory.CreateDirectory(Path.Combine(plan.CachePath(p), "vfsMeta", "test"));
            File.WriteAllText(Path.Combine(data.FullName, "missing"), "local");
            File.WriteAllText(Path.Combine(meta.FullName, "broken"), "{");
            File.WriteAllText(Path.Combine(data.FullName, "partial"), "local");
            File.WriteAllText(Path.Combine(meta.FullName, "partial"), """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":3}]}""");
            var found = await Assert.ThrowsAsync<PendingCache>(() => plan.Prepare(p, "", false));
            Assert.Equal(3, found.Items.Count);
            Assert.All(found.Items, item => Assert.False(item.Complete));
            await Assert.ThrowsAsync<IOException>(() => found.Items[0].CopyTo(Path.Combine(dir.FullName, "copy")));
        }
        finally { dir.Delete(true); }
    }
}
