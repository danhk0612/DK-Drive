#if WINFSP_DEV
using Item = DKDrive.SftpFileActions.Item;
using FileState = DKDrive.SftpFileActions.State;

namespace DKDrive;

sealed class FileActionDialog : Window
{
    internal bool AuthenticationRejected { get; private set; }
    internal MountPlan.ReadHostKeyFailure? HostKeyFailure { get; private set; }

    internal FileActionDialog(MountPlan plan, Profile profile, Func<Form, string?> getSecret, bool keyPending)
    {
        var store = new SftpFileActions(plan, profile);
        Text = $"DK-Drive · 서버 파일 관리 · {profile.Drive} {profile.Name}";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new(652, 494);

        void Place(Control control, int x, int y, int width, int height = 34)
        {
            control.SetBounds(x, y, width, height);
            Controls.Add(control);
        }
        var source = Input(@"예시   문서\회의록.txt");
        var destination = Input(@"예시   자료\지난 회의록.txt");
        var deletion = new CheckBox { Text = "복구 가능 삭제 · 같은 폴더에 별도 이름으로 보관" };
        var preview = Btn("서버 확인…");
        source.AccessibleName = "현재 서버 파일 경로";
        destination.AccessibleName = "새 서버 파일 경로";
        Place(Caption(keyPending ? "지문 확인 전에는 PC에 보관한 사본만 저장할 수 있습니다."
            : profile.ReadOnly ? "읽기 전용 · 새 작업과 복원은 수동 서버 쓰기 허용이 필요합니다."
            : "드라이브 안의 파일 경로를 입력하세요. 작업 전 원본 크기만큼 PC 공간이 필요합니다."), 16, 8, 620);
        Place(Caption("현재 경로"), 16, 48, 104);
        Place(source, 120, 48, 516);
        Place(Caption("새 경로"), 16, 90, 104);
        Place(destination, 120, 90, 516);
        Place(deletion, 16, 130, 442);
        Place(preview, 470, 130, 166, 36);

        var list = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
            BackColor = Gray(55), ForeColor = ForeColor, AccessibleName = "파일 작업 기록"
        };
        var history = Caption("작업 기록");
        Place(history, 16, 186, 104);
        Place(list, 120, 186, 516);
        var original = Input();
        var moved = Input();
        original.ReadOnly = moved.ReadOnly = true;
        original.AccessibleName = "기록의 원래 경로";
        moved.AccessibleName = "기록의 이동 또는 보관 경로";
        Place(Caption("원래 경로"), 16, 228, 104);
        Place(original, 120, 228, 516);
        Place(Caption("이동·보관"), 16, 270, 104);
        Place(moved, 120, 270, 516);
        var query = Btn("결과 조회");
        var restore = Btn("원위치 복원…");
        var local = Btn("작업 전 사본 저장");
        var remote = Btn("이동한 파일 저장");
        Place(query, 16, 320, 116, 36);
        Place(restore, 144, 320, 144, 36);
        Place(local, 300, 320, 162, 36);
        Place(remote, 474, 320, 162, 36);
        var status = Caption("PC에서 작업 기록을 읽고 있습니다.");
        status.AccessibleName = "서버 파일 관리 결과";
        Place(status, 16, 364, 620, 66);
        var close = Btn("닫기");
        Place(close, 500, 442, 136, 36);
        CancelButton = close;
        close.Click += (_, _) => Close();

        List<Item> records = [];
        Item? selected = null;
        bool observed = false;
        CancellationTokenSource? active = null;
        bool ready = false;
        bool Online() => !keyPending && HostKeyFailure == null && !AuthenticationRejected;
        void UpdateActions()
        {
            bool idle = active == null && ready;
            bool write = idle && Online() && !profile.ReadOnly;
            source.Enabled = deletion.Enabled = preview.Enabled = write;
            destination.Enabled = write && !deletion.Checked;
            list.Enabled = idle && records.Count > 0;
            local.Enabled = idle && selected != null;
            query.Enabled = local.Enabled && Online();
            restore.Enabled = write && observed && selected is { Status: FileState.Moved, CanRestore: true };
            remote.Enabled = query.Enabled && observed && selected?.Status is FileState.Moved or FileState.Changed or FileState.Both;
            close.Text = active == null ? "닫기" : "취소";
        }
        void SelectRecord()
        {
            observed = false;
            selected = list.SelectedIndex >= 0 ? records[list.SelectedIndex] : null;
            original.Text = selected?.Source ?? "";
            moved.Text = selected?.Destination ?? "";
            original.SelectionStart = original.Text.Length;
            moved.SelectionStart = moved.Text.Length;
            status.Text = selected == null ? store.Incomplete ? "작업 기록을 읽을 수 없습니다." : "저장된 작업 기록이 없습니다."
                : "이전 기록입니다. ‘결과 조회’로 현재 서버 파일을 확인하세요.";
            UpdateActions();
        }
        async Task LoadRecords(Guid? id = null)
        {
            ready = false;
            UpdateActions();
            records = await Task.Run(() => store.History());
            history.Text = store.Incomplete ? "일부 누락" : "작업 기록";
            history.ForeColor = store.Incomplete ? Color.SandyBrown : ForeColor;
            Tips.SetToolTip(history, store.Incomplete ? "읽을 수 없는 작업 기록이 있어 일부만 표시합니다." : null);
            list.Items.Clear();
            foreach (var item in records)
                list.Items.Add($"{item.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {(item.Deletion ? "삭제" : "이동")}  {item.Source}");
            int index = records.FindIndex(x => x.Id == id);
            if (records.Count > 0) list.SelectedIndex = index < 0 ? 0 : index;
            ready = true;
            SelectRecord();
        }
        list.SelectedIndexChanged += (_, _) => SelectRecord();
        deletion.CheckedChanged += (_, _) => UpdateActions();
        FormClosing += (_, e) =>
        {
            if (active == null) return;
            e.Cancel = true;
            active.Cancel();
            status.Text = "취소 요청 중입니다. 이미 실행한 작업은 서버에 반영될 수 있습니다.";
        };

        async Task Run(Func<CancellationToken, Task> action, string failure)
        {
            if (active != null) return;
            using var cancel = new CancellationTokenSource();
            active = cancel;
            UpdateActions();
            try { await action(cancel.Token); }
            catch (SftpCreate.Rejected e) { status.Text = e.Message; }
            catch (MountPlan.ReadHostKeyFailure e)
            {
                HostKeyFailure = e;
                status.Text = "서버 지문을 다시 확인하세요. 작업 결과는 확인되지 않았습니다.";
            }
            catch (MountPlan.ReadCredentialRejected e)
            {
                AuthenticationRejected = true;
                status.Text = e.Message;
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException
                or FormatException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException
                or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or TimeoutException
                or ArgumentException or NotSupportedException)
            {
                status.Text = failure;
            }
            finally
            {
                active = null;
                UpdateActions();
            }
        }
        void Result(Item item)
        {
            if (selected?.Id != item.Id)
            {
                status.Text = "선택한 기록을 다시 확인하지 못했습니다. 창을 닫고 다시 조회하세요.";
                return;
            }
            observed = true;
            selected = item;
            status.Text = item.Status switch
            {
                FileState.Moved => item.CanRestore ? "파일 이동을 확인했습니다. 원위치로 복원할 수 있습니다."
                    : "이동된 파일을 확인했습니다. 이 설정 또는 기록에서는 원위치 복원을 사용할 수 없습니다.",
                FileState.Original => "원래 경로의 파일이 작업 전 사본과 일치합니다.",
                FileState.Both => "두 경로 모두 파일이 있습니다. 덮어쓰지 않고 복원을 보류합니다.",
                FileState.Missing => "두 경로에 파일이 없습니다. 작업 전 사본을 PC에 저장해 확인하세요.",
                FileState.Changed => "파일 또는 권한이 달라졌습니다. 늦은 저장일 수 있어 복원을 보류합니다.",
                FileState.Conflict => "같은 이름 또는 구분하기 어려운 이름이 있습니다. 서버 폴더를 확인하세요.",
                _ => "서버 상태를 확인하지 못했습니다. 다시 조회하세요."
            };
        }
        bool Confirm(Item item, bool undo)
        {
            string heading = undo ? "파일을 원래 경로로 복원할까요?" :
                item.Deletion ? "원래 이름을 없애고 복구용 이름으로 보관할까요?" : "서버 파일 이름을 변경하거나 이동할까요?";
            var from = undo ? item.Destination : item.Source;
            var to = undo ? item.Source : item.Destination;
            return MessageBox.Show(this, $"{heading}\n\n{profile.Drive}  {profile.Host}\n{from}\n→ {to}\n\n" +
                "이동 후 출발 경로는 비게 됩니다. 폴더에 따라 상속 권한이 바뀔 수 있고, " +
                "열려 있던 파일의 늦은 저장이 이동한 파일에 반영될 수 있습니다.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }
        string? Secret()
        {
            var secret = getSecret(this);
            return secret == "" && profile.Key.Length == 0 ? null : secret;
        }
        const string unknown = "작업 결과 미확인 · 같은 작업을 반복하기 전에 기록과 서버 폴더를 확인하세요.";
        Shown += async (_, _) => await Run(_ => LoadRecords(), "작업 기록을 읽지 못했습니다. PC 저장 폴더를 확인하세요.");
        preview.Click += async (_, _) =>
        {
            if (!preview.Enabled || profile.ReadOnly || Secret() is not { } secret) return;
            var from = source.Text;
            string? to = deletion.Checked ? null : destination.Text;
            await Run(async token =>
            {
                status.Text = "서버에서 원본과 이동 경로를 확인합니다.";
                var item = await Task.Run(() => store.Preview(secret, from, to, token), token);
                token.ThrowIfCancellationRequested();
                if (item.Status != FileState.Preview || !Confirm(item, false))
                {
                    status.Text = "서버 작업을 실행하지 않았습니다.";
                    return;
                }
                status.Text = "PC 사본을 확보하고 서버 파일을 이동합니다.";
                try { item = await Task.Run(() => store.Apply(item, secret, token), token); }
                finally { await LoadRecords(item.Id); }
                Result(item);
            }, unknown);
        };
        async Task Inspect(bool undo)
        {
            if (selected is not { } item || (undo ? !restore.Enabled : !query.Enabled)) return;
            if (undo && !Confirm(item, true)) return;
            if (Secret() is not { } secret) return;
            await Run(async token =>
            {
                SelectRecord();
                status.Text = undo ? "복원 조건을 다시 확인합니다." : "서버의 두 경로를 확인합니다.";
                Result(await Task.Run(() => undo ? store.Restore(item, secret, token) : store.Query(item, secret, token), token));
            }, unknown);
        }
        async Task Export(bool server)
        {
            if (selected is not { } item || (server ? !remote.Enabled : !local.Enabled)) return;
            using var picker = new SaveFileDialog
            {
                Title = server ? "이동한 서버 파일을 PC에 저장" : "작업 전 사본을 PC에 저장",
                FileName = Path.GetFileName(item.Source), OverwritePrompt = false, CheckWriteAccess = false, RestoreDirectory = true
            };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            var secret = server ? Secret() : null;
            if (server && secret == null) return;
            var file = picker.FileName;
            await Run(async token =>
            {
                status.Text = "내용을 검증하고 새 PC 파일에 저장합니다.";
                await Task.Run(() =>
                {
                    if (server) store.Export(item, secret!, file, token);
                    else store.ExportOriginal(item, file, token);
                }, token);
                status.Text = "PC에 별도 사본을 저장했습니다.";
            }, "PC에 저장하지 못했습니다. 원본 상태와 저장할 경로를 확인하세요.");
        }
        query.Click += async (_, _) => await Inspect(false);
        restore.Click += async (_, _) => await Inspect(true);
        remote.Click += async (_, _) => await Export(true);
        local.Click += async (_, _) => await Export(false);
        UpdateActions();
    }
}
#endif
