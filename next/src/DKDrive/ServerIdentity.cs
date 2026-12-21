using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DKDrive;

record ServerIdentity(string Algorithm, string PublicKey)
{
    public string Fingerprint => "SHA256:" + Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(PublicKey))).TrimEnd('=');

    public static string Address(Profile p) => p.Port == 22 ? p.Host.Trim('[', ']') : $"[{p.Host.Trim('[', ']')}]:{p.Port}";

    public static string TrustFile(string root, Profile p)
    {
        var id = SHA256.HashData(Encoding.UTF8.GetBytes(Address(p).ToLowerInvariant()));
        return Path.Combine(root, "trust", Convert.ToHexString(id) + ".hosts");
    }

    // SSH public keys contain length-prefixed fields. Check the envelope before
    // choosing an algorithm. The SSH client still verifies the actual host key.
    static bool ValidKey(string algorithm, string encoded)
    {
        var bytes = new byte[8192];
        if (!Convert.TryFromBase64String(encoded, bytes, out int size) || size <= 24) return false;
        int offset = 0;
        ReadOnlySpan<byte> Field()
        {
            if (size - offset < 4) return [];
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset));
            offset += 4;
            if (length <= 0 || length > size - offset) return [];
            offset += length;
            return bytes.AsSpan(offset - length, length);
        }
        if (!Field().SequenceEqual(Encoding.ASCII.GetBytes(algorithm))) return false;
        bool valid = algorithm switch
        {
            "ssh-ed25519" => Field().Length == 32,
            "ssh-rsa" => !Field().IsEmpty && !Field().IsEmpty,
            "ecdsa-sha2-nistp256" => Field().SequenceEqual("nistp256"u8) && Field().Length == 65,
            "ecdsa-sha2-nistp384" => Field().SequenceEqual("nistp384"u8) && Field().Length == 97,
            "ecdsa-sha2-nistp521" => Field().SequenceEqual("nistp521"u8) && Field().Length == 133,
            _ => false
        };
        return valid && offset == size;
    }

    internal static ServerIdentity? ParseSaved(string text, Profile p)
    {
        var line = text.Trim();
        if (line.Contains('\r') || line.Contains('\n')) return null;
        var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 3 || !fields[0].Equals(Address(p), StringComparison.OrdinalIgnoreCase) ||
            !ValidKey(fields[1], fields[2])) return null;
        return new(fields[1], fields[2]);
    }

    public static string TrustedAlgorithms(string file, Profile p)
    {
        var saved = ParseSaved(File.ReadAllText(file), p) ??
            throw new IOException("등록된 서버 지문을 읽을 수 없습니다. 서버 주소와 포트, 등록 기록을 확인하세요.");
        return saved.Algorithm switch
        {
            "ssh-ed25519" or "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521" => saved.Algorithm,
            "ssh-rsa" => "rsa-sha2-512 rsa-sha2-256",
            _ => throw new IOException("등록된 서버 키 형식을 지원하지 않습니다.")
        };
    }

    public void Save(string root, Profile p)
    {
        var path = TrustFile(root, p);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(file);
        writer.WriteLine($"{Address(p)} {Algorithm} {PublicKey}");
    }

    internal static async Task<bool> MatchesSavedKey(string root, Profile p) =>
        await CompareSavedKey(root, p) is { } keys && keys.Saved == keys.Current;

    internal static async Task<(ServerIdentity Saved, ServerIdentity Current)?> CompareSavedKey(string root, Profile p)
    {
        var file = TrustFile(root, p);
        if (!File.Exists(file)) return null;
        var saved = ParseSaved(await File.ReadAllTextAsync(file), p);
        if (saved == null) return null;
        string family = saved.Algorithm switch
        {
            "ssh-ed25519" => "ed25519",
            "ssh-rsa" => "rsa",
            "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521" => "ecdsa",
            _ => ""
        };
        if (family == "") return null;
        return (saved, await Read(p, family));
    }

    public static async Task<ServerIdentity> Read(Profile p, string? savedType = null)
    {
        var exe = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keyscan.exe");
        if (!File.Exists(exe)) throw new IOException("서버 지문 확인에 Windows OpenSSH 클라이언트가 필요합니다.");
        if (Uri.CheckHostName(p.Host) == UriHostNameType.Unknown || p.Host.StartsWith('-') || p.Host.Contains(','))
            throw new IOException("서버 주소를 확인하세요.");
        var cmd = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-T", savedType == null ? "8" : "2", "-p", p.Port.ToString(), "-t", savedType ?? "ed25519,ecdsa,rsa", p.Host.Trim('[', ']') }
        };
        using var child = Process.Start(cmd)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException) { if (!child.HasExited) child.Kill(); throw; }
        await error;
        var lines = (await output).Split('\n').Select(line => line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        foreach (string algorithm in new[] { "ssh-ed25519", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521", "ssh-rsa" })
            foreach (var parts in lines)
                if (parts.Length == 3 && parts[1] == algorithm && ValidKey(algorithm, parts[2]))
                    return new(algorithm, parts[2]);
        throw new IOException("서버 공개키를 확인하지 못했습니다. SFTP 주소와 포트를 확인하세요.");
    }
}

record DavAddress(string Host, int Port, bool Https, string Folder)
{
    internal const string FolderError = "폴더명과 양끝의 //, . 또는 .. 경로를 확인하세요.";

    internal static bool ValidFolder(string path)
    {
        // The mount URL adds one leading and trailing slash. Never silently collapse extras.
        if (path.StartsWith("//", StringComparison.Ordinal) || path.EndsWith("//", StringComparison.Ordinal) ||
            path.Contains('\\') || path.Split('/').Any(s => s is "." or "..")) return false;
        for (int i = 0; i < path.Length;)
        {
            if (!Rune.TryGetRuneAt(path, i, out var rune) || Rune.IsControl(rune)) return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    // UnescapeDataString leaves invalid UTF-8 escapes in place. Encoding that
    // text again would turn the original bytes into a different folder name.
    static bool ValidEscapes(string path)
    {
        int i = path.IndexOf('%');
        if (i < 0) return true;
        var bytes = new byte[path.Length / 3];
        while (i < path.Length)
        {
            if (!Uri.IsHexEncoding(path, i)) { i++; continue; }
            int count = 0;
            do
            {
                byte value = (byte)Uri.HexUnescape(path, ref i);
                if (value == '/') return false;
                bytes[count++] = value;
            }
            while (i < path.Length && Uri.IsHexEncoding(path, i));
            if (!System.Text.Unicode.Utf8.IsValid(bytes.AsSpan(0, count))) return false;
        }
        return true;
    }

    static bool UnsupportedHostText(string text) =>
        text.Contains('%') || text.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

    // UriBuilder can interpret host text as credentials, path or port. Scoped
    // IPv6 addresses also lose their zone when serialized with AbsoluteUri.
    internal static bool ValidHost(string host)
    {
        if (string.IsNullOrEmpty(host) || UnsupportedHostText(host) ||
            Uri.CheckHostName(host) == UriHostNameType.Unknown) return false;
        try
        {
            var uri = new UriBuilder("https", host).Uri;
            return uri.IdnHost.Length > 0 && uri.UserInfo == "" && uri.AbsolutePath == "/";
        }
        catch (UriFormatException) { return false; }
    }

    public static DavAddress? Parse(string input)
    {
        string address = input.Trim();
        if (address.Contains('\\') || address.Any(char.IsControl) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !address.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase)
            || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || uri.Port < 1 || uri.Host == "") return null;

        // Uri.AbsolutePath has already resolved dot segments. Inspect the original
        // path and decode once so a literal "%2F" entered as "%252F" stays a name.
        int start = address.IndexOf('/', uri.Scheme.Length + 3);
        string authority = address[(uri.Scheme.Length + 3)..(start < 0 ? address.Length : start)];
        if (authority.Contains('@') || authority.EndsWith(':') || UnsupportedHostText(authority)) return null;
        string raw = start < 0 ? "/" : address[start..];
        if (!ValidEscapes(raw)) return null;
        var path = Uri.UnescapeDataString(raw);
        if (!ValidFolder(path)) return null;
        try
        {
            string host = uri.IdnHost;
            return ValidHost(host) ? new(host, uri.Port, uri.Scheme == "https", path) : null;
        }
        catch (UriFormatException) { return null; }
    }
}
