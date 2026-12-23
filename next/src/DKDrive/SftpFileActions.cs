using Renci.SshNet;
using Ticket = DKDrive.SftpActionJournal.Ticket;
using NameState = DKDrive.SftpCreate.NameState;

namespace DKDrive;

// A preview is single use. History is observational, never a queue of mutations.
internal sealed class SftpFileActions(MountPlan plan, Profile profile)
{
    internal enum State { Preview, Unverified, Moved, Original, Both, Missing, Changed, Conflict }
    internal sealed record Item(Guid Id, string Source, string Destination, bool Deletion,
        DateTime CreatedUtc, State Status, bool CanRestore = false);

    readonly SftpActionJournal journal = new(plan, profile);
    readonly NewFileRequest endpoint = new(plan, profile);
    Ticket? pending;

    static Item Row(Ticket t, State state = State.Unverified, bool restore = false) =>
        new(t.Id, t.Source, t.Destination, t.Deletion, t.CreatedUtc, state, restore);

    internal bool HasHistory() => journal.HasHistory();
    internal bool Incomplete => journal.Incomplete;
    internal List<Item> History() => journal.History().Select(t => Row(t)).ToList();

    static string Retained(string source, Guid id) =>
        Path.Combine(Path.GetDirectoryName(source) ?? "", $".dk-{id:N}.retained");

    string Relative(string path)
    {
        string name = SftpCreate.RelativePath(profile, path).Replace('/', '\\');
        if (SftpCreate.Reserved(name))
            throw new SftpCreate.Rejected("DK-Drive의 임시 파일과 보관본은 이력에서 확인하세요.");
        return name;
    }

    void Guard(string source, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (profile.ReadOnly || profile.Protocol != "SFTP" || profile.Id == Guid.Empty)
            throw new SftpCreate.Rejected("수동 서버 쓰기가 허용된 SFTP 드라이브에서만 실행할 수 있습니다.");
        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase))
            throw new SftpCreate.Rejected("대소문자만 다른 이름은 사용할 수 없습니다. 다른 경로를 입력하세요.");
        if (SftpCreate.FolderConflicts(plan, profile, source, token) ||
            SftpCreate.FolderConflicts(plan, profile, destination, token))
            throw new SftpCreate.Rejected("PC 편집본이나 전송 요청과 경로가 겹칩니다. 복구 확인에서 먼저 확인하세요.");
    }

    // Check the exact spelling of each component inside the configured drive.
    // InspectName also checks all ancestors for symbolic links.
    static NameState Name(SftpClient client, string path, string relative, CancellationToken token)
    {
        int start = path.Length - relative.Length;
        for (int slash = path.IndexOf('/', start); slash >= 0; slash = path.IndexOf('/', slash + 1))
            if (!SftpCreate.CheckName(client, path[..slash], true, token)) return NameState.Conflict;
        return SftpCreate.InspectName(client, path, token);
    }

    static string Hash(SftpClient client, string path, CancellationToken token)
    {
        using var input = client.OpenRead(path);
        return Convert.ToHexString(RecoveryItem.ReviewHash(input, token));
    }

    internal Item Preview(string secret, string source, string? destination, CancellationToken token,
        ServerIdentity? mountPin = null, string? openedDigest = null)
    {
        Interlocked.Exchange(ref pending, null);
        token.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        source = Relative(source);
        string target = destination == null ? Retained(source, id) : Relative(destination);
        Guard(source, target, token);
        var pin = endpoint.Pin();
        if (mountPin != null && pin != mountPin) throw new MountPlan.ReadHostKeyFailure(true);
        var ticket = NewFileObservation.Connected(profile, secret, plan, pin, reader =>
        {
            var from = endpoint.Target(source, reader.WorkingDirectory);
            var to = endpoint.Target(target, reader.WorkingDirectory);
            if (Name(reader, from, source, token) != NameState.Exact ||
                NewFileObservation.ReadAccess(reader, from) is not { } access)
                throw new SftpCreate.Rejected("원본 이름 또는 권한을 확인할 수 없습니다. 일반 파일만 선택하세요.");
            if (Name(reader, to, target, token) != NameState.Missing || reader.Exists(to))
                throw new SftpCreate.Rejected("대상 이름이 이미 있거나 폴더를 확인할 수 없습니다.");
            var original = new SftpEditBase(SftpEditBase.HashPath(from), Hash(reader, from, token),
                pin.Fingerprint, access);
            if ((mountPin != null && original.Digest != openedDigest) ||
                !SftpEditBase.Matches(reader, from, original.Digest, access, token) || endpoint.Pin() != pin)
                throw new SftpCreate.Rejected("확인 중 원본이 변경됐습니다. 다시 확인하세요.");
            return new Ticket(id, source, target, destination == null, DateTime.UtcNow, original,
                SftpEditBase.HashPath(to));
        }, token);
        token.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref pending, ticket);
        return Row(ticket, State.Preview);
    }

    FileStream Hold(Item selected, out Ticket ticket)
    {
        var held = journal.Read(selected.Id, out ticket);
        if (Row(ticket, selected.Status, selected.CanRestore) == selected) return held;
        held.Dispose();
        throw new RecoveryChanged();
    }

    T Connect<T>(Ticket t, string secret, CancellationToken token,
        Func<SftpClient, ServerIdentity, string, string, T> run)
    {
        token.ThrowIfCancellationRequested();
        if (Relative(t.Source) != t.Source ||
            (t.Deletion ? Retained(t.Source, t.Id) : Relative(t.Destination)) != t.Destination)
            throw new RecoveryChanged();
        var pin = endpoint.Pin();
        if (pin.Fingerprint != t.Original.Fingerprint) throw new MountPlan.ReadHostKeyFailure(true);
        return NewFileObservation.Connected(profile, secret, plan, pin, client =>
        {
            var from = endpoint.Target(t.Source, client.WorkingDirectory);
            var to = endpoint.Target(t.Destination, client.WorkingDirectory);
            if (!t.Original.Applies(from, pin.Fingerprint) || SftpEditBase.HashPath(to) != t.DestinationHash)
                throw new SftpCreate.Rejected("기록한 서버 경로와 현재 경로가 다릅니다.");
            return run(client, pin, from, to);
        }, token);
    }

    static State Observe(SftpClient reader, Ticket t, string from, string to, CancellationToken token)
    {
        State Once()
        {
            var a = Name(reader, from, t.Source, token);
            var b = Name(reader, to, t.Destination, token);
            if (a == NameState.Conflict || b == NameState.Conflict) return State.Conflict;
            if (a == NameState.Unverified || b == NameState.Unverified) return State.Unverified;
            if (a == b) return a == NameState.Missing ? State.Missing : State.Both;
            bool moved = b == NameState.Exact;
            if (!SftpEditBase.Matches(reader, moved ? to : from, t.Original.Digest, t.Original.Access, token))
                return State.Changed;
            if (!SftpCreate.CheckName(reader, moved ? from : to, false, token)) return State.Unverified;
            return moved ? State.Moved : State.Original;
        }
        var first = Once();
        return first == Once() ? first : State.Unverified;
    }

    bool Eligible(Ticket t)
    {
        if (profile.ReadOnly || journal.Spent(t.Id)) return false;
        // An old history row cannot authorize moving a later file back, even if
        // that later file has exactly the same bytes and mode.
        var history = journal.History();
        return !journal.Incomplete && !history.Any(other => other.Id != t.Id && other.CreatedUtc >= t.CreatedUtc &&
            (other.Source.Equals(t.Destination, StringComparison.OrdinalIgnoreCase) ||
             other.Destination.Equals(t.Destination, StringComparison.OrdinalIgnoreCase)));
    }

    internal Item Query(Item selected, string secret, CancellationToken token)
    {
        using var held = Hold(selected, out var t);
        return Connect(t, secret, token, (reader, pin, from, to) =>
        {
            var state = Observe(reader, t, from, to, token);
            if (endpoint.Pin() != pin) throw new MountPlan.ReadHostKeyFailure(true);
            return Row(t, state, state == State.Moved && Eligible(t));
        });
    }

    internal Item Apply(Item preview, string secret, CancellationToken token)
    {
        var t = Interlocked.Exchange(ref pending, null);
        if (t == null || Row(t, State.Preview) != preview) throw new RecoveryChanged();
        return Move(t, secret, false, token);
    }

    internal Item Restore(Item selected, string secret, CancellationToken token)
    {
        if (selected is not { Status: State.Moved, CanRestore: true }) throw new RecoveryChanged();
        using var held = Hold(selected, out var t);
        return Move(t, secret, true, token);
    }

    Item Move(Ticket t, string secret, bool restore, CancellationToken token)
    {
        Guard(t.Source, t.Destination, token);
        using var lease = journal.Lease();
        if (restore && !Eligible(t)) throw new SftpCreate.Rejected("이 기록으로는 다시 복원할 수 없습니다.");
        Connect(t, secret, token, (writer, pin, from, to) =>
        {
            State expected = restore ? State.Moved : State.Original;
            void Recheck()
            {
                if (Observe(writer, t, from, to, token) != expected || endpoint.Pin() != pin)
                    throw new SftpCreate.Rejected("이름·내용·권한이 달라져 이동하지 않았습니다. 두 경로를 다시 확인하세요.");
            }
            Recheck();
            var copy = journal.CopyPath(t.Id);
            if (!restore)
            {
                using var input = writer.OpenRead(from);
                RecoveryItem.WriteVerified(input, Convert.FromHexString(t.Original.Digest), copy, plan.Root, token)
                    .GetAwaiter().GetResult();
            }
            using var saved = File.OpenRead(copy);
            if (Convert.ToHexString(RecoveryItem.ReviewHash(saved, token)) != t.Original.Digest)
                throw new SftpCreate.Rejected("PC 원본 사본을 확인하지 못해 이동을 중단했습니다.");
            using var intent = restore ? null : journal.Begin(t);
            string destination = restore ? from : to;
            var probe = destination[..(destination.LastIndexOf('/') + 1)] + ".dk-" + Guid.NewGuid().ToString("N");
            if (!SftpSend.CheckRename(writer, probe, token))
                throw new SftpCreate.Rejected("서버에서 기존 파일을 보호할 수 없어 이동하지 않았습니다.");
            Guard(t.Source, t.Destination, token);
            Recheck();
            if (restore) journal.ReserveRestore(t.Id);
            token.ThrowIfCancellationRequested();
            writer.RenameFile(restore ? to : from, destination, false);
            return true;
        });
        return Query(Row(t), secret, token);
    }

    internal void ExportOriginal(Item selected, string destination, CancellationToken token)
    {
        using var held = Hold(selected, out var t);
        using var copy = File.OpenRead(journal.CopyPath(t.Id));
        destination = plan.CheckExportDestination(profile, destination);
        RecoveryItem.WriteVerified(copy, Convert.FromHexString(t.Original.Digest),
            destination, Path.GetPathRoot(destination), token)
            .GetAwaiter().GetResult();
    }

    internal void Export(Item selected, string secret, string destination, CancellationToken token)
    {
        using var held = Hold(selected, out var t);
        destination = plan.CheckExportDestination(profile, destination);
        bool saved = Connect(t, secret, token, (reader, pin, _, to) =>
        {
            if (Name(reader, to, t.Destination, token) != NameState.Exact ||
                NewFileObservation.ReadAccess(reader, to) != t.Original.Access) return false;
            using var input = reader.OpenRead(to);
            return SftpReplacement.SaveCandidate(input, null, destination, digest =>
                Connect(t, secret, token, (other, _, _, path) =>
                    Name(other, path, t.Destination, token) == NameState.Exact &&
                    SftpEditBase.Matches(other, path, Convert.ToHexString(digest), t.Original.Access, token) &&
                    endpoint.Pin() == pin), token);
        });
        if (!saved) throw new SftpCreate.Rejected("이동한 파일의 내용 또는 권한을 확인하지 못했습니다.");
    }
}
