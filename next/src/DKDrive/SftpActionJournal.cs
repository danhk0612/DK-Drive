using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DKDrive;

internal sealed class SftpActionJournal(MountPlan plan, Profile profile)
{
    internal sealed record Ticket(Guid Id, string Source, string Destination, bool Deletion,
        DateTime CreatedUtc, SftpEditBase Original, string DestinationHash);

    static readonly JsonSerializerOptions Format = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    readonly string state = plan.CachePath(profile);
    string Folder => Path.Combine(state, "file-actions");
    internal bool Incomplete { get; private set; }

    string Checked(string file)
    {
        var path = Path.Combine(Folder, file);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        return path;
    }

    static string Key(Guid id) => id != Guid.Empty ? id.ToString("N") : throw new RecoveryChanged();
    byte[] Purpose(Guid id) => StageReceipt.Binding(profile.Id, Path.GetFileName(state), "file-action-v1\0" + Key(id));

    internal FileStream Lease()
    {
        RecoveryItem.CheckWorkPath(plan.Root, Folder);
        Directory.CreateDirectory(Folder);
        return new FileStream(Checked("active.lock"), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal string CopyPath(Guid id) => Checked(Key(id) + ".copy");

    string[] Records()
    {
        RecoveryItem.CheckWorkPath(plan.Root, Folder);
        try { return Directory.GetFileSystemEntries(Folder, "*.ticket"); }
        catch (DirectoryNotFoundException) { return []; }
    }

    internal bool HasHistory() => Records().Length != 0;

    internal List<Ticket> History()
    {
        Incomplete = false;
        var items = new List<Ticket>();
        foreach (string file in Records())
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id) ||
                    Path.GetFileName(file) != Key(id) + ".ticket") throw new RecoveryChanged();
                using var held = Read(id, out var ticket);
                items.Add(ticket);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException
                or JsonException or ArgumentException or FormatException)
            {
                Incomplete = true;
            }
        }
        return items.OrderByDescending(t => t.CreatedUtc).ThenBy(t => t.Id).ToList();
    }

    void Validate(Ticket ticket, Guid id)
    {
        if (profile.Id == Guid.Empty || ticket.Id != id || ticket.CreatedUtc.Kind != DateTimeKind.Utc ||
            string.IsNullOrEmpty(ticket.Source) || string.IsNullOrEmpty(ticket.Destination) ||
            string.IsNullOrEmpty(ticket.DestinationHash) || ticket.Original == null)
            throw new RecoveryChanged();
    }

    internal FileStream Read(Guid id, out Ticket ticket)
    {
        var held = File.OpenRead(Checked(Key(id) + ".ticket"));
        try
        {
            if (held.Length is < 1 or > 65536) throw new RecoveryChanged();
            var data = new byte[held.Length];
            held.ReadExactly(data);
            var bytes = ProtectedData.Unprotect(data, Purpose(id), DataProtectionScope.CurrentUser);
            ticket = JsonSerializer.Deserialize<Ticket>(bytes, Format) ?? throw new RecoveryChanged();
            Validate(ticket, id);
            held.Position = 0;
            return held;
        }
        catch { held.Dispose(); throw; }
    }

    internal FileStream Begin(Ticket ticket)
    {
        Validate(ticket, ticket.Id);
        if (Spent(ticket.Id)) throw new RecoveryChanged();
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(ticket, Format),
            Purpose(ticket.Id), DataProtectionScope.CurrentUser);
        if (bytes.Length > 65536) throw new RecoveryChanged();
        using (var output = new FileStream(Checked(Key(ticket.Id) + ".ticket"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None))
        {
            output.Write(bytes);
            output.Flush(true);
        }
        var held = Read(ticket.Id, out var actual);
        if (actual == ticket) return held;
        held.Dispose();
        throw new RecoveryChanged();
    }

    internal bool Spent(Guid id)
    {
        // Any marker, including an interrupted write, blocks replay after a crash.
        try { File.GetAttributes(Checked(Key(id) + ".restore")); return true; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    // Caller holds Lease. A folder rename must not let an old restore
    // ticket claim a different file at its former destination.
    internal bool BlocksFolderChange(string from, string? to, CancellationToken token)
    {
        var history = History();
        if (Incomplete) return true;
        var newer = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in history)
        {
            token.ThrowIfCancellationRequested();
            bool Below(string folder) => item.Destination.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
                item.Destination.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
            if ((Below(from) || to != null && Below(to)) &&
                !newer.Contains(item.Destination) && !Spent(item.Id)) return true;
            newer.Add(item.Source);
            newer.Add(item.Destination);
        }
        return false;
    }

    internal void ReserveRestore(Guid id)
    {
        using var marker = new FileStream(Checked(Key(id) + ".restore"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        marker.WriteByte(1);
        marker.Flush(true);
    }
}
