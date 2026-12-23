#nullable disable
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using DKDrive;
using System.Security.Cryptography;
using System.Xml.Linq;
using System.Text;

// Keep the SFTP backend alive between Windows directory callbacks.
// This private read-only HTTP endpoint never receives the SFTP password.
sealed class Reader(int port) : IDisposable
{
    readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
        Timeout = TimeSpan.FromSeconds(10)
    };
#if DK_DEVELOPMENT
    readonly string token;
    internal Reader(int port, string token) : this(port) => this.token = token;
    static readonly XNamespace Dav = "DAV:";

    HttpResponseMessage Request(string relative, bool directory)
    {
        var path = string.Join('/', relative.Split('\\').Select(Uri.EscapeDataString));
        if (directory && path.Length > 0) path += "/";
        using var request = new HttpRequestMessage(directory ? new HttpMethod("PROPFIND") : HttpMethod.Get, path);
        request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("trial:" + token)));
        if (directory) request.Headers.Add("Depth", "1");
        var response = http.Send(request, directory ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == (directory ? HttpStatusCode.MultiStatus : HttpStatusCode.OK)) return response;
        response.Dispose();
        throw new IOException("Unverified read");
    }

    public Entry[] List(string relative)
    {
        using var response = Request(relative, true);
        using var xml = response.Content.ReadAsStream();
        var result = new List<Entry>();
        bool parent = false;
        var root = XDocument.Load(xml).Root;
        if (root?.Name != Dav + "multistatus") throw new IOException("Invalid listing");
        foreach (var item in root.Elements(Dav + "response"))
        {
            string raw = item.Element(Dav + "href")?.Value ?? throw new IOException();
            if (!raw.StartsWith('/') || raw.StartsWith("//")) throw new IOException("Untrusted path");
            string name = Uri.UnescapeDataString(raw.Trim('/')).Replace('/', '\\');
            var matches = item.Elements(Dav + "propstat")
                .Where(p => p.Element(Dav + "status")?.Value.Contains(" 200 ") == true).ToArray();
            if (matches.Length != 1) throw new IOException("Unverified listing entry");
            var props = matches[0].Element(Dav + "prop") ?? throw new IOException("Missing properties");
            var type = props.Element(Dav + "resourcetype") ?? throw new IOException("Missing type");
            bool dir = type.Element(Dav + "collection") != null;
            if (name == relative)
            {
                if (parent || !dir) throw new IOException("Invalid directory");
                parent = true;
                continue;
            }
            if (Path.GetDirectoryName(name) != relative) throw new IOException("Outside requested folder");
            long size = 0;
            if (!dir && (!long.TryParse(props.Element(Dav + "getcontentlength")?.Value, out size) || size < 0))
                throw new IOException("Invalid file length");
            result.Add(new Entry(Path.GetFileName(name), dir, size));
        }
        if (!parent) throw new IOException("Missing directory");
        return result.ToArray();
    }

#endif
    internal bool VerifyDownloads { get; init; }
    // Query the running rclone process with its fixed, authenticated remote.
    // Only direct children may enter the WinFsp directory view.
    public Entry[] ListRemote(string relative, string fs, int control, string secret, CancellationToken cancel = default)
    {
        if (relative.Length != 0 && relative.Split('\\').Any(MountPlan.AmbiguousWindowsName))
            throw new IOException("Invalid listing path");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{control}/operations/list");
        request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("dk:" + secret)));
        var body = new { fs, remote = relative.Replace('\\', '/'), opt = new { noMimeType = true } };
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = http.Send(request, cancel);
        response.EnsureSuccessStatusCode();
        using var data = response.Content.ReadAsStream();
        return ParseListing(data, body.remote);
    }

    internal static Entry[] ParseListing(Stream data, string remote)
    {
        string prefix = remote.Length == 0 ? "" : remote + "/";
        using var json = JsonDocument.Parse(data);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("list", out var items) ||
            items.ValueKind != JsonValueKind.Array) throw new IOException("Missing list");
        var entries = new Entry[items.GetArrayLength()];
        int index = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("Name", out var name) || name.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("Path", out var path) || path.ValueKind != JsonValueKind.String)
                throw new IOException("Invalid remote listing entry");
            string leaf = name.GetString();
            if (!path.ValueEquals(prefix.Length == 0 ? leaf : prefix + leaf) || MountPlan.AmbiguousWindowsName(leaf) ||
                !item.TryGetProperty("IsDir", out var dir) || dir.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !item.TryGetProperty("Size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out long length) || (!dir.GetBoolean() && length < 0))
                throw new IOException("Invalid remote listing entry");
            ulong modified = 0;
            if (item.TryGetProperty("ModTime", out var stamp) && stamp.ValueKind == JsonValueKind.String &&
                stamp.TryGetDateTimeOffset(out var time) && time.UtcDateTime >= DateTime.FromFileTimeUtc(0))
                modified = (ulong)time.UtcDateTime.ToFileTimeUtc();
            entries[index++] = new Entry(leaf, dir.GetBoolean(), dir.GetBoolean() ? 0 : length, modified);
        }
        return entries;
    }

    internal class RevisionChanged() : IOException("Server file changed during read");
    internal sealed class LengthChanged() : RevisionChanged;

#if DK_DEVELOPMENT
    public string Fetch(string relative, string path, long expected)
    {
        using var response = Request(relative, false);
        return Save(response, path, expected);
    }

#endif
    // Read one object using the same pinned remote as operations/list. The
    // remote selector never comes from a Windows file name.
    public string FetchRemote(string relative, string path, long expected, string fs, int control, string secret, CancellationToken cancel = default)
    {
        using var response = OpenRemote(relative, fs, control, secret, cancel);
        return Save(response, path, expected, cancel, VerifyDownloads
            ? hash => ConfirmRemote(response, hash, relative, expected, fs, control, secret, cancel) : null);
    }

    public byte[] FetchSmall(string relative, long expected, string fs, int control, string secret, CancellationToken cancel = default)
    {
        if (expected is < 0 or > 65536) throw new IOException("Invalid memory read");
        using var response = OpenRemote(relative, fs, control, secret, cancel);
        if (response.Content.Headers.ContentLength is long length && length != expected)
            throw new LengthChanged();
        using var input = response.Content.ReadAsStream();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(http.Timeout);
        var bytes = new byte[(int)expected];
        try { input.ReadExactlyAsync(bytes, timeout.Token).AsTask().GetAwaiter().GetResult(); }
        catch (EndOfStreamException) { throw new LengthChanged(); }
        if (input.ReadAsync(new byte[1].AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult() != 0)
            throw new LengthChanged();
        cancel.ThrowIfCancellationRequested();
        if (VerifyDownloads)
        {
            // Bound the whole verification pass even if the sender trickles bytes.
            timeout.CancelAfter(http.Timeout);
            ConfirmRemote(response, SHA256.HashData(bytes), relative, expected, fs, control, secret, timeout.Token);
        }
        return bytes;
    }

    // An in-place edit can leave both length and modification time unchanged.
    // Reopen the pinned object and hash it without keeping a second copy.
    void ConfirmRemote(HttpResponseMessage read, byte[] hash, string relative, long expected, string fs,
        int control, string secret, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var current = OpenRemote(relative, fs, control, secret, cancel);
        if (current.Content.Headers.ContentLength is long size && size != expected) throw new LengthChanged();
        if (current.Content.Headers.LastModified != read.Content.Headers.LastModified) throw new RevisionChanged();
        using var input = current.Content.ReadAsStream();
        if (!CryptographicOperations.FixedTimeEquals(hash, HashBody(input, expected, cancel)))
            throw new RevisionChanged();
        cancel.ThrowIfCancellationRequested();
    }

    // One response per sequential open. Never serve file bytes from the listing.
    internal sealed class RemoteRead : IDisposable
    {
        readonly Func<long, HttpResponseMessage> open;
        readonly CancellationToken session;
        readonly Action<CancellationToken> timeout;
        readonly DateTimeOffset? modified;
        HttpResponseMessage current;
        long position;
        internal long Length { get; }
        internal ulong LastWrite => modified is { } stamp && stamp.UtcDateTime >= DateTime.FromFileTimeUtc(0)
            ? (ulong)stamp.UtcDateTime.ToFileTimeUtc() : 0;

        internal RemoteRead(Func<long, HttpResponseMessage> open, CancellationToken session, Action<CancellationToken> timeout = null)
        {
            this.open = open;
            this.session = session;
            this.timeout = timeout;
            current = open(0);
            if (current.StatusCode != HttpStatusCode.OK || current.Content.Headers.ContentLength is not long size)
            {
                current.Dispose();
                throw new IOException("Missing file length");
            }
            Length = size;
            modified = current.Content.Headers.LastModified;
        }

        readonly Lock sync = new();
        internal int Read(long offset, byte[] buffer, int count)
        {
            lock (sync)
            {
                session.ThrowIfCancellationRequested();
                if (current == null) throw new IOException("Closed read");
                if (offset >= Length || count == 0) return 0;
                try
                {
                    if (offset != position)
                    {
                        current.Dispose();
                        current = open(offset);
                        var headers = current.Content.Headers;
                        var range = headers.ContentRange;
                        if (modified == null || headers.LastModified != modified ||
                            headers.ContentLength != Length - offset ||
                            (offset == 0 ? current.StatusCode != HttpStatusCode.OK :
                                current.StatusCode != HttpStatusCode.PartialContent ||
                                range?.Unit != "bytes" || range.From != offset ||
                                range.To != Length - 1 || range.Length != Length))
                            throw new RevisionChanged();
                        position = offset;
                    }
                    int wanted = (int)Math.Min(Length - offset, count);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    current.Content.ReadAsStream().ReadExactlyAsync(buffer.AsMemory(0, wanted), timeout.Token)
                        .AsTask().GetAwaiter().GetResult();
                    session.ThrowIfCancellationRequested();
                    position += wanted;
                    return wanted;
                }
                catch (Exception error)
                {
                    if (error is OperationCanceledException && !session.IsCancellationRequested) timeout?.Invoke(session);
                    current?.Dispose();
                    current = null;
                    throw;
                }
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                current?.Dispose();
                current = null;
            }
        }
    }

    internal RemoteRead OpenStream(string relative, string fs, int control, string secret, CancellationToken token,
        Action<CancellationToken> timeout) =>
        new(offset => OpenRemote(relative, fs, control, secret, token, offset), token, timeout);

    HttpResponseMessage OpenRemote(string relative, string fs, int control, string secret, CancellationToken cancel, long offset = 0)
    {
        if (fs.Length < 35 || !fs.StartsWith("dk", StringComparison.Ordinal) || fs[34] != ':' ||
            !Guid.TryParseExact(fs.AsSpan(2, 32), "N", out _) || fs.AsSpan(35).IndexOfAny('[', ']') >= 0 ||
            relative.Split('\\').Any(MountPlan.AmbiguousWindowsName))
            throw new IOException("Invalid read path");
        string target = string.Join('/', relative.Split('\\').Select(Uri.EscapeDataString));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"http://127.0.0.1:{control}/[{Uri.EscapeDataString(fs)}]/{target}");
        request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("dk:" + secret)));
        if (offset > 0) request.Headers.Range = new(offset, null);
        var response = http.Send(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (response.StatusCode == (offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)) return response;
        response.Dispose();
        throw new IOException("Object unavailable");
    }

    // Unlike FILE_FLAG_DELETE_ON_CLOSE, this disposition can be cleared after
    // the complete response has reached disk. A terminated reader runs no catch.
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref int info, uint size);

    internal static void SetTemporary(FileStream stream, bool temporary)
    {
        const int FileDispositionInfo = 4;
        int delete = temporary ? 1 : 0;
        if (!SetFileInformationByHandle(stream.SafeFileHandle, FileDispositionInfo, ref delete, sizeof(int)))
            throw new IOException("임시 파일의 보관 상태를 설정하지 못했습니다.",
                new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
    }

    byte[] HashBody(Stream input, long expected, CancellationToken cancel, Stream output = null)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[(int)Math.Clamp(expected, 1, 65536)];
        long remaining = expected;
        while (true)
        {
            idle.CancelAfter(http.Timeout);
            int count = input.ReadAsync(buffer.AsMemory(), idle.Token).AsTask().GetAwaiter().GetResult();
            if (count == 0) break;
            if (count > remaining) throw new LengthChanged();
            remaining -= count;
            sha.AppendData(buffer, 0, count);
            output?.Write(buffer, 0, count);
        }
        if (remaining != 0) throw new LengthChanged();
        return sha.GetHashAndReset();
    }

    string Save(HttpResponseMessage response, string path, long expected, CancellationToken cancel = default,
        Action<byte[]> confirm = null)
    {
        if (response.Content.Headers.ContentLength is long length && length != expected)
            throw new LengthChanged();
        using var input = response.Content.ReadAsStream();
        string tmp = Path.Combine(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N"));
        byte[] digest;
        var output = new FileInfo(tmp).Create(FileMode.CreateNew,
            FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.ReadAttributes | FileSystemRights.Synchronize,
            FileShare.None, 4096, FileOptions.None, null);
        bool pendingDelete = false;
        try
        {
            using (output)
            {
                SetTemporary(output, true);
                pendingDelete = true;
                digest = HashBody(input, expected, cancel, output);
                if (output.Length != expected) throw new IOException("Incomplete file");
                cancel.ThrowIfCancellationRequested();
                if (confirm != null && expected > 65536)
                {
                    // The first stream is complete. Only the flush touches output
                    // while the independent second pass verifies the digest.
                    var flush = Task.Run(() => output.Flush(true));
                    try { confirm(digest); }
                    finally { flush.GetAwaiter().GetResult(); }
                }
                else
                {
                    output.Flush(true);
                    confirm?.Invoke(digest);
                }
                cancel.ThrowIfCancellationRequested();
                SetTemporary(output, false);
                pendingDelete = false;
            }
            cancel.ThrowIfCancellationRequested();
            File.Move(tmp, path);
            return Convert.ToHexString(digest);
        }
        catch
        {
            if (!pendingDelete) File.Delete(tmp);
            throw;
        }
    }

#if DK_DEVELOPMENT
    public void Invalidate(string parent, int control, string secret)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{control}/vfs/forget");
        request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("dk:" + secret)));
        if (parent != null) request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { { "dir", parent.Replace('\\', '/') } });
        using var response = http.Send(request);
        response.EnsureSuccessStatusCode();
        using var obj = System.Text.Json.JsonDocument.Parse(response.Content.ReadAsStream());
        if (!obj.RootElement.TryGetProperty("forgotten", out var forgotten) || forgotten.ValueKind != System.Text.Json.JsonValueKind.Array || parent != null && forgotten.GetArrayLength() == 0)
            throw new IOException("Listing invalidation not confirmed");
    }
#endif
    public void Dispose() => http.Dispose();
}
