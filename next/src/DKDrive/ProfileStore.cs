using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("DKDrive.Tests")]
namespace DKDrive;

sealed class ProfileStore(string root)
{
    public static readonly string Home = Path.Combine(
#if DK_DEVELOPMENT
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DK-Drive", "Next-Development");
#else
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DK-Drive", "Next");
#endif
    readonly string path = Path.Combine(root, "profiles.dat");

    public string Root => root;
    public string RecoveryRoot => Path.Combine(root, "recovery");
    string PolicyFile => Path.Combine(root, "recovery-policy.txt");
    public RecoveryPolicy Policy
    {
        get
        {
            string text;
            try { text = File.ReadAllText(PolicyFile); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return RecoveryPolicy.Ask; }
            return ParsePolicy(text);
        }
        set => SaveFile(PolicyFile, System.Text.Encoding.UTF8.GetBytes(value.ToString()));
    }

    internal RecoveryPolicy PendingAction(bool interactive, bool requestedReview)
    {
        if (!interactive) return RecoveryPolicy.Hold;
        RecoveryPolicy policy;
        try { policy = Policy; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Keep the saved preference intact. Manual review can still offer local recovery.
            policy = RecoveryPolicy.Hold;
        }
        return requestedReview && policy == RecoveryPolicy.Hold ? RecoveryPolicy.Ask : policy;
    }

    // Enum.TryParse also accepts comma-separated names and numeric values.
    internal static RecoveryPolicy ParsePolicy(string text) => text.Trim() switch
    {
        nameof(RecoveryPolicy.Hold) => RecoveryPolicy.Hold,
        nameof(RecoveryPolicy.Copy) => RecoveryPolicy.Copy,
        _ => RecoveryPolicy.Ask
    };

    // The path and digest belong to a verified match, never to a transfer decision.
    // Bind the protected digest to the exact profile, target and relative path.
    internal byte[]? WorkBaseline(string identity, byte[]? matched)
    {
        var key = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity));
        var directory = Path.Combine(root, "work-history");
        var file = Path.Combine(directory, Convert.ToHexString(key) + ".dat");
        try
        {
            RecoveryItem.CheckWorkPath(directory, file);
            byte[]? previous = null;
            try
            {
                using var source = File.OpenRead(file);
                if (source.Length is <= 0 or > 4096) return null;
                var data = new byte[source.Length];
                source.ReadExactly(data);
                previous = ProtectedData.Unprotect(data, key, DataProtectionScope.CurrentUser);
                if (previous.Length != SHA256.HashSizeInBytes) return null;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            if (matched != null && (previous == null || !previous.SequenceEqual(matched)))
            {
                var encrypted = ProtectedData.Protect(matched, key, DataProtectionScope.CurrentUser);
                RecoveryItem.CheckWorkPath(directory, file);
                new ProfileStore(directory).SaveFile(file, encrypted);
            }
            return previous;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // History is optional. Keep inaccessible or malformed records intact.
            return null;
        }
    }

    void SaveFile(string destination, byte[] data)
    {
        Directory.CreateDirectory(root);
        // A previous interrupted save may still own the old fixed .tmp name.
        string temp = destination + "." + Path.GetRandomFileName() + ".tmp";
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                file.Write(data);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, destination, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    static readonly JsonSerializerOptions ProfileOptions = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true
    };

    static bool HasValidIds(List<Profile> profiles)
    {
        var ids = new HashSet<Guid>();
        return profiles.All(p => p != null && p.Id != Guid.Empty && ids.Add(p.Id));
    }

    public List<Profile> Load()
    {
        byte[] encrypted;
        try { encrypted = File.ReadAllBytes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
        var bytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try
        {
            var profiles = JsonSerializer.Deserialize<List<Profile>>(bytes, ProfileOptions);
            if (profiles == null || !HasValidIds(profiles)) throw new JsonException();
            return profiles;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Save(List<Profile> profiles)
    {
        if (!HasValidIds(profiles)) throw new IOException("드라이브 등록 ID가 비어 있거나 중복됩니다.");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(profiles);
        try
        {
            var encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            SaveFile(path, encrypted);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static bool ValidDrive(string drive) =>
        drive.Length == 2 && char.IsAsciiLetter(drive[0]) && drive[1] == ':';

    public static bool Occupied(Profile p, IEnumerable<Profile> profiles) =>
        profiles.Any(x => x.Id != p.Id && x.Drive.Equals(p.Drive, StringComparison.OrdinalIgnoreCase))
        || Environment.GetLogicalDrives().Any(d => d.StartsWith(p.Drive, StringComparison.OrdinalIgnoreCase));
}
