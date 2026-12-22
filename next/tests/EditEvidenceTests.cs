using System.Security.Cryptography;
using DKDrive;
using Xunit;

public class EditEvidenceTests
{
    [Fact]
    public void ReceiptExtensionRequiresMatchingDigestAndCompleteMetadata()
    {
        byte[] payload = [.. SHA256.HashData("edit"u8), .. SHA256.HashData("original"u8)];
        string fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData("host"u8)).TrimEnd('=');
        var basis = new SftpEditBase(SftpEditBase.HashPath("/folder/file"), Convert.ToHexString(payload.AsSpan(32)),
            fingerprint, new(42, 52, 420));
        var encoded = SftpEditBase.Encode(payload, basis);
        Assert.Equal(basis, SftpEditBase.Decode(encoded));
        Assert.True(basis.Applies("/folder/file", fingerprint));
        Assert.False(basis.Applies("/other/file", fingerprint));
        Assert.False(basis.Applies("/folder/file", fingerprint + "x"));
        Assert.Null(SftpEditBase.Decode(payload));
        Assert.Null(SftpEditBase.Decode(encoded.AsSpan(0, encoded.Length - 1)));
        Assert.Equal(payload, SftpEditBase.Encode(payload, basis with { Digest = "" }));
        Assert.Equal(payload[..32], SftpEditBase.Encode(payload[..32], basis));
        encoded[64] ^= 1;
        Assert.Null(SftpEditBase.Decode(encoded));
        encoded[64] ^= 1;
        encoded[^1] = 255;
        Assert.Null(SftpEditBase.Decode(encoded));
    }

    [Theory]
    [InlineData("later-save")]
    [InlineData("repeat")]
    [InlineData("not-published")]
    public async Task ReplacementCannotAdoptLaterEvidenceOrBecomeNewUpload(string scenario)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var p = new Profile { Drive = "T:", Host = "localhost", User = "test", ReadOnly = false };
            var plan = new MountPlan("unused", root.FullName, ServerIdentity.TrustFile(root.FullName, p));
            var pin = new ServerIdentity("ssh-ed25519", Convert.ToBase64String(
                [0, 0, 0, 11, .. "ssh-ed25519"u8, 0, 0, 0, 32, .. RandomNumberGenerator.GetBytes(32)]));
            pin.Save(root.FullName, p);
            const string name = "edit.txt";
            var path = MountTests.WriteStageReceipt(plan, p, name, true);
            var store = new NewFileRequest(plan, p);
            RecoveryItem Read() => Assert.Single(PendingCache.ForReview(plan.WriteRoot(p), plan.CachePath(p)));
            var legacy = Read();
            Assert.Throws<SftpCreate.Rejected>(() => SftpSend.Replace(plan, p, "", legacy, default));
            var binding = StageReceipt.Binding(p.Id, Path.GetFileName(plan.CachePath(p)), name);
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(path), binding, DataProtectionScope.CurrentUser);
            var target = store.Target(name, "/home");
            var basis = new SftpEditBase(SftpEditBase.HashPath(target), legacy.Receipt!.Baseline!,
                pin.Fingerprint, new(1, 2, 420));
            var forged = legacy with { Receipt = legacy.Receipt with { EditBase = basis } };
            Assert.Throws<RecoveryChanged>(() => store.HoldCurrent(forged, replace: true));
            void Seal(SftpEditBase proof) => File.WriteAllBytes(path, ProtectedData.Protect(
                SftpEditBase.Encode(raw, proof), binding, DataProtectionScope.CurrentUser));
            Seal(basis with { Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData("other"u8)).TrimEnd('=') });
            Assert.Throws<SftpCreate.Rejected>(() => SftpSend.Replace(plan, p, "", Read(), default));
            Assert.Empty(store.Pending());
            Seal(basis);
            var edit = Read();
            Assert.Throws<RecoveryChanged>(() => new NewFileRequest(plan, p with { ReadOnly = true })
                .HoldCurrent(edit, replace: true));
            Assert.Throws<SftpCreate.Rejected>(() => store.HoldCurrent(edit, "other.txt", replace: true));
            Assert.Throws<SftpCreate.Rejected>(() => store.HoldCurrent(edit));
            var entry = new NewFileRequest.Entry(Guid.NewGuid(), name, target, Convert.ToHexString(edit.InspectedHash!),
                pin.Fingerprint) { Original = basis, Source = name };
            using (var source = store.HoldCurrent(edit, replace: true))
            using (await store.BeginWithSnapshot(entry, source, default))
            using (store.Prepare(entry, basis.Access)) { }
            if (scenario == "later-save") File.WriteAllText(edit.PathOnDisk, "later edit");
            var restart = new NewFileRequest(plan with { }, p with { });
            var row = Assert.Single(restart.Pending());
            Assert.True(row.Replacement);
            Assert.Throws<RecoveryChanged>(() => restart.Restore(row, "", default));
            var expected = scenario == "not-published" ? SftpCreate.Confirmation.OriginalPresent :
                SftpCreate.Confirmation.Confirmed;
            var confirmed = Assert.Single(restart.Review((request, mode) =>
            {
                Assert.Equal(basis, request.Original);
                Assert.Equal(basis.Access, mode);
                return expected;
            }));
            Assert.False(restart.FinishVerified(confirmed with { Replacement = false },
                (_, _) => throw new InvalidOperationException()));
            Assert.False(restart.FinishVerified(confirmed, (_, _) => SftpCreate.Confirmation.BackupChanged));
            Assert.False(restart.FinishVerified(confirmed, (_, _) => scenario == "not-published"
                ? SftpCreate.Confirmation.Confirmed : SftpCreate.Confirmation.OriginalPresent));
            Assert.True(restart.FinishVerified(confirmed, (_, _) => expected));
            Assert.Empty(restart.Pending());
            Assert.Equal(scenario == "later-save" ? "later edit" : "local", File.ReadAllText(edit.PathOnDisk));
            if (scenario == "repeat")
            {
                Assert.Equal(basis with { Digest = entry.Digest }, Read().Receipt!.EditBase);
                Assert.Throws<SftpCreate.Rejected>(() => store.HoldCurrent(Read(), replace: true));
            }
            else if (scenario == "not-published")
                Assert.Equal(basis, Read().Receipt!.EditBase);
            else Assert.Null(Read().Receipt);
        }
        finally { root.Delete(true); }
    }
}
