using System.Security.Cryptography;
using DKDrive;
using Xunit;

public class NewRequestTests
{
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
}
