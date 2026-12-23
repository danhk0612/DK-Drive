using DKDrive;
using Xunit;

internal static class TestCapture
{
    internal static void SaveNew(Form window, string path)
    {
        using var image = new Bitmap(window.Width, window.Height);
        window.DrawToBitmap(image, new Rectangle(Point.Empty, window.Size));
        using var png = new MemoryStream();
        image.Save(png, System.Drawing.Imaging.ImageFormat.Png);
        WriteNew(path, png);
    }

    internal static void WriteNew(string path, MemoryStream png)
    {
        // Preserve prior evidence, even if two tests request the same output.
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        png.WriteTo(file);
    }
}

public class WindowsTests
{
    [Fact]
    public void CaptureCannotReplaceEarlierEvidence()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(temp.FullName, "evidence.bin");
            using var first = new MemoryStream("first"u8.ToArray());
            first.Position = first.Length;
            TestCapture.WriteNew(path, first);
            using var later = new MemoryStream("later"u8.ToArray());
            Assert.Throws<IOException>(() => TestCapture.WriteNew(path, later));
            Assert.Equal("first", File.ReadAllText(path));
            Assert.Single(temp.GetFiles());
        }
        finally { temp.Delete(true); }
    }

    static IEnumerable<Control> All(Control parent) =>
        parent.Controls.Cast<Control>().SelectMany(c => All(c).Prepend(c));

    [Theory]
    [InlineData("FTP", "SFTP", 2222)]
    [InlineData("", "WebDAV", 2222)]
    [InlineData("SFTP ", "SFTP", 443)]
    [InlineData("webdav", "WebDAV", 22)]
    public async Task UnknownProtocolNeedsExplicitRepair(string invalid, string chosen, int port)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var drive = Enumerable.Range('A', 26).Reverse().Select(n => (char)n + ":")
                    .Except(Environment.GetLogicalDrives().Select(d => d[..2])).First();
                var original = new Profile { Protocol = invalid, Drive = drive, Name = "등록",
                    Host = "nas.example.com", Port = port, User = "test", Key = "old.pem", Https = false,
                    Secret = Guid.NewGuid().ToString("N"), Obscured = "unused", Auto = true, DirTime = 47 };
                using var editor = new Editor(original, [original])
                {
                    ConfirmPreset = (_, _) => throw new InvalidOperationException("Unexpected preset replacement")
                };
                using var canvas = new Panel { Size = editor.ClientSize, Font = editor.Font };
                canvas.Controls.AddRange(editor.Controls.Cast<Control>().ToArray());
                canvas.CreateControl();
                var fields = All(canvas).ToArray();
                var protocol = fields.OfType<ComboBox>().Single(c => c.AccessibleName == "프로토콜");
                Assert.Equal(-1, protocol.SelectedIndex);
                Assert.Empty(editor.Secret);
                Assert.False(editor.Remember);
                var hint = fields.OfType<Label>().Single(l => l.Visible && l.Text.Contains("프로토콜을 선택"));
                Assert.True(hint.PreferredWidth <= hint.Width);
                Assert.False(fields.OfType<TextBox>().Single(t => t.UseSystemPasswordChar).Enabled);
                Assert.False(fields.OfType<CheckBox>().Single(c => c.Text.Contains("자동 연결")).Enabled);
                var save = fields.OfType<Button>().Single(b => b.Text == "저장");
                save.PerformClick();
                Assert.Equal(DialogResult.None, editor.DialogResult);
                Assert.Same(original, editor.Result);
                protocol.SelectedItem = chosen;
                Assert.Empty(editor.Secret);
                Assert.DoesNotContain(fields.OfType<Label>(), l => l.Visible && l.Text.Contains("프로토콜을 선택"));
                save.PerformClick();
                Assert.Equal(DialogResult.OK, editor.DialogResult);
                var result = editor.Result;
                Assert.Equal(original.Id, result.Id);
                Assert.Equal(chosen, result.Protocol);
                Assert.Equal(port, result.Port);
                Assert.Equal(47, result.DirTime);
                Assert.True(result.Https);
                Assert.False(result.Auto || editor.Connect || editor.Visible);
                Assert.Empty(result.Key);
                Assert.Empty(result.Secret);
                Assert.Empty(result.Obscured);
                Assert.NotEmpty(original.Secret);
                using var cancelled = new Editor(original, [original]);
                using var cancelPanel = new Panel { Size = cancelled.ClientSize, Font = cancelled.Font };
                cancelPanel.Controls.AddRange(cancelled.Controls.Cast<Control>().ToArray());
                cancelPanel.CreateControl();
                All(cancelPanel).OfType<ComboBox>().Single(c => c.AccessibleName == "프로토콜").SelectedItem = chosen;
                ((Button)cancelled.CancelButton!).PerformClick();
                Assert.Same(original, cancelled.Result);
                Assert.False(cancelled.Visible);
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("SFTP", "개발 작업")]
    [InlineData("WebDAV", "외부망")]
    public async Task OffscreenInvalidPerformanceNeedsConfirmation(string protocol, string usage)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var drive = Enumerable.Range('A', 26).Reverse().Select(n => (char)n + ":")
                    .Except(Environment.GetLogicalDrives().Select(d => d[..2])).First();
                var p = new Profile { Drive = drive, Name = "등록", Host = "nas.example.com", User = "test",
                    Protocol = protocol, Port = protocol == "SFTP" ? 22 : 443, Auto = true, Usage = usage,
                    Cache = "broken", SizeGB = 0, Hours = -1, DirTime = 47, BufferMB = 1000000,
                    Timeout = int.MaxValue, Transfers = 3, SftpRequests = -1 };
                bool accept = false;
                var messages = new List<string>();
                using var editor = new Editor(p, [p])
                {
                    ConfirmPreset = (_, message) => { messages.Add(message); return accept; }
                };
                using var panel = new Panel { Size = editor.ClientSize, Font = editor.Font };
                panel.Controls.AddRange(editor.Controls.Cast<Control>().ToArray());
                panel.CreateControl();
                var fields = All(panel).ToArray();
                var plan = new MountPlan("unused.exe", Path.GetTempPath(), "");
                Assert.Throws<IOException>(() => plan.Build(p, ""));
                var save = fields.OfType<Button>().Single(b => b.Text == "저장");
                save.PerformClick();
                Assert.Same(p, editor.Result);
                Assert.Equal(DialogResult.None, editor.DialogResult);
                var message = Assert.Single(messages);
                Assert.Contains("캐시 용량", message);
                Assert.Contains("연결 제한", message);
                Assert.Contains("파일 캐시", message);
                Assert.DoesNotContain("폴더 정보 유지", message);
                var target = Performance.For(protocol, usage);
                fields.OfType<NumericUpDown>().Single(n => n.AccessibleName == "버퍼 (MiB)").Value = 19;
                accept = true;
                save.PerformClick();
                Assert.Contains("19 MiB", messages.Last());
                Assert.Equal(DialogResult.OK, editor.DialogResult);
                Assert.Equal(target with { DirTime = 47, BufferMB = 19, Transfers = 3, WriteBack = p.WriteBack },
                    Performance.From(editor.Result));
                Assert.Equal(p.Id, editor.Result.Id);
                Assert.False(editor.Visible);
                Assert.Contains("19M", plan.Build(editor.Result, "").ArgumentList);
                Assert.Equal(0, p.SizeGB);
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"C:\folder")]
    [InlineData("x:")]
    public async Task ExistingDriveRequiresValidSelection(string drive)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var p = new Profile { Drive = drive };
                using var editor = new Editor(p, [p]);
                var box = All(editor).OfType<ComboBox>().Single(c => c.AccessibleName == "드라이브");
                Assert.Equal(drive == "x:" ? "X:" : null, box.SelectedItem);
                Assert.DoesNotContain(drive, box.Items.Cast<string>());
                Assert.Same(p, editor.Result);
                Assert.False(editor.Visible);
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("SFTP", 0)]
    [InlineData("WebDAV", 65536)]
    public async Task InvalidPortRequiresFreshCredentials(string protocol, int port)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var p = new Profile { Drive = "X:", Host = "nas.example.com", Protocol = protocol,
                    Port = port, Secret = Guid.NewGuid().ToString("N"), Key = "old.pem", Auto = true };
                using var editor = new Editor(p, [p]);
                var fields = All(editor).ToArray();
                Assert.Empty(editor.Secret);
                Assert.False(editor.Remember);
                Assert.False(fields.OfType<CheckBox>().Single(c => c.Text.Contains("자동 연결")).Checked);
                Assert.Empty(fields.OfType<TextBox>().Single(t => t.AccessibleName == "개인키 파일").Text);
                Assert.Empty(fields.OfType<TextBox>().Single(t => t.AccessibleName == "포트").Text);
                Assert.Equal(protocol, fields.OfType<ComboBox>().Single(c => c.AccessibleName == "프로토콜").Text);
                Assert.Same(p, editor.Result);
                Assert.False(editor.Visible);
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("주소")]
    [InlineData("포트")]
    [InlineData("계정")]
    [InlineData("개인키 파일")]
    [InlineData("전송 방식")]
    public async Task HiddenCredentialEdit(string field)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var p = new Profile { Protocol = field == "전송 방식" ? "WebDAV" : "SFTP",
                    Key = field == "개인키 파일" ? "first.pem" : "", Host = "nas.example.com",
                    Port = field == "전송 방식" ? 5006 : 22, User = "test", Drive = "X:", Auto = true,
                    Secret = Guid.NewGuid().ToString("N") };
                using var editor = new Editor(p, [p]);
                var controls = All(editor).ToArray();
                TextBox Input(string name) => controls.OfType<TextBox>().Single(t => t.AccessibleName == name);
                var password = controls.OfType<TextBox>().Single(t => t.UseSystemPasswordChar);
                Assert.False(editor.Visible);
                foreach (var saved in new[] { true, false })
                {
                    if (!saved) password.Text = Guid.NewGuid().ToString("N");
                    Input("이름").Text = saved ? "첫 이름" : "다른 이름";
                    Input("원격 경로").Text = saved ? "/docs" : "/other";
                    Assert.True(editor.Secret.Length > 0);
                    if (field == "전송 방식")
                        controls.OfType<ComboBox>().Single(c => c.AccessibleName == field).SelectedItem = saved ? "HTTP" : "HTTPS";
                    else Input(field).Text = field == "포트" ? (saved ? "2222" : "2223") : (saved ? "changed" : "updated");
                    Assert.True(editor.Secret.Length == 0);
                    Assert.Contains(controls.OfType<Label>(), l => l.Text.Contains("인증 대기") || l.Text.Contains("암호 필요 시 대기"));
                }
                Assert.False(editor.Visible);
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("SFTP", "일반 NAS")]
    [InlineData("SFTP", "개발 작업")]
    [InlineData("SFTP", "외부망")]
    [InlineData("WebDAV", "일반 NAS")]
    [InlineData("WebDAV", "개발 작업")]
    [InlineData("WebDAV", "외부망")]
    public Task SavedPresetReachesMount(string protocol, string usage) =>
        CheckSavedPreset(protocol, usage, offscreen: false);

    [Theory]
    [InlineData("SFTP", "일반 NAS")]
    [InlineData("SFTP", "개발 작업")]
    [InlineData("SFTP", "외부망")]
    [InlineData("WebDAV", "일반 NAS")]
    [InlineData("WebDAV", "개발 작업")]
    [InlineData("WebDAV", "외부망")]
    [InlineData("SFTP", "일반 NAS", true)]
    [InlineData("SFTP", "개발 작업", true)]
    [InlineData("SFTP", "외부망", true)]
    [InlineData("WebDAV", "일반 NAS", true)]
    [InlineData("WebDAV", "개발 작업", true)]
    [InlineData("WebDAV", "외부망", true)]
    public Task OffscreenSavedPresetReachesMount(string protocol, string usage, bool custom = false) =>
        CheckSavedPreset(protocol, usage, offscreen: true, custom);

    const string DirectoryHelp = "\n오래 유지하면 같은 폴더를 다시 열 때 빠릅니다." +
        "\n다른 기기의 변경이 늦게 보이면 새로 고침을 누르세요." +
        "\n파일 내용은 갱신하지 않습니다.";

    static async Task CheckSavedPreset(string protocol, string usage, bool offscreen, bool custom = false)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                using var editor = new Editor(null, []);
                var fields = All(editor).ToArray();
                using var canvas = offscreen ? new Panel { Size = editor.ClientSize, Font = editor.Font } : null;
                if (canvas != null)
                {
                    canvas.Controls.AddRange(editor.Controls.Cast<Control>().ToArray());
                    canvas.CreateControl();
                    Assert.False(editor.Visible);
                }
                else editor.Show();
                ComboBox Choice(string name) => fields.OfType<ComboBox>().Single(c => c.AccessibleName == name);
                Assert.NotEmpty(Choice("드라이브").Text);
                Choice("프로토콜").SelectedItem = protocol;
                if (protocol == "SFTP") Choice("SFTP 파일 작업").SelectedItem = "읽기 전용";
                Assert.Equal("일반 NAS", Choice("추천 설정").Text);
                Choice("추천 설정").SelectedItem = usage;
                var expected = Performance.Recommended(protocol, usage, false);
                var guidance = usage switch
                {
                    "개발 작업" => "소스 파일용 · 버퍼 16 MiB",
                    "외부망" => "느린 연결용 · 연결 제한 60초",
                    _ => protocol == "SFTP" ? "탐색 우선 · 파일당 요청 1개" : "일반 파일용 · 버퍼 32 MiB"
                };
                var caption = fields.OfType<Label>().Single(label => label.Text == guidance);
                Assert.Contains("새로 고침 후 다시 여세요", Choice("추천 설정").AccessibleDescription);
                if (!offscreen)
                {
                    Assert.True(caption.Visible && caption.PreferredWidth <= caption.Width);
                    if (Environment.GetEnvironmentVariable("DK_CAPTURE_USAGE") is string folder)
                        TestCapture.SaveNew(editor, Path.Combine(folder, protocol + "-" + usage + ".png"));
                }
                var retention = fields.OfType<NumericUpDown>().Single(n => n.AccessibleName == "폴더 정보 유지 (초)");
                string help = $"{usage} 추천값 · {expected.DirTime}초" + DirectoryHelp;
                Assert.Equal(help, retention.AccessibleDescription);
                if (custom)
                {
                    fields.OfType<Button>().Single(b => b.Text.Contains("고급 옵션")).PerformClick();
                    NumericUpDown Number(string name) => fields.OfType<NumericUpDown>().Single(n => n.AccessibleName == name);
                    Number("폴더 정보 유지 (초)").Value = 47;
                    Assert.Contains("새로 고침 후 다시 여세요", caption.Text);
                    Assert.Equal(Color.SandyBrown, caption.ForeColor);
                    Assert.Equal(help, retention.AccessibleDescription);
                    Number("연결 제한 (초)").Value = 13;
                    Number("동시 전송 (개)").Value = 3;
                    if (protocol == "SFTP") Number("파일당 요청 (개)").Value = 7;
                    expected = expected with { DirTime = 47, Timeout = 13, Transfers = 3,
                        SftpRequests = protocol == "SFTP" ? 7 : 0 };
                    Assert.Equal("사용자 지정", Choice("추천 설정").Text);
                    Assert.True(fields.OfType<Button>().Single(b => b.Text == "추천값 복원").Visible);
                }
                foreach (var name in new[] { "이름", "주소", "계정" })
                    fields.OfType<TextBox>().Single(c => c.AccessibleName == name).Text = name == "주소" ? "localhost" : "test";
                fields.OfType<Button>().Single(b => b.Text == "저장").PerformClick();
                Assert.Equal(DialogResult.OK, editor.DialogResult);
                var store = new ProfileStore(root.FullName);
                store.Save([editor.Result]);
                var saved = Assert.Single(store.Load());
                if (offscreen) Assert.False(editor.Visible);
                Assert.False(editor.Connect);
                Assert.True(saved.ReadOnly);
                Assert.Equal(protocol == "SFTP" ? 22 : 443, saved.Port);
                Assert.Equal(protocol, saved.Protocol);
                Assert.Equal(usage, saved.Usage);
                Assert.Equal(expected, Performance.From(saved));
                var prompts = new List<(string Title, string Message)>();
                bool accept = false;
                using var reopened = new Editor(saved, [saved])
                {
                    ConfirmPreset = (title, message) => { prompts.Add((title, message)); return accept; }
                };
                Assert.Equal(custom ? "사용자 지정" : usage,
                    All(reopened).OfType<ComboBox>().Single(c => c.AccessibleName == "추천 설정").Text);
                Assert.Equal(expected.DirTime, All(reopened).OfType<NumericUpDown>()
                    .Single(n => n.AccessibleName == "폴더 정보 유지 (초)").Value);
                if (custom)
                {
                    using var panel = new Panel { Size = reopened.ClientSize, Font = reopened.Font };
                    panel.Controls.AddRange(reopened.Controls.Cast<Control>().ToArray());
                    panel.CreateControl();
                    var controls = All(panel).ToArray();
                    var preset = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "추천 설정");
                    var type = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "프로토콜");
                    var next = usage == "개발 작업" ? "외부망" : "개발 작업";
                    var target = Performance.For(protocol, next);
                    var numbers = controls.OfType<NumericUpDown>().ToArray();
                    var original = numbers.Select(n => n.Value).ToArray();
                    void CheckPrompt(string name, Performance recommended)
                    {
                        var prompt = Assert.Single(prompts);
                        Assert.Equal(name + " 설정 적용", prompt.Title);
                        var changes = expected.Changes(recommended);
                        if (expected.WriteBack != recommended.WriteBack)
                            changes += "\n\n서버 반영 대기 시간은 저장만 하며 현재 사용하지 않습니다.";
                        Assert.Equal("다음 값을 바꾸시겠습니까?\n\n" + changes, prompt.Message);
                        Assert.Contains("폴더 정보 유지    47초 → ", prompt.Message);
                        Assert.Contains("연결 제한    13초 → ", prompt.Message);
                        Assert.Contains("동시 전송    3개 → ", prompt.Message);
                        prompts.Clear();
                    }
                    preset.SelectedItem = next;
                    CheckPrompt(next, target);
                    Assert.Equal("사용자 지정", preset.Text);
                    Assert.Equal(original, numbers.Select(n => n.Value));
                    string other = protocol == "SFTP" ? "WebDAV" : "SFTP";
                    type.SelectedItem = other;
                    CheckPrompt(usage, Performance.Recommended(other, usage, false));
                    Assert.Equal(protocol, type.Text);
                    Assert.Equal("사용자 지정", preset.Text);
                    Assert.Equal(original, numbers.Select(n => n.Value));
                    accept = true;
                    preset.SelectedItem = next;
                    CheckPrompt(next, target);
                    Assert.Equal(next, preset.Text);
                    controls.OfType<Button>().Single(b => b.Text == "저장").PerformClick();
                    Assert.Equal(DialogResult.OK, reopened.DialogResult);
                    Assert.Equal(target, Performance.From(reopened.Result));
                    Assert.Equal(next, reopened.Result.Usage);
                    Assert.False(reopened.Visible);
                    Assert.Equal(saved, Assert.Single(store.Load()));

                    var previous = saved with { Usage = "이전 추천 설정" };
                    using var legacy = new Editor(previous, [previous]);
                    Assert.Equal("사용자 지정", All(legacy).OfType<ComboBox>()
                        .Single(c => c.AccessibleName == "추천 설정").Text);
                    Assert.Equal(expected.DirTime, All(legacy).OfType<NumericUpDown>()
                        .Single(n => n.AccessibleName == "폴더 정보 유지 (초)").Value);
                }
                if (!custom && expected.Cache == "writes")
                {
                    bool oldFull = usage == "외부망" || (protocol == "SFTP" && usage == "일반 NAS");
                    int oldSeconds = (protocol, usage) switch
                    {
                        ("SFTP", "일반 NAS") => 60,
                        ("SFTP", "개발 작업") => 15,
                        ("WebDAV", "개발 작업") => 30,
                        ("WebDAV", "외부망") => 180,
                        _ => 120
                    };
                    var previous = saved with { DirTime = oldSeconds, Cache = oldFull ? "full" : "writes" };
                    if (protocol == "SFTP" && usage == "일반 NAS")
                        previous = previous with { BufferMB = 32, SftpRequests = 4 };
                    using var legacy = new Editor(previous, [previous]);
                    Assert.Equal("사용자 지정", All(legacy).OfType<ComboBox>().Single(c => c.AccessibleName == "추천 설정").Text);
                    Assert.Equal(oldSeconds, All(legacy).OfType<NumericUpDown>().Single(n => n.AccessibleName == "폴더 정보 유지 (초)").Value);
                    var oldCommand = new MountPlan("unused.exe", root.FullName, "").Build(previous, "");
                    Assert.Equal(previous.Cache, oldCommand.ArgumentList[Mount.OptionIndex(oldCommand, "--vfs-cache-mode") + 1]);
                    if (protocol == "SFTP" && usage == "일반 NAS")
                        Assert.Contains("--sftp-idle-timeout", oldCommand.ArgumentList);
                    Assert.Equal(oldSeconds + "s", oldCommand.ArgumentList[Mount.OptionIndex(oldCommand, "--dir-cache-time") + 1]);
                }
                var cmd = new MountPlan("unused.exe", root.FullName, "").Build(saved, "");
                void Option(string key, string value)
                {
                    int index = Mount.OptionIndex(cmd, key);
                    Assert.True(index >= 0, key);
                    Assert.Equal(value, cmd.ArgumentList[index + 1]);
                }
                Option("--contimeout", expected.Timeout + "s");
                Option("--dir-cache-time", protocol == "SFTP" && usage == "일반 NAS" && !custom ? "0s" : expected.DirTime + "s");
                if (protocol == "SFTP" && usage == "일반 NAS" && !custom)
                {
                    Option("--sftp-idle-timeout", "120s");
                    var plan = new MountPlan("unused.exe", root.FullName, "");
                    Assert.DoesNotContain("--sftp-idle-timeout", plan.Build(saved with { ReadOnly = false }, "", false).ArgumentList);
                    Assert.DoesNotContain("--sftp-idle-timeout", plan.Build(saved with { Usage = "" }, "").ArgumentList);
                    Assert.DoesNotContain("--sftp-idle-timeout", plan.Build(saved with { BufferMB = 8 }, "").ArgumentList);
                    Assert.DoesNotContain("--sftp-idle-timeout", plan.Build(saved with { SftpRequests = 7 }, "").ArgumentList);
                    foreach (var countBefore in new[] { 0, 4 })
                    {
                        var prior = saved with { BufferMB = 32, SftpRequests = countBefore, DirTime = 0 };
                        var old = plan.Build(prior, "").ArgumentList;
                        Assert.Contains("--sftp-idle-timeout", old);
                        Assert.Equal("32M", old[old.IndexOf("--buffer-size") + 1]);
                        Assert.Contains("--sftp-idle-timeout", plan.Build(prior with { Cache = "full", DirTime = 60 }, "").ArgumentList);
                        using var previousEditor = new Editor(prior, [prior]);
                        Assert.Equal("사용자 지정", All(previousEditor).OfType<ComboBox>().Single(c => c.AccessibleName == "추천 설정").Text);
                    }
                    var legacy = saved with { SftpRequests = 0 };
                    var args = plan.Build(legacy, "").ArgumentList;
                    Assert.DoesNotContain("--sftp-concurrency", args);
                    Assert.Contains("--sftp-idle-timeout", args);
                    Assert.Equal("120s", args[args.IndexOf("--sftp-idle-timeout") + 1]);
                    using var oldEditor = new Editor(legacy, [legacy])
                    {
                        ConfirmPreset = (title, message) => { prompts.Add((title, message)); return accept; }
                    };
                    using var legacyPanel = new Panel { Size = oldEditor.ClientSize, Font = oldEditor.Font };
                    legacyPanel.Controls.AddRange(oldEditor.Controls.Cast<Control>().ToArray());
                    legacyPanel.CreateControl();
                    var choice = All(legacyPanel).OfType<ComboBox>().Single(c => c.AccessibleName == "추천 설정");
                    var count = All(legacyPanel).OfType<NumericUpDown>().Single(n => n.AccessibleName == "파일당 요청 (개)");
                    Assert.Equal("사용자 지정", choice.Text);
                    choice.SelectedItem = "일반 NAS";
                    Assert.Contains("파일당 동시 요청    기본값 → 1개", Assert.Single(prompts).Message);
                    Assert.Equal(0, count.Value);
                    Assert.Equal("사용자 지정", choice.Text);
                    accept = true;
                    choice.SelectedItem = "일반 NAS";
                    Assert.Equal(2, prompts.Count);
                    Assert.Equal(1, count.Value);
                    Assert.Equal("일반 NAS", choice.Text);
                }
                else Assert.DoesNotContain("--sftp-idle-timeout", cmd.ArgumentList);
                Option("--buffer-size", expected.BufferMB + "M");
                Option("--transfers", expected.Transfers.ToString());
                Option("--vfs-cache-mode", expected.Cache);
                Option("--vfs-cache-max-age", expected.Hours + "h");
                Option("--vfs-cache-max-size", expected.SizeGB + "G");
                Option("--vfs-write-back", expected.WriteBack + "s");
                if (expected.SftpRequests > 0) Option("--sftp-concurrency", expected.SftpRequests.ToString());
                else Assert.DoesNotContain("--sftp-concurrency", cmd.ArgumentList);
                Assert.DoesNotContain("--bwlimit", cmd.ArgumentList);
                Assert.Contains("--network-mode", cmd.ArgumentList);
                Assert.Contains("--read-only", cmd.ArgumentList);
            }
            catch (Exception ex) { done.TrySetException(ex); }
            finally { root.Delete(true); }
            done.TrySetResult();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void UnsupportedKeys()
    {
        const string header = "-----BEGIN OPENSSH PRIVATE KEY-----\n";
        string prefix = Convert.ToBase64String("openssh-key-v1\0\0\0\0\u000aaes256-ctr"u8);
        foreach (string value in new[] { header + prefix, header + "broken", "PuTTY-User-Key-File-3: ssh-rsa",
            "-----BEGIN ENCRYPTED PRIVATE KEY-----" })
        {
            Assert.NotNull(Editor.KeyIssue(new StringReader(value), out bool unencrypted));
            Assert.False(unencrypted);
        }
    }

    internal static async Task CheckKeyStartup(ProfileStore store, Profile p, string expected, Action? replaceKey = null)
    {
        store.Save([p]);
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            using var main = new MainWindow(false, store);
            var mounts = (Dictionary<Guid, Mount>)typeof(MainWindow).GetField("mounts",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(main)!;
            async Task Until(string text, int seconds = 12)
            {
                string? ActionText() => All(main).OfType<Button>().SingleOrDefault(b => b.Name == p.Drive && b.Enabled)?.Text;
                for (int i = 0; i < seconds * 20 && ActionText() != text; i++) await Task.Delay(50);
                Assert.Equal(text, ActionText());
                Assert.Empty(main.OwnedForms);
            }
            void Interrupt()
            {
                using var worker = System.Diagnostics.Process.GetProcessById(mounts[p.Id].ProcessId);
                worker.Kill();
            }
            Exception? failure = null;
            main.Shown += async (_, _) =>
            {
                try
                {
                    await Until(expected);
                    if (expected == "연결 끊기")
                        Assert.Equal("server", File.ReadAllText(Path.Combine(p.Drive + @"\", "edit.txt")));
                    else Assert.Empty(mounts);
                    if (replaceKey != null)
                    {
                        Interrupt();
                        await Until("재시도 취소");
                        await Until("연결 끊기");
                        Assert.Equal("server", File.ReadAllText(Path.Combine(p.Drive + @"\", "edit.txt")));
                        Interrupt();
                        await Until("재시도 취소");
                        replaceKey();
                        // The second interruption uses a 15 s delay plus the monitor interval.
                        await Until("인증 입력", 22);
                        Assert.Empty(mounts);
                        Assert.Contains(All(main), c => c.Text.Contains("인증 대기"));
                    }
                    Assert.Empty(Assert.Single(store.Load()).Secret);
                }
                catch (Exception e) { failure = e; }
                finally { await main.Quit(); }
            };
            Application.Run(main);
            if (failure != null) done.TrySetException(failure);
            else done.TrySetResult();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(50));
    }

    internal static async Task CheckRequestReview(Profile p, MountPlan plan, string secret, string? expected)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var items = PendingCache.ForReview(plan.WriteRoot(p), plan.CachePath(p));
                using var window = new RecoveryDialog(p, Path.Combine(plan.Root, "backup"), items, plan, secret);
                Exception? failure = null;
                window.Shown += async (_, _) =>
                {
                    RequestDialog? dialog = null;
                    try
                    {
                        async Task Until(Func<bool> ready)
                        {
                            for (int i = 0; i < 200 && !ready(); i++) await Task.Delay(50);
                            Assert.True(ready());
                        }
                        await Until(() => All(window).OfType<Button>().Any(b => b.Text == "전송 상태" && b.Visible && b.Enabled));
                        var open = All(window).OfType<Button>().Single(b => b.Text == "전송 상태");
                        Assert.True(window.ClientRectangle.Contains(open.Bounds));
                        Assert.DoesNotContain(window.Controls.Cast<Control>(), c =>
                            c != open && c.Visible && c.Bounds.IntersectsWith(open.Bounds));
                        if (expected == null) return;
                        window.BeginInvoke(open.PerformClick);
                        await Until(() => window.OwnedForms.OfType<RequestDialog>().Any());
                        dialog = Assert.Single(window.OwnedForms.OfType<RequestDialog>());
                        var list = Assert.Single(All(dialog).OfType<ComboBox>());
                        list.SelectedIndex = Enumerable.Range(0, list.Items.Count)
                            .Single(i => list.Items[i]!.ToString()!.EndsWith("별도.txt", StringComparison.Ordinal));
                        var query = All(dialog).OfType<Button>().Single(b => b.Text == "결과 조회");
                        var finish = All(dialog).OfType<Button>().Single(b => b.Text == "확인 종료");
                        var status = All(dialog).OfType<Label>().Single(b => b.AccessibleName == "전송 상태");
                        Assert.False(finish.Enabled);
                        query.PerformClick();
                        await Until(() => query.Enabled && status.Text.Contains(expected));
                        Assert.False(finish.Enabled);
                        Assert.True(status.PreferredWidth <= status.Width);
                        Assert.All(dialog.Controls.Cast<Control>(), c => Assert.True(dialog.ClientRectangle.Contains(c.Bounds)));
                        list.SelectedIndex = 1 - list.SelectedIndex;
                        Assert.Contains("미확인", status.Text);
                        Assert.False(finish.Enabled);
                    }
                    catch (Exception ex) { failure = ex; }
                    finally
                    {
                        dialog?.Close();
                        window.Close();
                    }
                };
                Application.Run(window);
                if (failure != null) done.TrySetException(failure);
                else done.TrySetResult();
            }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(40));
    }

    internal static async Task CheckCredentialRetry(ProfileStore store, Profile p)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            using var main = new MainWindow(false, store);
            Button? Action() => All(main).OfType<Button>().FirstOrDefault(b => b.Enabled && b.Name == p.Drive);
            async Task Until(string text)
            {
                for (int i = 0; i < 240 && Action()?.Text != text; i++) await Task.Delay(50);
                Assert.Equal(text, Action()?.Text);
            }
            Exception? failure = null;
            main.Shown += async (_, _) =>
            {
                try
                {
                    await Until("인증 입력");
                    Assert.Contains(All(main), c => c.Text.Contains("인증 실패"));
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        Action()!.PerformClick();
                        for (int i = 0; i < 100 && main.OwnedForms.Length == 0; i++) await Task.Delay(50);
                        var prompt = Assert.Single(main.OwnedForms);
                        var input = Assert.Single(All(prompt).OfType<TextBox>());
                        var connect = (Button)prompt.AcceptButton!;
                        Assert.True(input.UseSystemPasswordChar);
                        Assert.Empty(input.Text);
                        if (p.Key == "") Assert.False(connect.Enabled);
                        else
                        {
                            Assert.True(connect.Enabled);
                            Assert.Contains(All(prompt), c => c.Text.StartsWith("키 암호"));
                        }
                        if (attempt == 0)
                        {
                            if (Environment.GetEnvironmentVariable("DK_CAPTURE_AUTH") is string path)
                            {
                                TestCapture.SaveNew(prompt, p.Key == "" ? path : Path.ChangeExtension(path, "key.png"));
                            }
                            ((Button)prompt.CancelButton!).PerformClick();
                            await Until("인증 입력");
                        }
                        else
                        {
                            input.Text = p.Secret;
                            Assert.True(connect.Enabled);
                            connect.PerformClick();
                        }
                    }
                    await Until("연결 끊기");
                    Assert.Equal("server", File.ReadAllText(Path.Combine(p.Drive + @"\", "edit.txt")));
                    Assert.Equal("expired", Assert.Single(store.Load()).Secret);
                    var gear = All(main).OfType<Button>().Single(b => Equals(b.Tag, (p.Id, "settings")));
                    Assert.Equal(p.Drive + " 설정", gear.AccessibleName);
                    Assert.False(gear.Enabled);
                    gear.PerformClick();
                    Assert.Empty(main.OwnedForms);
                    Assert.DoesNotContain(All(main), c => c.Text is "사본 만들기" or "서버에 새로 만들기");
                    await Until("연결 끊기");
                    var mounts = (Dictionary<Guid, Mount>)typeof(MainWindow).GetField("mounts",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(main)!;
                    using var child = System.Diagnostics.Process.GetProcessById(mounts[p.Id].ProcessId);
                    child.Kill();
                    await Until("인증 입력");
                    Assert.Empty(mounts);
                    Assert.Empty(main.OwnedForms);
                    Assert.Contains(All(main), c => c.Text.Contains("인증 대기"));
                }
                catch (Exception e) { failure = e; }
                finally
                {
                    foreach (var form in main.OwnedForms) form.Close();
                    await main.Quit();
                }
            };
            Application.Run(main);
            if (failure != null) done.TrySetException(failure);
            else done.TrySetResult();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    static extern nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);

    internal static async Task CheckReconnect(ProfileStore store, Profile p, Profile other, Action stopServer, Action restartServer, Action differentServer)
    {
        bool prolonged = Environment.GetEnvironmentVariable("DK_TEST_LONG_OUTAGE") == "1";
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            using var main = new MainWindow(false, store);
            T Field<T>(string name) => (T)typeof(MainWindow).GetField(name,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(main)!;
            var mounts = Field<Dictionary<Guid, Mount>>("mounts");
            var tray = Field<NotifyIcon>("tray");
            // Deliver WM_POWERBROADCAST only to this test window. Never suspend the computer.
            void ResumeWindow() => SendMessageW(main.Handle, 0x0218, 0x0012, 0);
            Button? Action() => All(main).OfType<Button>().FirstOrDefault(b => b.Name == p.Drive && b.Enabled);
            async Task Until(string text, int seconds = 16)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (Action()?.Text != text && timer.Elapsed.TotalSeconds < seconds) await Task.Delay(50);
                Assert.Equal(text, Action()?.Text);
            }
            void Interrupt()
            {
                var session = mounts[p.Id];
                Assert.True(session.Running);
                using var process = System.Diagnostics.Process.GetProcessById(session.ProcessId);
                process.Kill();
            }
            Exception? failure = null;
            main.Shown += async (_, _) =>
            {
                try
                {
                    await Until("연결 끊기");
                    Assert.True(tray.Visible);
                    var original = mounts[p.Id];
                    var online = Field<HashSet<Guid>>("online");
                    var busy = Field<HashSet<Guid>>("busy");
                    main.Close();
                    string[] Listing() => Directory.GetFiles(p.Drive + @"\");
                    var initial = Listing();
                    var added = Path.Combine(p.Drive + @"\", "절전.txt");
                    File.WriteAllText(Path.Combine(store.Root, "server", "절전.txt"), "awake");
                    Assert.Equal(initial, Listing());
                    var waking = Field<Dictionary<Guid, (int Attempt, long? OnlineSince)>>("retryCount");
                    waking[p.Id] = (2, Environment.TickCount64 - 61000);
                    ResumeWindow();
                    ResumeWindow();
                    Assert.Equal(2, waking[p.Id].Attempt);
                    Assert.Null(waking[p.Id].OnlineSince);
                    waking.Remove(p.Id);
                    for (int i = 0; i < 60 && !Listing().Contains(added); i++) await Task.Delay(100);
                    Assert.Contains(added, Listing());
                    Assert.Equal("awake", File.ReadAllText(added));
                    File.WriteAllText(Path.Combine(store.Root, "server", "이후.txt"), "later");
                    await Task.Delay(3200);
                    Assert.DoesNotContain(Path.Combine(p.Drive + @"\", "이후.txt"), Listing());
                    // A working-copy dialog can keep the drive busy across a monitor tick.
                    Assert.True(busy.Add(p.Id));
                    try
                    {
                        ResumeWindow();
                        for (int i = 0; i < 60 && !original.ResumePending; i++) await Task.Delay(100);
                        Assert.True(original.ResumePending);
                        Assert.DoesNotContain(Path.Combine(p.Drive + @"\", "이후.txt"), Listing());
                    }
                    finally { busy.Remove(p.Id); }
                    for (int i = 0; i < 60 && (original.ResumePending || busy.Contains(p.Id)); i++) await Task.Delay(100);
                    Assert.False(original.ResumePending);
                    Assert.Contains(Path.Combine(p.Drive + @"\", "이후.txt"), Listing());
                    Assert.Same(original, mounts[p.Id]);
                    Assert.False(main.Visible);
                    Assert.Empty(busy);
                    tray.ContextMenuStrip!.Items[0].PerformClick();
                    Button OtherAction() => All(main).OfType<Button>().Single(b => b.Name == other.Drive);
                    main.Activate();
                    Assert.True(OtherAction().Focus());
                    OtherAction().PerformClick();
                    for (int i = 0; i < 200 && !online.Contains(other.Id); i++) await Task.Delay(50);
                    Assert.Contains(other.Id, online);
                    Assert.Same(OtherAction(), main.ActiveControl);
                    var refresh = All(main).OfType<Button>().Single(b => b.Text == "새로 고침");
                    var summary = Field<Label>("status");
                    refresh.PerformClick();
                    string checking = summary.Text;
                    Assert.Equal("연결 끊기", OtherAction().Text);
                    Assert.True(OtherAction().Enabled);
                    for (int i = 0; i < 200 && busy.Count > 0; i++) await Task.Delay(50);
                    Assert.Empty(busy);
                    Assert.Same(OtherAction(), main.ActiveControl);
                    Assert.Contains("2개 드라이브", summary.Text);
                    Assert.Contains("파일 캐시는 유지", summary.Text);
                    Assert.Contains("확인 중", checking);
                    Assert.Contains("폴더 정보 유지 0초", refresh.AccessibleDescription);
                    Assert.Contains("새로 고침 후 파일을 다시 여세요", refresh.AccessibleDescription);
                    var normalSize = main.Size;
                    main.Size = main.MinimumSize;
                    Assert.True(summary.PreferredWidth <= summary.Width, $"{summary.PreferredWidth}/{summary.Width}");
                    if (Environment.GetEnvironmentVariable("DK_CAPTURE_MULTI_REFRESH") is string multiPath)
                    {
                        TestCapture.SaveNew(main, multiPath);
                    }
                    main.Size = normalSize;
                    var review = Field<HashSet<Guid>>("review");
                    Assert.True(review.Add(other.Id));
                    refresh.PerformClick();
                    for (int i = 0; i < 200 && busy.Count > 0; i++) await Task.Delay(50);
                    Assert.Empty(busy);
                    Assert.Contains(other.Drive + " 복구 보류 · 읽기 전용 연결", summary.Text);
                    review.Remove(other.Id);
                    refresh.PerformClick();
                    Assert.Contains(other.Id, busy);
                    Assert.True(OtherAction().Enabled);
                    OtherAction().PerformClick();
                    Assert.Equal("해제 중", OtherAction().Text);
                    Assert.False(OtherAction().Enabled);
                    for (int i = 0; i < 200 && (busy.Count != 0 || mounts.ContainsKey(other.Id)); i++) await Task.Delay(50);
                    Assert.DoesNotContain(other.Id, mounts.Keys);
                    Assert.Contains(p.Id, online);
                    OtherAction().PerformClick();
                    for (int i = 0; i < 200 && !online.Contains(other.Id); i++) await Task.Delay(50);
                    Assert.Contains(other.Id, online);
                    stopServer();
                    try
                    {
                        All(main).OfType<Button>().Single(b => b.Text == "새로 고침").PerformClick();
                        var concurrent = busy.Contains(p.Id) && busy.Contains(other.Id);
                        var label = All(main).OfType<Button>().Single(b => b.Name == p.Drive).Text;
                        for (int i = 0; i < 200 && busy.Count > 0; i++) await Task.Delay(100);
                        Assert.True(concurrent, "정상 드라이브가 중단된 서버의 응답을 기다렸습니다.");
                        Assert.Equal("연결 끊기", label);
                        Assert.Contains(other.Id, online);
                        Assert.StartsWith("폴더 목록 갱신", Field<Dictionary<Guid, string>>("notices")[other.Id]);
                        Assert.Contains("서버 응답 미확인", summary.Text);
                        Assert.Equal("server", File.ReadAllText(Path.Combine(other.Drive + @"\", "edit.txt")));
                        Assert.True(OtherAction().Focus());
                        OtherAction().PerformClick();
                        for (int i = 0; i < 150 && mounts.ContainsKey(other.Id); i++) await Task.Delay(100);
                        Assert.DoesNotContain(other.Id, mounts.Keys);
                        Assert.Same(OtherAction(), main.ActiveControl);
                        Assert.DoesNotContain(p.Id, online);
                        Assert.Contains(All(main), c => c.Text.Contains("재확인 (1/4)"));
                        var state = All(main).OfType<Panel>().Single(c => c.AccessibleName == p.Drive + " 서버 연결 미확인");
                        Assert.Contains("재확인 (1/4)", state.AccessibleDescription);
                        Assert.Contains(All(main), c => c.AccessibleName == other.Drive + " 연결 안 됨");
                        Assert.True(original.Running);
                        if (Environment.GetEnvironmentVariable("DK_CAPTURE_OUTAGE") is string outagePath)
                        {
                            TestCapture.SaveNew(main, outagePath);
                        }
                        if (prolonged)
                        {
                            var elapsed = System.Diagnostics.Stopwatch.StartNew();
                            foreach (string status in new[] { "재확인 (2/4)", "재확인 (3/4)", "재확인 (4/4)", "새로 고침으로 다시 확인" })
                            {
                                while (elapsed.Elapsed.TotalSeconds < 210 && !All(main).Any(c => c.Visible && c.Text.Contains(status)))
                                    await Task.Delay(200);
                                Assert.Contains(All(main), c => c.Visible && c.Text.Contains(status));
                                Assert.DoesNotContain(p.Id, online);
                                Assert.True(original.Running);
                            }
                            Assert.True(elapsed.Elapsed.TotalSeconds >= 109);
                            Assert.Empty(Field<Dictionary<Guid, (long, int)>>("recheck"));
                        }
                    }
                    finally { restartServer(); }
                    if (prolonged)
                    {
                        await Task.Delay(3000);
                        Assert.DoesNotContain(p.Id, online);
                        All(main).OfType<Button>().Single(b => b.Text == "새로 고침").PerformClick();
                    }
                    for (int i = 0; i < 150 && !online.Contains(p.Id); i++) await Task.Delay(100);
                    Assert.Contains(p.Id, online);
                    Assert.Same(original, mounts[p.Id]);
                    Assert.Contains(All(main), c => c.AccessibleName == p.Drive + " 연결됨");
                    Assert.Equal("new", File.ReadAllText(Path.Combine(p.Drive + @"\", "복귀.txt")));
                    var folder = Path.Combine(p.Drive + @"\", "하위");
                    stopServer();
                    Task<string[]> read;
                    try
                    {
                        read = Task.Run(() =>
                        {
                            try { return Directory.GetFiles(folder); }
                            catch (IOException) { return []; }
                        });
                        for (int i = 0; i < 200 && online.Contains(p.Id); i++) await Task.Delay(100);
                        Assert.DoesNotContain(p.Id, online);
                        Assert.True(original.Running);
                    }
                    finally { restartServer(); }
                    var returned = await read.WaitAsync(TimeSpan.FromSeconds(25));
                    if (returned.Length != 0) Assert.Equal(Path.Combine(folder, "검사.txt"), Assert.Single(returned));
                    for (int i = 0; i < 180 && !online.Contains(p.Id); i++) await Task.Delay(100);
                    Assert.Contains(p.Id, online);
                    Assert.Same(original, mounts[p.Id]);
                    Assert.Equal("read", File.ReadAllText(Path.Combine(folder, "검사.txt")));
                    stopServer();
                    var trusted = File.ReadAllText(ServerIdentity.TrustFile(store.Root, p));
                    differentServer();
                    try
                    {
                        await Task.Delay(500);
                        All(main).OfType<Button>().Single(b => b.Text == "새로 고침").PerformClick();
                        for (int i = 0; i < 180 && !All(main).Any(c => c.Text.Contains("지문")); i++)
                            await Task.Delay(100);
                        Assert.DoesNotContain(p.Id, online);
                        Assert.True(original.Running);
                        ResumeWindow();
                        await Task.Delay(3000);
                        Assert.DoesNotContain(p.Id, online);
                        Assert.Empty(busy);
                        Assert.Empty(Field<Dictionary<Guid, (long, int)>>("recheck"));
                        Assert.Contains(All(main), c => c.Visible && c.Text.Contains("지문"));
                        Assert.Equal(trusted, File.ReadAllText(ServerIdentity.TrustFile(store.Root, p)));
                        if (Environment.GetEnvironmentVariable("DK_CAPTURE_OUTAGE") is string capture)
                        {
                            TestCapture.SaveNew(main, Path.ChangeExtension(capture, "key.png"));
                        }
                    }
                    finally { stopServer(); restartServer(); }
                    await Task.Delay(500);
                    All(main).OfType<Button>().Single(b => b.Text == "새로 고침").PerformClick();
                    for (int i = 0; i < 150 && !online.Contains(p.Id); i++) await Task.Delay(100);
                    Assert.Contains(p.Id, online);
                    Assert.Same(original, mounts[p.Id]);
                    Assert.Contains(All(main), c => c.Visible && c.Text.Contains("폴더 목록 갱신") && c.Text.Contains("캐시는 유지"));
                    if (Environment.GetEnvironmentVariable("DK_CAPTURE_REFRESH") is string refreshPath)
                    {
                        TestCapture.SaveNew(main, refreshPath);
                    }
                    // A stopped server-key check must survive the mount process exiting in the tray.
                    stopServer();
                    differentServer();
                    try
                    {
                        await Task.Delay(500);
                        All(main).OfType<Button>().Single(b => b.Text == "새로 고침").PerformClick();
                        for (int i = 0; i < 180 && (!All(main).Any(c => c.Text.Contains("지문")) || busy.Contains(p.Id)); i++)
                            await Task.Delay(100);
                        Assert.DoesNotContain(p.Id, online);
                        Assert.Contains(All(main), c => c.Visible && c.Text.Contains("지문"));
                        main.Close();
                        Interrupt();
                        await Until("지문 확인", 5);
                        await Task.Delay(8500);
                        Assert.False(main.Visible);
                        Assert.Empty(mounts);
                        Assert.Empty(Field<Dictionary<Guid, long>>("retryAt"));
                        Assert.Empty(Field<Dictionary<Guid, (long, int)>>("recheck"));
                        Assert.Equal(trusted, File.ReadAllText(ServerIdentity.TrustFile(store.Root, p)));
                        tray.ContextMenuStrip!.Items[0].PerformClick();
                        var fields = trusted.Trim().Split(' ');
                        var saved = new ServerIdentity(fields[1], fields[2]);
                        var current = await ServerIdentity.Read(p);
                        Assert.NotEqual(saved, current);
                        // A second login warning must not divert this click to a password dialog.
                        Assert.Contains(p.Id, Field<HashSet<Guid>>("pendingHostKeys"));
                        var rejected = Field<HashSet<Guid>>("rejectedCredentials");
                        Assert.True(rejected.Add(p.Id));
                        Action()!.PerformClick();
                        for (int i = 0; i < 160 && main.OwnedForms.Length == 0; i++) await Task.Delay(50);
                        var dialog = Assert.Single(main.OwnedForms);
                        try
                        {
                            var values = All(dialog).OfType<TextBox>().ToArray();
                            Assert.All(values, value => Assert.True(value.ReadOnly));
                            Assert.Contains(values, value => value.Text == saved.Fingerprint);
                            Assert.Contains(values, value => value.Text == current.Fingerprint);
                            foreach (var value in values.Where(v => v.Text.StartsWith("SHA256:", StringComparison.Ordinal)))
                                Assert.True(TextRenderer.MeasureText(value.Text, value.Font).Width <= value.ClientSize.Width);
                            Assert.Contains(values, value => value.Text.Contains(p.Host) && value.Text.Contains(p.Port.ToString()));
                            Assert.Same(dialog.CancelButton, Assert.Single(All(dialog).OfType<Button>()));
                            if (Environment.GetEnvironmentVariable("DK_CAPTURE_OUTAGE") is string keyPath)
                            {
                                TestCapture.SaveNew(dialog, Path.ChangeExtension(keyPath, "compare.png"));
                            }
                        }
                        finally { dialog.Close(); }
                        await Until("지문 확인", 5);
                        Assert.Contains(p.Id, Field<HashSet<Guid>>("pendingHostKeys"));
                        Assert.True(rejected.Remove(p.Id));
                        Assert.Empty(mounts);
                        Assert.Empty(Field<Dictionary<Guid, long>>("retryAt"));
                        Assert.Equal(trusted, File.ReadAllText(ServerIdentity.TrustFile(store.Root, p)));
                        main.Close();
                    }
                    finally { stopServer(); restartServer(); }
                    await Task.Delay(500);
                    tray.ContextMenuStrip!.Items[0].PerformClick();
                    Assert.Contains(All(main), c => c.Visible && c.Text.Contains("지문"));
                    if (Environment.GetEnvironmentVariable("DK_CAPTURE_OUTAGE") is string stopped)
                    {
                        TestCapture.SaveNew(main, Path.ChangeExtension(stopped, "stopped.png"));
                    }
                    Action()!.PerformClick();
                    await Until("연결 끊기");
                    main.Close();
                    Assert.False(main.Visible);
                    Interrupt();
                    await Until("재시도 취소");
                    await Until("연결 끊기");
                    Assert.False(main.Visible);
                    Assert.Equal("server", File.ReadAllText(Path.Combine(p.Drive + @"\", "edit.txt")));
                    tray.ContextMenuStrip!.Items[0].PerformClick();
                    Assert.True(main.Visible);
                    Interrupt();
                    await Until("재시도 취소");
                    var attempts = Field<Dictionary<Guid, (int Attempt, long? OnlineSince)>>("retryCount");
                    Assert.Equal(2, attempts[p.Id].Attempt);
                    Assert.Contains("15초 후 재연결 (2/4)", Field<Dictionary<Guid, string>>("notices")[p.Id]);
                    var deadlines = Field<Dictionary<Guid, long>>("retryAt");
                    var deadline = deadlines[p.Id];
                    var gear = All(main).OfType<Button>().Single(b => Equals(b.Tag, (p.Id, "settings")));
                    main.BeginInvoke(gear.PerformClick);
                    for (int i = 0; i < 100 && main.OwnedForms.Length == 0; i++) await Task.Delay(50);
                    var editor = Assert.IsType<Editor>(Assert.Single(main.OwnedForms));
                    try
                    {
                        Assert.Contains(p.Id, busy);
                        Assert.Equal(deadline, deadlines[p.Id]);
                        deadlines[p.Id] = Environment.TickCount64 - 1000;
                        typeof(MainWindow).GetMethod("CheckExited", System.Reflection.BindingFlags.Instance |
                            System.Reflection.BindingFlags.NonPublic)!.Invoke(main, null);
                        Assert.Empty(mounts);
                        Assert.True(deadlines.ContainsKey(p.Id));
                        deadlines[p.Id] = deadline;
                    }
                    finally { editor.Close(); }
                    // Close returns inside the modal loop. Edit releases busy after ShowDialog returns.
                    for (int i = 0; i < 100 && busy.Contains(p.Id); i++) await Task.Delay(50);
                    Assert.DoesNotContain(p.Id, busy);
                    await Until("재시도 취소");
                    Assert.Equal(deadline, deadlines[p.Id]);
                    Assert.Equal(2, attempts[p.Id].Attempt);
                    Action()!.PerformClick();
                    await Until("연결");
                    Assert.False(attempts.ContainsKey(p.Id));
                    ResumeWindow();
                    await Task.Delay(3000);
                    Assert.Empty(mounts);
                    Assert.Empty(Field<Dictionary<Guid, long>>("retryAt"));
                    Action()!.PerformClick();
                    await Until("연결 끊기");
                    // Leave an intentionally stopped worker registered until the monitor observes its exit.
                    Assert.True(busy.Add(p.Id));
                    try
                    {
                        var stopping = mounts[p.Id];
                        await stopping.Stop();
                        Assert.True(stopping.StopRequested);
                        Assert.False(stopping.Running);
                    }
                    finally { busy.Remove(p.Id); }
                    typeof(MainWindow).GetMethod("CheckExited", System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic)!.Invoke(main, null);
                    await Until("연결");
                    Assert.False(mounts.ContainsKey(p.Id));
                    Assert.DoesNotContain(p.Id, online);
                    Assert.False(deadlines.ContainsKey(p.Id));
                    Assert.False(attempts.ContainsKey(p.Id));
                    Action()!.PerformClick();
                    await Until("연결 끊기");
                    Assert.False(mounts[p.Id].StopRequested);
                    main.Close();
                    var cache = (MountPlan.Default with { Root = store.Root }).CachePath(p);
                    var file = Path.Combine(Directory.CreateDirectory(Path.Combine(cache, "stage")).FullName, "edit.txt");
                    File.WriteAllText(file, "pending");
                    Interrupt();
                    await Until("복구 확인", 5);
                    ResumeWindow();
                    await Task.Delay(3000);
                    Assert.Empty(mounts);
                    Assert.Empty(Field<Dictionary<Guid, long>>("retryAt"));
                    Assert.False(main.Visible);
                    Assert.Equal("pending", File.ReadAllText(file));
                    tray.ContextMenuStrip.Items[0].PerformClick();
                    Assert.Contains(All(main), c => c.Visible && c.Text.Contains("1개 전송 보류"));
                    if (Environment.GetEnvironmentVariable("DK_CAPTURE_TRAY") is string path)
                    {
                        TestCapture.SaveNew(main, path);
                    }
                    tray.ContextMenuStrip.Items[1].PerformClick();
                }
                catch (Exception e) { failure = e; await main.Quit(); }
            };
            Application.Run(main);
            if (failure != null) done.TrySetException(failure);
            else done.TrySetResult();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(prolonged ? 340 : 120));
    }

    internal static async Task CheckServerDialog(Profile profile, RecoveryItem item, MountPlan plan, string secret, bool changed = false, bool working = false)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                using var dialog = new RecoveryDialog(profile, Path.Combine(plan.Root, "recovery"), [item], plan, secret, working ? true : null);
                using var timer = new System.Windows.Forms.Timer { Interval = 50 };
                var compare = All(dialog).OfType<Button>().Single(c => c.Text == "서버와 비교");
                var result = All(dialog).Single(c => c.AccessibleName == "서버 비교 결과");
                var start = System.Diagnostics.Stopwatch.StartNew();
                dialog.Shown += (_, _) => { compare.PerformClick(); timer.Start(); };
                timer.Tick += (_, _) =>
                {
                    if (compare.Text != "서버와 비교" && start.Elapsed.TotalSeconds < 10) return;
                    timer.Stop();
                    try
                    {
                        if (changed)
                        {
                            var warning = All(dialog).Single(c => c.Text.Contains("PC 저장본이 변경"));
                            Assert.True(warning.PreferredSize.Width <= warning.Width);
                            Assert.False(compare.Enabled);
                            Assert.False(All(dialog).Single(c => c.Text == "다른 이름으로 저장").Enabled);
                            Assert.True(All(dialog).Single(c => c.Text == "다시 확인").Enabled);
                            Assert.Empty(result.Text);
                        }
                        else Assert.Contains("내용이 다릅니다", result.Text);
                        Assert.True(result.PreferredSize.Width <= result.Width);
                        Assert.Equal(working ? "닫기" : "나중에 처리", ((Button)dialog.CancelButton!).Text);
                        if (working) Assert.DoesNotContain(All(dialog), c => c.Text is "사본 만들기" or "서버에 새로 만들기");
                        string capture = working
                            ? (profile.Protocol == "WebDAV" ? "DK_CAPTURE_DAV_WORK" : "DK_CAPTURE_WORK")
                            : profile.Protocol == "WebDAV" ? "DK_CAPTURE_DAV_COMPARE" : changed ? "DK_CAPTURE_CHANGED" : "DK_CAPTURE_COMPARE";
                        if (Environment.GetEnvironmentVariable(capture) is string path)
                        {
                            TestCapture.SaveNew(dialog, path);
                        }
                    }
                    catch (Exception e) { done.TrySetException(e); }
                    finally { dialog.Close(); }
                };
                Application.Run(dialog);
                done.TrySetResult();
            }
            catch (Exception e) { done.TrySetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    internal static async Task CheckWorkEdit(Profile profile, RecoveryItem item, MountPlan plan, string secret)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            using var dialog = new RecoveryDialog(profile, plan.Root, [item], plan, secret, true);
            var compare = All(dialog).OfType<Button>().Single(c => c.Text == "서버와 비교");
            var result = All(dialog).Single(c => c.AccessibleName == "서버 비교 결과");
            var path = item.PathOnDisk;
            async Task WaitFor(string text)
            {
                for (int i = 0; i < 150 && !result.Text.Contains(text); i++) await Task.Delay(25);
                Assert.Contains(text, result.Text);
                Assert.True(result.PreferredSize.Width <= result.Width);
            }
            dialog.Shown += async (_, _) =>
            {
                try
                {
                    compare.PerformClick();
                    await WaitFor("내용이 같습니다");
                    var modified = File.GetLastWriteTimeUtc(path);
                    var data = File.ReadAllBytes(path);
                    data[0] ^= 1;
                    File.WriteAllBytes(path + ".tmp", data);
                    File.SetLastWriteTimeUtc(path + ".tmp", modified);
                    File.Move(path + ".tmp", path, true);
                    await WaitFor("다시 비교");
                    Assert.NotEqual(Color.LightGreen, result.ForeColor);
                    Assert.True(compare.Enabled);
                    if (Environment.GetEnvironmentVariable("DK_CAPTURE_RECHECK") is string prefix)
                    {
                        TestCapture.SaveNew(dialog, prefix + profile.Protocol + ".png");
                    }
                    compare.PerformClick();
                    await WaitFor("내용이 다릅니다");
                    File.AppendAllText(path, "!");
                    await WaitFor("다시 비교");
                    Assert.Contains(All(dialog), c => c.Text.Contains($"{data.Length + 1} 바이트"));
                    File.Move(path, path + ".tmp");
                    await WaitFor("이동되거나 삭제");
                    File.Move(path + ".tmp", path);
                    await WaitFor("다시 비교");
                    Assert.True(compare.Enabled);
                }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { dialog.Close(); }
            };
            Application.Run(dialog);
            done.TrySetResult();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(22));
    }

    [Fact]
    public async Task WorkCopiesWithoutTransferCache()
    {
        var root = Directory.CreateTempSubdirectory("dk-previous-");
        try
        {
            var plan = MountPlan.Default with { Root = root.FullName };
            var active = new Profile { Drive = "X:", Name = "현재", Host = "same.example.com", Folder = "docs" };
            var old = active with { Folder = "archive" };
            var deleted = active with { Id = Guid.NewGuid() };
            foreach (var p in new[] { active, old, deleted })
            {
                var directory = Directory.CreateDirectory(plan.WorkRoot(p));
                File.WriteAllText(Path.Combine(directory.FullName, "문서.txt"), p == old ? "old" : p == deleted ? "deleted" : "active");
            }
            Assert.False(Directory.Exists(plan.WriteRoot(active)));
            var files = plan.PreviousFiles([active with { Name = "새 이름", Drive = "Q:" }]);
            Assert.Equal(2, files.Count);
            var previous = Assert.Single(files, item => item.RemovedProfileId == active.Id);
            var removed = Assert.Single(files, item => item.RemovedProfileId == deleted.Id);
            Assert.Contains("변경 전", previous.DisplayName);
            Assert.Contains("삭제 전", removed.DisplayName);
            Assert.Null(plan.ComparisonPath(old, previous));
            Assert.Null(plan.ComparisonPath(deleted, removed));
            var destination = Path.Combine(root.FullName, "복구.txt");
            await previous.CopyTo(destination);
            await Assert.ThrowsAsync<IOException>(() => removed.CopyTo(destination));
            Assert.Equal("old", File.ReadAllText(destination));
            Assert.Equal("deleted", File.ReadAllText(removed.PathOnDisk));
            Assert.Equal("active", File.ReadAllText(Assert.Single(plan.WorkCopies(active)).PathOnDisk));
            Assert.Equal(3, plan.PreviousFiles([]).Count);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task RemovedDriveRecovery()
    {
        var root = Directory.CreateTempSubdirectory("dk-removed-");
        try
        {
            var plan = MountPlan.Default with { Root = root.FullName };
            var store = new ProfileStore(root.FullName);
            var removed = new Profile { Drive = "X:", Host = "old.example.com", Folder = "old" };
            var active = removed with { Id = Guid.NewGuid(), Host = "new.example.com" };
            string Create(Profile p, string content)
            {
                string Folder(string sub) => Directory.CreateDirectory(Path.Combine(plan.CachePath(p), sub,
                    "dk" + p.Id.ToString("N"), p.Folder)).FullName;
                var path = Path.Combine(Folder("vfs"), "작업.txt");
                File.WriteAllText(path, content);
                File.WriteAllText(Path.Combine(Folder("vfsMeta"), "작업.txt"),
                    """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""");
                return path;
            }
            store.Save([removed]);
            var source = Create(removed, "first");
            var item = Assert.Single(PendingCache.Inspect(plan.WriteRoot(removed)));
            Assert.Equal("작업.txt", plan.ComparisonPath(removed, item));
            Assert.Null(plan.ComparisonPath(removed with { Folder = "other" }, item));
            var copy = await item.Preserve(store.RecoveryRoot, removed.Id);
            var changed = removed with { Folder = "other" };
            var previousItem = Assert.Single(PendingCache.ForReview(plan.WriteRoot(changed), plan.CachePath(changed)));
            Assert.StartsWith("이전 대상", previousItem.DisplayName);
            Assert.Null(plan.ComparisonPath(changed, previousItem));
            Assert.Equal(copy, await previousItem.FindCopy(store.RecoveryRoot, changed.Id));
            Assert.Empty(PendingCache.FromRemovedProfiles(store.Root, [removed.Id]));
            store.Save([]);
            var other = Create(active, "other");
            store.Save([active]);
            var pending = Assert.Single(PendingCache.FromRemovedProfiles(store.Root, [active.Id]));
            Assert.Equal(removed.Id, pending.RemovedProfileId);
            Assert.Null(plan.ComparisonPath(removed, pending));
            Assert.Equal(source, pending.PathOnDisk);
            Assert.Equal(copy, await pending.FindCopy(store.RecoveryRoot, removed.Id));

            string Work(Profile p, string text)
            {
                var dir = Directory.CreateDirectory(Path.Combine(plan.WorkRoot(p), "old"));
                var file = Path.Combine(dir.FullName, "작업.txt");
                File.WriteAllText(file, text);
                return file;
            }
            var deletedWork = Work(removed, "deleted");
            var original = active with { User = "previous" };
            var changedWork = Work(original, "changed");
            var currentWork = Work(active, "current");

            var done = new TaskCompletionSource();
            var thread = new Thread(() =>
            {
                try
                {
                    using var main = new MainWindow(false, store);
                    using var timer = new System.Windows.Forms.Timer { Interval = 50 };
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    bool clicked = false, verified = false;
                    Exception? failure = null;
                    timer.Tick += (_, _) =>
                    {
                        var settings = main.OwnedForms.SingleOrDefault(f => f.Text == "설정");
                        if (settings == null) return;
                        var dialog = settings.OwnedForms.OfType<RecoveryDialog>().SingleOrDefault();
                        try
                        {
                            Assert.True(elapsed.Elapsed.TotalSeconds < 7, "복구 창 시간 초과");
                            if (!clicked)
                            {
                                clicked = true;
                                var recover = All(settings).OfType<Button>().Single(b => b.Text == "PC 저장본 복구");
                                Assert.True(recover.Visible && recover.Enabled);
                                Assert.True(TextRenderer.MeasureText(recover.Text, recover.Font).Width <= recover.Width);
                                if (Environment.GetEnvironmentVariable("DK_CAPTURE_REMOVED") is string settingsPath)
                                {
                                    TestCapture.SaveNew(settings, Path.ChangeExtension(settingsPath, "settings.png"));
                                }
                                recover.PerformClick();
                                return;
                            }
                            if (dialog == null || !All(dialog).Any(c => c.Text.Contains("내용 일치 확인"))) return;
                            var buttons = All(dialog).OfType<Button>().Where(b => b.Visible).ToList();
                            Assert.DoesNotContain(buttons, b => b.Text is "서버와 비교" or "읽기 전용 연결");
                            Assert.Contains(buttons, b => b.Text == "다른 이름으로 저장" && b.Enabled);
                            var list = All(dialog).OfType<ComboBox>().Single();
                            var entries = list.Items.Cast<RecoveryItem>().ToArray();
                            Assert.Equal(source, entries[0].PathOnDisk);
                            Assert.Equal(4, entries.Length);
                            Assert.Equal(4, entries.Select(list.GetItemText).Distinct().Count());
                            var current = Assert.Single(entries, e => e.PathOnDisk == currentWork);
                            Assert.StartsWith("현재 " + active.Drive, current.DisplayName);
                            Assert.Null(plan.ComparisonPath(active, current));
                            Assert.DoesNotContain(buttons, b => b.Text is "사본 만들기" or "서버에 새로 만들기");
                            foreach (var file in new[] { deletedWork, changedWork, currentWork })
                            {
                                var work = Assert.Single(entries, e => e.PathOnDisk == file);
                                Assert.Equal(Path.Combine("old", "작업.txt"), work.Name);
                                Assert.Null(plan.ComparisonPath(file == deletedWork ? removed : original, work));
                                list.SelectedItem = work;
                                Assert.Contains(All(dialog), c => c.Text == "PC 작업 사본 위치");
                                Assert.DoesNotContain(All(dialog), c => c.Visible && c.Text is "서버와 비교" or "읽기 전용 연결");
                                Assert.Contains(buttons, b => b.Text == "다른 이름으로 저장" && b.Enabled);
                            }
                            if (Environment.GetEnvironmentVariable("DK_CAPTURE_REMOVED") is string path)
                            {
                                TestCapture.SaveNew(dialog, path);
                            }
                            verified = true;
                        }
                        catch (Exception e) { failure = e; }
                        timer.Stop();
                        dialog?.Close();
                        settings.BeginInvoke(() => settings.Close());
                    };
                    main.Shown += (_, _) => main.BeginInvoke(() =>
                    {
                        timer.Start();
                        All(main).OfType<Button>().Single(b => b.Text == "설정").PerformClick();
                        _ = main.Quit();
                    });
                    Application.Run(main);
                    if (failure != null) throw failure;
                    Assert.True(verified);
                    done.SetResult();
                }
                catch (Exception e) { done.TrySetException(e); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal("first", File.ReadAllText(source));
            Assert.Equal("first", File.ReadAllText(copy));
            Assert.Equal("other", File.ReadAllText(other));
            Assert.Equal("deleted", File.ReadAllText(deletedWork));
            Assert.Equal("changed", File.ReadAllText(changedWork));
            Assert.Equal("current", File.ReadAllText(currentWork));
            Assert.Equal(active, Assert.Single(store.Load()));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task RecoveryBeforeConnection()
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var root = Directory.CreateTempSubdirectory("dk-recovery-");
            try
            {
                var profile = new Profile { Drive = "C:", Name = "개발 서버", Auto = true };
                var store = new ProfileStore(root.FullName) { Policy = RecoveryPolicy.Copy };
                store.Save([profile]);
                var plan = MountPlan.Default with { Root = root.FullName };
                var target = plan.CachePath(profile);
                string Folder(string dir) => Directory.CreateDirectory(Path.Combine(target, dir, "dk" + profile.Id.ToString("N"), "프로젝트")).FullName;
                var file = Path.Combine(Folder("vfs"), "설정.js");
                File.WriteAllText(file, "saved");
                File.WriteAllText(Path.Combine(Folder("vfsMeta"), "설정.js"),
                    """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""");
                File.WriteAllText(Path.Combine(Folder("vfs"), "부분.css"), "part");
                MountTests.WriteStageReceipt(plan, profile, @"작업\편집.txt", false);
                var record = MountTests.WriteStageReceipt(plan, profile, @"작업\보고서.txt", true);
                var history = Directory.CreateDirectory(Path.Combine(target, "history", Path.GetFileName(record)));
                File.WriteAllText(Path.Combine(history.FullName, Guid.NewGuid().ToString("N")), "local");
                File.WriteAllText(Path.Combine(target, "stage", @"작업\보고서.txt"), "half");
                using var main = new MainWindow(false, store);
                main.Shown += (_, _) => main.BeginInvoke(() =>
                {
                    try
                    {
                        var start = System.Diagnostics.Stopwatch.StartNew();
                        void Until(Func<bool> condition)
                        {
                            while (!condition() && start.Elapsed.TotalSeconds < 7) { Application.DoEvents(); Thread.Sleep(10); }
                            Assert.True(condition());
                        }
                        Button? Action() => All(main).OfType<Button>().FirstOrDefault(c => c.Text == "복구 확인" && c.Enabled);
                        Until(() => Action() != null);
                        Assert.False(Directory.Exists(store.RecoveryRoot));
                        using var timer = new System.Windows.Forms.Timer { Interval = 60 };
                        Exception? error = null;
                        bool checkedDialog = false;
                        timer.Tick += (_, _) =>
                        {
                            var dialog = Application.OpenForms.OfType<RecoveryDialog>().FirstOrDefault();
                            if (dialog == null) return;
                            timer.Stop();
                            try
                            {
                                var fields = All(dialog).ToList();
                                var list = Assert.Single(fields.OfType<ComboBox>());
                                var path = fields.OfType<TextBox>().Single(c => c.AccessibleName == "파일 위치");
                                var save = fields.OfType<Button>().Single(c => c.Text == "다른 이름으로 저장");
                                var items = list.Items.Cast<RecoveryItem>().ToArray();
                                Assert.Equal(5, items.Length);
                                Assert.Contains(fields.OfType<Label>(), x => x.Text == "파일 4개 전송 보류 · 이전 저장본 1개");
                                list.SelectedItem = items.Single(x => !x.Complete && x.Name.EndsWith("부분.css"));
                                Assert.False(save.Enabled);
                                var compare = fields.OfType<Button>().Single(c => c.Text == "서버와 비교");
                                Assert.False(compare.Enabled);
                                Assert.Contains("부분.css", path.Text);
                                list.SelectedItem = items.Single(x => x.Receipt != null);
                                Until(() => fields.OfType<Label>().Any(x => x.Text.Contains("내용 일치")));
                                Assert.True(save.Enabled);
                                Assert.False(compare.Enabled);
                                var result = fields.OfType<Label>().Single(x => x.AccessibleName == "서버 비교 결과");
                                Assert.Contains("비교할 원본", result.Text);
                                Assert.True(TextRenderer.MeasureText(result.Text, result.Font).Width <= result.Width);
                                if (Environment.GetEnvironmentVariable("DK_CAPTURE_RECEIPT") is string receiptOutput)
                                    TestCapture.SaveNew(dialog, receiptOutput);
                                list.SelectedItem = items.Single(x => x.PreviousEdit);
                                Until(() => fields.OfType<Label>().Any(x => x.Text.Contains("자동 저장한 사본")));
                                Assert.True(save.Enabled);
                                Assert.False(compare.Enabled);
                                Assert.Contains("마지막 변경", result.Text);
                                Assert.EndsWith("보고서.txt", path.Text);
                                Assert.True(TextRenderer.MeasureText(result.Text, result.Font).Width <= result.Width);
                                if (Environment.GetEnvironmentVariable("DK_CAPTURE_HISTORY") is string historyOutput)
                                    TestCapture.SaveNew(dialog, historyOutput);
                                list.SelectedItem = items.Single(x => !x.Complete && x.Name.EndsWith("보고서.txt"));
                                Assert.False(save.Enabled);
                                Assert.False(compare.Enabled);
                                list.SelectedItem = items.Single(x => x.Complete && x.Receipt == null && !x.PreviousEdit);
                                Until(() => fields.OfType<Label>().Any(x => x.Text.Contains("내용 일치")));
                                Assert.EndsWith("설정.js", path.Text);
                                path.Focus();
                                Assert.StartsWith(store.RecoveryRoot, path.Text);
                                Assert.Equal(path.Text, path.SelectedText);
                                Assert.True(save.Enabled);
                                Assert.True(compare.Enabled);
                                Assert.Equal("saved", File.ReadAllText(path.Text));
                                list.Focus();
                                Assert.Contains("…", path.Text);
                                var buttons = fields.OfType<Button>().ToArray();
                                var serverCopy = Assert.Single(buttons, b => b.Text == "서버 사본 저장");
                                foreach (var b in buttons)
                                {
                                    Assert.Equal(b != serverCopy, b.Visible);
                                    Assert.True(b.Bottom <= b.Parent!.ClientSize.Height);
                                    Assert.True(b.Width >= TextRenderer.MeasureText(b.Text, b.Font).Width);
                                }
                                var readOnly = fields.OfType<Button>().Single(b => b.Text == "읽기 전용 연결");
                                Assert.Contains("서버에서 다시 읽습니다", readOnly.AccessibleDescription);
                                Assert.Contains("미전송 파일은 PC에 남습니다", readOnly.AccessibleDescription);
                                if (Environment.GetEnvironmentVariable("DK_CAPTURE_RECOVERY") is string output)
                                {
                                    path.Select(0, 0);
                                    TestCapture.SaveNew(dialog, output);
                                }
                                compare.PerformClick();
                                Assert.Contains(fields.OfType<Label>(), x => x.Text.Contains("등록된 서버 지문이 없습니다"));
                                checkedDialog = true;
                            }
                            catch (Exception ex) { error = ex; }
                            finally { ((Button)dialog.CancelButton!).PerformClick(); }
                        };
                        timer.Start();
                        Action()!.PerformClick();
                        Until(() => checkedDialog || error != null);
                        if (error != null) throw error;
                        Until(() => Action() != null);
                        Assert.Equal("saved", File.ReadAllText(file));
                        _ = main.Quit();
                    }
                    catch (Exception ex) { done.TrySetException(ex); Application.ExitThread(); }
                });
                Application.Run(main);
                done.TrySetResult();
            }
            catch (Exception ex) { done.TrySetException(ex); }
            finally { root.Delete(true); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(12));
    }

    [Fact]
    public async Task PreviewAndDialog()
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                using (var warning = MainWindow.UploadWarning("X:", new UploadHold("전송 대기",
                    ["업로드 대기    프로젝트/설정.js", "업로드 중    프로젝트/화면.css", "재시도 대기    보고서.txt"])))
                {
                    warning.Show();
                    Application.DoEvents();
                    Assert.Equal(3, Assert.Single(All(warning).OfType<ListBox>()).Items.Count);
                    Assert.Same(warning.AcceptButton, warning.CancelButton);
                    foreach (var label in All(warning).OfType<Label>())
                        Assert.True(label.PreferredWidth <= label.Width);
                    if (Environment.GetEnvironmentVariable("DK_CAPTURE_HOLD") is string path)
                    {
                        TestCapture.SaveNew(warning, path);
                    }
                    ((Button)warning.CancelButton!).PerformClick();
                }
                using var main = new MainWindow(true);
                main.Show();
                Application.DoEvents();
                Assert.Equal(5, All(main).OfType<Button>().Count(b => b.Name.EndsWith(':')));
                var search = All(main).OfType<TextBox>().Single();
                search.Text = "SFTP";
                Assert.Equal(3, All(main).OfType<Button>().Count(b => b.Name.EndsWith(':')));
                search.Text = "누락";
                Assert.DoesNotContain(All(main).OfType<Button>(), b => b.Name.EndsWith(':'));
                search.Clear();
                main.Size = main.MinimumSize;
                Application.DoEvents();
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var preview = ((List<Profile>)typeof(MainWindow).GetField("profiles", flags)!.GetValue(main)!).Single(p => p.Drive == "Z:");
                var footer = (Label)typeof(MainWindow).GetField("status", flags)!.GetValue(main)!;
                void Notify(Profile profile, string message) => typeof(MainWindow).GetMethod("Notice", flags)!.Invoke(main, [profile, message]);
                Notify(preview with { Cache = "full" }, "준비");
                Assert.Contains("내용이 섞일", footer.Text);
                Assert.Equal(Color.SandyBrown, footer.ForeColor);
                Assert.Contains("폴더 정보 유지 0초", footer.AccessibleDescription);
                Assert.True(footer.PreferredWidth <= footer.Width);
                if (Environment.GetEnvironmentVariable("DK_CAPTURE_USAGE") is string folder)
                    TestCapture.SaveNew(main, Path.Combine(folder, "notice.png"));
                Notify(preview, "복구 보류 · 읽기 전용 연결");
                Assert.Contains("복구 보류", footer.Text);
                Notify(preview with { Cache = "writes", DirTime = 60 }, "준비");
                Assert.Contains("새로 고침 후 다시 여세요", footer.Text);
                Notify(preview with { Cache = "writes", DirTime = 0 }, "준비");
                Assert.Equal("준비", footer.Text);
                var rows = Assert.Single(All(main).OfType<Panel>(), p => p.VerticalScroll.Visible);
                Assert.False(rows.HorizontalScroll.Visible);
                rows.AutoScrollPosition = new Point(0, rows.DisplayRectangle.Height);
                Application.DoEvents();
                Assert.Equal(rows.ClientSize.Height, rows.Controls[4].Bottom);
                search.Text = "WebDAV";
                Application.DoEvents();
                Assert.Equal(2, rows.Controls.Count);
                Assert.False(rows.HorizontalScroll.Visible || rows.VerticalScroll.Visible);
                Assert.True(rows.Controls[1].Bottom <= rows.ClientSize.Height);
                foreach (var label in All(main).OfType<Label>().Where(c => c.Visible))
                    Assert.True(label.PreferredWidth <= label.Width, label.Text);
                search.Clear();
                using var editor = new Editor(null, []);
                editor.Show(main);
                Application.DoEvents();
                var fields = All(editor).ToArray();
                fields.OfType<ComboBox>().Single(c => c.AccessibleName == "SFTP 파일 작업").SelectedItem = "읽기 전용";
                var auto = fields.OfType<CheckBox>().Single(c => c.Text.Contains("자동 연결"));
                var remember = fields.OfType<CheckBox>().Single(c => c.Text == "저장");
                var password = fields.OfType<TextBox>().Single(c => c.UseSystemPasswordChar);
                auto.Checked = true;
                var authState = fields.OfType<Label>().Single(c => c.Text.Contains("인증 대기"));
                Assert.True(authState.PreferredWidth <= authState.Width);
                remember.Checked = true;
                Assert.Contains("인증 대기", authState.Text);
                password.Text = "test";
                Assert.DoesNotContain("인증 대기", authState.Text);
                remember.Checked = false;
                Assert.Contains("인증 대기", authState.Text);
                password.Clear();
                auto.Checked = false;
                Assert.DoesNotContain("인증 대기", authState.Text);
                var choices = fields.OfType<ComboBox>().ToArray();
                var protocol = choices.Single(c => c.Items.Contains("SFTP"));
                var usage = choices.Single(c => c.Items.Contains("일반 NAS"));
                Assert.Equal("일반 NAS", usage.Text);
                var dirTime = fields.OfType<NumericUpDown>().Single(n => n.AccessibleName == "폴더 정보 유지 (초)");
                var requests = fields.OfType<NumericUpDown>().Single(n => n.AccessibleName == "파일당 요청 (개)");
                Assert.Equal(1, requests.Value);
                Assert.Equal(5, dirTime.Value);
                usage.SelectedItem = "개발 작업";
                Assert.Equal(2, requests.Value);
                requests.Value = 0;
                Assert.Equal("사용자 지정", usage.Text);
                requests.Value = 2;
                Assert.Equal(0, dirTime.Value);
                Assert.Equal("개발 작업 추천값 · 0초" + DirectoryHelp, dirTime.AccessibleDescription);
                var cache = choices.Single(c => c.Items.Contains("전체 캐시"));
                Assert.Equal("쓰기 캐시", cache.Text);
                Assert.Equal("개발 작업", usage.Text);
                usage.SelectedItem = "일반 NAS";
                Assert.Equal("쓰기 캐시", cache.Text);
                var auth = choices.Single(c => c.Items.Contains("개인키 파일"));
                var key = fields.OfType<TextBox>().Single(t => t.AccessibleName == "개인키 파일");
                var port = fields.OfType<TextBox>().Single(t => t.AccessibleName == "포트");
                Assert.False(key.Visible);
                auth.SelectedIndex = 1;
                Assert.True(key.Visible);
                auto.Checked = true;
                int normalWidth = editor.Width;
                editor.Width = editor.MinimumSize.Width;
                Application.DoEvents();
                Assert.Contains("암호 필요 시 대기", authState.Text);
                Assert.True(authState.PreferredWidth <= authState.Width);
                if (Environment.GetEnvironmentVariable("DK_CAPTURE_KEY_AUTO") is string autoPath)
                {
                    TestCapture.SaveNew(editor, autoPath);
                }
                editor.Width = normalWidth;
                protocol.SelectedIndex = 1;
                Assert.Contains("인증 대기", authState.Text);
                auto.Checked = false;
                Assert.False(key.Visible);
                Assert.Equal("443", port.Text);
                Assert.Equal(0, dirTime.Value);
                Assert.Equal("일반 NAS 추천값 · 0초" + DirectoryHelp, dirTime.AccessibleDescription);
                usage.SelectedItem = "개발 작업";
                Assert.Equal("쓰기 캐시", cache.Text);
                Assert.Equal(0, dirTime.Value);
                Assert.Equal(0, requests.Value);
                var explanation = fields.OfType<Label>().Single(l => l.Text.Contains("소스 파일용"));
                Assert.True(explanation.PreferredWidth <= explanation.Width);
                usage.SelectedItem = "일반 NAS";
                Assert.Equal("쓰기 캐시", cache.Text);
                usage.SelectedItem = "외부망";
                Assert.Equal("쓰기 캐시", cache.Text);
                Assert.Equal(0, dirTime.Value);
                usage.SelectedItem = "일반 NAS";
                Assert.Equal("쓰기 캐시", cache.Text);
                var address = fields.OfType<TextBox>().Single(t => t.AccessibleName == "주소");
                address.Focus();
                address.Text = "https://nas.example.com:5006/한글%20문서";
                port.Focus();
                Assert.Equal("nas.example.com", address.Text);
                Assert.Equal("5006", port.Text);
                Assert.Equal("/한글 문서", fields.OfType<TextBox>().Single(t => t.AccessibleName == "원격 경로").Text);
                address.Focus();
                address.Text = "https://nas.example.com/";
                port.Focus();
                var scheme = choices.Single(c => c.Items.Contains("HTTP"));
                scheme.SelectedIndex = 1;
                Assert.Equal("80", port.Text);
                port.SelectAll();
                port.SelectedText = "5006";
                scheme.SelectedIndex = 0;
                Assert.Equal("5006", port.Text);
                var expand = fields.OfType<Button>().Single(b => b.Text.Contains("고급 옵션"));
                var size = fields.OfType<NumericUpDown>().Single(n => n.AccessibleName == "캐시 (GiB)");
                Assert.False(size.Visible);
                expand.PerformClick();
                Assert.DoesNotContain(All(editor).OfType<Panel>(), x => x.HorizontalScroll.Visible || x.VerticalScroll.Visible);
                size.Value = 22;
                Assert.Equal("사용자 지정", usage.Text);
                expand.PerformClick();
                expand.PerformClick();
                Assert.True(size.Visible);
                Assert.Equal(22, size.Value);
                Assert.True(((Button)editor.AcceptButton!).Visible);
                ((Button)editor.CancelButton!).PerformClick();
                Assert.Equal(DialogResult.Cancel, editor.DialogResult);
                var previous = new Profile
                {
                    Name = "이전 설정", Drive = choices.Single(c => c.AccessibleName == "드라이브").Text,
                    Protocol = "WebDAV", Host = "nas.example.com", User = "test", Port = 443, Usage = "개발 작업",
                    Cache = "full", DirTime = 30, BufferMB = 16, WriteBack = 1, Transfers = 4, Timeout = 30
                };
                var keyed = new Profile { Key = "first.pem", Secret = "saved", Drive = previous.Drive };
                using (var editKey = new Editor(keyed, [keyed]))
                {
                    editKey.Show(main);
                    var inputs = All(editKey).OfType<TextBox>().ToArray();
                    var pass = inputs.Single(t => t.AccessibleName == "키 암호");
                    Assert.True(pass.UseSystemPasswordChar);
                    Assert.NotEmpty(pass.Text);
                    inputs.Single(t => t.AccessibleName == "개인키 파일").Text = "second.pem";
                    Assert.Empty(pass.Text);
                    editKey.Close();
                }
                using var existing = new Editor(previous, [previous]);
                existing.Show(main);
                existing.Width = existing.MinimumSize.Width;
                Application.DoEvents();
                var cacheWarning = All(existing).OfType<Label>().Single(l => l.Text.Contains("변경 전후 내용이 섞일 수 있습니다"));
                Assert.True(cacheWarning.Visible && cacheWarning.PreferredWidth <= cacheWarning.Width);
                Assert.Equal(Color.SandyBrown, cacheWarning.ForeColor);
                if (Environment.GetEnvironmentVariable("DK_CAPTURE_CACHE") is string cachePath)
                    TestCapture.SaveNew(existing, cachePath);
                var timing = All(existing).OfType<Label>().Single(l => l.Text.Contains("다음 연결"));
                Assert.True(timing.Visible && timing.PreferredWidth <= timing.Width);
                Assert.Equal("사용자 지정", All(existing).OfType<ComboBox>().Single(c => c.AccessibleName == "추천 설정").Text);
                ((Button)existing.AcceptButton!).PerformClick();
                Assert.Equal(DialogResult.OK, existing.DialogResult);
                Assert.Equal(Performance.From(previous), Performance.From(existing.Result));
                main.Close();
                var root = Directory.CreateTempSubdirectory("dk-ui-");
                try
                {
                    var storage = new ProfileStore(root.FullName);
                    using var normal = new MainWindow(false, storage);
                    normal.Show();
                    Application.DoEvents();
                    Assert.DoesNotContain(All(normal).OfType<Button>(), b => b.Name.EndsWith(':'));
                    var add = All(normal).OfType<Button>().Single(b => b.Text == "드라이브 추가");
                    normal.BeginInvoke(() =>
                    {
                        var form = Application.OpenForms.OfType<Editor>().Single();
                        All(form).OfType<ComboBox>().Single(c => c.AccessibleName == "SFTP 파일 작업").SelectedItem = "읽기 전용";
                        var inputs = All(form).OfType<TextBox>().ToList();
                        inputs.Single(t => t.AccessibleName == "이름").Text = "프로필 시험";
                        inputs.Single(t => t.AccessibleName == "주소").Text = "localhost";
                        inputs.Single(t => t.AccessibleName == "계정").Text = "test";
                        inputs.Single(t => t.UseSystemPasswordChar).Text = "not-persisted";
                        All(form).OfType<Button>().Single(b => b.Text == "저장").PerformClick();
                    });
                    add.PerformClick();
                    var saved = Assert.Single(storage.Load());
                    Assert.Empty(saved.Secret);
                    Assert.Equal("일반 NAS", saved.Usage);
                    Assert.True(saved.LocalReadOnly);
                    Assert.Equal(Performance.Recommended("SFTP", saved.Usage, false), Performance.From(saved));
                    Assert.Equal("프로필 시험", saved.Name);
                    normal.Close();
                    Assert.False(normal.Visible);
                    normal.Restore();
                    Assert.True(normal.Visible);
                    _ = normal.Quit();
                    storage.Save(Enumerable.Range(0, 20).Select(i => saved with
                    {
                        Id = Guid.NewGuid(),
                        Drive = (char)('A' + i) + ":",
                        Name = new string('가', 60),
                        Host = new string('a', 60) + ".example.com",
                        Auto = true
                    }).ToList());
                    using var reopened = new MainWindow(false, storage);
                    reopened.Show();
                    Application.DoEvents();
                    Assert.Equal(20, All(reopened).OfType<Button>().Count(b => b.Name.EndsWith(':')));
                    Assert.Contains(All(reopened).OfType<Label>(), l => l.Text.Contains("인증 대기"));
                    Assert.Contains(All(reopened).OfType<Panel>(), panel => panel.VerticalScroll.Visible);
                    _ = reopened.Quit();
                }
                finally { root.Delete(true); }
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(12));
    }
}
