using System.Security.Cryptography;
using System.Text.Json;

namespace DKDrive;

// Separate from StageReceipt. Only an explicit new-file submission starts a request.
// Never infer a request from an absent baseline, or enqueue a request during review.
internal sealed class NewFileRequest(MountPlan plan, Profile profile)
{
    internal sealed record Permissions(int Owner, int Group, int Mode);
    internal sealed record Entry(Guid Id, string Name, string Target, string Digest, string Fingerprint)
    {
        // Older requests refer to the live stage. New requests pin an independent copy by ID.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Source { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public SftpEditBase? Original { get; init; }
    }
    internal sealed record Result(string? Name, Guid? Id, SftpCreate.Confirmation Status)
    {
        public bool Replacement { get; init; }
    }
    sealed record Prepared(Entry Request, Permissions Access);

    readonly string state = plan.CachePath(profile);
    string Folder => Path.Combine(state, "requests");
    string Slot(string name) => Convert.ToHexString(StageReceipt.Binding(profile.Id,
        Path.GetFileName(state), name.ToUpperInvariant()));

    internal string Target(string name, string workingDirectory)
    {
        var relative = SftpCreate.RelativePath(profile, name);
        var home = profile.Folder.StartsWith('/') ? "/" : workingDirectory;
        if (!home.StartsWith('/') || !SftpCreate.ValidFolder(home)) throw new RecoveryChanged();
        var parent = string.Join('/', profile.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries));
        return home.TrimEnd('/') + "/" + (parent.Length == 0 ? "" : parent + "/") + relative;
    }

    internal ServerIdentity Pin() =>
        ServerIdentity.ParseSaved(File.ReadAllText(plan.KnownHosts), profile) ?? throw new RecoveryChanged();

    byte[] Purpose(string file) => StageReceipt.Binding(profile.Id, Path.GetFileName(state), "request-v1\0" + file);

    FileStream Write<T>(string file, T value)
    {
        var path = Path.Combine(Folder, file);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        Directory.CreateDirectory(Folder);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        byte[] data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value), Purpose(file),
            DataProtectionScope.CurrentUser);
        if (data.Length > 65536) throw new RecoveryChanged();
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(data);
            output.Flush(true);
        }
        var held = Open(file);
        try
        {
            if (held.Length != data.Length || !SHA256.HashData(held).SequenceEqual(SHA256.HashData(data)))
                throw new RecoveryChanged();
            return held;
        }
        catch { held.Dispose(); throw; }
    }

    FileStream Open(string file)
    {
        var path = Path.Combine(Folder, file);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        return File.OpenRead(path);
    }

    T Read<T>(FileStream input) where T : class
    {
        if (input.Length is < 1 or > 65536) throw new RecoveryChanged();
        byte[] data = new byte[input.Length];
        input.ReadExactly(data);
        var bytes = ProtectedData.Unprotect(data, Purpose(Path.GetFileName(input.Name)), DataProtectionScope.CurrentUser);
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new RecoveryChanged();
    }

    // Re-read the protected receipt even when the caller still has a previously verified row.
    internal FileStream HoldCurrent(RecoveryItem item, string? destination = null, CancellationToken token = default,
        bool replace = false)
    {
        token.ThrowIfCancellationRequested();
        if (profile.ReadOnly || profile.Id == Guid.Empty || !item.Complete || item.PreviousEdit ||
            item.RemovedProfileId != null || item.EmptyFolder || item.Variant != null ||
            item.Receipt == null || item.InspectedHash is not { Length: 32 } ||
            item.PathOnDisk != Path.Combine(state, "stage", item.Name) ||
            item.CacheBase != Path.GetDirectoryName(plan.WriteRoot(profile))) throw new RecoveryChanged();
        _ = SftpCreate.RelativePath(profile, item.Name);
        destination ??= item.Name;
        _ = SftpCreate.RelativePath(profile, destination);
        if (replace && (destination != item.Name || item.Receipt.EditBase is not { } original ||
            original.Digest != item.Receipt.Baseline || original.Digest == Convert.ToHexString(item.InspectedHash)))
            throw new SftpCreate.Rejected("교체할 변경 내용이나 편집 시작 기록이 없습니다. 새 이름으로 저장하세요.");
        if (destination.Contains('/') || Path.GetDirectoryName(destination) != Path.GetDirectoryName(item.Name) ||
            (!replace && item.Receipt.Baseline != null && destination.Equals(item.Name, StringComparison.OrdinalIgnoreCase)))
            throw new SftpCreate.Rejected("같은 폴더에서 원본과 구분되는 새 파일 이름을 선택하세요.");
        RecoveryItem.CheckWorkPath(plan.Root, item.PathOnDisk);
        var held = File.OpenRead(item.PathOnDisk);
        try
        {
            // Only hash the selected edit. Other staged files may be large or locked.
            var root = plan.WriteRoot(profile);
            var staged = PendingCache.InspectForTransfer(root, item.Name, destination, token).Where(x =>
                x.PathOnDisk.StartsWith(state + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            var matches = staged.Where(x => string.Equals(x.Name, item.Name, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (matches.Length != 1 || matches[0].PathOnDisk != item.PathOnDisk) throw new RecoveryChanged();
            if (staged.Any(x => x.PathOnDisk != item.PathOnDisk &&
                string.Equals(x.Name, destination, StringComparison.OrdinalIgnoreCase)))
                throw new SftpCreate.Rejected("같은 이름의 다른 PC 저장본이 있습니다. 새 이름을 선택하세요.");
            var current = StageReceipt.Review(matches[0], root, token).Last();
            if (current is not { Complete: true, Variant: null, InspectedHash: not null } ||
                current.Receipt != item.Receipt ||
                !current.InspectedHash.SequenceEqual(item.InspectedHash)) throw new RecoveryChanged();
            return held;
        }
        catch { held.Dispose(); throw; }
    }

    string LocalPath(Entry entry)
    {
        _ = SftpCreate.RelativePath(profile, entry.Name);
        if (entry.Source == null) return Path.Combine(state, "stage", entry.Name);
        _ = SftpCreate.RelativePath(profile, entry.Source);
        if (entry.Id == Guid.Empty || Path.GetDirectoryName(entry.Source) != Path.GetDirectoryName(entry.Name))
            throw new RecoveryChanged();
        return Path.Combine(Folder, "copies", entry.Id.ToString("N"));
    }

    internal async Task<FileStream> BeginWithSnapshot(Entry entry, FileStream source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (entry.Source == null || source.Name != Path.Combine(state, "stage", entry.Source))
            throw new RecoveryChanged();
        var path = LocalPath(entry);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Serialize the local copy without reserving a persistent request on disk-full or cancellation.
        var slot = Slot(entry.Name);
        var guard = Path.Combine(Folder, "copies", slot + ".lock");
        RecoveryItem.CheckWorkPath(plan.Root, guard);
        using var lease = new FileStream(guard, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
            FileOptions.DeleteOnClose);
        foreach (var suffix in new[] { ".request", ".ready" })
        {
            try { using var occupied = Open(slot + suffix); }
            catch (FileNotFoundException) { continue; }
            throw new SftpCreate.Rejected("같은 이름의 전송 요청이 있습니다. ‘전송 상태’에서 먼저 확인하세요.");
        }
        await RecoveryItem.WriteVerified(source, Convert.FromHexString(entry.Digest), path, plan.Root, token);
        return Begin(entry);
    }

    internal FileStream OpenSnapshot(Entry entry, CancellationToken token)
    {
        if (entry.Source == null) throw new RecoveryChanged();
        var path = LocalPath(entry);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        var held = File.OpenRead(path);
        try
        {
            if (Convert.ToHexString(RecoveryItem.ReviewHash(held, token)) != entry.Digest)
                throw new RecoveryChanged();
            held.Position = 0;
            return held;
        }
        catch { held.Dispose(); throw; }
    }

    internal FileStream Begin(Entry entry)
    {
        var slot = Slot(entry.Name);
        RecoveryItem.CheckWorkPath(plan.Root, Completed(entry.Id));
        if (entry.Id == Guid.Empty || Directory.Exists(Completed(entry.Id))) throw new RecoveryChanged();
        // An orphaned proof is also evidence of a previous operation.
        try { using var existing = Open(slot + ".ready"); throw new RecoveryChanged(); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        return Write(slot + ".request", entry);
    }

    internal FileStream Prepare(Entry entry, Permissions access) =>
        Write(Slot(entry.Name) + ".ready", new Prepared(entry, access));

    // Only the live submitter can attest that no content or target rename was attempted.
    // Never infer that fact on restart from the absence of a proof.
    internal void ArchiveUnsent(Entry entry, FileStream request)
    {
        string slot = Slot(entry.Name);
        string path = Path.Combine(Folder, slot + ".request");
        if (request.Name != path) throw new RecoveryChanged();
        request.Position = 0;
        if (Read<Entry>(request) != entry) throw new RecoveryChanged();
        try { using var proof = Open(slot + ".ready"); throw new RecoveryChanged(); }
        catch (FileNotFoundException) { }
        var archive = Path.Combine(Folder, "unsent", entry.Id.ToString("N") + ".request");
        RecoveryItem.CheckWorkPath(plan.Root, archive);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        RecoveryItem.CheckWorkPath(plan.Root, archive);
        request.Dispose();
        File.Move(path, archive, overwrite: false);
    }

    // The user selects an existing request, never a caller-supplied source path.
    // A missing preparation record does not prevent saving the exact local bytes.
    internal async Task RecoverLocal(Result selected, string destination, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (selected.Name == null || selected.Id == null) throw new RecoveryChanged();
        using var held = Open(Slot(selected.Name) + ".request");
        var entry = Read<Entry>(held);
        if (entry.Id == Guid.Empty || entry.Id != selected.Id || entry.Name != selected.Name)
            throw new RecoveryChanged();
        var path = LocalPath(entry);
        var item = new RecoveryItem(path, entry.Name, true, "전송 요청의 PC 사본")
        {
            CacheBase = plan.Root, InspectedHash = Convert.FromHexString(entry.Digest)
        };
        await plan.ExportLocalCopy(item, plan.CheckExportDestination(profile, destination), cancellation);
    }

    internal Result InspectEntry(Entry entry, Func<Entry, Permissions, SftpCreate.Confirmation> observe) =>
        Inspect(Slot(entry.Name), (current, access) => current == entry
            ? observe(current, access) : SftpCreate.Confirmation.Unverified);

    // Discover from the request directory even when the PC file is gone. Never replay,
    // rename, remove or mark a PC edit complete as a side effect of this query.
    IEnumerable<string> Slots()
    {
        RecoveryItem.CheckWorkPath(plan.Root, Folder);
        string[] files;
        try { files = Directory.GetFiles(Folder); }
        catch (DirectoryNotFoundException) { yield break; }
        foreach (var slot in files.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return slot!;
    }

    internal bool HasPending() => profile.Protocol == "SFTP" && Slots().Any();

    // No server or stage reads while opening the dialog.
    internal List<Result> Pending() => Slots().Select(slot => Inspect(slot, null)).ToList();

    internal IEnumerable<Result> Review(Func<Entry, Permissions, SftpCreate.Confirmation> observe) =>
        Slots().Select(slot => Inspect(slot, observe));

    internal Result Query(Result selected, string secret, CancellationToken token,
        NewFileObservation.Session? session = null)
    {
        token.ThrowIfCancellationRequested();
        if (selected.Name == null || selected.Id == null) return selected with { Status = SftpCreate.Confirmation.Unverified };
        return Inspect(Slot(selected.Name), (entry, access) =>
            NewFileObservation.Query(plan, profile, secret, entry, access, token, session: session), selected, token);
    }

    internal bool Finish(Result selected, string secret, CancellationToken token,
        NewFileObservation.Session? session = null) =>
        FinishVerified(selected, (entry, access) =>
            NewFileObservation.Query(plan, profile, secret, entry, access, token, session: session), token);

    internal Result Restore(Result selected, string secret, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (profile.ReadOnly || selected is not { Replacement: true, Name: not null, Id: not null,
            Status: SftpCreate.Confirmation.RestoreAvailable }) throw new RecoveryChanged();
        return Inspect(Slot(selected.Name), (entry, access) =>
            NewFileObservation.Query(plan, profile, secret, entry, access, token, restore: true), selected, token);
    }

    internal void ExportChangedBackup(Result selected, string secret, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (selected is not { Replacement: true, Name: not null, Id: not null,
            Status: SftpCreate.Confirmation.BackupChanged }) throw new RecoveryChanged();
        destination = plan.CheckExportDestination(profile, destination);
        bool saved = false;
        Inspect(Slot(selected.Name), (entry, access) =>
        {
            saved = SftpReplacement.Export(plan, profile, secret, entry, destination, token);
            return SftpCreate.Confirmation.Unverified;
        }, selected, token);
        if (!saved) throw new RecoveryChanged();
    }

    internal bool FinishVerified(Result selected, Func<Entry, Permissions, SftpCreate.Confirmation> observe,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return selected is { Name: not null, Id: not null } &&
            (selected.Status == SftpCreate.Confirmation.Confirmed ||
             selected.Replacement && selected.Status == SftpCreate.Confirmation.OriginalPresent) &&
            Inspect(Slot(selected.Name), observe, selected, token, finish: true).Status == selected.Status;
    }

    string Completed(Guid id) => Path.Combine(Folder, "completed", id.ToString("N"));

    // A verified publication is the only point at which the next editing session
    // may use the uploaded version as its baseline. Never rebase a later PC save.
    void AdvanceBaseline(Entry entry, CancellationToken token)
    {
        if (entry.Original is not { } original) return;
        var binding = StageReceipt.Binding(profile.Id, Path.GetFileName(state), entry.Name);
        var receipt = Path.Combine(state, "receipts", Convert.ToHexString(binding));
        var stage = Path.Combine(state, "stage", entry.Name);
        RecoveryItem.CheckWorkPath(plan.Root, stage);
        RecoveryItem.CheckWorkPath(plan.Root, receipt);
        if (!File.Exists(stage) || !File.Exists(receipt)) return;
        using var edit = File.OpenRead(stage);
        var digest = RecoveryItem.ReviewHash(edit, token);
        if (Convert.ToHexString(digest) != entry.Digest) return;
        using var held = File.OpenRead(receipt);
        if (held.Length is < 1 or > 4096) return;
        var bytes = new byte[held.Length];
        held.ReadExactly(bytes);
        var previous = ProtectedData.Unprotect(bytes, binding, DataProtectionScope.CurrentUser);
        if (SftpEditBase.Decode(previous) != original || !previous.AsSpan(0, 32).SequenceEqual(digest)) return;
        byte[] payload = SftpEditBase.Encode([.. digest, .. digest], original with { Digest = entry.Digest });
        var next = ProtectedData.Protect(payload, binding, DataProtectionScope.CurrentUser);
        var temp = receipt + "." + Guid.NewGuid().ToString("N");
        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(next);
            output.Flush(true);
        }
        held.Dispose();
        File.Move(temp, receipt, overwrite: true);
    }

    FileStream OpenProof(string slot, Guid id)
    {
        try { return Open(slot + ".ready"); }
        catch (FileNotFoundException)
        {
            // A crash after moving the proof leaves the request active. Check the
            // exact archived proof and re-query the server before completing it.
            return Open(Path.Combine(Completed(id), slot + ".ready"));
        }
    }

    void Archive(string slot, Guid id, FileStream request, FileStream proof)
    {
        var destination = Completed(id);
        RecoveryItem.CheckWorkPath(plan.Root, destination);
        Directory.CreateDirectory(destination);
        RecoveryItem.CheckWorkPath(plan.Root, destination);
        var archivedProof = Path.Combine(destination, slot + ".ready");
        var archivedRequest = Path.Combine(destination, slot + ".request");
        // Serialize the two moves for this ID. The active request is moved last:
        // CreateNew cannot claim the name while either operation remains unfinished.
        using var gate = new FileStream(Path.Combine(destination, "closing"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var readyPath = proof.Name;
        var requestPath = request.Name;
        proof.Dispose();
        if (readyPath != archivedProof) File.Move(readyPath, archivedProof);
        request.Dispose();
        File.Move(requestPath, archivedRequest);
    }

    Result Inspect(string slot, Func<Entry, Permissions, SftpCreate.Confirmation>? observe,
        Result? selected = null, CancellationToken token = default, bool finish = false)
    {
        var pending = new Result(null, null, SftpCreate.Confirmation.Unverified);
        try
        {
            if (slot.Length != 64 || !slot.All(Uri.IsHexDigit)) return pending;
            using var request = Open(slot + ".request");
            var entry = Read<Entry>(request);
            if (entry.Id == Guid.Empty || Slot(entry.Name) != slot) return pending;
            if (selected != null && (selected.Id != entry.Id || selected.Name != entry.Name ||
                selected.Replacement != (entry.Original != null))) return pending;
            pending = pending with { Name = entry.Name, Id = entry.Id, Replacement = entry.Original != null };
            if (observe == null) return pending;
            using var proof = OpenProof(slot, entry.Id);
            var prepared = Read<Prepared>(proof);
            if (prepared.Request != entry ||
                prepared.Access is not { Owner: >= 0, Group: >= 0, Mode: >= 0 and <= 511 }) return pending;
            if (entry.Original is { } original && (entry.Name != entry.Source || original.Access != prepared.Access ||
                !original.Applies(entry.Target, entry.Fingerprint) || original.Digest == entry.Digest)) return pending;
            if (Pin().Fingerprint != entry.Fingerprint)
            {
                if (selected != null) throw new MountPlan.ReadHostKeyFailure(true);
                return pending;
            }
            var path = LocalPath(entry);
            RecoveryItem.CheckWorkPath(plan.Root, path);
            using var held = File.OpenRead(path);
            if (Convert.ToHexString(RecoveryItem.ReviewHash(held, token)) != entry.Digest) return pending;
            token.ThrowIfCancellationRequested();
            var result = observe(entry, prepared.Access);
            token.ThrowIfCancellationRequested();
            if (Pin().Fingerprint != entry.Fingerprint) return pending;
            if (finish && result == selected!.Status)
            {
                if (result == SftpCreate.Confirmation.Confirmed) AdvanceBaseline(entry, token);
                Archive(slot, entry.Id, request, proof);
            }
            return pending with { Status = result };
        }
        catch (Exception ex) when (selected != null && ex is MountPlan.ReadCredentialRejected or MountPlan.ReadHostKeyFailure)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or JsonException or ArgumentException or FormatException or Renci.SshNet.Common.SshException
            or System.Net.Sockets.SocketException or TimeoutException) { return pending; }
    }
}
