using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DKDrive;
using Xunit;

// The drive picker also uses the session's free letters. Reserve them for mount tests.
[CollectionDefinition("SFTP mounts", DisableParallelization = true)]
public class MountCollection { }

[Collection("SFTP mounts")]
public class Loopback(Xunit.Abstractions.ITestOutputHelper output)
{
    sealed class LocalFact : FactAttribute
    {
        public LocalFact()
        {
            if (!File.Exists(Environment.GetEnvironmentVariable("DK_TEST_RCLONE")))
                Skip = "DK_TEST_RCLONE에 시험용 rclone.exe 경로가 필요합니다.";
        }
    }

    [System.Runtime.InteropServices.DllImport("mpr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int WNetGetConnection(string drive, System.Text.StringBuilder path, ref int size);

    static void CheckShare(Profile profile)
    {
        // Explorer displays the UNC share name for a network drive. VolumeLabel is empty.
        int size = 512;
        var path = new System.Text.StringBuilder(size);
        Assert.Equal(0, WNetGetConnection(profile.Drive, path, ref size));
        Assert.Equal($@"\\DK-{profile.Drive[0]}\{profile.Name}", path.ToString());
    }

    static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    static Process Server(string exe, string path, string type, int port, string password, params string[] args) =>
        Process.Start(ServerCommand(exe, path, type, port, password, args))!;

    static ProcessStartInfo ServerCommand(string exe, string path, string type, int port, string password, params string[] args)
    {
        var cmd = new ProcessStartInfo(exe) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true };
        foreach (var key in cmd.Environment.Keys.Where(k => k.StartsWith("RCLONE_")).ToList()) cmd.Environment.Remove(key);
        cmd.Environment["RCLONE_PASS"] = password;
        foreach (var a in new[] { "serve", type, path, "--addr", $"127.0.0.1:{port}", "--config", "NUL", "--user", "test" }.Concat(args))
            cmd.ArgumentList.Add(a);
        return cmd;
    }

    sealed class DavConditionsFact : FactAttribute
    {
        public DavConditionsFact()
        {
            if (Environment.GetEnvironmentVariable("DK_TEST_DAV_CONDITIONS") != "1" ||
                !File.Exists(Environment.GetEnvironmentVariable("DK_TEST_RCLONE")))
                Skip = "격리된 WebDAV 조건부 쓰기 시험을 별도로 선택해야 합니다.";
        }
    }

    // This is a capability gate. A server that ignores the condition must fail this test.
    [DavConditionsFact]
    public Task WebDavConditionalWriteSafety() => CheckWebDavConditions(move: false);

    [DavConditionsFact]
    public Task WebDavMoveSafety() => CheckWebDavConditions(move: true);

    async Task CheckWebDavConditions(bool move)
    {
        // Persist milestones separately from xUnit, which may lose output if the host stops.
        using var trace = OpenDavTrace();
        string method = move ? "MOVE" : "PUT";
        int? serverId = null;
        void Mark(string phase) => trace?.WriteLine(
            $"{DateTimeOffset.Now:O} testhost={Environment.ProcessId} rclone={serverId?.ToString() ?? "-"} {method} {phase}");
        Mark("setup");
        var root = Directory.CreateTempSubdirectory("dk-dav-conditions-");
        string At(string file) => Path.Combine(root.FullName, file);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        int port = FreePort();
        Process? server = null;
        try
        {
            var remote = Directory.CreateDirectory(At("server")).FullName;
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());
            using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now.AddHours(1));
            File.WriteAllText(At("cert.pem"), cert.ExportCertificatePem());
            File.WriteAllText(At("tls.pem"), rsa.ExportRSAPrivateKeyPem());
            server = Server(Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!, remote, "webdav", port,
                secret, "--dir-cache-time", "0s", "--cert", At("cert.pem"), "--key", At("tls.pem"));
            serverId = server.Id;
            Mark("started");
            server.BeginErrorReadLine();
            using var http = new HttpClient(new HttpClientHandler
            {
                UseProxy = false, AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, peer, _, errors) =>
                    peer != null && peer.RawData.SequenceEqual(cert.RawData) &&
                    (errors & ~System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) == 0
            }) { BaseAddress = new Uri($"https://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.Authorization = new("Basic",
                Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("test:" + secret)));
            await Task.Delay(600);
            if (server.HasExited) throw new IOException("시험 서버가 시작되지 않았습니다.");

            if (move)
            {
                await CheckMoves(http, root.FullName, remote, Mark);
                return;
            }

            await CheckPuts(http, root.FullName, remote, Mark);
        }
        finally
        {
            if (server is { HasExited: false }) { server.Kill(); await server.WaitForExitAsync(); }
            server?.Dispose();
            root.Delete(true);
            Mark("closed");
        }
    }

    async Task CheckPuts(HttpClient http, string local, string remote, Action<string> Mark)
    {
        async Task<int> Put(string name, byte[] bytes, string? tag)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, name) { Content = new ByteArrayContent(bytes) };
            if (tag == null) request.Headers.IfNoneMatch.Add(System.Net.Http.Headers.EntityTagHeaderValue.Any);
            else request.Headers.IfMatch.ParseAdd(tag);
            using var result = await http.SendAsync(request);
            return (int)result.StatusCode;
        }

        async Task<string> ReadTag(string name, byte[] expected)
        {
            using var response = await http.GetAsync(name);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expected, await response.Content.ReadAsByteArrayAsync());
            return StrongTag(response);
        }

        var failed = new List<string>();
        for (int round = 1; round <= 3; round++)
        foreach (string test in new[] { "invalid", "stale", "same-time", "existing", "current", "new", "race", "edit-race" })
        {
            string name = $"{round}-{test}.txt";
            Mark($"{round} {test} prepare");
            string path = Path.Combine(remote, name);
            byte[] baseline = "server"u8.ToArray(), edited = "client"u8.ToArray(), second = "second"u8.ToArray();
            File.WriteAllBytes(Path.Combine(local, name), edited);
            bool racing = test is "race" or "edit-race";
            string other = Path.Combine(local, name + ".second");
            if (racing || test == "current") File.WriteAllBytes(other, second);
            string? tag = null, currentTag = null;
            if (test is not ("new" or "race"))
            {
                File.WriteAllBytes(path, baseline);
                tag = await ReadTag(name, baseline);
                if (test == "invalid") tag = "\"different\"";
                if (test is "stale" or "same-time")
                {
                    var time = File.GetLastWriteTimeUtc(path);
                    baseline = test == "stale" ? "external-update"u8.ToArray() : "change"u8.ToArray();
                    File.WriteAllBytes(path, baseline);
                    File.SetLastWriteTimeUtc(path, test == "stale" ? time.AddSeconds(12) : time);
                    if (test == "same-time") Assert.Equal(time, File.GetLastWriteTimeUtc(path));
                    currentTag = await ReadTag(name, baseline);
                    Mark($"{round} {test} sameTag={tag == currentTag}");
                    output.WriteLine($"{name} sameTag={tag == currentTag}");
                }
                Assert.Equal(baseline, File.ReadAllBytes(path));
            }
            int[] codes;
            byte[]? actual;
            try
            {
                Mark($"{round} {test} send");
                codes = racing
                    ? await Task.WhenAll(Put(name, edited, tag), Put(name, second, tag))
                    : [await Put(name, edited, test == "existing" ? null : tag)];
            }
            finally
            {
                // Record independent evidence even if a response is lost. Never replay the request.
                try { actual = File.ReadAllBytes(path); }
                catch (FileNotFoundException) { actual = null; }
                string hash = actual == null ? "missing" : Convert.ToHexString(SHA256.HashData(actual));
                output.WriteLine($"{name} serverSHA256={hash}");
                Assert.Equal(edited, File.ReadAllBytes(Path.Combine(local, name)));
                if (racing || test == "current") Assert.Equal(second, File.ReadAllBytes(other));
            }
            if ((test is "current" or "edit-race" or "new" or "race") && actual != null)
                currentTag = await ReadTag(name, actual);
            bool ok = AcceptPut(test, codes, actual, baseline, edited, second, tag, currentTag);
            Mark($"{round} {test} HTTP={string.Join("/", codes)} expected={ok}");
            output.WriteLine($"{name} HTTP={string.Join("/", codes)} expected={ok}");
            if (!ok) failed.Add(name);
            if (!ok || test != "current") continue;

            // A second editor started from the old revision before the first PUT succeeded.
            // Its different payload must not replace the first editor's saved bytes.
            Mark($"{round} delayed send");
            int delayed;
            try { delayed = await Put(name, second, tag); }
            finally
            {
                Assert.Equal(edited, File.ReadAllBytes(Path.Combine(local, name)));
                Assert.Equal(second, File.ReadAllBytes(other));
                actual = File.ReadAllBytes(path);
                output.WriteLine($"{name} delayed serverSHA256={Convert.ToHexString(SHA256.HashData(actual))}");
            }
            var after = await ReadTag(name, actual);
            bool preserved = AcceptPut("delayed", [delayed], actual, baseline, edited, second, currentTag, after);
            Mark($"{round} delayed HTTP={delayed} expected={preserved}");
            output.WriteLine($"{name} delayed HTTP={delayed} expected={preserved}");
            if (!preserved) failed.Add(name + " delayed");
        }
        Assert.Empty(failed);
    }

    static string? ParseStrongTag(string? value) =>
        System.Net.Http.Headers.EntityTagHeaderValue.TryParse(value, out var tag) &&
        !tag.IsWeak && tag.Tag != "*" ? tag.Tag : null;

    static string StrongTag(HttpResponseMessage response)
    {
        if (response.Headers.NonValidated.TryGetValues("ETag", out var values) && values.Count == 1 &&
            ParseStrongTag(values.Single()) is { } tag) return tag;
        throw new IOException("단일 강한 ETag를 확인할 수 없습니다.");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("*", false)]
    [InlineData("W/\"v1\"", false)]
    [InlineData("\"v1\", \"v2\"", false)]
    [InlineData("v1", false)]
    [InlineData("\"v1\"", true)]
    [InlineData("\"a,b\"", true)]
    public void ConditionalPutRequiresSingleStrongTag(string? value, bool valid)
    {
        using var response = new HttpResponseMessage();
        if (value != null) response.Headers.TryAddWithoutValidation("ETag", value);
        if (valid) Assert.Equal(value, StrongTag(response));
        else Assert.Throws<IOException>(() => StrongTag(response));
        response.Headers.TryAddWithoutValidation("ETag", new[] { "\"v2\"", "\"v3\"" });
        Assert.Throws<IOException>(() => StrongTag(response));
    }

    static bool AcceptPut(string test, int[] codes, byte[]? actual, byte[] baseline, byte[] edited,
        byte[] second, string? previousTag, string? currentTag) =>
        actual != null && test switch
        {
            "current" => !string.IsNullOrEmpty(previousTag) && !string.IsNullOrEmpty(currentTag)
                && previousTag != currentTag && codes is [200 or 204] && actual.SequenceEqual(edited),
            "delayed" => !string.IsNullOrEmpty(previousTag) && previousTag == currentTag
                && codes is [412] && actual.SequenceEqual(edited),
            "edit-race" => !string.IsNullOrEmpty(previousTag) && !string.IsNullOrEmpty(currentTag)
                && previousTag != currentTag && ((codes is [200 or 204, 412] && actual.SequenceEqual(edited)) ||
                                                (codes is [412, 200 or 204] && actual.SequenceEqual(second))),
            "new" => ParseStrongTag(currentTag) != null && codes is [201] && actual.SequenceEqual(edited),
            "race" => ParseStrongTag(currentTag) != null &&
                ((codes is [201, 412] && actual.SequenceEqual(edited)) ||
                 (codes is [412, 201] && actual.SequenceEqual(second))),
            "stale" or "same-time" => !string.IsNullOrEmpty(previousTag) && !string.IsNullOrEmpty(currentTag)
                && previousTag != currentTag && codes is [412] && actual.SequenceEqual(baseline),
            "existing" or "invalid" => codes is [412] && actual.SequenceEqual(baseline),
            _ => false
        };

    [Theory]
    [InlineData("same-time", 412, 0, "change", "v1", false)]
    [InlineData("same-time", 412, 0, "change", "v2", true)]
    [InlineData("same-time", 201, 0, "client", "v1", false)]
    [InlineData("stale", 412, 0, "external-update", "v1", false)]
    [InlineData("stale", 412, 0, "external-update", null, false)]
    [InlineData("stale", 412, 0, "external-update", "v2", true)]
    [InlineData("stale", 412, 0, "client", "v2", false)]
    [InlineData("existing", 412, 0, "server", null, true)]
    [InlineData("invalid", 412, 0, "server", null, true)]
    [InlineData("invalid", 412, 0, null, null, false)]
    [InlineData("current", 200, 0, "client", "v2", true)]
    [InlineData("current", 204, 0, "client", "v2", true)]
    [InlineData("current", 201, 0, "client", "v2", false)]
    [InlineData("current", 200, 0, "client", "v1", false)]
    [InlineData("current", 204, 0, "client", null, false)]
    [InlineData("current", 204, 0, "server", "v2", false)]
    [InlineData("delayed", 412, 0, "client", "v1", true)]
    [InlineData("delayed", 412, 0, "client", "v2", false)]
    [InlineData("delayed", 412, 0, "second", "v1", false)]
    [InlineData("delayed", 204, 0, "client", "v1", false)]
    [InlineData("delayed", 412, 0, null, "v1", false)]
    [InlineData("new", 201, 0, "client", "\"v2\"", true)]
    [InlineData("new", 201, 0, "client", null, false)]
    [InlineData("new", 201, 0, "client", "W/\"v2\"", false)]
    [InlineData("new", 201, 0, "second", "\"v2\"", false)]
    [InlineData("new", 201, 0, null, "\"v2\"", false)]
    [InlineData("new", 201, 412, "client", "\"v2\"", false)]
    [InlineData("edit-race", 200, 412, "client", "v2", true)]
    [InlineData("edit-race", 412, 204, "second", "v2", true)]
    [InlineData("edit-race", 204, 412, "second", "v2", false)]
    [InlineData("edit-race", 412, 200, "client", "v2", false)]
    [InlineData("edit-race", 204, 204, "second", "v2", false)]
    [InlineData("edit-race", 412, 412, "server", "v1", false)]
    [InlineData("edit-race", 201, 412, "client", "v2", false)]
    [InlineData("edit-race", 204, 412, "client", "v1", false)]
    [InlineData("edit-race", 204, 412, "client", null, false)]
    [InlineData("edit-race", 204, 412, null, "v2", false)]
    [InlineData("edit-race", 204, 0, "client", "v2", false)]
    [InlineData("race", 201, 412, "client", "\"v2\"", true)]
    [InlineData("race", 412, 201, "second", "\"v2\"", true)]
    [InlineData("race", 201, 412, "client", null, false)]
    [InlineData("race", 412, 201, "second", null, false)]
    [InlineData("race", 201, 412, "client", "W/\"v2\"", false)]
    [InlineData("race", 412, 201, "second", "W/\"v2\"", false)]
    [InlineData("race", 201, 412, "second", "\"v2\"", false)]
    [InlineData("race", 412, 201, "client", "\"v2\"", false)]
    [InlineData("race", 201, 201, "client", "\"v2\"", false)]
    [InlineData("unknown", 412, 0, "server", null, false)]
    public void ConditionalPutRequiresDistinctRevisionAndExactBytes(string test, int firstCode,
        int secondCode, string? content, string? currentTag, bool expected)
    {
        int[] codes = secondCode == 0 ? [firstCode] : [firstCode, secondCode];
        var baseline = test switch { "same-time" => "change", "stale" => "external-update", _ => "server" };
        var utf8 = System.Text.Encoding.UTF8;
        Assert.Equal(expected, AcceptPut(test, codes, content == null ? null : utf8.GetBytes(content),
            utf8.GetBytes(baseline), "client"u8.ToArray(), "second"u8.ToArray(),
            test is "new" or "race" ? null : "v1", currentTag));
    }

    static StreamWriter? OpenDavTrace()
    {
        string? directory = Environment.GetEnvironmentVariable("DK_TEST_DAV_TRACE_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return null;
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new IOException("시험 기록용 폴더의 전체 경로를 확인하세요.");
        string file = Path.Combine(directory, $"dav-{Environment.ProcessId}-{Guid.NewGuid():N}.log");
        return new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            { AutoFlush = true };
    }

    async Task CheckMoves(HttpClient http, string local, string remote, Action<string> mark)
    {
        async Task<int> Move(string source, string destination)
        {
            using var request = new HttpRequestMessage(new HttpMethod("MOVE"), source);
            request.Headers.Add("Destination", new Uri(http.BaseAddress!, destination).AbsoluteUri);
            request.Headers.Add("Overwrite", "F");
            using var response = await http.SendAsync(request);
            return (int)response.StatusCode;
        }

        async Task Seed(string name, byte[] content)
        {
            var path = Path.Combine(remote, name);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                file.Write(content);
            // Wait only for the local fixture to become visible. Never retry a MOVE.
            for (int attempt = 0; attempt < 10; attempt++)
            {
                using var response = await http.GetAsync(name);
                if (response.StatusCode == HttpStatusCode.NotFound && attempt < 9)
                {
                    await Task.Delay(100);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                Assert.Equal(content, await response.Content.ReadAsByteArrayAsync());
                return;
            }
        }

        byte[]? Observe(string name)
        {
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine(remote, name));
                output.WriteLine($"{name} serverSHA256={Convert.ToHexString(SHA256.HashData(bytes))}");
                return bytes;
            }
            catch (FileNotFoundException)
            {
                output.WriteLine($"{name} missing");
                return null;
            }
        }

        byte[] original = "server"u8.ToArray(), first = "client"u8.ToArray(), second = "second"u8.ToArray();
        var failed = new List<string>();
        for (int round = 1; round <= 3; round++)
        foreach (var test in new[] { "existing", "new", "race" })
        {
            mark($"{round} {test} prepare");
            string name = $"{round}-{test}.txt", a = name + ".a", b = name + ".b";
            File.WriteAllBytes(Path.Combine(local, a), first);
            await Seed(a, first);
            if (test == "existing") await Seed(name, original);
            if (test == "race")
            {
                File.WriteAllBytes(Path.Combine(local, b), second);
                await Seed(b, second);
            }
            int[] codes;
            byte[]? target, left, right;
            try
            {
                mark($"{round} {test} send");
                codes = test == "race" ? await Task.WhenAll(Move(a, name), Move(b, name)) : [await Move(a, name)];
            }
            finally
            {
                target = Observe(name);
                left = Observe(a);
                right = Observe(b);
                Assert.Equal(first, File.ReadAllBytes(Path.Combine(local, a)));
                if (test == "race") Assert.Equal(second, File.ReadAllBytes(Path.Combine(local, b)));
            }
            bool ok = target != null && test switch
            {
                "existing" => codes is [412] && target.SequenceEqual(original) &&
                    left != null && left.SequenceEqual(first) && right == null,
                "new" => codes is [201] && target.SequenceEqual(first) && left == null && right == null,
                _ => (codes is [201, 412] && target.SequenceEqual(first) && left == null &&
                      right != null && right.SequenceEqual(second)) ||
                     (codes is [412, 201] && target.SequenceEqual(second) && right == null &&
                      left != null && left.SequenceEqual(first))
            };
            mark($"{round} {test} HTTP={string.Join("/", codes)} expected={ok}");
            output.WriteLine($"{name} MOVE HTTP={string.Join("/", codes)} expected={ok}");
            if (!ok) failed.Add(name);
        }
        Assert.Empty(failed);
    }

    static string Key(string file, string? passphrase = null)
    {
        using var rsa = RSA.Create(2048);
        if (passphrase == null) File.WriteAllText(file, rsa.ExportRSAPrivateKeyPem());
        else
        {
            using var output = File.CreateText(file);
            var writer = new Org.BouncyCastle.OpenSsl.PemWriter(output);
            writer.WriteObject(Org.BouncyCastle.Security.DotNetUtilities.GetRsaKeyPair(rsa).Private,
                "AES-256-CBC", passphrase.ToCharArray(), new Org.BouncyCastle.Security.SecureRandom());
        }
        using var data = new MemoryStream();
        void Part(byte[] part)
        {
            data.Write(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(part.Length)));
            data.Write(part);
        }
        var key = rsa.ExportParameters(false);
        Part("ssh-rsa"u8.ToArray());
        Part(key.Exponent!);
        Part([0, .. key.Modulus!]);
        return "ssh-rsa " + Convert.ToBase64String(data.ToArray());
    }

    [Theory]
    [InlineData(false, "ok")]
    [InlineData(false, "arrival")]
    [InlineData(false, "race")]
    [InlineData(false, "unexpectedBackup")]
    [InlineData(false, "upload")]
    [InlineData(true, "ok")]
    [InlineData(true, "arrival")]
    [InlineData(true, "race")]
    [InlineData(true, "unexpectedBackup")]
    [InlineData(true, "original")]
    [InlineData(true, "earlyUpload")]
    [InlineData(true, "duringBackup")]
    [InlineData(true, "backup")]
    [InlineData(true, "permissions")]
    [InlineData(true, "upload")]
    public void PublishNameConflictPreservesVersions(bool replace, string fault)
    {
        var files = new Dictionary<string, string> { ["upload"] = "pending" };
        if (replace) files["target"] = "initial";
        int moves = 0;
        bool permissions = true;
        void Rename(string from, string to)
        {
            if (from == "upload" && fault == "race")
            {
                files.Add(to, "outside");
                throw new Renci.SshNet.Common.SshException("destination occupied");
            }
            files.Add(to, files[from]);
            files.Remove(from);
            moves++;
            if (to == "backup" && fault == "duringBackup") files[to] = "outside";
        }
        void BeforeBackup()
        {
            if (fault == "unexpectedBackup") files["backup"] = "outside";
            if (fault == "original") files["target"] = "outside";
            if (fault == "earlyUpload") files["upload"] = "outside";
        }
        void BeforeRename()
        {
            if (fault == "unexpectedBackup") files["backup"] = "outside";
            if (fault == "arrival") files["target"] = "outside";
            if (fault == "backup") files["backup"] = "outside";
            if (fault == "permissions") permissions = false;
            if (fault == "upload") files["upload"] = "outside";
        }
        bool result = SftpPublishTrial.TryPublishNames("target", "upload", "backup", replace, files.ContainsKey,
            path => permissions && files.GetValueOrDefault(path) == "initial",
            () => files.GetValueOrDefault("upload") == "pending", Rename, BeforeBackup, BeforeRename,
            () => SftpCreate.NameMatches(files.Keys, "target", false));
        Assert.Equal(fault == "ok", result);
        bool moved = replace && fault is not ("unexpectedBackup" or "original" or "earlyUpload");
        Assert.Equal((moved ? 1 : 0) + (result ? 1 : 0), moves);
        Assert.Equal(result ? "pending" : fault is "original" or "arrival" or "race" ? "outside" :
            replace && !moved ? "initial" : null, files.GetValueOrDefault("target"));
        Assert.Equal(fault is "backup" or "duringBackup" or "unexpectedBackup" ? "outside" :
            moved ? "initial" : null, files.GetValueOrDefault("backup"));
        Assert.Equal(result ? null : fault is "upload" or "earlyUpload" ? "outside" : "pending",
            files.GetValueOrDefault("upload"));
    }

    [Theory]
    [InlineData("target")]
    [InlineData("id")]
    [InlineData("edited")]
    [InlineData("original")]
    [InlineData("access")]
    [InlineData("broken")]
    [InlineData("locked")]
    [InlineData("duplicateIntent")]
    [InlineData("duplicateTarget")]
    [InlineData("duplicateMode")]
    [InlineData("missingIntent")]
    [InlineData("wrongStage")]
    [InlineData("mixedStages")]
    [InlineData("renamedIntent")]
    [InlineData("legacyOriginal")]
    [InlineData("legacyPair")]
    [InlineData("unknownStageField")]
    [InlineData("unknownOwner")]
    [InlineData("unknownGroup")]
    [InlineData("invalidMode")]
    [InlineData("emptyId")]
    public void PublishJournalRejectsAmbiguityBeforeServerAccess(string fault)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var disconnected = new Renci.SshNet.SftpClient("127.0.0.1", 1, "test", "unused");
            string copy = Path.Combine(root.FullName, "copy");
            File.WriteAllText(copy, "pending");
            var id = fault == "emptyId" ? Guid.Empty : Guid.NewGuid();
            var digest = SHA256.HashData(File.ReadAllBytes(copy));
            string journal = $"{copy}.{id:N}.json";
            string intent = Path.ChangeExtension(journal, "intent");
            var access = new { Owner = fault == "unknownOwner" ? -1 : 1, Group = fault == "unknownGroup" ? -1 : 1,
                Mode = fault == "invalidMode" ? 512 : 420 };
            var record = new { Target = "/new.txt", Id = id, Original = Array.Empty<byte>(), Edited = digest, NewFileAccess = access };
            string json = System.Text.Json.JsonSerializer.Serialize(record);
            if (fault == "duplicateTarget") json = json.Insert(1, "\"Target\":\"/other.txt\",");
            if (fault == "duplicateMode") json = json.Replace("\"Mode\":420", "\"Mode\":0,\"Mode\":420");
            if (fault is "missingIntent" or "wrongStage")
                json = json.Insert(1, "\"Stage\":\"prepared\",");
            if (fault == "renamedIntent")
                json = System.Text.Json.JsonSerializer.Serialize(new
                {
                    record.Target, record.Id, Original = digest, record.Edited, OriginalAccess = access, Stage = "intent"
                });
            if (fault is "legacyOriginal" or "legacyPair")
                json = System.Text.Json.JsonSerializer.Serialize(new
                {
                    record.Target, record.Id, Original = digest, record.Edited, OriginalAccess = access
                });
            if (fault == "unknownStageField") json = json.Insert(1, "\"stage\":\"intent\",");
            File.WriteAllText(journal, json);
            string start = System.Text.Json.JsonSerializer.Serialize(new
            {
                Target = fault == "target" ? "/other.txt" : record.Target,
                Id = fault == "id" ? Guid.NewGuid() : id,
                Original = fault == "original" ? digest : record.Original,
                Edited = fault == "edited" ? new byte[32] : digest,
                OriginalAccess = fault == "access" ? access : null
            });
            if (fault == "broken") start = "{";
            if (fault == "duplicateIntent") start = start.Insert(1, "\"Edited\":\"\",");
            if (fault == "wrongStage") start = start.Insert(1, "\"Stage\":\"prepared\",");
            if (fault == "mixedStages") start = start.Insert(1, "\"Stage\":\"intent\",");
            if (fault == "legacyPair") start = json;
            bool missing = fault is "missingIntent" or "renamedIntent" or "legacyOriginal";
            if (!missing) File.WriteAllText(intent, start);
            using (fault == "locked" ? File.Open(intent, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                Assert.Equal(SftpPublishTrial.Review.Unverified,
                    SftpPublishTrial.Recheck(disconnected, "/", "new.txt", journal, true));
            Assert.Equal("pending", File.ReadAllText(copy));
            if (missing) Assert.False(File.Exists(intent));
            else Assert.Equal(start, File.ReadAllText(intent));
            Assert.Equal(json, File.ReadAllText(journal));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("intent")]
    [InlineData("json")]
    public void JournalMustRemainReadableAndUnchanged(string extension)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(root.FullName, $"copy.{Guid.NewGuid():N}.{extension}");
            byte[] original = "first"u8.ToArray();
            Assert.Null(SftpPublishTrial.HoldRecord(path, original));
            using (var created = SftpPublishTrial.WriteAndHold(path, original))
            {
                Assert.NotNull(created);
                Assert.Equal(original, File.ReadAllBytes(path));
                Assert.Throws<IOException>(() => File.WriteAllText(path, "changed"));
                Assert.Throws<IOException>(() => File.Move(path, path + ".moved"));
            }
            Assert.Throws<IOException>(() => SftpPublishTrial.WriteAndHold(path, [2]));
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Null(SftpPublishTrial.HoldRecord(path, original));
            using (var held = SftpPublishTrial.HoldRecord(path, original))
            {
                Assert.NotNull(held);
                Assert.Equal(original, File.ReadAllBytes(path));
                Assert.Throws<IOException>(() => File.WriteAllText(path, "other"));
                Assert.Throws<IOException>(() => File.Move(path, path + ".old"));
                Assert.Equal(original, File.ReadAllBytes(path));
            }
            File.WriteAllText(path, "other");
            Assert.Null(SftpPublishTrial.HoldRecord(path, original));
            Assert.Equal("other", File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ValidJournalStillRequiresServerVerification(bool newFile, bool legacy)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var disconnected = new Renci.SshNet.SftpClient("127.0.0.1", 1, "test", "unused");
            string copy = Path.Combine(root.FullName, "copy");
            File.WriteAllText(copy, "pending");
            var id = Guid.NewGuid();
            var access = new { Owner = 0, Group = 0, Mode = 511 };
            var digest = SHA256.HashData(File.ReadAllBytes(copy));
            string journal = $"{copy}.{id:N}.json";
            void WriteJournal(string name)
            {
                var intent = new
                {
                    Target = "/" + name, Id = id, Original = newFile ? Array.Empty<byte>() : SHA256.HashData("original"u8),
                    Edited = digest, OriginalAccess = newFile ? null : access
                };
                if (!legacy)
                    File.WriteAllText(Path.ChangeExtension(journal, "intent"), System.Text.Json.JsonSerializer.Serialize(new
                    {
                        intent.Target, intent.Id, intent.Original, intent.Edited, intent.OriginalAccess, Stage = "intent"
                    }));
                File.WriteAllText(journal, System.Text.Json.JsonSerializer.Serialize(new
                {
                    intent.Target, intent.Id, intent.Original, intent.Edited, intent.OriginalAccess,
                    NewFileAccess = newFile ? access : null, Stage = legacy ? null : "prepared"
                }));
            }
            // Matching records cannot authorize an ambiguous Windows name.
            foreach (string name in new[] { "AUX.txt", "space ", "end.", new string('한', 86) })
            {
                WriteJournal(name);
                Assert.Equal(SftpPublishTrial.Review.Unverified,
                    SftpPublishTrial.Recheck(disconnected, "/", name, journal, true));
            }
            // Reaching the disconnected client proves that a local match alone cannot certify success.
            WriteJournal("file");
            Assert.Throws<Renci.SshNet.Common.SshConnectionException>(() =>
                SftpPublishTrial.Recheck(disconnected, "/", "file", journal));
            Assert.Equal("pending", File.ReadAllText(copy));
        }
        finally { root.Delete(true); }
    }

    [LocalFact]
    public async Task CreateSftpItems()
    {
        var root = Directory.CreateTempSubdirectory("dk-create-");
        string At(string name) => Path.Combine(root.FullName, name);
        try
        {
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
            var p = new Profile { Drive = "X:", Host = "127.0.0.1", Port = FreePort(), User = "test", Folder = "/root", ReadOnly = false };
            var plan = new MountPlan("unused.exe", root.FullName, ServerIdentity.TrustFile(root.FullName, p));
            Directory.CreateDirectory(At("files/root"));
            var pem = p with { Key = At("개인 키.pem"), Folder = "" };
            var passphrase = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            File.WriteAllText(At("authorized"), Key(pem.Key, passphrase) + "\n");
            var key = Key(At("key")).Split(' ');
            using var server = Server(Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!, At("files"), "sftp",
                p.Port, secret, "--dir-cache-time", "0s", "--key", At("key"), "--authorized-keys", At("authorized"));
            try
            {
                await Task.Delay(600);
                void Create(string path, bool folder) => SftpCreate.Create(plan, p, secret, path, folder, default);
                Assert.False(Assert.Throws<MountPlan.ReadHostKeyFailure>(() => Create("누락", true)).Mismatch);
                var wrong = Key(At("wrong")).Split(' ');
                new ServerIdentity(wrong[0], wrong[1]).Save(root.FullName, p);
                Assert.True(Assert.Throws<MountPlan.ReadHostKeyFailure>(() => Create("불일치", true)).Mismatch);
                File.Move(plan.KnownHosts, At("old"));
                new ServerIdentity(key[0], key[1]).Save(root.FullName, p);
                Assert.Throws<MountPlan.ReadCredentialRejected>(() =>
                    SftpCreate.Create(plan, p, "wrong", "암호", false, default));
                Assert.Empty(Directory.EnumerateFileSystemEntries(At("files/root")));
                foreach (var wrongPass in new[] { "", "incorrect" })
                    Assert.Throws<MountPlan.ReadCredentialRejected>(() =>
                        SftpCreate.Create(plan, pem, wrongPass, "개인키 시험", true, default));
                Assert.False(Directory.Exists(At("files/개인키 시험")));
                SftpCreate.Create(plan, pem, passphrase, "개인키 시험", true, default);
                Assert.True(Directory.Exists(At("files/개인키 시험")));
                Create("새 폴더", true);
                Assert.True(Directory.Exists(At("files/root/새 폴더")));
                Create(@"새 폴더\빈 #1.txt", false);
                string file = At("files/root/새 폴더/빈 #1.txt");
                Assert.Empty(File.ReadAllBytes(file));
                File.WriteAllText(file, "original");
                Assert.ThrowsAny<IOException>(() => Create("새 폴더/빈 #1.txt", false));
                Assert.ThrowsAny<IOException>(() => Create("새 폴더/빈 #1.TXT", true));
                Assert.ThrowsAny<IOException>(() => Create("새 폴더", true));
                Assert.ThrowsAny<IOException>(() => Create("없는 폴더/빈 파일", false));
                Assert.Equal("original", File.ReadAllText(file));
                Assert.Single(Directory.EnumerateFileSystemEntries(At("files/root")));
                Assert.Single(Directory.EnumerateFileSystemEntries(At("files/root/새 폴더")));
                await CheckCreateInFlight(root.FullName, p, secret, key, wrong);
                // Internal SFTP creation is not an application menu or a writable mount.
                Assert.Contains("--read-only", plan.Build(p with { ReadOnly = false }, "").ArgumentList);
                var stage = Directory.CreateDirectory(Path.Combine(plan.CachePath(p), "stage"));
                File.WriteAllText(Path.Combine(stage.FullName, "edit.txt"), "local");
                Assert.ThrowsAny<IOException>(() => Create("보류", true));
                Assert.False(Directory.Exists(At("files/root/보류")));
                Assert.Equal("local", File.ReadAllText(Path.Combine(stage.FullName, "edit.txt")));
                Assert.Contains("--read-only", plan.Build(p, "").ArgumentList);
            }
            finally
            {
                if (!server.HasExited) { server.Kill(); await server.WaitForExitAsync(); }
            }
        }
        finally { root.Delete(true); }
    }

    // Pause the isolated connection after the initial local checks, before SSH login.
    static async Task CheckCreateInFlight(string root, Profile server, string secret, string[] key, string[] wrong)
    {
        foreach (var change in new[] { "pending", "changed-key", "missing-key" })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var p = server with { Id = Guid.NewGuid(), Port = ((IPEndPoint)listener.LocalEndpoint).Port };
            string state = Path.Combine(root, change);
            var plan = new MountPlan("unused.exe", state, ServerIdentity.TrustFile(state, p));
            new ServerIdentity(key[0], key[1]).Save(state, p);
            var call = Task.Run(() => SftpCreate.Create(plan, p, secret, change, change == "pending", token));
            using var incoming = await listener.AcceptTcpClientAsync(token);
            listener.Stop();
            string local = Path.Combine(plan.CachePath(p), "stage", change);
            if (change == "pending")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                File.WriteAllText(local, "unsent");
            }
            else
            {
                File.Move(plan.KnownHosts, plan.KnownHosts + ".old");
                if (change == "changed-key") new ServerIdentity(wrong[0], wrong[1]).Save(state, p);
            }
            using var backend = new TcpClient();
            await backend.ConnectAsync(IPAddress.Loopback, server.Port, token);
            using var front = incoming.GetStream();
            using var back = backend.GetStream();
            var forward = front.CopyToAsync(back, token);
            var reverse = back.CopyToAsync(front, token);
            try
            {
                if (change == "pending")
                {
                    await Assert.ThrowsAsync<SftpCreate.Rejected>(() => call.WaitAsync(token));
                    Assert.Equal("unsent", File.ReadAllText(local));
                }
                else
                {
                    var error = await Assert.ThrowsAsync<MountPlan.ReadHostKeyFailure>(() => call.WaitAsync(token));
                    Assert.Equal(change == "changed-key", error.Mismatch);
                }
                Assert.False(Path.Exists(Path.Combine(root, "files", "root", change)));
            }
            finally
            {
                deadline.Cancel();
                try { await Task.WhenAll(forward, reverse); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
            }
        }
    }

    [LocalFact]
    public async Task StagedDriveCreation()
    {
        var root = Directory.CreateTempSubdirectory("dk-drive-stage-");
        string At(string path) => Path.Combine(root.FullName, path);
        var exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!;
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var drive = Enumerable.Range('D', 23).Reverse().Select(n => (char)n + ":")
            .Except(Environment.GetLogicalDrives().Select(s => s[..2])).First();
        var p = new Profile { Drive = drive, Name = "격리 생성 시험", Host = "127.0.0.1", Port = FreePort(),
            User = "test", ReadOnly = false, WriteBack = 1 };
        var plan = new MountPlan(exe, root.FullName, ServerIdentity.TrustFile(root.FullName, p));
        try
        {
            Directory.CreateDirectory(At("server"));
            File.WriteAllText(At("server/기존.txt"), "original");
            File.WriteAllText(At("authorized"), "");
            var key = Key(At("key")).Split(' ');
            new ServerIdentity(key[0], key[1]).Save(root.FullName, p);
            using var server = Server(exe, At("server"), "sftp", p.Port, secret, "--dir-cache-time", "0s",
                "--key", At("key"), "--authorized-keys", At("authorized"));
            try
            {
                await Task.Delay(600);
                var cmd = await plan.PrepareLocalStage(p, secret);
                Assert.False(ProfileStore.Occupied(p, []));
                using var mount = new Mount();
                await mount.Start(cmd, drive);
                string local = Path.Combine(plan.CachePath(p), "stage");
                string OnDrive(string name) => Path.Combine(drive + @"\", name);
                try
                {
                    CheckShare(p);
                    Assert.Equal("original", File.ReadAllText(OnDrive("기존.txt")));
                    Directory.CreateDirectory(OnDrive("빈 폴더"));
                    Assert.True(Directory.Exists(Path.Combine(local, "빈 폴더")));
                    Assert.False(Directory.Exists(At("server/빈 폴더")));
                    Assert.True(PendingCache.HasPending(plan.WriteRoot(p)));
                    await Assert.ThrowsAsync<UploadHold>(mount.Stop);
                    Directory.CreateDirectory(OnDrive("작업"));
                    using (var file = new FileStream(OnDrive(@"작업\신규.txt"), FileMode.CreateNew, FileAccess.Write))
                        file.Write("local"u8);
                    Directory.CreateDirectory(At("server/작업"));
                    File.WriteAllText(At("server/작업/신규.txt"), "outside");
                    string staged = Path.Combine(local, "작업", "신규.txt");
                    for (int i = 0; i < 100 && !File.Exists(staged); i++) await Task.Delay(100);
                    Assert.Equal("local", File.ReadAllText(staged));
                    Assert.Equal("outside", File.ReadAllText(At("server/작업/신규.txt")));
                    await Assert.ThrowsAsync<UploadHold>(() => mount.FinishLocalStage(_ =>
                        throw new InvalidOperationException("An unverified folder must block completion.")));
                    Assert.True(mount.Running);
                }
                finally
                {
                    if (mount.Running)
                    {
                        using var child = Process.GetProcessById(mount.ProcessId);
                        if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                    }
                }
                var held = await Assert.ThrowsAsync<PendingCache>(() => plan.PrepareLocalStage(p, secret));
                Assert.Equal(2, held.Items.Count);
                Assert.Contains(held.Items, item => item.EmptyFolder && item.Name == "빈 폴더");
                var copy = Assert.Single(held.Items, item => item.Complete);
                Assert.Equal("local", File.ReadAllText(await copy.Preserve(At("recovery"), p.Id)));
                Assert.Equal("outside", File.ReadAllText(At("server/작업/신규.txt")));
                Assert.Equal("original", File.ReadAllText(At("server/기존.txt")));
                Assert.False(Directory.Exists(At("server/빈 폴더")));
            }
            finally
            {
                if (!server.HasExited) { server.Kill(); await server.WaitForExitAsync(); }
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RejectInvalidCreatePath()
    {
        var p = new Profile { Host = "test.invalid", Drive = "X:", User = "test" };
        foreach (var name in new[] { "", ".", "..", "folder/../file", @"\root", "a//b", "a/", "AUX.txt", "x:ads",
            "space ", "end.", "x\nname", "\ud800", new string('한', 86) })
            Assert.ThrowsAny<IOException>(() => SftpCreate.RelativePath(p, name));
        Assert.ThrowsAny<IOException>(() => SftpCreate.RelativePath(p with { Protocol = "WebDAV" }, "name"));
        Assert.ThrowsAny<IOException>(() => SftpCreate.RelativePath(p with { Folder = "../other" }, "name"));
        Assert.ThrowsAny<IOException>(() => SftpCreate.RelativePath(p with { Folder = "/bad\ud800" }, "name"));
        using var disconnected = new Renci.SshNet.SftpClient("127.0.0.1", 1, "test", "unused");
        foreach (string name in new[] { "AUX.txt", "space ", "end.", "\ud800", new string('한', 86), "a/b", @"a\b" })
            Assert.Throws<ArgumentException>(() => new SftpPublishTrial(disconnected, "/", name, true));
        Assert.Throws<ArgumentException>(() => new SftpPublishTrial(disconnected, "/bad\udc00", "file", true));
        string limit = new string('한', 83) + "😀ab";
        Assert.Equal("하위/" + limit, SftpCreate.RelativePath(p with { Folder = "/😀/" }, @"하위\" + limit));
        Assert.Throws<Renci.SshNet.Common.SshConnectionException>(() =>
            new SftpPublishTrial(disconnected, "/😀/", limit, true));
        Assert.ThrowsAny<OperationCanceledException>(() => SftpCreate.Create(MountPlan.Default, p, "", "name", true, new(true)));
    }

    [LocalFact]
    public async Task PublishOrHold()
    {
        var root = Directory.CreateTempSubdirectory("dk-publish-");
        string At(string name) => Path.Combine(root.FullName, name);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var key = Convert.FromBase64String(Key(At("key")).Split(' ')[1]);
        File.WriteAllText(At("authorized"), "");
        int port = FreePort();
        var files = Directory.CreateDirectory(At("files"));
        using var server = Server(Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!, files.FullName, "sftp",
            port, secret, "--dir-cache-time", "0s", "--key", At("key"), "--authorized-keys", At("authorized"));
        try
        {
            await Task.Delay(600);
            using var client = new Renci.SshNet.SftpClient("127.0.0.1", port, "test", secret);
            client.HostKeyReceived += (_, e) => e.CanTrust = CryptographicOperations.FixedTimeEquals(e.HostKey, key);
            client.Connect();
            var file = At("files/문서.js");
            var local = At("copy.js");
            File.WriteAllText(file, "initial");
            File.WriteAllText(local, "pending");
            Assert.Throws<IOException>(() => new SftpPublishTrial(client, "/", "문서.js", true));
            Assert.Throws<ArgumentException>(() => new SftpPublishTrial(client, "/", "../file", true));
            // The Windows loopback backend reports unknown owner and group (-1).
            // It must not be used to test successful replacement.
            var attrs = client.Get("/문서.js").Attributes;
            Assert.True(attrs.UserId < 0 || attrs.GroupId < 0);
            Assert.Throws<RecoveryChanged>(() => new SftpPublishTrial(client, "/", "문서.js", false));
            Assert.Throws<RecoveryChanged>(() =>
                SftpPublishTrial.CaptureBase(client, "/", "문서.js", SHA256.HashData("initial"u8)));
            var journal = At($"edited.{Guid.NewGuid():N}.json");
            File.WriteAllText(journal, "{");
            Assert.Equal(SftpPublishTrial.Review.Unverified,
                SftpPublishTrial.Recheck(client, "/", "문서.js", journal, true));
            var entryId = Guid.NewGuid();
            var newJournal = At($"copy.{entryId:N}.json");
            var entry = new
            {
                Target = "/문서.js", Id = entryId, Original = Array.Empty<byte>(),
                Edited = SHA256.HashData(File.ReadAllBytes(file)),
                NewFileAccess = new { Owner = 1, Group = 1, Mode = 420 }
            };
            File.WriteAllBytes(newJournal, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(entry));
            var recovery = At("copy");
            Assert.Equal(SftpPublishTrial.Review.Unverified,
                SftpPublishTrial.Recheck(client, "/", "문서.js", newJournal, true));
            File.Copy(file, recovery);
            var existingIntent = Path.ChangeExtension(newJournal, "intent");
            File.WriteAllBytes(existingIntent, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                entry.Target, entry.Id, Original = entry.Edited, entry.Edited, OriginalAccess = entry.NewFileAccess
            }));
            using (var disconnected = new Renci.SshNet.SftpClient("127.0.0.1", port, "test", secret))
                Assert.Equal(SftpPublishTrial.Review.Unverified,
                    SftpPublishTrial.Recheck(disconnected, "/", "문서.js", existingIntent, true));
            Assert.Equal(SftpPublishTrial.Review.Unverified,
                SftpPublishTrial.Recheck(client, "/", "문서.js", newJournal, true));
            File.Move(existingIntent, existingIntent + ".saved");
            var originalTime = File.GetLastWriteTimeUtc(recovery);
            File.WriteAllText(recovery, "changed");
            File.SetLastWriteTimeUtc(recovery, originalTime);
            Assert.Equal(SftpPublishTrial.Review.Unverified,
                SftpPublishTrial.Recheck(client, "/", "문서.js", newJournal, true));
            File.WriteAllText(recovery, "initial");
            using (File.Open(recovery, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Equal(SftpPublishTrial.Review.Unverified,
                    SftpPublishTrial.Recheck(client, "/", "문서.js", newJournal, true));
            // A matching digest alone is insufficient. This server cannot verify ownership.
            Assert.Equal(SftpPublishTrial.Review.TargetChanged,
                SftpPublishTrial.Recheck(client, "/", "문서.js", newJournal, true));
            File.WriteAllBytes(newJournal, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new { entry.Target, entry.Id, Original = entry.Edited, entry.Edited, entry.NewFileAccess, OriginalAccess = entry.NewFileAccess }));
            Assert.Equal(SftpPublishTrial.Review.Unverified,
                SftpPublishTrial.Recheck(client, "/", "문서.js", newJournal, true));
            File.WriteAllBytes(newJournal, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new { entry.Target, entry.Id, entry.Original, entry.Edited, NewFileAccess = new { Owner = 1, Group = 1 } }));
            Assert.Equal(SftpPublishTrial.Review.Unverified,
                SftpPublishTrial.Recheck(client, "/", "문서.js", newJournal, true));
            Assert.Equal("initial", File.ReadAllText(file));
            using var verify = new Renci.SshNet.SftpClient("127.0.0.1", port, "test", secret);
            verify.HostKeyReceived += (_, e) => e.CanTrust = CryptographicOperations.FixedTimeEquals(e.HostKey, key);
            var initialFiles = Directory.GetFiles(files.FullName).Order().ToArray();
            foreach (var check in new[] { null, client, verify })
            {
                var noCheck = new SftpPublishTrial(client, "/", "skip.js", true) { VerificationClient = check };
                Assert.False(noCheck.Publish(local));
                Assert.Null(noCheck.Journal);
                Assert.Equal(initialFiles, Directory.GetFiles(files.FullName).Order().ToArray());
            }
            verify.Connect();
            var blocked = new SftpPublishTrial(client, "/", "blocked.js", true) { VerificationClient = verify };
            var intentPath = local + "." + Path.GetFileNameWithoutExtension(blocked.Upload)[".dk-".Length..] + ".intent";
            File.WriteAllText(intentPath, "existing");
            var before = Directory.GetFiles(files.FullName);
            Assert.Throws<IOException>(() => blocked.Publish(local));
            Assert.Null(blocked.Journal);
            Assert.Equal("existing", File.ReadAllText(intentPath));
            Assert.Equal(before, Directory.GetFiles(files.FullName));
            File.WriteAllBytes(existingIntent, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                entry.Target, entry.Id, entry.Original, entry.Edited, OriginalAccess = (object?)null
            }));
            File.WriteAllBytes(newJournal, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(entry));
            Assert.Equal(SftpPublishTrial.Review.TargetChanged,
                SftpPublishTrial.Recheck(client, "/", "문서.js", newJournal, true));
            foreach (var suffix in new[] { ".a", ".b", ".upload", ".original" })
            {
                var occupied = new SftpPublishTrial(client, "/", "occupied.js", true) { VerificationClient = verify };
                string name = Path.GetFileNameWithoutExtension(occupied.Upload) + suffix;
                string path = Path.Combine(files.FullName, name);
                File.WriteAllText(path, "existing");
                var prior = Directory.GetFiles(files.FullName).Order().ToArray();
                Assert.False(occupied.Publish(local));
                Assert.Equal("existing", File.ReadAllText(path));
                Assert.Equal(prior, Directory.GetFiles(files.FullName).Order().ToArray());
                Assert.Equal("pending", File.ReadAllText(local));
            }
            var create = new SftpPublishTrial(client, "/", "new.js", true) { VerificationClient = verify };
            bool allowed = create.Publish(local);
            output.WriteLine($"Loopback rename refused existing target: {allowed}");
            Assert.False(allowed);
            Assert.False(File.Exists(At("files/new.js")));
            Assert.False(client.Exists(create.Upload));
            Assert.NotNull(create.Journal);
            Assert.EndsWith(".intent", create.Journal);
            using var intent = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(create.Journal));
            Assert.Equal("intent", intent.RootElement.GetProperty("Stage").GetString());
            Assert.Equal("/new.js", intent.RootElement.GetProperty("Target").GetString());
            Assert.Equal(SHA256.HashData(File.ReadAllBytes(local)), intent.RootElement.GetProperty("Edited").GetBytesFromBase64());
            Assert.Contains(intent.RootElement.GetProperty("Id").GetGuid().ToString("N"), create.Upload);
            Assert.Equal(SftpPublishTrial.Review.Unverified,
                SftpPublishTrial.Recheck(client, "/", "new.js", create.Journal, true));
            Assert.False(File.Exists(At("files/new.js")));
            Assert.Equal("pending", File.ReadAllText(local));

            // A PC receipt alone never starts a transfer. The explicit request survives
            // the loopback backend's refusal even when no upload can be prepared.
            var p = new Profile { Drive = "T:", Host = "127.0.0.1", User = "test", Port = port,
                Folder = "/", ReadOnly = false };
            var plan = new MountPlan("unused.exe", root.FullName, ServerIdentity.TrustFile(root.FullName, p));
            new ServerIdentity("ssh-rsa", Convert.ToBase64String(key)).Save(root.FullName, p);
            MountTests.WriteStageReceipt(plan, p, "요청.txt", false);
            var pc = Assert.Single(PendingCache.ForReview(plan.WriteRoot(p), plan.CachePath(p)));
            Assert.Empty(SftpPublishTrial.ReviewNew(plan, p, secret));
            Assert.False(SftpPublishTrial.SubmitNew(plan, p, secret, pc));
            var pending = Assert.Single(SftpPublishTrial.ReviewNew(plan with { }, p with { }, secret));
            Assert.Equal("요청.txt", pending.Name);
            Assert.NotNull(pending.Id);
            Assert.Equal(SftpCreate.Confirmation.Unverified, pending.Status);
            var dir = Path.Combine(plan.CachePath(p), "requests");
            var savedRequest = Assert.Single(Directory.GetFiles(dir));
            var proof = File.ReadAllBytes(savedRequest);
            Assert.ThrowsAny<IOException>(() => SftpPublishTrial.SubmitNew(plan, p, secret, pc));
            Assert.Equal(proof, File.ReadAllBytes(savedRequest));
            Assert.False(File.Exists(At("files/요청.txt")));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(pc.PathOnDisk)!));
            Assert.Equal("local", File.ReadAllText(pc.PathOnDisk));

            // Model a crash after preparation, then query through a fresh pinned connection.
            var store = new NewFileRequest(plan, p);
            MountTests.WriteStageReceipt(plan, p, "별도.txt", false);
            var request = new NewFileRequest.Entry(Guid.NewGuid(), "별도.txt", "/별도.txt",
                Convert.ToHexString(pc.InspectedHash!), store.Pin().Fingerprint);
            using (store.Begin(request)) { }
            using (store.Prepare(request, new(1, 1, 420))) { }
            NewFileRequest.Result Reopen() =>
                Assert.Single(SftpPublishTrial.ReviewNew(plan, p, secret), r => r.Id == request.Id);
            File.WriteAllText(At("files/별도.txt"), "other");
            Assert.Equal(SftpCreate.Confirmation.Changed, Reopen().Status);
            Assert.Equal("other", File.ReadAllText(At("files/별도.txt")));
            File.WriteAllText(At("files/별도.txt"), "local");
            Assert.Equal(SftpCreate.Confirmation.Unverified, Reopen().Status); // Unknown UID/GID
            var interrupted = At($"files/.dk-{request.Id:N}.upload");
            File.WriteAllText(interrupted, "unfinished");
            File.WriteAllText(At("files/별도.txt"), "other");
            Assert.Equal(SftpCreate.Confirmation.Unverified, Reopen().Status);
            Assert.Equal("unfinished", File.ReadAllText(interrupted));
            Assert.Equal(proof, File.ReadAllBytes(savedRequest));
            Assert.Equal("local", File.ReadAllText(pc.PathOnDisk));
            if (Environment.GetEnvironmentVariable("DK_TEST_REQUEST_UI") == "1")
            {
                await WindowsTests.CheckRequestReview(p, plan, secret, "전송 결과 미확인");
                File.Delete(interrupted);
                await WindowsTests.CheckRequestReview(p, plan, secret, "서버 파일이 요청과 다릅니다");
                Assert.Equal("other", File.ReadAllText(At("files/별도.txt")));
                File.Move(At("files/별도.txt"), At("files/rename.tmp"));
                File.Move(At("files/rename.tmp"), At("files/별도.TXT"));
                Assert.Equal(SftpCreate.Confirmation.NameConflict, Reopen().Status);
                await WindowsTests.CheckRequestReview(p, plan, secret, "이름 충돌");
                Assert.Equal("other", File.ReadAllText(At("files/별도.TXT")));
                File.Delete(pc.PathOnDisk);
                File.Delete(Path.Combine(plan.CachePath(p), "stage", "별도.txt"));
                Assert.Empty(PendingCache.ForReview(plan.WriteRoot(p), plan.CachePath(p)));
                await WindowsTests.CheckRequestReview(p, plan, secret, null);
            }
        }
        finally
        {
            if (!server.HasExited) { server.Kill(); server.WaitForExit(); }
            root.Delete(true);
        }
    }

    static async Task GenerateEd25519(string path)
    {
        using var generate = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-q", "-t", "ed25519", "-N", "", "-f", path }
        })!;
        await generate.WaitForExitAsync();
        Assert.Equal(0, generate.ExitCode);
    }

    [LocalFact]
    public async Task EncryptedPem()
    {
        var root = Directory.CreateTempSubdirectory("dk-pem-");
        string At(string name) => Path.Combine(root.FullName, name);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var drive = Enumerable.Range('D', 23).Reverse().Select(n => (char)n + ":")
            .Except(Environment.GetLogicalDrives().Select(s => s[..2])).First();
        var p = new Profile { Name = "키 인증", Host = "127.0.0.1", Port = FreePort(), User = "test",
            Drive = drive, Auto = true, Key = At("개인 키.pem"), Secret = secret };
        try
        {
            string exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!;
            Directory.CreateDirectory(At("server"));
            File.WriteAllText(At("server/edit.txt"), "server");
            Key(At("host"));
            var plain = p with { Key = At("plain.pem"), Secret = "" };
            var ed = plain with { Key = At("client-ed") };
            await GenerateEd25519(ed.Key);
            File.WriteAllText(At("authorized"), Key(p.Key, secret) + "\n" + Key(plain.Key) + "\n" +
                File.ReadAllText(ed.Key + ".pub"));
            var digest = SHA256.HashData(File.ReadAllBytes(p.Key));
            using var server = Server(exe, At("server"), "sftp", p.Port, Guid.NewGuid().ToString("N"),
                "--key", At("host"), "--authorized-keys", At("authorized"));
            try
            {
                await Task.Delay(500);
                (await ServerIdentity.Read(p)).Save(root.FullName, p);
                var plan = new MountPlan(exe, root.FullName, ServerIdentity.TrustFile(root.FullName, p));
                using (var keyFile = File.OpenText(p.Key))
                {
                    Assert.Null(Editor.KeyIssue(keyFile, out bool unencrypted));
                    Assert.False(unencrypted);
                }
                foreach (string pass in new[] { "", "expired" })
                {
                    using var mount = new Mount();
                    var cmd = await plan.Prepare(p, pass);
                    var failure = await Assert.ThrowsAsync<IOException>(() => mount.Start(cmd, drive));
                    Assert.Equal(Mount.CredentialFailure, failure.Message);
                    Assert.False(mount.Running);
                }
                File.Copy(exe, At("rclone.exe"));
                var store = new ProfileStore(root.FullName);
                store.Save([p with { Secret = "expired" }]);
                await WindowsTests.CheckCredentialRetry(store, p);
                await WindowsTests.CheckKeyStartup(store, p with { Secret = "" }, "인증 입력");
                await WindowsTests.CheckKeyStartup(store, plain with { Key = At("missing") }, "인증 입력");
                await WindowsTests.CheckKeyStartup(store, ed, "연결 끊기");
                await WindowsTests.CheckKeyStartup(store, plain, "연결 끊기", () => File.Copy(p.Key, plain.Key, true));
                var held = Directory.CreateDirectory(Path.Combine(plan.CachePath(ed), "vfs", "dk" + ed.Id.ToString("N")));
                var pending = Path.Combine(held.FullName, "edit.txt");
                File.WriteAllText(pending, "pending");
                await WindowsTests.CheckKeyStartup(store, ed, "복구 확인");
                Assert.Equal("pending", File.ReadAllText(pending));
                Assert.Equal("server", File.ReadAllText(At("server/edit.txt")));
                Assert.Equal(digest, SHA256.HashData(File.ReadAllBytes(p.Key)));
            }
            finally
            {
                if (!server.HasExited) { server.Kill(); await server.WaitForExitAsync(); }
            }
        }
        finally { root.Delete(true); }
    }

    [LocalFact]
    public Task SftpListing() => CheckSftpListing(mounted: false);

    [LocalFact]
    public Task MountedSftpListing() => CheckSftpListing(mounted: true);

    async Task CheckSftpListing(bool mounted)
    {
        var exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!;
        var temp = Directory.CreateTempSubdirectory("dk-list-");
        string At(string name) => Path.Combine(temp.FullName, name);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var preset = Performance.For("SFTP", "일반 NAS");
        var p = new Profile { Host = "127.0.0.1", Port = FreePort(), User = "test", Drive = "X:", Cache = preset.Cache,
            BufferMB = preset.BufferMB, DirTime = preset.DirTime, Timeout = preset.Timeout, Transfers = preset.Transfers,
            SftpRequests = preset.SftpRequests, WriteBack = preset.WriteBack };
        Process? server = null, vfs = null;
        try
        {
            var folder = temp.CreateSubdirectory("files");
            var expected = Enumerable.Range(0, 1000).Select(i => $"문서 {i}.txt").ToHashSet();
            foreach (var name in expected) File.WriteAllText(Path.Combine(folder.FullName, name), name);
            if (mounted) p = p with { Drive = Enumerable.Range('D', 23).Reverse().Select(n => (char)n + ":")
                .Except(Environment.GetLogicalDrives().Select(s => s[..2])).First() };
            var plan = new MountPlan(exe, temp.FullName, At("known_hosts"));
            File.WriteAllText(plan.KnownHosts, $"[127.0.0.1]:{p.Port} " + Key(At("host")) + "\n");
            File.WriteAllText(At("authorized"), "");
            server = Server(exe, folder.FullName, "sftp", p.Port, secret, "--dir-cache-time", "0s",
                "--key", At("host"), "--authorized-keys", At("authorized"));
            await Task.Delay(500);
            var cmd = await plan.Prepare(p, secret);
            if (mounted)
            {
                Assert.Contains("--read-only", cmd.ArgumentList);
                Assert.False(ProfileStore.Occupied(p, []));
                using var drive = new Mount();
                await drive.Start(cmd, p.Drive);
                try
                {
                    void CheckListing()
                    {
                        var names = Directory.GetFiles(p.Drive + @"\").Select(Path.GetFileName).ToArray();
                        Assert.Equal(expected.Count, names.Length);
                        Assert.True(expected.SetEquals(names!));
                    }
                    CheckListing();
                    CheckListing();
                    const string renamed = "바뀐 이름.txt";
                    File.Move(At("files/문서 0.txt"), At("files/" + renamed));
                    File.Delete(At("files/문서 1.txt"));
                    File.WriteAllText(At("files/신규.txt"), "new");
                    expected.Remove("문서 0.txt");
                    expected.Remove("문서 1.txt");
                    expected.Add(renamed);
                    expected.Add("신규.txt");
                    Assert.True(await drive.RefreshDirectories());
                    CheckListing();
                    Assert.Equal("문서 0.txt", File.ReadAllText(Path.Combine(p.Drive + @"\", renamed)));
                    Assert.Equal("new", File.ReadAllText(Path.Combine(p.Drive + @"\", "신규.txt")));
                }
                finally { await drive.Stop(); }
                Assert.False(drive.Running);
                return;
            }
            // Use the same SFTP backend and VFS via local PROPFIND, without WinFsp.
            int port = FreePort(), control = FreePort();
            while (port == control) control = FreePort();
            var args = cmd.ArgumentList;
            args[0] = "serve";
            args[2] = args[1];
            args[1] = "webdav";
            args.Remove("--network-mode");
            args[args.IndexOf("--rc-addr") + 1] = $"127.0.0.1:{control}";
            foreach (var arg in new[] { "--addr", $"127.0.0.1:{port}", "--user", "test" }) args.Add(arg);
            cmd.Environment["RCLONE_PASS"] = secret;
            Assert.Contains("--read-only", args);
            using var session = new Mount();
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var rc = (HttpClient)typeof(Mount).GetField("rc", flags)!.GetValue(session)!;
            rc.BaseAddress = new Uri($"http://127.0.0.1:{control}/");
            rc.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(
                System.Text.Encoding.ASCII.GetBytes("dk:" + cmd.Environment["RCLONE_RC_PASS"])));
            vfs = Process.Start(cmd)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var ready = new TcpClient();
            while (!vfs.HasExited)
            {
                try { await ready.ConnectAsync(IPAddress.Loopback, port, timeout.Token); break; }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
                { await Task.Delay(50, timeout.Token); }
            }
            Assert.False(vfs.HasExited);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(
                System.Text.Encoding.ASCII.GetBytes("test:" + secret)));
            var timings = new List<double>();
            async Task ListFiles()
            {
                using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), $"http://127.0.0.1:{port}/");
                request.Headers.Add("Depth", "1");
                var watch = Stopwatch.StartNew();
                using var response = await http.SendAsync(request, timeout.Token);
                var body = await response.Content.ReadAsStringAsync(timeout.Token);
                timings.Add(watch.Elapsed.TotalMilliseconds);
                Assert.Equal(HttpStatusCode.MultiStatus, response.StatusCode);
                var names = System.Xml.Linq.XDocument.Parse(body).Descendants(System.Xml.Linq.XName.Get("href", "DAV:"))
                    .Select(x => Uri.UnescapeDataString(x.Value.Trim('/'))).Where(x => x != "").ToArray();
                Assert.Equal(expected.Count, names.Length);
                Assert.True(expected.SetEquals(names));
            }
            for (int i = 0; i < 6; i++) await ListFiles();
            const string added = "새 파일.txt";
            File.WriteAllText(Path.Combine(folder.FullName, added), "new");
            expected.Add(added);
            var refresh = Stopwatch.StartNew();
            Assert.True(await session.RefreshDirectories());
            output.WriteLine($"SFTP refresh ms: {refresh.Elapsed.TotalMilliseconds:F2}");
            await ListFiles();
            output.WriteLine($"SFTP listing ms (first, five repeats, after refresh): {string.Join(" ", timings.Select(t => t.ToString("F2")))}");
        }
        finally
        {
            foreach (var child in new[] { vfs, server })
            {
                if (child == null) continue;
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                child.Dispose();
            }
            temp.Delete(true);
        }
    }

    [LocalFact]
    public async Task MultipleHostKeys()
    {
        var exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!;
        var temp = Directory.CreateTempSubdirectory("dk-keys-");
        string At(string name) => Path.Combine(temp.FullName, name);
        try
        {
            var p = new Profile { Drive = "X:", Host = "127.0.0.1", Port = FreePort(), User = "test" };
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
            var root = Directory.CreateDirectory(At("files"));
            Key(At("rsa"));
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllText(At("ec"), ec.ExportECPrivateKeyPem());
            await GenerateEd25519(At("ed"));
            using (var keyFile = File.OpenText(At("ed")))
            {
                Assert.Null(Editor.KeyIssue(keyFile, out bool unencrypted));
                Assert.True(unencrypted);
            }
            File.WriteAllText(At("authorized"), "");
            using var server = Server(exe, root.FullName, "sftp", p.Port, secret,
                "--key", At("rsa"), "--key", At("ec"), "--key", At("ed"), "--authorized-keys", At("authorized"));
            try
            {
                await Task.Delay(600);
                var identity = await ServerIdentity.Read(p);
                Assert.Equal("ssh-ed25519", identity.Algorithm);
                identity.Save(temp.FullName, p);
                string file = ServerIdentity.TrustFile(temp.FullName, p);
                var plan = new MountPlan(exe, temp.FullName, file);
                async Task<bool> Verify(string expectedError = "key mismatch")
                {
                    var cmd = await plan.Prepare(p, secret);
                    string remote = cmd.ArgumentList[1];
                    cmd.ArgumentList.Clear();
                    foreach (var arg in new[] { "lsf", remote, "--config", "NUL", "--retries", "1" })
                        cmd.ArgumentList.Add(arg);
                    using var child = Process.Start(cmd)!;
                    var error = await child.StandardError.ReadToEndAsync();
                    await child.WaitForExitAsync();
                    if (child.ExitCode == 0) return true;
                    Assert.Contains(expectedError, error);
                    return false;
                }
                Assert.True(await Verify());
                foreach (string type in new[] { "rsa", "ecdsa" })
                {
                    var registered = await ServerIdentity.Read(p, type);
                    File.WriteAllText(file, $"{ServerIdentity.Address(p)} {registered.Algorithm} {registered.PublicKey}\n");
                    Assert.True(await ServerIdentity.MatchesSavedKey(temp.FullName, p));
                    var pinned = File.ReadAllBytes(file);
                    Assert.True(await Verify());
                    Assert.Equal(pinned, File.ReadAllBytes(file));
                    output.WriteLine($"Confirmed pinned {registered.Algorithm} with rclone.");
                }
                File.WriteAllText(file, $"{ServerIdentity.Address(p)} ssh-ed25519 invalid!\n");
                Assert.Null(await ServerIdentity.CompareSavedKey(temp.FullName, p));
                File.WriteAllText(file, $"{ServerIdentity.Address(p)} {identity.Algorithm} {identity.PublicKey}\n");
                var replaced = (await File.ReadAllTextAsync(file)).Trim().Split(' ');
                var blob = Convert.FromBase64String(replaced[2]);
                blob[^1] ^= 1;
                File.WriteAllText(file, $"{replaced[0]} {replaced[1]} {Convert.ToBase64String(blob)}\n");
                Assert.False(await Verify());

                // The endpoint now offers only an unregistered algorithm.
                File.WriteAllText(file, $"{ServerIdentity.Address(p)} {identity.Algorithm} {identity.PublicKey}\n");
                var original = File.ReadAllBytes(file);
                server.Kill();
                await server.WaitForExitAsync();
                using var rsaOnly = Server(exe, root.FullName, "sftp", p.Port, secret,
                    "--key", At("rsa"), "--authorized-keys", At("authorized"));
                try
                {
                    await Task.Delay(600);
                    Assert.Equal("ssh-rsa", (await ServerIdentity.Read(p)).Algorithm);
                    await Assert.ThrowsAsync<IOException>(() => ServerIdentity.CompareSavedKey(temp.FullName, p));
                    Assert.False(await Verify("no common algorithm"));
                    Assert.Equal(original, File.ReadAllBytes(file));
                    output.WriteLine("RSA-only endpoint refused with the Ed25519 pin preserved.");
                }
                finally { if (!rsaOnly.HasExited) { rsaOnly.Kill(); rsaOnly.WaitForExit(); } }
            }
            finally { if (!server.HasExited) { server.Kill(); server.WaitForExit(); } }
        }
        finally { temp.Delete(true); }
    }

    [LocalFact]
    public async Task TrayReconnect()
    {
        var root = Directory.CreateTempSubdirectory("dk-tray-");
        string At(string name) => Path.Combine(root.FullName, name);
        var exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!;
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var drive = Enumerable.Range('D', 23).Reverse().Select(n => (char)n + ":")
            .Except(Environment.GetLogicalDrives().Select(s => s[..2])).First();
        var p = new Profile { Drive = drive, Name = "재연결 시험", Port = FreePort(), Host = "127.0.0.1",
            User = "test", Secret = secret, Auto = true };
        try
        {
            File.Copy(exe, At("rclone.exe"));
            Directory.CreateDirectory(At("server"));
            File.WriteAllText(At("server/edit.txt"), "server");
            _ = Key(At("host"));
            File.WriteAllText(At("authorized"), "");
            _ = Key(At("other-host"));
            // Let out-of-band changes reach the client without a second directory cache on the test server.
            Process Start(bool different = false) => Server(exe, At("server"), "sftp", p.Port, secret,
                "--dir-cache-time", "0s", "--key", At(different ? "other-host" : "host"), "--authorized-keys", At("authorized"));
            var server = Start();
            void Stop()
            {
                if (!server.HasExited) { server.Kill(); server.WaitForExit(); }
                server.Dispose();
            }
            try
            {
                await Task.Delay(500);
                (await ServerIdentity.Read(p)).Save(root.FullName, p);
                var store = new ProfileStore(root.FullName);
                store.Save([p with { Secret = "expired" }]);
                await WindowsTests.CheckCredentialRetry(store, p);
                var other = p with { Id = Guid.NewGuid(), Name = "정상 연결", Auto = false, Cache = "writes", Port = FreePort(),
                    Drive = Enumerable.Range('D', 23).Reverse().Select(n => (char)n + ":")
                        .First(d => d != drive && !Environment.GetLogicalDrives().Contains(d + @"\")) };
                using var healthy = Server(exe, At("server"), "sftp", other.Port, secret, "--key", At("host"),
                    "--authorized-keys", At("authorized"));
                try
                {
                    await Task.Delay(500);
                    (await ServerIdentity.Read(other)).Save(root.FullName, other);
                    store.Save([other, p]);
                    await WindowsTests.CheckReconnect(store, p, other, Stop, () =>
                    {
                        Directory.CreateDirectory(At("server/하위"));
                        File.WriteAllText(At("server/하위/검사.txt"), "read");
                        File.WriteAllText(At("server/복귀.txt"), "new");
                        server = Start();
                    }, () => server = Start(true));
                }
                finally
                {
                    if (!healthy.HasExited) { healthy.Kill(); await healthy.WaitForExitAsync(); }
                }
                Assert.False(ProfileStore.Occupied(other, []));
                Assert.Equal("server", File.ReadAllText(At("server/edit.txt")));
                Assert.False(ProfileStore.Occupied(p, []));
            }
            finally { Stop(); }
        }
        finally { root.Delete(true); }
    }

    [LocalFact]
    public async Task ControlEndpointAloneIsNotConnected()
    {
        var drive = Enumerable.Range('D', 23).Reverse().Select(n => (char)n + ":")
            .Except(Environment.GetLogicalDrives().Select(s => s[..2])).First();
        var plan = new MountPlan(Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!, Path.GetTempPath(), "");
        var cmd = plan.Build(new Profile { Drive = drive }, "");
        cmd.ArgumentList.Clear();
        foreach (string arg in new[] { "rcd", "--config", "NUL", "--rc-addr", "127.0.0.1:0", "--contimeout", "1s" })
            cmd.ArgumentList.Add(arg);
        using var session = new Mount();
        await Assert.ThrowsAsync<TimeoutException>(() => session.Start(cmd, drive));
        Assert.Equal(Phase.Failed, session.State);
        Assert.False(session.Running);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("[]", false)]
    [InlineData("""{"forgotten":null}""", false)]
    [InlineData("""{"forgotten":[],"forgotten":[]}""", false)]
    [InlineData("null", true)]
    [InlineData("[]", true)]
    [InlineData("{", true)]
    [InlineData("""{"result":{"":"failed","":"OK"}}""", true)]
    [InlineData("""{"result":{"other":"OK"}}""", true)]
    [InlineData("""{"result":{"":"\uD800"}}""", true)]
    [InlineData("""{"\uDC00":[],"forgotten":[]}""", false)]
    [InlineData("""{"error":"forget failed","forgotten":[]}""", false)]
    [InlineData("""{"error":"refresh failed","result":{"":"OK"}}""", true)]
    public Task RefreshRejectsInvalidReply(string invalid, bool atRoot) =>
        WithRefreshServer(async (session, reply) =>
        {
            const string forgotten = """{"forgotten":[]}""";
            const string refreshed = """{"result":{"":"OK"}}""";
            var first = session.RefreshDirectories();
            await reply("forget", atRoot ? forgotten : invalid);
            if (atRoot) await reply("refresh", invalid);
            Assert.False(await first);

            var retry = session.RefreshDirectories();
            await reply("forget", forgotten);
            await reply("refresh", refreshed);
            Assert.True(await retry);
        });

    [Theory]
    [InlineData("{", false)]
    [InlineData("null", false)]
    [InlineData("""{"diskCache":{}}""", false)]
    [InlineData("""{"diskCache":{"path":"\uD800","outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""", false)]
    [InlineData("""{"diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":-1,"uploadsInProgress":0}}""", false)]
    [InlineData("""{"diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""", true)]
    [InlineData("""{"error":"stats unavailable","diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""", false)]
    public Task HostKeyRefreshRequiresValidStats(string body, bool newWarning) =>
        WithRefreshServer(async (session, reply) =>
        {
            const string ready = """{"diskCache":{"outOfSpace":false,"erroredFiles":0,"uploadsQueued":0,"uploadsInProgress":0}}""";
            async Task<string?> Refresh(string stats, bool warn)
            {
                var refresh = session.RefreshStatus(session.FailureVersion, hostKeyMatched: true);
                await reply("forget", """{"forgotten":[]}""");
                await reply("refresh", """{"result":{"":"OK"}}""");
                if (warn) session.MarkHostKeyMismatch();
                await reply("stats", stats);
                return await refresh;
            }
            var warning = session.MarkHostKeyMismatch();
            Assert.Null(await Refresh(body, newWarning));
            Assert.True(session.HostKeyReview);
            Assert.Equal(warning, session.TrustFailure);
            Assert.Equal("준비", await Refresh(ready, false));
            Assert.False(session.HostKeyReview);
            Assert.Null(session.TrustFailure);
            Assert.Equal("전송 상태 미확인", await Refresh("{}", false));
            session.MarkHostKeyMismatch();
            Assert.Equal("전송 실패", await Refresh(ready.Replace("false", "true"), false));
            Assert.False(session.HostKeyReview);
            Assert.Null(session.TrustFailure);
        });

    [Theory]
    [InlineData("tls: failed to verify certificate: x509: certificate signed by unknown authority", "인증서")]
    [InlineData("PROPFIND failed: 401 Unauthorized", "인증에 실패")]
    [InlineData("403 Forbidden", "접근이 거부")]
    public Task RootRefreshReportsFailure(string diagnostic, string warning) =>
        WithRefreshServer(async (session, reply) =>
        {
            int before = session.FailureVersion;
            var refresh = session.RefreshDirectories();
            await reply("forget", """{"forgotten":[]}""");
            await reply("refresh", System.Text.Json.JsonSerializer.Serialize(new
            {
                result = new Dictionary<string, string> { [""] = diagnostic }
            }));
            Assert.False(await refresh);
            Assert.Contains(warning, session.TrustFailure);
            Assert.False(session.TryClearFailure(before));
            Assert.DoesNotContain(diagnostic, session.TrustFailure);
        });

    static async Task WithRefreshServer(Func<Mount, Func<string, string, Task>, Task> test)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var session = new Mount();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var rc = (HttpClient)typeof(Mount).GetField("rc", flags)!.GetValue(session)!;
        rc.BaseAddress = new Uri($"http://{listener.LocalEndpoint}/");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        async Task Reply(string path, string body)
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            Assert.Equal($"POST /vfs/{path} HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
            var response = $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(response), timeout.Token);
        }
        await test(session, Reply);
    }

    [LocalFact]
    public async Task HeadlessWriteBack()
    {
        foreach (var mode in new[] { "full", "writes" })
            foreach (bool interrupt in new[] { false, true })
                await CheckWriteBack(mode, interrupt);
    }

    async Task CheckWriteBack(string mode, bool interrupt)
    {
        var root = Directory.CreateTempSubdirectory("dk-writeback-");
        var exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!;
        var plan = new MountPlan(exe, root.FullName, "");
        int port = FreePort(), control = FreePort();
        while (control == port) control = FreePort();
        var profile = new Profile { Host = "127.0.0.1", Port = port, Protocol = "WebDAV", Drive = "X:", Cache = mode, ReadOnly = false };
        string folder = Directory.CreateDirectory(Path.Combine(root.FullName, "server")).FullName;
        string destination = Path.Combine(folder, "edit.txt");
        if (interrupt) File.WriteAllText(destination, "initial");
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var cmd = ServerCommand(exe, folder, "webdav", port, secret, "--cache-dir", plan.CachePath(profile),
            "--vfs-cache-mode", mode, "--vfs-write-back", interrupt ? "30s" : "2s",
            "--rc", "--rc-addr", $"127.0.0.1:{control}");
        cmd.Environment["RCLONE_RC_USER"] = "test";
        cmd.Environment["RCLONE_RC_PASS"] = secret;

        // Substitute a loopback VFS for WinFsp. Exercise the actual status and stop paths only.
        using var session = new Mount();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var child = (Process)typeof(Mount).GetField("process", flags)!.GetValue(session)!;
        var rc = (HttpClient)typeof(Mount).GetField("rc", flags)!.GetValue(session)!;
        rc.BaseAddress = new Uri($"http://127.0.0.1:{control}/");
        string auth = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("test:" + secret));
        rc.DefaultRequestHeaders.Authorization = new("Basic", auth);
        child.StartInfo = cmd;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        bool started = false;
        try
        {
            started = child.Start();
            typeof(Mount).GetField("started", flags)!.SetValue(session, started);
            typeof(Mount).GetField("writeRoot", flags)!.SetValue(session, plan.WriteRoot(profile));
            typeof(Mount).GetProperty("State")!.SetValue(session, Phase.Online);
            using var client = new TcpClient();
            while (true)
            {
                Assert.True(session.Running);
                try { await client.ConnectAsync(IPAddress.Loopback, port, token); break; }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
                { await Task.Delay(50, token); }
            }
            if (!interrupt && mode == "full")
            {
                Assert.True(await session.RefreshDirectories());
                // A different target of this profile has dirty bytes outside the live VFS queue.
                var previous = Directory.CreateDirectory(plan.CachePath(profile with { Folder = "previous" }));
                try
                {
                    string Item(string kind) => Path.Combine(previous.CreateSubdirectory(Path.Combine(kind, "remote")).FullName, "old.bin");
                    string old = Item("vfs");
                    using (var file = File.Create(old)) file.SetLength(32 * 1024 * 1024);
                    File.WriteAllText(Item("vfsMeta"), """{"Size":33554432,"Dirty":true,"Rs":[{"Pos":0,"Size":33554432}]}""");
                    Assert.Equal("전송 대기", await session.TransferStatus());
                    var times = new List<double>();
                    for (int i = 0; i < 6; i++)
                    {
                        var watch = Stopwatch.StartNew();
                        var pending = await Assert.ThrowsAsync<UploadHold>(session.Stop);
                        if (i > 0) times.Add(watch.Elapsed.TotalMilliseconds);
                        Assert.Contains("미전송 · 서버 기준 내용 미확인    old.bin", Assert.Single(pending.Files));
                        Assert.True(session.Running);
                    }
                    output.WriteLine($"32 MiB hold ms: {string.Join(" ", times.Select(t => t.ToString("F2")))}");
                    File.WriteAllText(old, "changed");
                    var changed = await Assert.ThrowsAsync<UploadHold>(session.Stop);
                    Assert.Contains("부분 캐시", Assert.Single(changed.Files));
                    Assert.Equal("changed", File.ReadAllText(old));
                }
                finally { previous.Delete(true); }
                Assert.Equal("준비", await session.TransferStatus());
            }
            using var stream = client.GetStream();
            var data = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
            string headers = $"PUT /edit.txt HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Basic {auth}\r\n" +
                $"Content-Length: {data.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(headers), token);
            await stream.WriteAsync(data.AsMemory(0, data.Length / 2), token);
            // Do not open metadata while rclone is creating it on Windows.
            string cache = Path.Combine(plan.CachePath(profile), "vfs");
            while (!Directory.Exists(cache) || !Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories)
                .Any(path => new FileInfo(path).Length == data.Length / 2))
            {
                Assert.True(session.Running);
                Assert.False(stream.DataAvailable, "The server replied before the PUT body was complete.");
                await Task.Delay(25, token);
            }
            using var stats = await rc.PostAsync("vfs/stats", null, token);
            stats.EnsureSuccessStatusCode();
            Assert.Equal("준비", Mount.ParseTransferStatus(await stats.Content.ReadAsByteArrayAsync(token)));
            async Task CheckHold()
            {
                var hold = await Assert.ThrowsAsync<UploadHold>(session.Stop);
                Assert.Contains("edit.txt", Assert.Single(hold.Files));
                Assert.False(session.StopRequested);
                Assert.True(session.Running);
                Assert.Equal(Phase.Online, session.State);
                if (interrupt) Assert.Equal("initial", File.ReadAllText(destination));
                else Assert.False(File.Exists(destination));
            }
            Assert.NotEqual("준비", await session.TransferStatus());
            // Simulate unavailable RC stats and queue on this isolated server while the PUT is open.
            var savedAuth = rc.DefaultRequestHeaders.Authorization;
            rc.DefaultRequestHeaders.Authorization = null;
            try
            {
                var error = await Assert.ThrowsAsync<HttpRequestException>(session.TransferStatus);
                Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
                await CheckHold();
            }
            finally { rc.DefaultRequestHeaders.Authorization = savedAuth; }
            await CheckHold();
            await stream.WriteAsync(data.AsMemory(data.Length / 2), token);
            using var reader = new StreamReader(stream);
            Assert.StartsWith("HTTP/1.1 201", await reader.ReadLineAsync(token));
            Assert.Equal("전송 대기", await session.TransferStatus());
            await CheckHold();
            if (interrupt)
            {
                child.Kill();
                await child.WaitForExitAsync(token);
                Assert.Equal("initial", File.ReadAllText(destination));
                File.WriteAllText(destination, "external change");
                var restarted = new MountPlan(exe, root.FullName, "");
                var blocked = await Assert.ThrowsAsync<PendingCache>(() => restarted.Prepare(profile, secret, false));
                var recovered = Path.Combine(root.FullName, "saved");
                await Assert.Single(blocked.Items).CopyTo(recovered);
                Assert.Equal(data, File.ReadAllBytes(recovered));
                Assert.Equal("external change", File.ReadAllText(destination));
            }
            else
            {
                while (await session.TransferStatus() != "준비") await Task.Delay(50, token);
                Assert.Equal(data, File.ReadAllBytes(destination));
                Assert.False(session.StopRequested);
                await session.Stop();
                Assert.True(session.StopRequested);
                Assert.False(session.Running);
                Assert.Equal(Phase.Offline, session.State);
            }
            output.WriteLine($"{mode} interrupted={interrupt}: open and queued stops held, bytes verified");
        }
        finally
        {
            if (started && !child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
            root.Delete(true);
        }
    }

    [LocalFact]
    public async Task InterruptedSftpDownloadRequiresFreshCopy()
    {
        var root = Directory.CreateTempSubdirectory("dk-interrupt-");
        string At(string file) => Path.Combine(root.FullName, file);
        var exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!;
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var p = new Profile { Host = "127.0.0.1", Port = FreePort(), User = "test", Protocol = "SFTP",
            Drive = Directory.CreateDirectory(At("view")).FullName, Timeout = 5, Bandwidth = 2 };
        var plan = new MountPlan(exe, root.CreateSubdirectory("app").FullName, At("known_hosts"));
        var folder = root.CreateSubdirectory("server").FullName;
        Process Start() => Server(exe, folder, "sftp", p.Port, secret, "--dir-cache-time", "0s",
            "--key", At("host"), "--authorized-keys", At("authorized"));
        Process? server = null;
        try
        {
            File.WriteAllText(plan.KnownHosts, $"[127.0.0.1]:{p.Port} " + Key(At("host")) + "\n");
            File.WriteAllText(At("authorized"), "");
            var source = Path.Combine(p.Drive, "중단.bin");
            var remote = Path.Combine(folder, "중단.bin");
            File.WriteAllText(source, "cached");
            var bytes = RandomNumberGenerator.GetBytes(8 * 1024 * 1024);
            File.WriteAllBytes(remote, bytes);
            server = Start();
            await Task.Delay(500);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var download = plan.CreateWorkCopy(p, secret, source, timeout.Token, () => Task.FromResult(true));
            long received = 0;
            while (!download.IsCompleted)
            {
                var partial = new DirectoryInfo(plan.Root).GetFiles("*.partial").SingleOrDefault();
                // Directory enumeration can report a stale size while the writer holds the file open.
                partial?.Refresh();
                if (partial is { Exists: true, Length: >= 256 * 1024 } && partial.Length < bytes.Length)
                {
                    received = partial.Length;
                    server.Kill();
                    break;
                }
                await Task.Delay(25);
            }
            await Assert.ThrowsAsync<IOException>(() => download);
            Assert.InRange(received, 256 * 1024, bytes.Length - 1);
            await server.WaitForExitAsync(timeout.Token);
            Assert.Empty(plan.WorkCopies(p));
            Assert.Empty(Directory.GetFiles(plan.Root, "*.partial"));
            Assert.False(PendingCache.HasPending(plan.WriteRoot(p)));
            Assert.Equal("cached", File.ReadAllText(source));
            Assert.Equal(bytes, File.ReadAllBytes(remote));

            // Keep the length and change the prefix already received before reconnecting.
            bytes[0] ^= 1;
            File.WriteAllBytes(remote, bytes);
            server.Dispose();
            server = null;
            server = Start();
            await Task.Delay(500);
            var copy = await plan.CreateWorkCopy(p, secret, source, timeout.Token, () => Task.FromResult(true));
            Assert.Equal(bytes, File.ReadAllBytes(copy.PathOnDisk));
            Assert.Single(plan.WorkCopies(p));
            Assert.Empty(Directory.GetFiles(plan.Root, "*.partial"));
        }
        finally
        {
            if (server is { HasExited: false }) { server.Kill(); await server.WaitForExitAsync(); }
            server?.Dispose();
            root.Delete(true);
        }
    }

    [LocalFact]
    public async Task SftpWorkCopyRevision() => await CheckWorkCopyRevision("SFTP");

    [LocalFact]
    public async Task WebDavWorkCopyRevision() => await CheckWorkCopyRevision("WebDAV");

    async Task CheckWorkCopyRevision(string protocol)
    {
        var root = Directory.CreateTempSubdirectory("dk-revision-");
        string At(string file) => Path.Combine(root.FullName, file);
        var exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!;
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        // A temporary directory stands in for the drive view. All server reads use rclone.
        var p = new Profile { Host = "127.0.0.1", Port = FreePort(), User = "test", Protocol = protocol,
            Drive = Directory.CreateDirectory(At("view")).FullName };
        var plan = new MountPlan(exe, root.CreateSubdirectory("app").FullName, At("known_hosts"));
        Process? server = null;
        try
        {
            var folder = Directory.CreateDirectory(At("server")).FullName;
            if (protocol == "SFTP")
            {
                File.WriteAllText(plan.KnownHosts, $"[127.0.0.1]:{p.Port} " + Key(At("host")) + "\n");
                File.WriteAllText(At("authorized"), Key(At("client")) + "\n");
                server = Server(exe, folder, "sftp", p.Port, secret, "--dir-cache-time", "0s",
                    "--key", At("host"), "--authorized-keys", At("authorized"));
            }
            else
            {
                using var rsa = RSA.Create(2048);
                var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var san = new SubjectAlternativeNameBuilder();
                san.AddIpAddress(IPAddress.Loopback);
                req.CertificateExtensions.Add(san.Build());
                using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now.AddDays(1));
                File.WriteAllText(At("cert.pem"), cert.ExportCertificatePem());
                File.WriteAllText(At("tls.pem"), rsa.ExportRSAPrivateKeyPem());
                plan = plan with { WebDavCaCertificate = At("cert.pem") };
                server = Server(exe, folder, "webdav", p.Port, secret, "--dir-cache-time", "0s",
                    "--cert", At("cert.pem"), "--key", At("tls.pem"));
            }
            await Task.Delay(500);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            p = p with { Timeout = 5, Bandwidth = 8, SftpRequests = 2, Transfers = 3 };
            foreach (bool hash in new[] { true, false })
            {
                var read = await plan.ReadCommand(p, secret, hash);
                var args = read.ArgumentList;
                Assert.Equal(hash ? "hashsum" : "cat", args[0]);
                Assert.DoesNotContain("--rc", args);
                Assert.DoesNotContain("--cache-dir", args);
                Assert.DoesNotContain(secret, args);
                Assert.Contains("--no-traverse", args);
                Assert.Contains("--bwlimit", args);
                Assert.Equal("8M", args[args.IndexOf("--bwlimit") + 1]);
                Assert.Equal("3", args[args.IndexOf("--transfers") + 1]);
                Assert.Equal("5s", args[args.IndexOf("--contimeout") + 1]);
                if (protocol == "SFTP")
                    Assert.Equal("2", args[args.IndexOf("--sftp-concurrency") + 1]);
                else Assert.DoesNotContain("--sftp-concurrency", args);
            }
            // Both spellings may coexist on the same NAS. Never normalize one into the other.
            bool useKey = protocol == "SFTP";
            var exact = p with { Id = Guid.NewGuid(), Key = useKey ? At("client") : "" };
            string credential = useKey ? "" : secret;
            string composed = "문서 #1.txt";
            string decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);
            string localDir = Directory.CreateDirectory(Path.Combine(p.Drive, "하위 [01]")).FullName;
            string serverDir = Directory.CreateDirectory(Path.Combine(folder, "하위 [01]")).FullName;
            File.WriteAllText(Path.Combine(serverDir, composed), "first");
            File.WriteAllText(Path.Combine(serverDir, decomposed), "other");
            foreach (var (file, expected) in new[] { (composed, "first"), (decomposed, "other") })
            {
                string selected = Path.Combine(localDir, file);
                File.WriteAllText(selected, "cached");
                var exactCopy = await plan.CreateWorkCopy(exact, credential, selected, timeout.Token, () => Task.FromResult(true));
                Assert.Equal(expected, File.ReadAllText(exactCopy.PathOnDisk));
                Assert.True(await plan.CompareServer(exact, credential, exactCopy, timeout.Token));
                Assert.Equal("cached", File.ReadAllText(selected));
            }
            var pair = plan.WorkCopies(exact);
            Assert.Equal(2, pair.Count);
            Assert.NotEqual(pair[0].DisplayName.Normalize(), pair[1].DisplayName.Normalize());
            Assert.Contains(pair, item => item.Name == Path.Combine("하위 [01]", composed));
            Assert.Contains(pair, item => item.Name == Path.Combine("하위 [01]", decomposed));
            Assert.Equal("first", File.ReadAllText(Path.Combine(serverDir, composed)));
            Assert.Equal("other", File.ReadAllText(Path.Combine(serverDir, decomposed)));

            const string name = "변경 #1 100%.txt";
            var source = Path.Combine(p.Drive, name);
            var remote = Path.Combine(folder, name);
            File.WriteAllText(source, "cached");
            if (protocol == "WebDAV")
            {
                var url = $"https://127.0.0.1:{p.Port}/팀%20자료/%23%25%20%252F/";
                var dav = Assert.IsType<DavAddress>(DavAddress.Parse(url));
                Assert.Equal("/팀 자료/#% %2F/", dav.Folder);
                var nested = p with { Host = dav.Host, Port = dav.Port, Https = dav.Https, Folder = dav.Folder };
                var nestedRoot = Directory.CreateDirectory(Path.Combine(folder, "팀 자료", "#% %2F"));
                File.WriteAllText(Path.Combine(nestedRoot.FullName, name), "nested");
                File.WriteAllText(remote, "root");
                var copy = await plan.CreateWorkCopy(nested, secret, source, timeout.Token, () => Task.FromResult(true));
                // Authentication failures must never become a retry with unverified bytes.
                var fresh = nested with { Id = Guid.NewGuid() };
                var untrusted = plan with { WebDavCaCertificate = null };
                Task<bool> NoRetry() => throw new InvalidOperationException("Unexpected download prompt");
                await Assert.ThrowsAsync<IOException>(() =>
                    untrusted.CreateWorkCopy(fresh, secret, source, timeout.Token, NoRetry));
                await Assert.ThrowsAsync<MountPlan.ReadCredentialRejected>(() =>
                    plan.CreateWorkCopy(fresh, "incorrect", source, timeout.Token, NoRetry));
                Assert.Empty(plan.WorkCopies(fresh));
                Assert.Null(await untrusted.CompareServer(nested, secret, copy, timeout.Token));
                await Assert.ThrowsAsync<MountPlan.ReadCredentialRejected>(() =>
                    plan.CompareServer(nested, "incorrect", copy, timeout.Token));
                Assert.Equal("cached", File.ReadAllText(source));
                Assert.Equal("nested", File.ReadAllText(Path.Combine(nestedRoot.FullName, name)));
                Assert.Empty(Directory.GetFiles(plan.Root, "*.partial"));
                Assert.Equal("nested", File.ReadAllText(copy.PathOnDisk));
                Assert.True(await plan.CompareServer(nested, secret, copy, timeout.Token));
                Assert.Equal("root", File.ReadAllText(remote));
            }
            foreach (var revision in new[] { "server", "s", "" })
            {
                File.WriteAllText(remote, "origin");
                var time = File.GetLastWriteTimeUtc(remote);
                int prompts = 0;
                Task<bool> Confirm()
                {
                    prompts++;
                    string partial = Assert.Single(Directory.GetFiles(plan.Root, "*.partial"));
                    Assert.Throws<IOException>(() =>
                    {
                        using var writer = File.Open(partial, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    });
                    File.WriteAllText(remote, revision);
                    File.SetLastWriteTimeUtc(remote, time);
                    return Task.FromResult(true);
                }
                var error = await Assert.ThrowsAsync<IOException>(() =>
                    plan.CreateWorkCopy(p, secret, source, timeout.Token, Confirm));
                Assert.Contains("서버 파일이 바뀌었습니다", error.Message);
                Assert.Equal(1, prompts);
                Assert.Equal("cached", File.ReadAllText(source));
                Assert.Equal(revision, File.ReadAllText(remote));
                Assert.Empty(plan.WorkCopies(p));
                Assert.Empty(Directory.GetFiles(plan.Root, "*.partial"));
            }
            // The destination may change while the user confirms a fresh download.
            var redirected = p with { Id = Guid.NewGuid() };
            var outside = root.CreateSubdirectory("outside");
            var link = plan.WorkRoot(redirected);
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            var blocked = await Assert.ThrowsAsync<IOException>(() =>
                plan.CreateWorkCopy(redirected, secret, source, timeout.Token, () =>
                {
                    Directory.CreateSymbolicLink(link, outside.FullName);
                    return Task.FromResult(true);
                }));
            Assert.Contains("링크", blocked.Message);
            Assert.Empty(outside.GetFileSystemInfos());
            Assert.Empty(Directory.GetFiles(plan.Root, "*.partial"));
            Assert.Empty(File.ReadAllBytes(remote));
            Assert.Equal("cached", File.ReadAllText(source));
            // A confirmed, stable empty file is legitimate on a fresh attempt.
            var item = await plan.CreateWorkCopy(p, secret, source, timeout.Token, () => Task.FromResult(true));
            Assert.Empty(File.ReadAllBytes(item.PathOnDisk));
            Assert.True(await plan.CompareServer(p, secret, item, timeout.Token));
            File.WriteAllText(item.PathOnDisk, "edited");
            // This fixture uses a local drive for the picker. Use a separate letter
            // when testing export to the local disk, as on a real mount.
            var exportProfile = p with { Drive = p.Drive == "Z:" ? "Y:" : "Z:" };
            var initial = await plan.CompareVersions(exportProfile, secret, item, timeout.Token);
            Assert.Equal(MountPlan.Comparison.LocalChanged, initial.Status);
            var saved = Path.Combine(root.FullName, "server-copy.txt");
            var bytes = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
            File.WriteAllBytes(remote, bytes);
            await Assert.ThrowsAsync<IOException>(() => plan.SaveServerVersion(exportProfile, secret, item,
                Assert.IsType<MountPlan.ServerVersion>(initial.Version), saved, timeout.Token));
            Assert.False(File.Exists(saved));
            var updated = await plan.CompareVersions(exportProfile, secret, item, timeout.Token);
            Assert.Equal(MountPlan.Comparison.BothChanged, updated.Status);
            var stage = Directory.CreateDirectory(Path.Combine(plan.CachePath(p), "stage"));
            var unsafeTarget = Path.Combine(stage.FullName, "server-copy.txt");
            await Assert.ThrowsAsync<IOException>(() => plan.SaveServerVersion(exportProfile, secret, item,
                Assert.IsType<MountPlan.ServerVersion>(updated.Version), unsafeTarget, timeout.Token));
            await Assert.ThrowsAsync<IOException>(() => plan.ExportLocalCopy(item, unsafeTarget, timeout.Token));
            string localExport = At("local-copy.txt");
            await plan.ExportLocalCopy(item, localExport, timeout.Token);
            Assert.Equal("edited", File.ReadAllText(localExport));
            Assert.Empty(stage.GetFileSystemInfos());
            Assert.False(PendingCache.HasPending(plan.WriteRoot(p)));
            await plan.SaveServerVersion(exportProfile, secret, item, Assert.IsType<MountPlan.ServerVersion>(updated.Version),
                saved, timeout.Token);
            Assert.Equal(bytes, File.ReadAllBytes(saved));
            await Assert.ThrowsAsync<IOException>(() => plan.CreateWorkCopy(p, secret, source, timeout.Token,
                () => throw new InvalidOperationException("Existing work must not be replaced.")));
            Assert.Equal("edited", File.ReadAllText(item.PathOnDisk));
            var separate = p with { Id = Guid.NewGuid() };
            var large = await plan.CreateWorkCopy(separate, secret, source, timeout.Token, () => Task.FromResult(true));
            Assert.Equal(bytes, File.ReadAllBytes(large.PathOnDisk));
            string original = Path.Combine(outside.FullName, name);
            File.Move(large.PathOnDisk, original);
            File.CreateSymbolicLink(large.PathOnDisk, original);
            var changedPath = await Assert.ThrowsAsync<IOException>(() =>
                plan.CompareServer(separate, secret, large, timeout.Token));
            Assert.Contains("링크", changedPath.Message);
            Assert.Equal(bytes, File.ReadAllBytes(original));
            Assert.Equal(bytes, File.ReadAllBytes(remote));
            Assert.Equal("cached", File.ReadAllText(source));
            Assert.Empty(Directory.GetFiles(plan.Root, "*.partial"));
        }
        finally
        {
            if (server is { HasExited: false }) { server.Kill(); await server.WaitForExitAsync(); }
            server?.Dispose();
            root.Delete(true);
        }
    }

    [LocalFact]
    public async Task SaveWorkDuringComparison()
    {
        var root = Directory.CreateTempSubdirectory("dk-compare-");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var p = new Profile { Protocol = "WebDAV", Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
        var plan = new MountPlan(Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!, root.FullName, "");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var path = Path.Combine(Directory.CreateDirectory(plan.WorkRoot(p)).FullName, "문서.txt");
            File.WriteAllText(path, "처음");
            var item = Assert.Single(plan.WorkCopies(p));
            var compare = plan.CompareServer(p, "", item, cancel.Token);
            try
            {
                // Hold the TLS handshake until the editor has replaced its file.
                using var client = await listener.AcceptTcpClientAsync(cancel.Token);
                Assert.False(compare.IsCompleted);
                File.WriteAllText(path + ".tmp", "수정");
                File.Move(path + ".tmp", path, true);
            }
            finally
            {
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compare);
            }
            Assert.Equal("수정", File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }

    [LocalFact]
    public async Task LocalServers()
    {
        string exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE")!;
        var root = Directory.CreateTempSubdirectory("dk-local-");
        string At(string file) => Path.Combine(root.FullName, file);
        var plan = new MountPlan(exe, root.FullName, At("known_hosts"));
        var drives = Enumerable.Range('D', 23).Reverse().Select(n => (char)n + ":")
            .Except(Environment.GetLogicalDrives().Select(s => s[..2])).Take(2).ToArray();
        Assert.Equal(2, drives.Length);
        var port = FreePort();
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var p = new Profile { Name = "개인 NAS", Host = "127.0.0.1", Port = port, User = "test", Drive = drives[0] };
        Directory.CreateDirectory(At("root/한글 폴더"));
        const string name = "한글 폴더/파일 1.txt";
        string source = At("root/" + name);
        File.WriteAllText(source, "처음");
        var samples = Directory.CreateDirectory(At("root/목록"));
        for (int i = 0; i < 1000; i++)
            File.WriteAllText(Path.Combine(samples.FullName, $"문서 {i}." + new[] { "php", "js", "css" }[i % 3]), "내용");
        if (Environment.GetEnvironmentVariable("DK_BENCHMARK") == "1")
        {
            var big = Directory.CreateDirectory(At("root/대량"));
            for (int i = 0; i < 10000; i++) File.WriteAllText(Path.Combine(big.FullName, $"파일 {i}.js"), "내용");
        }
        File.WriteAllText(plan.KnownHosts, $"[127.0.0.1]:{port} " + Key(At("host")) + "\n");
        File.WriteAllText(At("authorized"), Key(At("client")) + "\n");
        using var ssh = Server(exe, At("root"), "sftp", port, secret, "--dir-cache-time", "0s", "--key", At("host"), "--authorized-keys", At("authorized"));
        Process? web = null;
        var sessions = new List<Mount>();
        async Task<Mount> Open(Profile profile, string pass, bool trial = true)
        {
            Assert.False(ProfileStore.Occupied(profile, []));
            var cmd = await plan.Prepare(profile, pass, trial);
            var session = new Mount();
            sessions.Add(session);
            await session.Start(cmd, profile.Drive);
            return session;
        }
        string Mounted(Profile profile) => Path.Combine(profile.Drive + @"\", name);
        try
        {
            await Task.Delay(500);
            if (ssh.HasExited) throw new IOException((await ssh.StandardError.ReadToEndAsync()).Replace(secret, "***"));
            var invalidSftp = await Assert.ThrowsAsync<IOException>(() => Open(p, "invalid"));
            Assert.Contains("인증에 실패", invalidSftp.Message);
            var hosts = File.ReadAllText(plan.KnownHosts);
            File.WriteAllText(plan.KnownHosts, $"[127.0.0.1]:{port} " + File.ReadAllText(At("authorized")));
            await Assert.ThrowsAsync<IOException>(() => Open(p, secret));
            File.WriteAllText(plan.KnownHosts, hosts);
            var identity = await ServerIdentity.Read(p);
            identity.Save(root.FullName, p);
            plan = plan with { KnownHosts = ServerIdentity.TrustFile(root.FullName, p) };
            Assert.Equal(hosts.Trim(), File.ReadAllText(plan.KnownHosts).Trim());
            var first = await Open(p, secret);
            CheckShare(p);
            Assert.Equal("처음", File.ReadAllText(Mounted(p)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                plan.CreateWorkCopy(p, secret, Mounted(p), new CancellationToken(true)));
            Assert.Empty(Directory.GetFiles(plan.Root, "*.partial"));
            File.WriteAllText(source, "다름");
            try
            {
                Assert.Equal("처음", File.ReadAllText(Mounted(p)));
                await Assert.ThrowsAsync<IOException>(() => plan.CreateWorkCopy(p, secret, Mounted(p), default));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    plan.CreateWorkCopy(p, secret, Mounted(p), default, () => Task.FromResult(false)));
                Assert.Empty(plan.WorkCopies(p));
                var retry = p with { Id = Guid.NewGuid() };
                int prompts = 0;
                var received = await plan.CreateWorkCopy(retry, secret, Mounted(p), default, () => Task.FromResult(++prompts == 1));
                Assert.Equal(1, prompts);
                Assert.Equal("다름", File.ReadAllText(received.PathOnDisk));
                Assert.Equal("다름", File.ReadAllText(source));
                Assert.Equal("처음", File.ReadAllText(Mounted(p)));
                Assert.Empty(Directory.GetFiles(plan.Root, "*.partial"));
            }
            finally { File.WriteAllText(source, "처음"); }
            var work = await plan.CreateWorkCopy(p, secret, Mounted(p), default);
            Assert.True(await plan.CompareServer(p, secret, work, default));
            await WindowsTests.CheckWorkEdit(p, work, plan, secret);
            foreach (var version in new[] { "수정 1", "수정 2" })
            {
                File.WriteAllText(work.PathOnDisk + ".tmp", version);
                File.Move(work.PathOnDisk + ".tmp", work.PathOnDisk, true);
            }
            var reopened = Assert.Single(new MountPlan(exe, root.FullName, plan.KnownHosts).WorkCopies(p));
            Assert.False(await plan.CompareServer(p, secret, reopened, default));
            await WindowsTests.CheckServerDialog(p, reopened, plan, secret, working: true);
            await Assert.ThrowsAsync<IOException>(() => plan.CreateWorkCopy(p, secret, Mounted(p), default));
            await Assert.ThrowsAsync<IOException>(() => plan.CreateWorkCopy(p, secret, source, default));
            Assert.Null(plan.ComparisonPath(p with { User = "other" }, reopened));
            Assert.Empty(plan.WorkCopies(p with { Folder = "other" }));
            Assert.Empty(PendingCache.Inspect(plan.WriteRoot(p)));
            Assert.Equal("수정 2", File.ReadAllText(reopened.PathOnDisk));
            Assert.Equal("처음", File.ReadAllText(source));
            void ListFiles(Profile profile)
            {
                for (int i = 0; i < 3; i++)
                {
                    var sw = Stopwatch.StartNew();
                    var files = Directory.GetFiles(Path.Combine(profile.Drive + @"\", "목록"));
                    sw.Stop();
                    Assert.Equal(1000, files.Length);
                    output.WriteLine($"{profile.Protocol} list {i + 1} {sw.Elapsed.TotalMilliseconds:F2} ms");
                }
            }
            ListFiles(p);
            var nested = Path.Combine(p.Drive + @"\", "한글 폴더");
            Assert.Empty(Directory.GetFiles(nested, "추가.txt"));
            File.WriteAllText(At("root/한글 폴더/추가.txt"), "서버 변경");
            Assert.Empty(Directory.GetFiles(nested, "추가.txt"));
            Assert.True(await first.RefreshDirectories());
            for (int i = 0; i < 25 && Directory.GetFiles(nested, "추가.txt").Length == 0; ++i) await Task.Delay(100);
            Assert.Equal("서버 변경", File.ReadAllText(Assert.Single(Directory.GetFiles(nested, "추가.txt"))));
            await first.Stop();
            Assert.False(first.Running);

            // Closing the last job handle models loss of the read-only owner without core/quit.
            using (var owner = new Mount())
            {
                await owner.Start(await plan.Prepare(p with { Name = "--contimeout", Network = false }, secret), p.Drive);
                using var child = Process.GetProcessById(owner.ProcessId);
                Assert.Equal("처음", File.ReadAllText(Mounted(p)));
                owner.Dispose();
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                finally
                {
                    if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                }
                Assert.False(ssh.HasExited);
                Assert.Equal("처음", File.ReadAllText(source));
                for (int i = 0; i < 50 && ProfileStore.Occupied(p, []); i++) await Task.Delay(50);
                Assert.False(ProfileStore.Occupied(p, []));
            }
            var staged = p with { Id = Guid.NewGuid(), ReadOnly = false, Folder = "한글 폴더", WriteBack = 1 };
            var stageCmd = await plan.PrepareLocalStage(staged, secret);
            using (var stage = new Mount())
            {
                await stage.Start(stageCmd, staged.Drive);
                try
                {
                    string file = Path.Combine(staged.Drive + @"\", "파일 1.txt");
                    string localFile = Path.Combine(plan.CachePath(staged), "stage", "파일 1.txt");
                    Assert.Equal("처음", File.ReadAllText(file));
                    var before = File.GetLastWriteTimeUtc(source);
                    File.WriteAllText(file, "수정");
                    File.WriteAllText(source, "외부");
                    File.SetLastWriteTimeUtc(source, before);
                    for (int i = 0; i < 80 && !File.Exists(localFile); i++) await Task.Delay(100);
                    Assert.Equal("외부", File.ReadAllText(source));
                    Assert.Equal("수정", File.ReadAllText(localFile));
                    Assert.Equal("수정", File.ReadAllText(file));
                    // The mounted read can keep the VFS file locked after the stage appears.
                    for (int i = 0; i < 90 && await stage.TransferStatus() != "PC 저장본 있음 · 서버 미전송"; i++)
                        await Task.Delay(100);
                    Assert.Equal("PC 저장본 있음 · 서버 미전송", await stage.TransferStatus());
                    var heldLocal = await Assert.ThrowsAsync<UploadHold>(stage.Stop);
                    Assert.Contains("파일 1.txt", Assert.Single(heldLocal.Files));
                }
                finally
                {
                    using var child = Process.GetProcessById(stage.ProcessId);
                    if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                }
            }
            await Task.Delay(500);
            var heldStage = await Assert.ThrowsAsync<PendingCache>(() => plan.PrepareLocalStage(staged, secret));
            var savedStage = Assert.Single(heldStage.Items);
            Assert.True(savedStage.Complete);
            Assert.Contains("서버 미전송", savedStage.Reason);
            Assert.False(await plan.CompareServer(staged, secret, savedStage, default));
            await WindowsTests.CheckServerDialog(staged, savedStage, plan, secret);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                plan.CompareServer(staged, secret, savedStage, new CancellationToken(true)));
            Assert.Null(await plan.CompareServer(staged with { Folder = "another" }, secret, savedStage, default));
            Assert.Null(await plan.CompareServer(staged, secret, savedStage with { Name = "../다른 파일" }, default));
            Assert.Null(await plan.CompareServer(staged, secret, savedStage with { Complete = false }, default));
            File.WriteAllText(source, "수정");
            Assert.True(await plan.CompareServer(staged, secret, savedStage, default));
            File.WriteAllText(source, "외부");
            var recovered = await savedStage.Preserve(At("recovery"), staged.Id);
            Assert.Equal("수정", File.ReadAllText(recovered));
            Assert.Equal("외부", File.ReadAllText(source));
            File.WriteAllText(savedStage.PathOnDisk, "다름");
            await Assert.ThrowsAsync<RecoveryChanged>(() => plan.CompareServer(staged, secret, savedStage, default));
            await WindowsTests.CheckServerDialog(staged, savedStage, plan, secret, changed: true);
            var mismatched = Assert.Single(PendingCache.Inspect(plan.WriteRoot(staged)));
            Assert.False(mismatched.Complete);
            Assert.Equal("수정", File.ReadAllText(recovered));

            // Interrupt before VFS flushes to the local stage. The VFS copy is
            // now the only copy of the edit and must not be replayed on startup.
            var early = staged with { Id = Guid.NewGuid(), WriteBack = 30 };
            using (var stage = new Mount())
            {
                await stage.Start(await plan.PrepareLocalStage(early, secret), early.Drive);
                try
                {
                    var mounted = Path.Combine(early.Drive + @"\", "파일 1.txt");
                    Assert.Equal("외부", File.ReadAllText(mounted));
                    File.WriteAllText(mounted, "보존");
                    // Closing the handle can expose a dirty cache before the queue entry appears.
                    for (int i = 0; i < 30 && await stage.TransferStatus() != "PC 저장 중 · 서버 미전송"; i++) await Task.Delay(50);
                    Assert.Equal("PC 저장 중 · 서버 미전송", await stage.TransferStatus());
                    Assert.False(File.Exists(Path.Combine(plan.CachePath(early), "stage", "파일 1.txt")));
                    var saving = await Assert.ThrowsAsync<UploadHold>(stage.Stop);
                    Assert.Contains("PC 저장 중    파일 1.txt", Assert.Single(saving.Files));
                }
                finally
                {
                    using var child = Process.GetProcessById(stage.ProcessId);
                    if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                }
            }
            await Task.Delay(500);
            var interruptedStage = await Assert.ThrowsAsync<PendingCache>(() => plan.PrepareLocalStage(early, secret));
            var earlyCopy = await Assert.Single(interruptedStage.Items).Preserve(At("recovery"), early.Id);
            Assert.Equal("보존", File.ReadAllText(earlyCopy));
            Assert.Equal("외부", File.ReadAllText(source));
            // Flush does not close the editor's handle. rclone can still report an empty queue.
            foreach (var cache in new[] { "full", "writes" })
            {
                var editing = staged with { Id = Guid.NewGuid(), Cache = cache, WriteBack = 30 };
                using var stage = new Mount();
                await stage.Start(await plan.PrepareLocalStage(editing, secret), editing.Drive);
                try
                {
                    var mounted = Path.Combine(editing.Drive + @"\", "파일 1.txt");
                    Assert.Equal("외부", File.ReadAllText(mounted));
                    Assert.Equal("준비", await stage.TransferStatus());
                    using (var stream = new FileStream(mounted, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                    {
                        stream.Write("edited"u8);
                        stream.Flush(true);
                        var openHold = await Assert.ThrowsAsync<UploadHold>(stage.Stop);
                        Assert.Contains("파일 1.txt", Assert.Single(openHold.Files));
                        Assert.Contains("미확인", await stage.TransferStatus());
                        Assert.True(stage.Running);
                        Assert.Equal("외부", File.ReadAllText(source));
                    }
                    for (int i = 0; i < 40 && await stage.TransferStatus() != "PC 저장 중 · 서버 미전송"; i++)
                        await Task.Delay(50);
                    Assert.Equal("PC 저장 중 · 서버 미전송", await stage.TransferStatus());
                    await Assert.ThrowsAsync<UploadHold>(stage.Stop);
                }
                finally
                {
                    if (stage.Running)
                    {
                        using var child = Process.GetProcessById(stage.ProcessId);
                        child.Kill();
                        await child.WaitForExitAsync();
                    }
                }
                var pendingEdit = await Assert.ThrowsAsync<PendingCache>(() => plan.PrepareLocalStage(editing, secret));
                var copy = await Assert.Single(pendingEdit.Items).Preserve(At("recovery"), editing.Id);
                Assert.Equal("edited", File.ReadAllText(copy));
                Assert.Equal("외부", File.ReadAllText(source));
            }
            var finished = staged with { Id = Guid.NewGuid() };
            using (var stage = new Mount())
            {
                await stage.Start(await plan.PrepareLocalStage(finished, secret), finished.Drive);
                try
                {
                    var mounted = Path.Combine(finished.Drive + @"\", "파일 1.txt");
                    Assert.Equal("외부", File.ReadAllText(mounted));
                    File.WriteAllText(mounted, "수정");
                    for (int i = 0; i < 90 && await stage.TransferStatus() != "PC 저장본 있음 · 서버 미전송"; i++)
                        await Task.Delay(100);
                    Task<byte[]?> Verify(string name)
                    {
                        Assert.Equal("파일 1.txt", name);
                        return Task.FromResult<byte[]?>(SHA256.HashData(File.ReadAllBytes(source)));
                    }
                    var interruptedCheck = await Assert.ThrowsAsync<UploadHold>(() =>
                        stage.FinishLocalStage(_ => Task.FromException<byte[]?>(new TimeoutException())));
                    Assert.Equal("서버 대조 중단    파일 1.txt", Assert.Single(interruptedCheck.Files));
                    Assert.True(stage.Running);
                    Assert.Equal(Phase.Online, stage.State);
                    Assert.Equal("수정", File.ReadAllText(Path.Combine(plan.CachePath(finished), "stage", "파일 1.txt")));
                    await Assert.ThrowsAsync<UploadHold>(() => stage.FinishLocalStage(Verify));
                    Assert.True(stage.Running);
                    File.WriteAllText(source, "수정");
                    await Assert.ThrowsAsync<UploadHold>(() => stage.FinishLocalStage(name =>
                    {
                        File.WriteAllText(mounted, "최종");
                        return Verify(name);
                    }));
                    Assert.True(stage.Running);
                    for (int i = 0; i < 90 && File.ReadAllText(Path.Combine(plan.CachePath(finished), "stage", "파일 1.txt")) != "최종"; i++)
                        await Task.Delay(100);
                    File.WriteAllText(source, "최종");
                    await stage.FinishLocalStage(Verify);
                    Assert.False(stage.Running);
                    Assert.Empty(PendingCache.Inspect(plan.WriteRoot(finished)));
                    var archive = Assert.Single(Directory.GetDirectories(plan.CachePath(finished), "stage.verified-*"));
                    Assert.Equal("최종", File.ReadAllText(Path.Combine(archive, "파일 1.txt")));
                }
                finally
                {
                    if (stage.Running)
                    {
                        using var child = Process.GetProcessById(stage.ProcessId);
                        child.Kill();
                        await child.WaitForExitAsync();
                    }
                }
            }
            File.WriteAllText(source, "처음");
            var dev = Performance.For("SFTP", "개발 작업");
            var second = await Open(p with { Key = At("client"), Cache = dev.Cache, SftpRequests = dev.SftpRequests }, "");
            Assert.Equal("처음", File.ReadAllText(Mounted(p)));
            var initialTime = File.GetLastWriteTimeUtc(source);
            File.WriteAllText(source, "변경");
            File.SetLastWriteTimeUtc(source, initialTime);
            Assert.Equal("변경", File.ReadAllText(Mounted(p)));
            File.WriteAllText(source, "처음");
            File.SetLastWriteTimeUtc(source, initialTime);

            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());
            using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now.AddDays(1));
            File.WriteAllText(At("cert.pem"), cert.ExportCertificatePem());
            File.WriteAllText(At("tls.pem"), rsa.ExportRSAPrivateKeyPem());
            var dav = new Profile { Name = p.Name, Protocol = "WebDAV", Host = p.Host, User = p.User, Port = FreePort(), Drive = drives[1] };
            web = Server(exe, At("root"), "webdav", dav.Port, secret, "--dir-cache-time", "0s", "--cert", At("cert.pem"), "--key", At("tls.pem"));
            await Task.Delay(400);
            var certificate = await Assert.ThrowsAsync<IOException>(() => Open(dav, secret));
            Assert.Contains("인증서", certificate.Message);
            plan = plan with { WebDavCaCertificate = At("cert.pem") };
            var invalidDav = await Assert.ThrowsAsync<IOException>(() => Open(dav, "invalid"));
            Assert.Contains("인증에 실패", invalidDav.Message);
            var third = await Open(dav, secret);
            CheckShare(dav);
            Assert.Equal("처음", File.ReadAllText(Mounted(dav)));
            ListFiles(dav);
            await second.Stop();
            Assert.True(third.Accessible(dav.Drive));
            await third.Stop();

            // Interrupt a real HTTPS write before upload, then compare without remounting.
            const string davRoot = "복구 #1";
            const string davName = "하위/파일 100%.txt";
            Directory.CreateDirectory(At($"root/{davRoot}/하위"));
            string davFile = At($"root/{davRoot}/{davName}");
            File.WriteAllText(davFile, "server");
            var workDav = dav with { Id = Guid.NewGuid(), Folder = "/" + davRoot };
            var workMount = await Open(workDav, secret);
            string workFile = Path.Combine(workDav.Drive + @"\", davName);
            Assert.Equal("server", File.ReadAllText(workFile));
            var plain = workDav with { Https = false };
            await Assert.ThrowsAsync<IOException>(() => plan.CreateWorkCopy(plain, secret, workFile, default));
            Assert.Empty(plan.WorkCopies(plain));
            var davWork = await plan.CreateWorkCopy(workDav, secret, workFile, default);
            Assert.Equal(davName, plan.ComparisonPath(workDav, davWork));
            Assert.Null(plan.ComparisonPath(plain, davWork));
            Assert.Null(plan.ComparisonPath(workDav with { Folder = "/" }, davWork));
            Assert.Null(plan.ComparisonPath(workDav with { User = "other" }, davWork));
            Assert.True(await plan.CompareServer(workDav, secret, davWork, default));
            await WindowsTests.CheckWorkEdit(workDav, davWork, plan, secret);
            foreach (var text in new[] { "edit-1", "edit-2" })
            {
                File.WriteAllText(davWork.PathOnDisk + ".tmp", text);
                File.Move(davWork.PathOnDisk + ".tmp", davWork.PathOnDisk, true);
            }
            await Assert.ThrowsAsync<IOException>(() => plan.CreateWorkCopy(workDav, secret, workFile, default));
            Assert.Equal("edit-2", File.ReadAllText(Assert.Single(plan.WorkCopies(workDav)).PathOnDisk));
            Assert.False(await plan.CompareServer(workDav, secret, davWork, default));
            await WindowsTests.CheckServerDialog(workDav, davWork, plan, secret, working: true);
            Assert.Equal("server", File.ReadAllText(davFile));
            var fresh = workDav with { Id = Guid.NewGuid() };
            var untrusted = plan with { WebDavCaCertificate = null };
            await Assert.ThrowsAsync<IOException>(() => untrusted.CreateWorkCopy(fresh, secret, workFile, default));
            await Assert.ThrowsAsync<MountPlan.ReadCredentialRejected>(() => plan.CreateWorkCopy(fresh, "incorrect", workFile, default));
            var originalStamp = File.GetLastWriteTimeUtc(davFile);
            File.WriteAllText(davFile, "remote");
            File.SetLastWriteTimeUtc(davFile, originalStamp);
            Assert.Equal("server", File.ReadAllText(workFile));
            await Assert.ThrowsAsync<IOException>(() => plan.CreateWorkCopy(fresh, secret, workFile, default));
            Assert.Empty(plan.WorkCopies(fresh));
            await Assert.ThrowsAsync<MountPlan.ReadCredentialRejected>(() => plan.CreateWorkCopy(fresh, "incorrect", workFile, default,
                () => throw new InvalidOperationException("Cannot retry an unverified server")));
            var downloaded = await plan.CreateWorkCopy(fresh, secret, workFile, default, () => Task.FromResult(true));
            Assert.Equal("remote", File.ReadAllText(downloaded.PathOnDisk));
            Assert.Equal("server", File.ReadAllText(workFile));
            Assert.Empty(Directory.GetFiles(plan.Root, "*.partial"));
            Assert.Empty(PendingCache.Inspect(plan.WriteRoot(workDav)));
            await workMount.Stop();
            Assert.Equal("remote", File.ReadAllText(davFile));
            var previousDav = Assert.Single(plan.PreviousFiles([p, fresh]), x => x.RemovedProfileId == workDav.Id);
            Assert.Null(plan.ComparisonPath(workDav, previousDav));
            Assert.Equal("edit-2", File.ReadAllText(previousDav.PathOnDisk));
            File.WriteAllText(davFile, "server");

            var heldDav = dav with { Id = Guid.NewGuid(), Folder = "/" + davRoot, ReadOnly = false, WriteBack = 60 };
            var davMount = await Open(heldDav, secret, false);
            string localDavFile = Path.Combine(heldDav.Drive + @"\", davName);
            Assert.Equal("server", File.ReadAllText(localDavFile));
            File.WriteAllText(localDavFile, "client");
            for (int i = 0; i < 40 && await davMount.TransferStatus() != "전송 대기"; i++) await Task.Delay(50);
            Assert.Equal("전송 대기", await davMount.TransferStatus());
            using (var child = Process.GetProcessById(davMount.ProcessId))
            {
                child.Kill();
                await child.WaitForExitAsync();
            }
            await Task.Delay(500);
            var davItem = Assert.Single(PendingCache.Inspect(plan.WriteRoot(heldDav)));
            Assert.True(davItem.Complete);
            Assert.Equal(davName, plan.ComparisonPath(heldDav, davItem));
            Assert.Null(plan.ComparisonPath(heldDav with { Folder = "/" }, davItem));
            Assert.Null(plan.ComparisonPath(heldDav with { User = "other" }, davItem));
            Assert.Null(plan.ComparisonPath(heldDav with { Https = false }, davItem));
            Assert.Null(plan.ComparisonPath(heldDav, davItem with { RemovedProfileId = heldDav.Id }));
            Assert.Null(plan.ComparisonPath(heldDav, davItem with { Name = "../file" }));
            Assert.Null(plan.ComparisonPath(heldDav, davItem with { Complete = false }));
            Assert.Null(await (plan with { WebDavCaCertificate = null }).CompareServer(heldDav, secret, davItem, default));
            await Assert.ThrowsAsync<MountPlan.ReadCredentialRejected>(() => plan.CompareServer(heldDav, "incorrect", davItem, default));
            Assert.False(await plan.CompareServer(heldDav, secret, davItem, default));
            await WindowsTests.CheckServerDialog(heldDav, davItem, plan, secret);
            Assert.Equal("server", File.ReadAllText(davFile));
            Assert.Equal("client", File.ReadAllText(davItem.PathOnDisk));
            var davStamp = File.GetLastWriteTimeUtc(davFile);
            File.WriteAllText(davFile, "client");
            File.SetLastWriteTimeUtc(davFile, davStamp);
            Assert.True(await plan.CompareServer(heldDav, secret, davItem, default));
            File.Move(davFile, davFile + ".moved");
            Assert.Null(await plan.CompareServer(heldDav, secret, davItem, default));
            Assert.False(File.Exists(davFile));
            Assert.Equal("client", File.ReadAllText(davItem.PathOnDisk));


            foreach (var usage in new[] { "일반 NAS", "개발 작업" })
            {
                var tuning = Performance.For("WebDAV", usage);
                var cache = tuning.Cache;
                var read = dav with { Id = Guid.NewGuid(), Cache = cache, DirTime = tuning.DirTime, BufferMB = tuning.BufferMB,
                    SftpRequests = tuning.SftpRequests, Transfers = tuning.Transfers, Timeout = tuning.Timeout, WriteBack = tuning.WriteBack };
                var session = await Open(read, secret);
                for (int i = 1; i <= 3; i++)
                {
                    var leaf = $"변경 확인 {i}.txt";
                    var path = At("root/" + leaf);
                    var davPath = Path.Combine(read.Drive + @"\", leaf);
                    File.WriteAllText(path, "처음");
                    File.SetLastWriteTimeUtc(path, initialTime);
                    Assert.True(await session.RefreshDirectories());
                    for (int t = 0; t < 25 && !File.Exists(davPath); t++) await Task.Delay(100);
                    Assert.Equal("처음", File.ReadAllText(davPath));
                    File.WriteAllText(path, "변경");
                    File.SetLastWriteTimeUtc(path, initialTime);
                    Assert.Equal(initialTime, File.GetLastWriteTimeUtc(path));
                    var opened = File.ReadAllText(davPath);
                    Assert.True(await session.RefreshDirectories());
                    var refreshed = File.ReadAllText(davPath);
                    output.WriteLine($"WebDAV {cache} {i} reopened={opened} refreshed={refreshed}");
                    if (usage == "개발 작업")
                    {
                        Assert.Equal("변경", opened);
                        Assert.Equal("변경", refreshed);
                    }
                    Assert.Equal("변경", File.ReadAllText(path));
                    File.Delete(path);
                }
                await session.Stop();
            }

            var write = await Open(p with { ReadOnly = false }, secret, false);
            // A live editor can have dirty bytes even while vfs/stats reports zero queued uploads.
            var openName = "열린 문서.txt";
            using (var stream = new FileStream(Path.Combine(p.Drive + @"\", openName), FileMode.CreateNew,
                FileAccess.Write, FileShare.ReadWrite))
            {
                stream.Write("pending"u8);
                stream.Flush(true);
                var hold = await Assert.ThrowsAsync<UploadHold>(write.Stop);
                Assert.Contains(openName, Assert.Single(hold.Files));
                Assert.True(write.Running);
                Assert.False(File.Exists(At("root/" + openName)));
            }
            for (int i = 0; i < 100 && await write.TransferStatus() != "준비"; i++) await Task.Delay(50);
            Assert.Equal("준비", await write.TransferStatus());
            Assert.Equal("pending", File.ReadAllText(At("root/" + openName)));
            foreach (var content in new[] { "수정", "변경", "저장" })
            {
                var sw = Stopwatch.StartNew();
                File.WriteAllText(Mounted(p), content);
                for (int i = 0; i < 20 && await write.TransferStatus() != "전송 대기"; i++) await Task.Delay(50);
                Assert.Equal("전송 대기", await write.TransferStatus());
                for (int i = 0; i < 300 && File.ReadAllText(source) != content; i++) await Task.Delay(50);
                sw.Stop();
                Assert.Equal(content, File.ReadAllText(source));
                output.WriteLine($"SFTP save {sw.Elapsed.TotalMilliseconds:F2} ms");
                for (int i = 0; i < 40 && await write.TransferStatus() != "준비"; i++) await Task.Delay(50);
                Assert.Equal("준비", await write.TransferStatus());
            }
            await write.Stop();

            if (Environment.GetEnvironmentVariable("DK_BENCHMARK") == "1")
            {
                foreach (var target in new[] { p, dav })
                    foreach (var usage in new[] { "일반 NAS", "개발 작업", "외부망" })
                    {
                        var settings = Performance.For(target.Protocol, usage);
                        for (int run = 1; run <= 3; run++)
                        {
                            var profile = target with
                            {
                                Id = Guid.NewGuid(),
                                Usage = usage,
                                Cache = settings.Cache,
                                DirTime = settings.DirTime,
                                WriteBack = settings.WriteBack,
                                BufferMB = settings.BufferMB,
                                Hours = settings.Hours,
                                Timeout = settings.Timeout,
                                SftpRequests = settings.SftpRequests,
                                Transfers = settings.Transfers
                            };
                            var timer = Stopwatch.StartNew();
                            var current = await Open(profile, secret);
                            var connect = timer.Elapsed.TotalMilliseconds;
                            foreach (var (folder, total) in new[] { ("목록", 1000), ("대량", 10000) })
                            {
                                var path = Path.Combine(profile.Drive + @"\", folder);
                                timer.Restart();
                                var files = Directory.GetFiles(path);
                                var firstMs = timer.Elapsed.TotalMilliseconds;
                                timer.Restart();
                                var again = Directory.GetFiles(path);
                                var secondMs = timer.Elapsed.TotalMilliseconds;
                                Assert.Equal(total, files.Length);
                                Assert.Equal(total, again.Length);
                                using var proc = Process.GetProcessById(current.ProcessId);
                                output.WriteLine(FormattableString.Invariant($"BENCH,{profile.Protocol},{usage},{run},{total},{connect:F2},{firstMs:F2},{secondMs:F2},{proc.WorkingSet64 / 1048576.0:F1}"));
                            }
                            await current.Stop();
                        }
                    }
            }

            async Task FileScenarios(Profile target)
            {
                var writable = target with { ReadOnly = false, WriteBack = 1 };
                var tested = await Open(writable, secret, false);
                string Remote(string file) => At("root/" + file);
                string Local(string file) => Path.Combine(target.Drive + @"\", file);
                async Task Confirm(string file, byte[] data)
                {
                    var hash = SHA256.HashData(data);
                    for (int i = 0; i < 140; i++)
                    {
                        if (File.Exists(Remote(file)) && new FileInfo(Remote(file)).Length == data.Length &&
                            SHA256.HashData(File.ReadAllBytes(Remote(file))).SequenceEqual(hash)) return;
                        await Task.Delay(100);
                    }
                    Assert.Fail($"{target.Protocol} 서버 내용 불일치: {file}");
                }
                var prefix = target.Protocol + " 한글 # 100% ";
                var empty = prefix + "빈 파일";
                File.WriteAllBytes(Local(empty), []);
                await Confirm(empty, []);
                var large = prefix + "대용량.bin";
                var bytes = RandomNumberGenerator.GetBytes(32 * 1024 * 1024);
                File.WriteAllBytes(Local(large), bytes);
                await Confirm(large, bytes);
                File.Move(Local(large), Local(large + ".moved"));
                await Confirm(large + ".moved", bytes);
                Assert.False(File.Exists(Remote(large)));
                var sourceName = prefix + "저장.js";
                for (int i = 1; i <= 10; i++) File.WriteAllText(Local(sourceName), $"save-{i}");
                await Confirm(sourceName, "save-10"u8.ToArray());
                File.WriteAllText(Local(sourceName + ".tmp"), "replace");
                File.Move(Local(sourceName + ".tmp"), Local(sourceName), true);
                await Confirm(sourceName, "replace"u8.ToArray());

                // Characterize the live write-back race on a disposable file only.
                var stamp = File.GetLastWriteTimeUtc(Remote(sourceName));
                File.WriteAllText(Local(sourceName), "pending");
                for (int i = 0; i < 30 && await tested.TransferStatus() != "전송 대기"; i++) await Task.Delay(30);
                Assert.Equal("전송 대기", await tested.TransferStatus());
                File.WriteAllText(Remote(sourceName), "outside");
                File.SetLastWriteTimeUtc(Remote(sourceName), stamp);
                await Task.Delay(2400);
                output.WriteLine($"{target.Protocol} live conflict: {File.ReadAllText(Remote(sourceName))}");
                Assert.Contains("--read-only", plan.Build(writable, "").ArgumentList);
                await tested.Stop();
            }
            await FileScenarios(p);
            await FileScenarios(dav);

            var recovery = p with { ReadOnly = false, WriteBack = 5, Secret = secret, Network = false, Name = "--read-only" };
            recovery = await plan.Remember(recovery);
            var store = new ProfileStore(root.FullName);
            store.Save([recovery]);
            var interrupted = await Open(recovery, secret, false);
            File.WriteAllText(Mounted(p), "복구");
            for (int i = 0; i < 30 && await interrupted.TransferStatus() != "전송 대기"; i++) await Task.Delay(50);
            Assert.Equal("전송 대기", await interrupted.TransferStatus());
            var held = await Assert.ThrowsAsync<UploadHold>(interrupted.Stop);
            Assert.Contains("파일 1.txt", Assert.Single(held.Files));
            Assert.Contains("업로드 대기", held.Files[0]);
            Assert.Contains("전송 대기", held.Message);
            Assert.True(interrupted.Running);
            Assert.Equal(Phase.Online, interrupted.State);
            using (var child = Process.GetProcessById(interrupted.ProcessId))
            {
                child.Kill();
                await child.WaitForExitAsync();
            }
            Assert.Equal("저장", File.ReadAllText(source));
            Assert.True(Directory.Exists(plan.CachePath(p)));
            await Task.Delay(600);
            var blocked = await Assert.ThrowsAsync<PendingCache>(() => Open(Assert.Single(store.Load()), secret, false));
            var local = Assert.Single(blocked.Items);
            Assert.False(await plan.CompareServer(recovery, secret, local, default));
            await local.CopyTo(At("saved-copy.txt"));
            Assert.Equal("복구", File.ReadAllText(At("saved-copy.txt")));
            Assert.Equal("저장", File.ReadAllText(source));
            var stamp = File.GetLastWriteTimeUtc(source);
            var baseline = SHA256.HashData(File.ReadAllBytes(source));
            File.WriteAllText(source, "외부");
            File.SetLastWriteTimeUtc(source, stamp);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(source));
            Assert.NotEqual(baseline, SHA256.HashData(File.ReadAllBytes(source)));
            await Task.Delay(600);
            await Assert.ThrowsAsync<PendingCache>(() => Open(recovery, secret, false));
            var isolated = await Open(recovery, secret);
            Assert.Equal("외부", File.ReadAllText(Mounted(recovery)));
            await Task.Delay(5500);
            Assert.Equal("외부", File.ReadAllText(source));
            Assert.Equal("복구", File.ReadAllText(local.PathOnDisk));
            ssh.Kill();
            await ssh.WaitForExitAsync();
            Assert.True(isolated.Running);
            bool reachable;
            try { reachable = await isolated.RefreshDirectories(); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { reachable = false; }
            Assert.False(reachable);
            await isolated.Stop();
            Assert.DoesNotContain(sessions, session => session.Running);
        }
        finally
        {
            // A failed check may leave a dirty trial mount. Stop only our temporary
            // workers without retrying uploads or masking the original assertion.
            foreach (var session in sessions)
            {
                using (session)
                {
                    if (!session.Running) continue;
                    using var child = Process.GetProcessById(session.ProcessId);
                    if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                }
            }
            foreach (var server in new[] { ssh, web })
                if (server != null && !server.HasExited) { server.Kill(); server.WaitForExit(); }
            web?.Dispose();
            root.Delete(true);
        }
    }
}
