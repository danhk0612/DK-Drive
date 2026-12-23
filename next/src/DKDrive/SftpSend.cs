using Renci.SshNet;
using Renci.SshNet.Common;
using System.Security.Cryptography;

namespace DKDrive;

// An explicit submission or a freshly closed edit from an opted-in mount.
// Recovery never resubmits a request.
internal static class SftpSend
{
    internal static bool Submit(MountPlan plan, Profile profile, string secret, RecoveryItem item,
        string destination, CancellationToken token) => Send(plan, profile, secret, item, destination, token, false);

    internal static bool Replace(MountPlan plan, Profile profile, string secret, RecoveryItem item,
        CancellationToken token) => Send(plan, profile, secret, item, item.Name, token, true);

    internal static bool SendClosed(MountPlan plan, Profile profile, string secret, RecoveryItem item,
        ServerIdentity mountPin, CancellationToken token, Action<Guid> confirmed, NewFileObservation.Batch batch) =>
        Send(plan, profile, secret, item, item.Name, token, item.Receipt!.Baseline != null, mountPin, confirmed,
            item.Receipt.Baseline == null ? batch : null);

    static bool Send(MountPlan plan, Profile profile, string secret, RecoveryItem item,
        string destination, CancellationToken token, bool replace, ServerIdentity? mountPin = null,
        Action<Guid>? confirmed = null, NewFileObservation.Batch? batch = null)
    {
        if (SftpCreate.Reserved(item.Name) || SftpCreate.Reserved(destination))
            throw new SftpCreate.Rejected("DK-Drive 내부 파일은 전송하거나 교체할 수 없습니다.");
        var store = new NewFileRequest(plan, profile);
        using var local = store.HoldCurrent(item, destination, token, replace);
        var pin = store.Pin();
        if (mountPin != null && mountPin != pin) throw new MountPlan.ReadHostKeyFailure(true);
        var original = replace ? item.Receipt!.EditBase : null;
        if (replace && original?.Fingerprint != pin.Fingerprint)
            throw new SftpCreate.Rejected("편집을 시작한 서버와 지문이 달라 교체하지 않습니다.");
        return NewFileObservation.Connected(profile, secret, plan, pin, writer =>
        {
            var target = store.Target(destination, writer.WorkingDirectory);
            bool Available() => SftpCreate.CheckName(writer, target, false, token) && !writer.Exists(target);
            bool OriginalIntact(string path) => original != null && original.Applies(target, pin.Fingerprint) &&
                SftpEditBase.Matches(writer, path, original.Digest, original.Access, token);
            void CheckTarget()
            {
                if (replace ? !OriginalIntact(target) : !Available())
                    throw new SftpCreate.Rejected(replace
                        ? "서버의 경로·내용·권한이 편집 전과 달라 교체를 중단했습니다."
                        : "같은 이름이 있거나 폴더를 확인할 수 없습니다. 새 이름을 선택하세요.");
            }
            CheckTarget();

            var entry = new NewFileRequest.Entry(Guid.NewGuid(), destination, target,
                Convert.ToHexString(item.InspectedHash!), pin.Fingerprint) { Source = item.Name, Original = original };
            var prefix = target[..(target.LastIndexOf('/') + 1)] + ".dk-" + entry.Id.ToString("N");
            var upload = prefix + ".upload";
            token.ThrowIfCancellationRequested();
            using var request = store.BeginWithSnapshot(entry, local, token).GetAwaiter().GetResult();
            FileStream VerifyBeforeWrite()
            {
                try
                {
                    CheckTarget();
                    if (store.Pin() != pin) throw new MountPlan.ReadHostKeyFailure(true);
                    return store.OpenSnapshot(entry, token);
                }
                catch
                {
                    store.ArchiveUnsent(entry, request);
                    throw;
                }
            }
            using var snapshot = VerifyBeforeWrite();

            FileStream PrepareUpload(out NewFileRequest.Permissions access)
            {
                FileStream? proof = null;
                try
                {
                    if (!CheckRename(writer, prefix, token, requireAccess: true))
                        throw new SftpCreate.Rejected("이 서버에서 이름 선점을 보호할 수 없어 전송을 중단했습니다. 시험용 임시 파일이 남을 수 있습니다.")
                            { StopAutomaticWrites = true };
                    token.ThrowIfCancellationRequested();
                    using var output = writer.Open(upload, FileMode.CreateNew, FileAccess.Write);
                    var permissions = NewFileObservation.ReadAccess(writer, upload);
                    if (permissions == null || (original != null && original.Access != permissions))
                        throw new SftpCreate.Rejected("임시 파일 권한을 확인할 수 없거나 원본과 다릅니다. 빈 임시 파일이 남을 수 있습니다.")
                            { StopAutomaticWrites = permissions == null };
                    access = permissions;
                    proof = store.Prepare(entry, permissions);
                    snapshot.CopyToAsync(output, token).GetAwaiter().GetResult();
                    return proof;
                }
                catch
                {
                    if (proof == null) store.ArchiveUnsent(entry, request);
                    else proof.Dispose();
                    throw;
                }
            }
            using var prepared = PrepareUpload(out var access);
            // For new files the post-hash upload listing also checks destination aliases.
            // Keep the direct existence probe and the fresh listing immediately before rename.
            bool UploadIntact() => SftpEditBase.Matches(writer, upload, entry.Digest, access, token,
                missingSibling: replace ? null : target);
            bool DestinationFree() => replace ? Available() : !writer.Exists(target);
            void Rename(string from, string to)
            {
                // After moving the original, complete the guarded publication even if
                // cancellation arrives. A conflict leaves the backup for explicit restore.
                if (store.Pin() != pin || !SftpCreate.CheckName(writer, to, false, token)) throw new RecoveryChanged();
                token.ThrowIfCancellationRequested();
                writer.RenameFile(from, to, false);
                if (from == target) token = CancellationToken.None;
            }
            if (!SftpReplacement.TryPublishNames(target, upload, prefix + ".original", replace, writer.Exists,
                OriginalIntact, UploadIntact, Rename, null, null, DestinationFree)) return false;
            var selected = new NewFileRequest.Result(destination, entry.Id, SftpCreate.Confirmation.Unverified)
                { Replacement = replace };
            var result = store.Query(selected, secret, token, batch?.Reader);
            if (result.Status != SftpCreate.Confirmation.Confirmed) return false;
            if (mountPin == null) return true;
            // Finish rechecks this exact request over a separate connection. Release
            // the two handles it must archive, keeping the local edit locked.
            prepared.Dispose();
            request.Dispose();
            if (!store.Finish(result, secret, token, batch?.Verifier)) return false;
            confirmed?.Invoke(entry.Id);
            return true;
        }, token, batch?.Writer);
    }

    static readonly Lock probeCleanup = new();

    // Require actual refusal of an occupied destination on this server, in this directory.
    internal static bool CheckRename(SftpClient client, string scratch, CancellationToken token = default,
        bool requireAccess = false)
    {
        var first = scratch + ".a";
        var second = scratch + ".b";
        var one = RandomNumberGenerator.GetBytes(32);
        var two = RandomNumberGenerator.GetBytes(32);
        bool Same(string path, byte[] expected)
        {
            var file = client.Get(path);
            if (!file.IsRegularFile || file.IsSymbolicLink || file.Length != expected.Length) return false;
            using var input = client.OpenRead(path);
            Span<byte> bytes = stackalloc byte[32];
            input.ReadExactly(bytes);
            return bytes.SequenceEqual(expected) && input.ReadByte() < 0;
        }
        if (!NewFileObservation.CheckPaths(client, scratch, null, token)) return false;
        token.ThrowIfCancellationRequested();
        using (var a = client.Open(first, FileMode.CreateNew, FileAccess.Write)) a.Write(one);
        using (var b = client.Open(second, FileMode.CreateNew, FileAccess.Write)) b.Write(two);
        try { client.RenameFile(first, second, false); return false; }
        catch (SshException)
        {
            // Serialize probe cleanup only. Never retry uncertain removal.
            lock (probeCleanup)
            {
                try
                {
                    if (!Same(first, one) || !Same(second, two)) return false;
                    // Check the server's attribute support before creating the real upload.
                    // The upload itself must still pass the independent permission check.
                    bool unsupported = requireAccess && NewFileObservation.ReadAccess(client, first) == null;
                    client.DeleteFile(first);
                    client.DeleteFile(second);
                    if (unsupported)
                        throw new SftpCreate.Rejected("서버가 파일 소유자·그룹·권한을 확인할 정보를 제공하지 않아 전송을 중단했습니다.")
                            { StopAutomaticWrites = true };
                    return true;
                }
                catch (SftpException) { return false; }
            }
        }
    }
}
