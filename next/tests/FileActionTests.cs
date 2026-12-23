using System.Security.Cryptography;
using DKDrive;
using Xunit;

public class FileActionTests
{
    sealed class LocalState : IDisposable
    {
        internal readonly DirectoryInfo Root = Directory.CreateTempSubdirectory();
        internal readonly Profile Profile = new()
        {
            Drive = "T:", Host = "test.invalid", Folder = "/root", User = "test", ReadOnly = false
        };
        internal readonly MountPlan Plan;
        internal readonly SftpActionJournal Journal;
        internal readonly byte[] Original = "저장 전 내용"u8.ToArray();

        internal LocalState()
        {
            var home = Root.CreateSubdirectory("app").FullName;
            Plan = new MountPlan("unused", home, ServerIdentity.TrustFile(home, Profile));
            Journal = new SftpActionJournal(Plan, Profile);
        }

        internal SftpActionJournal.Ticket Ticket(bool deletion = false)
        {
            var id = Guid.NewGuid();
            var target = deletion ? $".dk-{id:N}.retained" : "after.txt";
            var pin = "SHA256:" + Convert.ToBase64String(SHA256.HashData("server"u8)).TrimEnd('=');
            var evidence = new SftpEditBase(SftpEditBase.HashPath("/root/before.txt"),
                Convert.ToHexString(SHA256.HashData(Original)), pin, new(12, 13, 420));
            return new(id, "before.txt", target, deletion, DateTime.UtcNow, evidence,
                SftpEditBase.HashPath("/root/" + target));
        }

        public void Dispose() => Root.Delete(true);
    }

    [Fact]
    public void JournalBindsProfileAndTicket()
    {
        using var state = new LocalState();
        var journal = state.Journal;
        Assert.False(journal.HasHistory());
        var ticket = state.Ticket();
        using var lease = journal.Lease();
        string path;
        using (var held = journal.Begin(ticket))
        {
            path = held.Name;
            Assert.ThrowsAny<IOException>(() => File.Delete(path));
            Assert.ThrowsAny<IOException>(() => journal.Begin(ticket));
        }
        var other = new SftpActionJournal(state.Plan, state.Profile with { Id = Guid.NewGuid() });
        using (other.Lease())
        {
            File.Copy(path, Path.ChangeExtension(other.CopyPath(ticket.Id), "ticket"));
            Assert.Empty(other.History());
            Assert.True(other.Incomplete);
        }
        var duplicate = Path.ChangeExtension(journal.CopyPath(Guid.NewGuid()), "ticket");
        File.Copy(path, duplicate);
        var reopened = new SftpActionJournal(state.Plan with { }, state.Profile with { });
        Assert.Equal(ticket, Assert.Single(reopened.History()));
        Assert.True(reopened.Incomplete);
        File.Delete(duplicate);
        Assert.Equal(ticket, Assert.Single(reopened.History()));
        Assert.False(reopened.Incomplete);
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.True(reopened.HasHistory());
        Assert.Empty(reopened.History());
        Assert.True(reopened.Incomplete);
    }

    [Fact]
    public void FolderChangesPreserveRestoreTargets()
    {
        using var state = new LocalState();
        var journal = state.Journal;
        var ticket = state.Ticket() with { Destination = @"Reports\old\after.txt" };
        using var lease = journal.Lease();
        using var held = journal.Begin(ticket);
        Assert.True(journal.BlocksFolderChange("reports", null, default));
        Assert.True(journal.BlocksFolderChange("other", @"Reports\old", default));
        Assert.False(journal.BlocksFolderChange("report", "Reports2", default));
        Assert.False(journal.Spent(ticket.Id));
        journal.ReserveRestore(ticket.Id);
        Assert.False(journal.BlocksFolderChange("Reports", null, default));
        var next = state.Ticket() with { Destination = @"Reports\moved" };
        using var active = journal.Begin(next);
        using var later = journal.Begin(state.Ticket() with
        {
            CreatedUtc = next.CreatedUtc.AddSeconds(1),
            Source = next.Destination, Destination = @"Other\moved"
        });
        Assert.False(journal.BlocksFolderChange("Reports", null, default));
        Assert.True(journal.BlocksFolderChange("Other", null, default));
        File.WriteAllBytes(Path.ChangeExtension(journal.CopyPath(Guid.NewGuid()), "ticket"), [1]);
        Assert.True(journal.BlocksFolderChange("Reports", null, default));
    }

    [Fact]
    public void RestoreIntentSurvivesRestart()
    {
        using var state = new LocalState();
        var journal = state.Journal;
        var ticket = state.Ticket(true);
        var second = new SftpActionJournal(state.Plan, state.Profile);
        using (journal.Lease())
        {
            Assert.ThrowsAny<IOException>(() => second.Lease());
            using var held = journal.Begin(ticket);
            Assert.False(journal.Spent(ticket.Id));
            journal.ReserveRestore(ticket.Id);
        }
        using var lease = second.Lease();
        Assert.True(second.Spent(ticket.Id));
        Assert.ThrowsAny<IOException>(() => second.ReserveRestore(ticket.Id));
        Assert.Equal(ticket, Assert.Single(second.History()));
        var interrupted = state.Ticket(true);
        using (journal.Begin(interrupted)) { }
        File.WriteAllBytes(Path.ChangeExtension(journal.CopyPath(interrupted.Id), "restore"), []);
        Assert.True(second.Spent(interrupted.Id));
        Assert.ThrowsAny<IOException>(() => second.ReserveRestore(interrupted.Id));
    }

    [Fact]
    public void ExportRetainsOriginalBytes()
    {
        using var state = new LocalState();
        var ticket = state.Ticket(true);
        var journal = state.Journal;
        using (journal.Lease())
        {
            File.WriteAllBytes(journal.CopyPath(ticket.Id), state.Original);
            using var held = journal.Begin(ticket);
        }
        var actions = new SftpFileActions(state.Plan, state.Profile with { ReadOnly = true });
        var selected = Assert.Single(actions.History());
        Assert.Equal(ticket.Id, selected.Id);
        Assert.True(selected.Deletion);
        var destination = Path.Combine(state.Root.FullName, "원본.txt");
        Assert.ThrowsAny<OperationCanceledException>(() => actions.ExportOriginal(selected, destination, new(true)));
        Assert.False(File.Exists(destination));
        Assert.ThrowsAny<IOException>(() => actions.ExportOriginal(selected, Path.Combine(state.Plan.Root, "inside.txt"), default));
        actions.ExportOriginal(selected, destination, default);
        Assert.Equal(state.Original, File.ReadAllBytes(destination));
        File.WriteAllText(destination, "occupied");
        Assert.ThrowsAny<IOException>(() => actions.ExportOriginal(selected, destination, default));
        Assert.Equal("occupied", File.ReadAllText(destination));
        File.WriteAllText(journal.CopyPath(ticket.Id), "changed");
        Assert.ThrowsAny<IOException>(() => actions.ExportOriginal(selected, destination + ".copy", default));
        Assert.False(File.Exists(destination + ".copy"));
    }

    [Fact]
    public void UnsafePreviewDoesNotStart()
    {
        using var state = new LocalState();
        var actions = new SftpFileActions(state.Plan, state.Profile);
        var readOnly = new SftpFileActions(state.Plan, state.Profile with { ReadOnly = true });
        // No saved host key is present. Validation must fail before trying to load it.
        static void Rejected(Action attempt)
        {
            var error = Assert.ThrowsAny<IOException>(attempt);
            Assert.IsNotType<FileNotFoundException>(error);
            Assert.IsNotType<DirectoryNotFoundException>(error);
        }
        Rejected(() => readOnly.Preview("", "a.txt", null, default));
        Rejected(() => actions.Preview("", "a.txt", "A.txt", default));
        foreach (string unsafeName in new[] { @"..\outside", "/rooted", @"folder\NUL", "ends.", "stream:alt",
            $".dk-{Guid.NewGuid():N}.original", $".dk-{Guid.NewGuid():N}.retained", $".dk-{Guid.NewGuid():N}.upload" })
        {
            Rejected(() => actions.Preview("", unsafeName, null, default));
            Rejected(() => actions.Preview("", "a.txt", unsafeName, default));
        }
        Assert.ThrowsAny<OperationCanceledException>(() => actions.Preview("", "a.txt", null, new(true)));
        Assert.False(state.Journal.HasHistory());
    }
}
