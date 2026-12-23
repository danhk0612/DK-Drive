using System.Runtime.InteropServices;
using DKDrive;
using Xunit;

public class Dpi(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public async Task OffscreenKeyReview(bool? online, bool empty)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var root = Directory.CreateTempSubdirectory();
                try
                {
                    var plan = new MountPlan("unused.exe", root.FullName, "");
                    var p = new Profile { Drive = "Z:", Host = "test.invalid" };
                    if (!empty)
                    {
                        var work = Directory.CreateDirectory(plan.WorkRoot(p));
                        foreach (var name in new[] { "첫 파일.txt", "두 번째.txt" })
                            File.WriteAllText(Path.Combine(work.FullName, name), "local");
                    }
                    var items = plan.WorkCopies(p);
                    using var dialog = new RecoveryDialog(p, root.FullName, items, plan, null, online, keyReview: true);
                    using var canvas = new Panel { Size = dialog.ClientSize, Font = dialog.Font, BindingContext = new() };
                    canvas.Controls.AddRange(dialog.Controls.Cast<Control>().ToArray());
                    canvas.CreateControl();
                    var buttons = canvas.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().ToArray();
                    var compare = canvas.Controls.OfType<Button>().Single(b => b.Text == "서버와 비교");
                    var copy = buttons.Single(b => b.Text == "다른 이름으로 저장");
                    var list = canvas.Controls.OfType<ComboBox>().Single();
                    foreach (var index in empty ? new[] { -1 } : new[] { 0, 1, 0 })
                    {
                        list.SelectedIndex = index;
                        Assert.False(compare.Enabled);
                        Assert.Equal(!empty, copy.Enabled && copy.Visible);
                        Assert.DoesNotContain(canvas.Controls.OfType<Button>(), b => b.Visible && b.Text == "서버 사본 저장");
                        var alert = Assert.Single(canvas.Controls.OfType<Label>(), l => l.Visible && l.Text.Contains("지문 확인 필요"));
                        Assert.True(alert.PreferredWidth <= alert.Width);
                    }
                    if (online == null)
                    {
                        var proceed = buttons.Single(b => b.Text == "지문 확인 후 연결");
                        Assert.True(proceed.Enabled && proceed.Visible && proceed.DialogResult == DialogResult.OK);
                        Assert.True(TextRenderer.MeasureText(proceed.Text, proceed.Font).Width <= proceed.Width - 8);
                    }
                    else Assert.DoesNotContain(buttons, b => b.Text is "사본 만들기" or "서버에 새로 만들기");
                    Assert.False(dialog.Visible);
                }
                finally { root.Delete(true); }
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("empty")]
    [InlineData("truncated")]
    [InlineData("edited")]
    [InlineData("locked")]
    [InlineData("switchToEdited")]
    [InlineData("switchToValid")]
    [InlineData("blockedSibling")]
    public async Task OffscreenSavedRecovery(string scenario)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var input = Path.Combine(temp.FullName, "작업 문서.txt");
            File.WriteAllText(input, scenario == "empty" ? "" : "local");
            var store = new ProfileStore(temp.FullName);
            var plan = new MountPlan("unused.exe", temp.FullName, "");
            var saved = await new RecoveryItem(input, "작업 문서.txt", true, "").Preserve(store.RecoveryRoot, Guid.NewGuid());
            if (scenario == "truncated")
            {
                string partial = Path.Combine(Path.GetDirectoryName(saved)!, Path.GetRandomFileName() + ".partial");
                File.Move(saved, partial);
                File.WriteAllText(partial, "lo");
            }
            if (scenario == "edited") File.WriteAllText(saved, "other");
            using var held = scenario == "locked" ? File.Open(saved, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
            bool switching = scenario.StartsWith("switch", StringComparison.Ordinal);
            if (switching)
            {
                string second = Path.Combine(temp.FullName, "수정 문서.txt");
                File.WriteAllText(second, "local");
                var edited = await new RecoveryItem(second, "수정 문서.txt", true, "").Preserve(store.RecoveryRoot, Guid.NewGuid());
                File.WriteAllText(edited, "other");
            }
            if (scenario == "blockedSibling")
                File.WriteAllText(Path.Combine(store.RecoveryRoot, Guid.NewGuid().ToString("N")), "keep");
            bool incomplete = false;
            var items = plan.PreviousFiles([], archiveUnavailable: () => incomplete = true);
            Assert.Equal(scenario == "blockedSibling", incomplete);
            Assert.Equal(switching ? 2 : 1, items.Count);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    using var dialog = new RecoveryDialog(null, store.RecoveryRoot, items, plan, null, incompleteArchive: incomplete);
                    using var canvas = new Panel { Size = dialog.ClientSize, Font = dialog.Font,
                        BackColor = dialog.BackColor, ForeColor = dialog.ForeColor, BindingContext = new() };
                    canvas.Controls.AddRange(dialog.Controls.Cast<Control>().ToArray());
                    canvas.CreateControl();
                    var list = canvas.Controls.OfType<ComboBox>().Single();
                    int index = switching ? items.FindIndex(x => (x.PathOnDisk == saved) == (scenario == "switchToValid")) : 0;
                    if (switching) list.SelectedIndex = 1 - index;
                    list.SelectedIndex = index;
                    Assert.False(dialog.Visible);
                    Assert.Equal(items[index].DisplayName, list.Text);
                    var location = canvas.Controls.OfType<TextBox>().Single();
                    Assert.EndsWith(items[index].Name, location.Text);
                    Assert.True(location.Visible && location.ReadOnly);
                    Assert.True(TextRenderer.MeasureText(list.Text, list.Font).Width < list.Width - SystemInformation.VerticalScrollBarWidth);
                    Assert.True(TextRenderer.MeasureText(location.Text, location.Font, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width <= location.ClientSize.Width);
                    var labels = canvas.Controls.OfType<Label>().Where(x => x.Visible).ToArray();
                    Assert.Contains(labels, x => x.Text.EndsWith($"복구본 {items.Count}개"));

                    var buttons = canvas.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().ToArray();
                    var export = Assert.Single(buttons, x => x.Text == "다른 이름으로 저장" && x.Visible);
                    Assert.Equal(incomplete, labels.Any(x => x.Text.StartsWith("일부 복구 폴더")));
                    bool valid = scenario is "valid" or "empty" or "switchToValid" or "blockedSibling";
                    if (!valid) Assert.False(export.Enabled);
                    string expected = scenario switch
                    {
                        "edited" or "truncated" or "switchToEdited" => "저장 당시와 내용이 다릅니다",
                        "locked" => "복구본을 읽지 못했습니다",
                        _ => "저장 당시와 내용이 같습니다"
                    };
                    var timeout = System.Diagnostics.Stopwatch.StartNew();
                    while (!labels.Any(x => x.Text.Contains(expected)) && timeout.ElapsedMilliseconds < 3000)
                    {
                        Application.DoEvents();
                        Thread.Sleep(5);
                    }
                    Assert.Contains(labels, x => x.Text.Contains(expected));
                    Assert.Equal(valid, export.Enabled);
                    Assert.All(labels, x => Assert.True(x.PreferredWidth <= x.Width, x.Text));
                    Assert.DoesNotContain(buttons, x => x.Visible && x.Text == "읽기 전용 연결");
                    Assert.DoesNotContain(canvas.Controls.OfType<Button>(), x => x.Visible && x.Text == "서버와 비교");
                    if (Environment.GetEnvironmentVariable("DK_CAPTURE_VERIFIED_COPY") is string folder)
                    {
                        using var image = new Bitmap(canvas.Width, canvas.Height);
                        canvas.DrawToBitmap(image, canvas.ClientRectangle);
                        using var png = new MemoryStream();
                        image.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                        TestCapture.WriteNew(Path.Combine(folder, scenario + ".png"), png);
                    }
                    done.SetResult();
                }
                catch (Exception e) { done.SetException(e); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task OffscreenLongRecoveryChoices()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var plan = new MountPlan("unused.exe", root.FullName, "");
                string common = string.Concat(Enumerable.Repeat(@"한글 프로젝트 폴더\", 10));
                var items = new List<RecoveryItem>();
                foreach (var name in new[] { common + @"원본\보고서.xlsx", common + @"수정\보고서.xlsx",
                    common + new string('가', 110) + "-마지막.xlsx", "짧은 이름.xlsx" })
                {
                    var path = Path.Combine(root.FullName, items.Count + ".txt");
                    File.WriteAllText(path, "local");
                    items.Add(new RecoveryItem(path, name, true, "시험") { PendingGroup = "현재 대상", Variant = "후보 1/2" });
                }
                using var dialog = new RecoveryDialog(new Profile { Drive = "X:" }, root.FullName, items, plan, null);
                using var canvas = new Panel { Size = dialog.ClientSize, Font = dialog.Font, BindingContext = new() };
                canvas.Controls.AddRange(dialog.Controls.Cast<Control>().ToArray());
                canvas.CreateControl();
                var list = canvas.Controls.OfType<ComboBox>().Single();
                var choices = new HashSet<string>();
                for (int i = 0; i < items.Count; i++)
                {
                    list.SelectedIndex = i;
                    Assert.Same(items[i], list.SelectedItem);
                    Assert.True(choices.Add(list.Text));
                    Assert.Contains("현재 대상", list.Text);
                    Assert.Contains("후보 1/2", list.Text);
                    Assert.EndsWith(i == 2 ? "-마지막.xlsx" : ".xlsx", list.Text);
                    Assert.Equal(list.GetItemText(items[i]), list.Text);
                    Assert.True(TextRenderer.MeasureText(list.Text, list.Font).Width <= list.Width - SystemInformation.VerticalScrollBarWidth - 8);
                    if (i == 0) Assert.EndsWith(@"원본\보고서.xlsx", list.Text);
                    if (i == 1) Assert.EndsWith(@"수정\보고서.xlsx", list.Text);
                    if (i == 3) Assert.Equal(items[i].DisplayName, list.Text);
                    else Assert.Contains("…", list.Text);
                }
                Assert.False(dialog.Visible);
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
            finally { root.Delete(true); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void RecoveryLocationKeepsSuffixAndWholeTextElements()
    {
        const string folder = @"C:\프로젝트\작업 폴더\";
        const string cluster = "e\u0301";
        string leaf = string.Concat(Enumerable.Repeat(cluster, 60)) + "-최종-03.xlsx";
        string path = folder + leaf;
        Assert.Equal(path, RecoveryDialog.LocationText(path, _ => true));
        Assert.Equal("", RecoveryDialog.LocationText(path, _ => false));
        Assert.Equal(leaf, RecoveryDialog.LocationText(path, s => s.Length <= leaf.Length));
        for (int width = 32; width <= 64; width++)
        {
            var value = RecoveryDialog.LocationText(path, s => s.Length <= width);
            Assert.InRange(value.Length, 1, width);
            Assert.StartsWith(cluster, value);
            Assert.EndsWith("-최종-03.xlsx", value);
            Assert.DoesNotContain("e…", value);
            Assert.DoesNotContain("…\u0301", value);
        }
        Assert.Equal(@"C:\…\개발 & 설정.js",
            RecoveryDialog.LocationText(folder + "개발 & 설정.js", s => s.Length <= 16));
    }

    [Theory]
    [InlineData(805)]
    [InlineData(624)]
    public async Task OffscreenDriveSearch(int width)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var main = new MainWindow(true);
                using var canvas = new Panel { Size = new Size(width, 433), Font = main.Font };
                canvas.Controls.AddRange(main.Controls.Cast<Control>().ToArray());
                canvas.CreateControl();
                T Field<T>(string name) => (T)typeof(MainWindow).GetField(name,
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(main)!;
                var search = Field<TextBox>("search");
                var rows = Field<Panel>("rows");
                var header = Field<Panel>("header");
                var empty = Field<Label>("empty");
                var profiles = Field<List<Profile>>("profiles");
                search.Text = " ";
                Assert.False(main.Visible);
                Assert.Equal(5, rows.Controls.Count);
                Assert.False(rows.HorizontalScroll.Visible || rows.VerticalScroll.Visible);
                Assert.True(rows.Controls[4].Bottom <= rows.ClientSize.Height);
                Assert.All(header.Controls.OfType<Label>(), label =>
                    Assert.True(label.PreferredWidth <= label.Width, label.Text));
                for (int i = 0; i < 15; i++)
                    profiles.Add(new Profile { Drive = (char)('A' + i) + ":", Name = $"보관소 {i} " + new string('가', 50),
                        Host = new string('a', 50) + ".example.com" });
                search.Clear();
                Assert.True(rows.VerticalScroll.Visible);
                Assert.False(rows.HorizontalScroll.Visible);
                var first = rows.Controls[5].Controls;
                foreach (int i in new[] { 1, 3 })
                {
                    var label = Assert.IsType<Label>(first[i]);
                    Assert.True(label.AutoEllipsis && label.PreferredWidth > label.Width);
                }
                foreach (Control row in rows.Controls)
                {
                    var cells = row.Controls;
                    Assert.True(cells[2].Right <= cells[3].Left && cells[3].Right <= cells[4].Left);
                    Assert.True(cells[4].Right <= cells[5].Left && cells[5].Right <= rows.ClientSize.Width);
                    Assert.True(TextRenderer.MeasureText(cells[4].Text, cells[4].Font).Width <= cells[4].Width);
                    Assert.Contains(cells[0].Text, cells[5].AccessibleName);
                    Assert.Contains(cells[0].Text, cells[6].AccessibleName);
                }
                rows.AutoScrollPosition = new Point(0, rows.DisplayRectangle.Height);
                Assert.True(rows.AutoScrollPosition.Y < 0);
                Assert.Equal(rows.ClientSize.Height, rows.Controls[19].Bottom);
                int before = rows.AutoScrollPosition.Y;
                void RefreshRows() => typeof(MainWindow).GetMethod("Render", System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance)!.Invoke(main, null);
                var original = rows.Controls.Cast<Control>().ToArray();
                var busy = Field<HashSet<Guid>>("busy");
                var online = Field<HashSet<Guid>>("online");
                var notices = Field<Dictionary<Guid, string>>("notices");
                var id = profiles[8].Id;
                busy.Add(id);
                notices[id] = "연결 중";
                RefreshRows();
                Assert.Equal(1, original.Count(row => row.IsDisposed));
                Assert.True(original[8].IsDisposed);
                Assert.Equal("연결 중", rows.Controls[8].Controls[4].Text);
                Assert.False(rows.Controls[8].Controls[4].Enabled);
                busy.Remove(id);
                online.Add(id);
                notices.Remove(id);
                RefreshRows();
                Assert.Equal("연결 끊기", rows.Controls[8].Controls[4].Text);
                Assert.True(rows.Controls[8].Controls[4].Enabled);
                Assert.Equal("D: 연결됨", rows.Controls[8].Controls[6].AccessibleName);
                profiles[8] = profiles[8] with { Name = "보관소 수정" };
                RefreshRows();
                Assert.Equal("보관소 수정", rows.Controls[8].Controls[1].Text);
                var stable = rows.Controls.Cast<Control>().ToArray();
                RefreshRows();
                Assert.Equal(stable, rows.Controls.Cast<Control>());
                Assert.Equal(before, rows.AutoScrollPosition.Y);
                Assert.Equal(rows.ClientSize.Height, rows.Controls[19].Bottom);
                search.Text = "보관소";
                Assert.Equal(15, rows.Controls.Count);
                Assert.Equal(0, rows.AutoScrollPosition.Y);
                Assert.Equal("A:", rows.Controls[0].Controls[0].Text);
                Assert.Equal(stable.Skip(5), rows.Controls.Cast<Control>());
                Assert.Equal(Enumerable.Range(0, 15), rows.Controls.Cast<Control>().Select(row => row.TabIndex));
                Assert.True(rows.Controls[0].Top >= 0);
                search.Clear();
                Assert.Equal(profiles.Select(p => p.Drive), rows.Controls.Cast<Control>().Select(row => row.Controls[0].Text));
                Assert.Equal(stable.Skip(5), rows.Controls.Cast<Control>().Skip(5));
                Assert.Equal("연결 끊기", rows.Controls[8].Controls[4].Text);
                Assert.Equal(0, rows.AutoScrollPosition.Y);
                profiles.RemoveAt(8);
                RefreshRows();
                Assert.True(stable[8].IsDisposed);
                Assert.Same(stable[9], rows.Controls[8]);
                Assert.Equal("E:", rows.Controls[8].Controls[0].Text);
                Assert.Equal(8, rows.Controls[8].TabIndex);
                search.Text = "일치하지 않음";
                Assert.True(empty.Visible && !rows.Visible);
                Assert.True(empty.PreferredWidth <= empty.Width);
                search.Text = "WebDAV";
                Assert.Equal(2, rows.Controls.Count);
                Assert.True(rows.Visible && !empty.Visible);
                Assert.False(rows.HorizontalScroll.Visible || rows.VerticalScroll.Visible);
                Assert.False(main.Visible);
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData(516)]
    [InlineData(580)]
    [InlineData(688)]
    [InlineData(1032)]
    public async Task OffscreenEditor(int height)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // Lay out the actual client controls on an unparented panel.
                // The form stays hidden and no desktop input is generated.
                using var editor = new Editor(null, [], new Size(960, height));
                using var canvas = new Panel { Size = editor.ClientSize, Font = editor.Font,
                    ForeColor = editor.ForeColor, BackColor = editor.BackColor };
                canvas.Controls.AddRange(editor.Controls.Cast<Control>().ToArray());
                canvas.CreateControl();
                var advanced = (Panel)Assert.Single(canvas.Controls.Find("Advanced", true));
                var body = (Panel)advanced.Parent!;
                var footer = (Button)editor.AcceptButton!;
                var fields = body.Controls.OfType<TableLayoutPanel>().SelectMany(r => r.Controls.Cast<Control>()).ToList();
                var choices = fields.OfType<Panel>().SelectMany(p => p.Controls.OfType<ComboBox>()).ToArray();
                ComboBox Choice(string label) => choices.Single(c => c.AccessibleName == label);
                var protocol = Choice("프로토콜");
                var method = Choice("인증 방식");
                var scheme = Choice("전송 방식");
                var expand = fields.OfType<Button>().Single(c => c.Text.Contains("고급 옵션"));
                var issues = new List<string>();
                void Check(string mode, bool expanded)
                {
                    editor.Width = editor.MinimumSize.Width;
                    canvas.Size = editor.ClientSize;
                    canvas.PerformLayout();
                    Assert.False(editor.Visible);
                    Assert.Equal(expanded, advanced.Visible);
                    Assert.True(footer.Visible && footer.Bottom <= footer.Parent!.ClientSize.Height);
                    Assert.True(editor.Height <= height);
                    var other = protocol.Text == "SFTP" ? method : scheme;
                    int delta = protocol.Parent!.Top + protocol.Top - other.Parent!.Top - other.Top;
                    string state = $"{height}-{mode}-{expanded}";
                    output.WriteLine($"{state} offset={delta} bodyScroll={body.VerticalScroll.Visible} advancedScroll={expanded && advanced.VerticalScroll.Visible}");
                    if (delta != 0 || protocol.Height != other.Height) issues.Add(state + " alignment");
                    if (body.VerticalScroll.Visible || body.HorizontalScroll.Visible || advanced.HorizontalScroll.Visible)
                        issues.Add(state + " scroll");
                    foreach (var row in body.Controls.OfType<TableLayoutPanel>().Concat(advanced.Controls.OfType<TableLayoutPanel>()).Where(r => r.Visible))
                        foreach (var label in row.Controls.OfType<Label>().Where(l => l.Visible && l.Text.Length != 0))
                            if (label.PreferredWidth > label.Width || label.PreferredHeight > label.Height)
                                issues.Add($"{state} {label.Text} {label.PreferredWidth}x{label.PreferredHeight} in {label.Size}");
                    if (expanded)
                    {
                        var rows = advanced.Controls.OfType<TableLayoutPanel>().ToArray();
                        var retention = rows.Single(row => row.Controls.OfType<NumericUpDown>()
                            .Any(n => n.AccessibleName == "중복본 보존 (일)"));
                        Assert.Equal(protocol.Text == "SFTP", retention.Visible);
                        bool scroll = advanced.VerticalScroll.Visible;
                        // At 688 the extra key and retention rows together need vertical scrolling.
                        bool needsScroll = height < 688 || height == 688 && mode == "key";
                        if (scroll != needsScroll) issues.Add(state + " unexpected advanced scroll");
                        if (scroll) advanced.AutoScrollPosition = new Point(0, advanced.DisplayRectangle.Height);
                        if (rows.Where(row => row.Visible).Max(row => row.Bottom) > advanced.ClientSize.Height)
                            issues.Add(state + " last row clipped");
                        advanced.AutoScrollPosition = Point.Empty;
                    }
                }
                foreach (string mode in new[] { "key", "password", "https", "http" })
                {
                    if (mode == "key") method.SelectedIndex = 1;
                    if (mode == "password") method.SelectedIndex = 0;
                    if (mode == "https") protocol.SelectedItem = "WebDAV";
                    if (mode == "http") scheme.SelectedItem = "HTTP";
                    Check(mode, false);
                    expand.PerformClick();
                    Check(mode, true);
                    expand.PerformClick();
                }
                Assert.True(issues.Count == 0, string.Join(Environment.NewLine, issues));
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public async Task LogicalWorkArea(int dpi)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                // Simulate available logical space without changing Windows display settings.
                var area = new Size(1920 * 96 / dpi, 1032 * 96 / dpi);
                output.WriteLine($"Logical desktop {area}, actual device DPI is unchanged.");
                using var main = new MainWindow(true);
                main.Show();
                Application.DoEvents();
                var action = Assert.Single(main.Controls.Find("X:", true));
                Assert.True(action.Width >= TextRenderer.MeasureText(action.Text, action.Font).Width);
                Assert.False(((Panel)action.Parent!.Parent!).VerticalScroll.Visible);
                using var editor = new Editor(null, [], area);
                editor.Show();
                Application.DoEvents();
                var panel = Assert.Single(editor.Controls.Find("Advanced", true));
                var footer = (Button)editor.AcceptButton!;
                Assert.True(footer.Visible && footer.Bottom <= footer.Parent!.ClientSize.Height);
                Assert.False(panel.Visible);
                Assert.False(((Panel)panel.Parent!).VerticalScroll.Visible);
                var expand = panel.Parent.Controls.OfType<TableLayoutPanel>().SelectMany(r => r.Controls.OfType<Button>())
                    .Single(b => b.Text.Contains("고급 옵션"));
                expand.PerformClick();
                Application.DoEvents();
                Assert.True(panel.Visible);
                Assert.True(editor.Height <= area.Height);
                Assert.False(((Panel)panel.Parent!).VerticalScroll.Visible);
                Assert.Equal(dpi == 192, ((Panel)panel).VerticalScroll.Visible);
                if (dpi == 144)
                    Assert.All(panel.Controls.Cast<Control>(), row => Assert.InRange(row.Bottom, 1, panel.ClientSize.Height));
                Assert.False(((Panel)panel).HorizontalScroll.Visible);
                Assert.True(footer.Visible && footer.Bottom <= footer.Parent!.ClientSize.Height);
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
