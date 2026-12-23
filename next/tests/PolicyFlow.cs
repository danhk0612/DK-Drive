using DKDrive;
using Xunit;

[Collection("SFTP mounts")]
public class PolicyFlow
{
    static IEnumerable<Control> All(Control root) =>
        root.Controls.Cast<Control>().SelectMany(c => All(c).Prepend(c));

    static Button Button(Form form, string text) =>
        All(form).OfType<Button>().Single(b => b.Text == text && b.Enabled);

    [Theory]
    [InlineData(0, "처리 방법", true)]
    [InlineData(1, "직접 처리", true)]
    [InlineData(2, "한 부 더", true)]
    [InlineData(0, "처리 방법", false)]
    [InlineData(1, "직접 처리", false)]
    [InlineData(2, "한 부 더", false)]
    public async Task SettingsAndRecovery(int option, string hint, bool automatic)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var root = Directory.CreateTempSubdirectory("dk-policy-");
            try
            {
                var store = new ProfileStore(root.FullName);
                var p = new Profile { Drive = "C:", Name = "시험", Secret = "local-test", Auto = automatic };
                var cache = (MountPlan.Default with { Root = store.Root }).CachePath(p);
                string Pending()
                {
                    string Folder(string name) => Directory.CreateDirectory(Path.Combine(cache, name, "dk" + p.Id.ToString("N"))).FullName;
                    var file = Path.Combine(Folder("vfs"), "작업.txt");
                    File.WriteAllText(file, "local");
                    File.WriteAllText(Path.Combine(Folder("vfsMeta"), "작업.txt"),
                        """{"Size":5,"Dirty":true,"Rs":[{"Pos":0,"Size":5}]}""");
                    return file;
                }

                using (var main = new MainWindow(false, store))
                {
                    main.Show();
                    Application.DoEvents();
                    void Choose(int index, bool save)
                    {
                        Exception? error = null;
                        main.BeginInvoke(() =>
                        {
                            var dialog = main.OwnedForms.Single(f => f.Text == "설정");
                            try
                            {
                                var list = All(dialog).OfType<ComboBox>().Single();
                                Assert.Equal((int)store.Policy, list.SelectedIndex);
                                list.SelectedIndex = index;
                                if (save)
                                {
                                    var info = All(dialog).OfType<Label>().Single(l => l.Text.Contains(hint));
                                    Assert.True(info.PreferredWidth <= info.Width);
                                    var note = All(dialog).OfType<Label>().Single(l => l.Text.Contains("자동 연결·복구 재개 시 서버에 자동 전송하지 않습니다."));
                                    Assert.Contains("파일 작업", note.Text);
                                    Assert.True(note.PreferredWidth <= note.Width && note.PreferredHeight <= note.Height);
                                    if (automatic && Environment.GetEnvironmentVariable("DK_CAPTURE_POLICY") is string dir)
                                    {
                                        TestCapture.SaveNew(dialog, Path.Combine(dir, $"policy-{index}.png"));
                                    }
                                }
                                Button(dialog, save ? "저장" : "취소").PerformClick();
                            }
                            catch (Exception e) { error = e; dialog.Close(); }
                        });
                        Button(main, "설정").PerformClick();
                        if (error != null) throw error;
                    }
                    Assert.Equal(RecoveryPolicy.Ask, store.Policy);
                    Choose(option, true);
                    Choose((option + 1) % 3, false);
                    Assert.Equal((RecoveryPolicy)option, new ProfileStore(store.Root).Policy);
                    _ = main.Quit();
                }

                store.Save([p]);
                var file = automatic ? Pending() : "";
                using var reopened = new MainWindow(false, new ProfileStore(store.Root));
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Exception? failure = null;
                using var monitor = new System.Windows.Forms.Timer { Interval = 50 };
                int step = automatic ? 0 : -1;
                monitor.Tick += (_, _) =>
                {
                    var dialog = reopened.OwnedForms.OfType<RecoveryDialog>().SingleOrDefault();
                    try
                    {
                        Assert.True(watch.Elapsed.TotalSeconds < 8);
                        var ready = All(reopened).OfType<Button>().SingleOrDefault(b => b.Name == p.Drive && b.Enabled);
                        if (step == -1)
                        {
                            if (ready == null) return;
                            Assert.Equal("연결", ready.Text);
                            file = Pending();
                            step = option == (int)RecoveryPolicy.Ask ? 1 : 0;
                            ready.PerformClick();
                            return;
                        }
                        if (step == 0)
                        {
                            Assert.Null(dialog);
                            if (ready == null) return;
                            Assert.Equal("복구 확인", ready.Text);
                            Assert.Equal(!automatic && option == (int)RecoveryPolicy.Copy, Directory.Exists(store.RecoveryRoot));
                            if (!automatic && option == (int)RecoveryPolicy.Copy)
                            {
                                var saved = Assert.Single(Directory.GetFiles(store.RecoveryRoot, "*", SearchOption.AllDirectories));
                                Assert.Equal("local", File.ReadAllText(saved));
                                File.WriteAllText(saved, "edits");
                            }
                            step++;
                            ready.PerformClick();
                            return;
                        }
                        if (step == 1)
                        {
                            if (dialog == null) return;
                            if (option == (int)RecoveryPolicy.Copy)
                            {
                                var copies = Directory.GetFiles(store.RecoveryRoot, "*", SearchOption.AllDirectories);
                                Assert.Equal(automatic ? 1 : 2, copies.Length);
                                Assert.Single(copies, path => File.ReadAllText(path) == "local");
                                if (!automatic) Assert.Single(copies, path => File.ReadAllText(path) == "edits");
                            }
                            else Assert.False(Directory.Exists(store.RecoveryRoot));
                            step++;
                            Button(dialog, "나중에 처리").PerformClick();
                            return;
                        }
                        if (ready == null) return;
                        Assert.Equal("복구 확인", ready.Text);
                        Assert.Equal("local", File.ReadAllText(file));
                        Assert.Equal(p, Assert.Single(store.Load()));
                        step++;
                    }
                    catch (Exception e) { failure = e; dialog?.Close(); }
                    monitor.Stop();
                    reopened.BeginInvoke(() => _ = reopened.Quit());
                };
                reopened.Shown += (_, _) => monitor.Start();
                Application.Run(reopened);
                if (failure != null) throw failure;
                Assert.Equal(3, step);
                done.SetResult();
            }
            catch (Exception e) { done.TrySetException(e); }
            finally { root.Delete(true); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
