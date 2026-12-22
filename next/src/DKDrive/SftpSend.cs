using Renci.SshNet;
using Renci.SshNet.Common;
using System.Security.Cryptography;

namespace DKDrive;

// Called only on explicit confirmation in the development recovery dialog.
// Neither a mount nor recovery of an existing request may start publication.
internal static class SftpSend
{
    internal static bool Submit(MountPlan plan, Profile profile, string secret, RecoveryItem item,
        string destination, CancellationToken token)
    {
        var store = new NewFileRequest(plan, profile);
        using var local = store.HoldCurrent(item, destination, token);
        var pin = store.Pin();
        return NewFileObservation.Connected(profile, secret, plan, pin, writer =>
        {
            var target = store.Target(destination, writer.WorkingDirectory);
            bool Available() => SftpCreate.CheckName(writer, target, false, token) && !writer.Exists(target);
            if (!Available())
                throw new SftpCreate.Rejected("같은 이름이 있거나 폴더를 확인할 수 없습니다. 새 이름을 선택하세요.");

            var entry = new NewFileRequest.Entry(Guid.NewGuid(), destination, target,
                Convert.ToHexString(item.InspectedHash!), pin.Fingerprint) { Source = item.Name };
            var prefix = target[..(target.LastIndexOf('/') + 1)] + ".dk-" + entry.Id.ToString("N");
            var upload = prefix + ".upload";
            token.ThrowIfCancellationRequested();
            using var request = store.BeginWithSnapshot(entry, local, token).GetAwaiter().GetResult();
            FileStream VerifyBeforeWrite()
            {
                try
                {
                    if (!Available()) throw new SftpCreate.Rejected("같은 이름이 먼저 등록됐습니다. 새 이름을 선택하세요.");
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
            if (!CheckRename(writer, prefix, token)) return false;

            token.ThrowIfCancellationRequested();
            NewFileRequest.Permissions? access;
            using (var output = writer.Open(upload, FileMode.CreateNew, FileAccess.Write))
            {
                access = NewFileObservation.ReadAccess(writer, upload);
                if (access == null) return false;
                using var proof = store.Prepare(entry, access);
                snapshot.CopyToAsync(output, token).GetAwaiter().GetResult();
            }
            if (!SftpCreate.CheckName(writer, upload, true, token) ||
                NewFileObservation.ReadAccess(writer, upload) != access) return false;
            using (var input = writer.OpenRead(upload))
                if (Convert.ToHexString(RecoveryItem.ReviewHash(input, token)) != entry.Digest) return false;
            if (NewFileObservation.ReadAccess(writer, upload) != access || !Available() || store.Pin() != pin)
                return false;
            token.ThrowIfCancellationRequested();
            // Standard SFTP rename refuses an occupied destination. Never use POSIX rename here.
            writer.RenameFile(upload, target, false);
            var selected = new NewFileRequest.Result(destination, entry.Id, SftpCreate.Confirmation.Unverified);
            return store.Query(selected, secret, token).Status == SftpCreate.Confirmation.Confirmed;
        }, token);
    }

    static readonly Lock probeCleanup = new();

    // Require actual refusal of an occupied destination on this server, in this directory.
    internal static bool CheckRename(SftpClient client, string scratch, CancellationToken token = default)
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
        if (client.Exists(first) || client.Exists(second)) return false;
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
                    client.DeleteFile(first);
                    client.DeleteFile(second);
                    return true;
                }
                catch (SftpException) { return false; }
            }
        }
    }
}
