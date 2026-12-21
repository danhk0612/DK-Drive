using DKDrive;
using Xunit;

public class Profiles
{
    [Fact]
    public void RestoreEditRemove()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ProfileStore(dir.FullName);
            Assert.Empty(store.Load());
            var p = new Profile { Name = "한글", Drive = "Z:", Secret = Guid.NewGuid().ToString() };
            store.Save([p]);
            Assert.DoesNotContain(p.Secret, System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir.FullName, "profiles.dat"))));
            var restored = Assert.Single(new ProfileStore(dir.FullName).Load());
            Assert.Equal(p, restored);
            store.Save([restored with { Name = "새 이름", Secret = "", SftpRequests = 2 }]);
            var edited = Assert.Single(store.Load());
            Assert.Equal(p.Id, edited.Id);
            Assert.Empty(edited.Secret);
            Assert.Equal(2, edited.SftpRequests);
            Assert.Equal("새 이름", edited.Name);
            store.Save([]);
            Assert.Empty(store.Load());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SameLoginRetainsRejectionForUnrelatedEdits()
    {
        var p = new Profile { Host = "nas.example.com", User = "test", Secret = Guid.NewGuid().ToString("N") };
        Assert.True(p.SameLogin(p with { Name = "새 이름", Drive = "Q:", Host = "NAS.example.com",
            Auto = true, Folder = "/docs", BufferMB = 64, Obscured = "updated" }));
        Assert.False(p.SameLogin(p with { Host = "other.example.com" }));
        Assert.False(p.SameLogin(p with { Port = 2222 }));
        Assert.False(p.SameLogin(p with { User = "TEST" }));
        Assert.False(p.SameLogin(p with { Secret = "" }));
        Assert.False(p.SameLogin(p with { Key = "new.pem" }));
        var dav = p with { Protocol = "WebDAV" };
        Assert.False(p.SameLogin(dav));
        Assert.False(dav.SameLogin(dav with { Https = false }));
    }

    [Fact]
    public void PendingActionKeepsManualReviewAvailable()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ProfileStore(dir.FullName);
            var path = Path.Combine(dir.FullName, "recovery-policy.txt");
            Assert.Equal(RecoveryPolicy.Ask, store.PendingAction(true, false));
            Assert.False(File.Exists(path));
            foreach (var policy in Enum.GetValues<RecoveryPolicy>())
            {
                store.Policy = policy;
                Assert.Equal(RecoveryPolicy.Hold, store.PendingAction(false, false));
                Assert.Equal(RecoveryPolicy.Hold, store.PendingAction(false, true));
                Assert.Equal(policy, store.PendingAction(true, false));
                Assert.Equal(policy == RecoveryPolicy.Copy ? RecoveryPolicy.Copy : RecoveryPolicy.Ask,
                    store.PendingAction(true, true));
                var original = File.ReadAllBytes(path);
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Assert.Equal(RecoveryPolicy.Hold, store.PendingAction(false, true));
                    Assert.Equal(RecoveryPolicy.Hold, store.PendingAction(true, false));
                    Assert.Equal(RecoveryPolicy.Ask, store.PendingAction(true, true));
                    Assert.ThrowsAny<IOException>(() => store.Policy);
                }
                Assert.Equal(original, File.ReadAllBytes(path));
                Assert.Equal(policy, store.PendingAction(true, false));
            }
            File.Move(path, path + ".saved");
            Directory.CreateDirectory(path);
            Assert.Equal(RecoveryPolicy.Hold, store.PendingAction(true, false));
            Assert.Equal(RecoveryPolicy.Ask, store.PendingAction(true, true));
            Assert.True(Directory.Exists(path));
            Assert.False(Directory.Exists(store.RecoveryRoot));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SaveKeepsInterruptedFilesAndLockedSettings()
    {
        // Windows can report access denied when replacing a file opened without delete sharing.
        static void AssertLockedSave(Action save)
        {
            var error = Record.Exception(save);
            Assert.True(error is IOException or UnauthorizedAccessException { HResult: unchecked((int)0x80070005) },
                $"Expected a locked file error, got {error?.GetType().Name ?? "success"}.");
        }

        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ProfileStore(dir.FullName);
            var profile = new Profile { Name = "원본", Drive = "Z:" };
            string profiles = Path.Combine(dir.FullName, "profiles.dat");
            string policy = Path.Combine(dir.FullName, "recovery-policy.txt");
            File.WriteAllText(profiles + ".tmp", "interrupted");
            File.WriteAllText(policy + ".tmp", "pending");
            store.Save([profile]);
            store.Policy = RecoveryPolicy.Hold;
            var original = File.ReadAllBytes(profiles);
            var originalPolicy = File.ReadAllBytes(policy);
            using (File.OpenRead(profiles))
            using (File.Open(policy, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                AssertLockedSave(() => store.Save([]));
                AssertLockedSave(() => store.Policy = RecoveryPolicy.Copy);
                Assert.ThrowsAny<IOException>(() => store.Policy);
            }
            Assert.Equal(original, File.ReadAllBytes(profiles));
            Assert.Equal(originalPolicy, File.ReadAllBytes(policy));
            Assert.Equal(2, dir.GetFiles("*.tmp").Length);
            Assert.Equal(profile, Assert.Single(store.Load()));
            Assert.Equal(RecoveryPolicy.Hold, store.Policy);
            store.Save([profile with { Name = "수정" }]);
            store.Policy = RecoveryPolicy.Copy;
            Assert.Equal("수정", Assert.Single(store.Load()).Name);
            Assert.Equal(RecoveryPolicy.Copy, store.Policy);
            Assert.Equal("interrupted", File.ReadAllText(profiles + ".tmp"));
            Assert.Equal("pending", File.ReadAllText(policy + ".tmp"));
            Assert.Equal(2, dir.GetFiles("*.tmp").Length);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("""[{"Id":"00000000-0000-0000-0000-000000000000"}]""")]
    [InlineData("""[{"Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"},{"Id":"AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA"}]""")]
    [InlineData("""[{"Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","Id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}]""")]
    [InlineData("""[{"Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","Host":null}]""")]
    [InlineData("""[{"Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","Protocol":null}]""")]
    [InlineData("""[{"Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","Port":null}]""")]
    [InlineData("""[{"Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","Auto":false,"Auto":true}]""")]
    public void InvalidProfileDataKeepsOriginalRegistration(string json)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "profiles.dat");
            var encrypted = System.Security.Cryptography.ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(json), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path, encrypted);
            Assert.Throws<System.Text.Json.JsonException>(() => new ProfileStore(dir.FullName).Load());
            Assert.Equal(encrypted, File.ReadAllBytes(path));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void MissingEndpointCannotUseNewDriveDefaults(bool missingProtocol, bool missingPort)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ProfileStore(dir.FullName);
            var original = new Profile { Drive = "X:", Protocol = "WebDAV", Host = "nas.example.com",
                Port = 5006, User = "test", Auto = true, Secret = Guid.NewGuid().ToString("N") };
            var other = new Profile { Drive = "Z:", Host = "other.example.com" };
            var json = System.Text.Json.JsonSerializer.SerializeToNode(new[] { original, other })!;
            var entry = json[0]!.AsObject();
            if (missingProtocol) entry.Remove("Protocol");
            if (missingPort) entry.Remove("Port");
            var encrypted = System.Security.Cryptography.ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()), null,
                System.Security.Cryptography.DataProtectionScope.CurrentUser);
            string path = Path.Combine(dir.FullName, "profiles.dat");
            File.WriteAllBytes(path, encrypted);
            var loaded = store.Load();
            Assert.Equal(encrypted, File.ReadAllBytes(path));
            Assert.Equal(other, loaded[1]);
            var pending = loaded[0];
            Assert.Equal(original.Id, pending.Id);
            Assert.Equal(missingProtocol ? "" : original.Protocol, pending.Protocol);
            Assert.Equal(missingPort ? 0 : original.Port, pending.Port);
            Assert.False(pending.CanCompareFiles);
            Assert.Throws<IOException>(() => MountPlan.ValidateEndpoint(pending));
            store.Save([pending, other with { Name = "정상 등록" }]);
            Assert.Equal(pending, store.Load()[0]);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void InvalidIdsCannotReplaceExistingProfiles()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ProfileStore(dir.FullName);
            var original = new Profile { Drive = "Y:" };
            var other = new Profile { Drive = "Z:" };
            store.Save([original, other]);
            var path = Path.Combine(dir.FullName, "profiles.dat");
            var saved = File.ReadAllBytes(path);
            Assert.Throws<IOException>(() => store.Save([original, other with { Id = original.Id }]));
            Assert.Throws<IOException>(() => store.Save([original with { Id = Guid.Empty }]));
            Assert.Equal(saved, File.ReadAllBytes(path));
            Assert.Equal(new[] { original, other }, store.Load());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void InvalidDriveRequiresSelectionBeforeMount()
    {
        var plan = new MountPlan("unused.exe", Path.GetTempPath(), "");
        foreach (var value in new[] { "", "Y", "Y:/", @"C:\folder", "--help", "1:", "Ｙ:", "Y: " })
        {
            var p = new Profile { Drive = value, Name = "테스트" };
            Assert.Throws<IOException>(() => MountPlan.ValidateEndpoint(p));
            Assert.Throws<IOException>(() => plan.Build(p, ""));
        }
        foreach (var value in new[] { "Y:", "y:" })
            Assert.Equal(value, plan.Build(new Profile { Drive = value }, "").ArgumentList[2]);
    }

    [Fact]
    public void Conflicts()
    {
        var p = new Profile { Drive = "Z:" };
        Assert.True(ProfileStore.Occupied(new Profile { Drive = "z:" }, [p]));
        Assert.True(ProfileStore.Occupied(new Profile { Drive = "Z:" }, [p]));
        Assert.True(ProfileStore.Occupied(new Profile { Drive = Environment.GetLogicalDrives()[0][..2] }, []));
    }

    [Fact]
    public void Defaults()
    {
        var p = new Profile();
        Assert.True(p.ReadOnly && p.Network && p.Https);
        Assert.Empty(p.Secret);
        Assert.Equal((22, "full", 10, 1, 1, 30, 32), (p.Port, p.Cache, p.SizeGB, p.Hours, p.WriteBack, p.DirTime, p.BufferMB));
    }

    [Theory]
    [InlineData("nas", 2)]
    [InlineData("Sftp", 3)]
    [InlineData("x:", 1)]
    [InlineData("192.168", 2)]
    [InlineData("개발", 1)]
    [InlineData("없는 이름", 0)]
    public void Search(string query, int count) => Assert.Equal(count, Profile.Examples().Count(p => p.Matches(query)));
}
