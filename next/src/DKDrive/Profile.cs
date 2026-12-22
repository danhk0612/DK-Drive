namespace DKDrive;

record Profile
{
    public Profile() { }

    // A saved endpoint must not inherit a new registration's SFTP/22 defaults.
    [System.Text.Json.Serialization.JsonConstructor]
    internal Profile(string protocol = "", int port = 0)
    {
        Protocol = protocol;
        Port = port;
    }

    // Only a new registration may generate an identity. Loading must reuse the stored cache owner.
    [System.Text.Json.Serialization.JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Drive { get; init; } = "";
    public string Name { get; init; } = "";
    public string Protocol { get; init; } = "SFTP";
    public string Host { get; init; } = "";
    public string Folder { get; init; } = "";
    public string User { get; init; } = "";
    public string Key { get; init; } = "";
    public string Cache { get; init; } = "full";
    public bool Auto { get; init; } = false;
    public bool ReadOnly { get; init; } = true;
    // Older product registrations were read-only. Development registrations
    // already allowed local edits, even when server writes were disabled.
#if DK_DEVELOPMENT
    public bool PcEditing { get; init; } = true;
#else
    public bool PcEditing { get; init; }
#endif
    public bool ExplorerWrites { get; init; }
    internal bool LocalReadOnly => Protocol != "SFTP" || ReadOnly && !PcEditing;
    internal bool WritesOnConnect => Protocol == "SFTP" && !ReadOnly && ExplorerWrites;
    internal bool AllowExplorerWrites(bool requested, bool automatic, bool checkingKey, bool recovering) =>
        requested && Protocol == "SFTP" && !ReadOnly && !automatic && !checkingKey && !recovering;
    public bool Https { get; init; } = true;
    public bool Network { get; init; } = true;
    public int Port { get; init; } = 22;
    public int SizeGB { get; init; } = 10;
    public int VerifiedGB { get; init; } = 10;
    public int VerifiedDays { get; init; } = 30;
    public int Hours { get; init; } = 1;
    public int WriteBack { get; init; } = 1;
    public int DirTime { get; init; } = 30;
    public int BufferMB { get; init; } = 32;
    public int Transfers { get; init; } = 0;
    public int Bandwidth { get; init; } = 0;
    public int Timeout { get; init; } = 0;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int SftpRequests { get; init; }
    public string Usage { get; init; } = "";
    public int PresetVersion { get; init; }
    public string Secret { get; init; } = "";
    public string Obscured { get; init; } = "";
    internal bool CanCompareFiles => Port is >= 1 and <= 65535 &&
        (Protocol == "SFTP" || (Protocol == "WebDAV" && Https));

    internal bool SameLogin(Profile other) =>
        Protocol == other.Protocol && Host.Equals(other.Host, StringComparison.OrdinalIgnoreCase) &&
        Port == other.Port && User == other.User && Secret == other.Secret &&
        (Protocol == "SFTP" ? Key.Equals(other.Key, StringComparison.OrdinalIgnoreCase) : Https == other.Https);

    public override string ToString() => Drive;

    public bool Matches(string query) => new[] { Drive, Name, Protocol, Host }
        .Any(s => s.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));

    public static List<Profile> Examples() =>
    [
        new() { Drive="Z:", Name="개인 NAS", Protocol="WebDAV", Port=443, Host="nas.example.com" },
        new() { Drive="Y:", Name="회사 서버", Host="192.168.0.10" },
        new() { Drive="X:", Name="개발 서버", Host="dev.example.com" },
        new() { Drive="W:", Name="백업 NAS", Protocol="WebDAV", Port=443, Host="backup.example.com" },
        new() { Drive="V:", Name="테스트 서버", Host="192.168.0.20" }
    ];
}
