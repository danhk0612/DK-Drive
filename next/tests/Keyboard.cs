using DKDrive;
using Xunit;

[Collection("SFTP mounts")]
public class Keyboard
{
    static Control Current(Form window)
    {
        var current = window.ActiveControl!;
        while (current is ContainerControl { ActiveControl: { } child } && current is not NumericUpDown)
            current = child;
        return current;
    }

    // Route through WinForms without sending keystrokes to other desktop applications.
    static void Press(Form window, Keys key)
    {
        // WinForms reads the thread's current modifiers even for a synthetic Tab.
        var deadline = Environment.TickCount64 + 2000;
        while (Control.ModifierKeys != Keys.None && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(15);
            Application.DoEvents();
        }
        Assert.Equal(Keys.None, Control.ModifierKeys);
        var control = Current(window);
        var keyDown = Message.Create(control.Handle, 0x100, (nint)key, 0);
        Assert.True(control.PreProcessMessage(ref keyDown), $"{control.GetType().Name} {key} {Control.ModifierKeys}");
        Application.DoEvents();
    }

    static void Expect(Form window, string name)
    {
        var current = Current(window);
        Assert.Equal(name, current.AccessibleName ?? current.Text);
        Assert.True(current.Visible && current.Enabled && current.ContainsFocus, name);
        for (var parent = current.Parent; parent != null; parent = parent.Parent)
        {
            var rect = parent.RectangleToClient(current.RectangleToScreen(current.ClientRectangle));
            Assert.True(parent.ClientRectangle.Contains(rect), $"{name} {rect} outside {parent.Name} {parent.ClientRectangle}");
        }
    }

    static void Tabs(Form window, params string[] names)
    {
        foreach (string name in names)
        {
            Press(window, Keys.Tab);
            Expect(window, name);
        }
    }

    [Theory]
    [InlineData(516)]
    [InlineData(580)]
    [InlineData(688)]
    [InlineData(1032)]
    public async Task MainEditorAndRecovery(int height)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                using var main = new MainWindow(true);
                main.Show();
                Application.DoEvents();
                Expect(main, "X: 연결");
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var online = (HashSet<Guid>)typeof(MainWindow).GetField("online", flags)!.GetValue(main)!;
                var profiles = (List<Profile>)typeof(MainWindow).GetField("profiles", flags)!.GetValue(main)!;
                var profileId = profiles.Single(p => p.Drive == "X:").Id;
                void RefreshRows() => typeof(MainWindow).GetMethod("Render", flags)!.Invoke(main, null);
                var busy = (HashSet<Guid>)typeof(MainWindow).GetField("busy", flags)!.GetValue(main)!;
                busy.Add(profileId);
                RefreshRows();
                Assert.False(main.Controls.Find("X:", true).Single().Enabled);
                busy.Remove(profileId);
                online.Add(profileId);
                RefreshRows();
                Expect(main, "X: 연결 끊기");
                using (var other = new Form())
                {
                    other.Show(main);
                    other.Activate();
                    Application.DoEvents();
                    Assert.True(other.ContainsFocus);
                    online.Remove(profileId);
                    RefreshRows();
                    Application.DoEvents();
                    Assert.True(other.ContainsFocus);
                    other.Close();
                    main.Activate();
                    main.Focus();
                    Application.DoEvents();
                    Expect(main, "X: 연결");
                    if (height == 1032 && Environment.GetEnvironmentVariable("DK_CAPTURE_FOCUS") is string capture)
                    {
                        TestCapture.SaveNew(main, capture);
                    }
                }

                Tabs(main, "X: 설정", "W: 연결 끊기", "W: 설정", "V: 연결", "V: 설정",
                    "드라이브 추가", "새로 고침", "설정", "검색", "Z: 연결 끊기");
                main.Controls.Find("X:", true).Single().Focus();
                busy.Add(profileId);
                RefreshRows();
                var search = (TextBox)typeof(MainWindow).GetField("search", flags)!.GetValue(main)!;
                search.Focus();
                search.Text = "SFTP";
                search.Select(3, 1);
                busy.Remove(profileId);
                RefreshRows();
                Expect(main, "검색");
                Assert.Equal("P", search.SelectedText);
                Tabs(main, "Y: 연결 끊기", "Y: 설정");
                RefreshRows();
                Expect(main, "Y: 설정");
                using var editor = new Editor(null, [], new Size(800, height));
                editor.Show(main);
                Application.DoEvents();
                Expect(editor, "프로토콜");
                var protocol = (ComboBox)Current(editor);
                void CheckAlignment(Control option)
                {
                    Assert.Equal(protocol.PointToScreen(Point.Empty).Y, option.PointToScreen(Point.Empty).Y);
                    Assert.Equal(protocol.Height, option.Height);
                }
                Tabs(editor, "인증 방식");
                CheckAlignment(Current(editor));
                ((ComboBox)Current(editor)).SelectedIndex = 1;
                Tabs(editor, "드라이브", "이름", "추천 설정", "프로그램 시작 시 자동 연결", "주소", "포트",
                    "원격 경로", "계정", "개인키 파일", "찾아보기", "키 암호", "키 암호 저장", "SFTP 파일 작업");
                var access = (ComboBox)Current(editor);
                Assert.Equal("읽기 전용", access.Text);
                Tabs(editor, "고급 옵션 펼치기");
                Press(editor, Keys.Enter);
                Expect(editor, "고급 옵션 접기");
                Tabs(editor, "드라이브 형식", "캐시 모드", "캐시 (GiB)", "보존 시간 (시간)",
                    "폴더 정보 유지 (초)", "버퍼 (MiB)", "동시 전송 (개)", "대역폭 (MiB/s)", "연결 제한 (초)", "파일당 요청 (개)",
                    "중복본 (GiB)", "중복본 보존 (일)");
                var advanced = (Panel)editor.Controls.Find("Advanced", true).Single();
                Assert.False(((Panel)advanced.Parent!).VerticalScroll.Visible);
                Assert.False(advanced.HorizontalScroll.Visible);
                var numbers = advanced.Controls.OfType<TableLayoutPanel>()
                    .SelectMany(row => row.Controls.OfType<NumericUpDown>()).ToArray();
                Assert.False(numbers.Single(n => n.AccessibleName == "서버 반영 (초)").Visible);
                if (height == 580 && Environment.GetEnvironmentVariable("DK_CAPTURE_KEYS") is string path)
                {
                    TestCapture.SaveNew(editor, path);
                }
                Tabs(editor, "저장 후 연결", "저장", "취소", "프로토콜");
                ((ComboBox)Current(editor)).SelectedIndex = 1;
                Assert.False(access.Visible);
                Assert.False(numbers.Single(n => n.AccessibleName == "중복본 (GiB)").Visible);
                Assert.False(numbers.Single(n => n.AccessibleName == "중복본 보존 (일)").Visible);
                Tabs(editor, "전송 방식");
                CheckAlignment(Current(editor));
                Tabs(editor, "드라이브", "이름", "추천 설정", "프로그램 시작 시 자동 연결",
                    "주소", "포트", "원격 경로", "계정", "비밀번호", "비밀번호 저장", "고급 옵션 접기");
                Press(editor, Keys.Enter);
                Tabs(editor, "저장 후 연결");
                Press(editor, Keys.Enter);
                Expect(editor, "이름");
                Current(editor).Text = "키보드 시험";
                Tabs(editor, "추천 설정", "프로그램 시작 시 자동 연결", "주소");
                Current(editor).Text = "https://nas.example.com:5006/한글%20폴더";
                Tabs(editor, "포트", "원격 경로", "계정");
                Current(editor).Text = "test";
                Tabs(editor, "비밀번호", "비밀번호 저장", "고급 옵션 펼치기", "저장 후 연결", "저장");
                Press(editor, Keys.Enter);
                Assert.Equal(DialogResult.OK, editor.DialogResult);
                Assert.False(editor.Connect);
                Assert.Equal("/한글 폴더", editor.Result.Folder);
                Assert.Equal(5006, editor.Result.Port);
                editor.Hide();
                using var edit = new Editor(editor.Result, [editor.Result], new Size(800, height));
                edit.Show(main);
                Application.DoEvents();
                Expect(edit, "프로토콜");
                Press(edit, Keys.Escape);
                Assert.Equal(DialogResult.Cancel, edit.DialogResult);
                edit.Hide();

                var profile = new Profile();
                var staged = Path.Combine(MountPlan.Default.CachePath(profile), "stage", "edit.txt");
                using var recovery = new RecoveryDialog(profile, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()),
                    [new RecoveryItem(staged, "edit.txt", true, "보류")], MountPlan.Default, null);
                recovery.Show(main);
                Application.DoEvents();
                Expect(recovery, "복구 파일");
                Tabs(recovery, "파일 위치", "위치 열기", "서버와 비교", "다른 이름으로 저장", "다시 확인",
                    "읽기 전용 연결", "나중에 처리", "이전 사본", "복구 파일");
                Press(recovery, Keys.Escape);
                Assert.Equal(DialogResult.Cancel, recovery.DialogResult);
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
