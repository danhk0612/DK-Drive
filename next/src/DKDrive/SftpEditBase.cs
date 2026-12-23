using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;

namespace DKDrive;

// The protected receipt already binds profile, endpoint and relative name.
// Also bind the absolute SFTP path: a login's home can change between sessions.
internal sealed record SftpEditBase(string TargetHash, string Digest, string Fingerprint,
    NewFileRequest.Permissions Access)
{
    internal static string HashPath(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));

    internal bool Applies(string target, string fingerprint) =>
        Access is { Owner: >= 0, Group: >= 0, Mode: >= 0 and <= 511 } &&
        TargetHash == HashPath(target) && Fingerprint == fingerprint && Digest is { Length: 64 } &&
        Digest.All(Uri.IsHexDigit);

    internal static bool Matches(SftpClient client, string path, string digest,
        NewFileRequest.Permissions access, CancellationToken token, string? missingSibling = null)
    {
        if (!SftpCreate.CheckName(client, path, true, token) ||
            NewFileObservation.ReadAccess(client, path) != access) return false;
        using var file = client.OpenRead(path);
        return Convert.ToHexString(RecoveryItem.ReviewHash(file, token)) == digest &&
            NewFileObservation.ReadAccess(client, path) == access &&
            SftpCreate.InspectName(client, path, token, missingSibling) == SftpCreate.NameState.Exact;
    }

    internal static SftpEditBase? TryCapture(MountPlan plan, Profile profile, string secret, ServerIdentity pin,
        string name, string baseline, CancellationToken token)
    {
        if (profile.ReadOnly || profile.Protocol != "SFTP" || baseline is not { Length: 64 } ||
            pin == null || token.IsCancellationRequested) return null;
        try
        {
            var store = new NewFileRequest(plan, profile);
            if (store.Pin() != pin) return null;
            return NewFileObservation.Connected<SftpEditBase?>(profile, secret, plan, pin, reader =>
            {
                var path = store.Target(name, reader.WorkingDirectory);
                if (!SftpCreate.CheckName(reader, path, true, token)) return null;
                var access = NewFileObservation.ReadAccess(reader, path);
                if (access == null || !Matches(reader, path, baseline, access, token) ||
                    store.Pin() != pin || token.IsCancellationRequested) return null;
                return new(HashPath(path), baseline, pin.Fingerprint, access);
            }, token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or CryptographicException or FormatException or NotSupportedException or Renci.SshNet.Common.SshException
            or System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    // Keep the existing 32/64-byte local records readable. Never synthesize
    // replacement authority for a receipt written without edit-time evidence.
    internal static byte[] Encode(byte[] legacyPayload, SftpEditBase? evidence)
    {
        if (legacyPayload.Length != 64 || evidence == null ||
            evidence.Digest != Convert.ToHexString(legacyPayload.AsSpan(32))) return legacyPayload;
        var bytes = new byte[144];
        legacyPayload.CopyTo(bytes, 0);
        "DKR1"u8.CopyTo(bytes.AsSpan(64));
        Convert.FromHexString(evidence.TargetHash).CopyTo(bytes, 68);
        Convert.FromBase64String(evidence.Fingerprint["SHA256:".Length..] + "=").CopyTo(bytes, 100);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(132), evidence.Access.Owner);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(136), evidence.Access.Group);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(140), evidence.Access.Mode);
        return bytes;
    }

    internal static SftpEditBase? Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 144 || !bytes.Slice(64, 4).SequenceEqual("DKR1"u8)) return null;
        var owner = BinaryPrimitives.ReadInt32LittleEndian(bytes[132..]);
        var group = BinaryPrimitives.ReadInt32LittleEndian(bytes[136..]);
        var mode = BinaryPrimitives.ReadInt32LittleEndian(bytes[140..]);
        if (owner < 0 || group < 0 || mode is < 0 or > 511) return null;
        return new(Convert.ToHexString(bytes.Slice(68, 32)), Convert.ToHexString(bytes.Slice(32, 32)),
            "SHA256:" + Convert.ToBase64String(bytes.Slice(100, 32)).TrimEnd('='), new(owner, group, mode));
    }
}
