using System;
using System.Drawing;
using System.Windows.Forms;

namespace ZlibGui;

/// <summary>Manage the encrypted local account list used for automatic quota switching.</summary>
public sealed class AccountsForm : Form
{
    private readonly AccountManager manager;
    private readonly ListView list;
    private readonly Label lblInfo;
    private readonly Label lblPath;
    private readonly Label lblStatus;
    private readonly Label lblVaultWarning;
    private readonly Button btnRebuild;
    private readonly Button btnAdd;
    private readonly Button btnEdit;
    private readonly Button btnDelete;
    private readonly Button btnMoveUp;
    private readonly Button btnMoveDown;
    private readonly Button btnToggle;
    private readonly Button btnActivate;
    private readonly Button btnRefresh;
    private readonly Button btnClose;
    private bool busy;

    private const string EmptyHint = "（无）";

    public AccountsForm(AccountManager manager)
    {
        this.manager = manager;
        Text = "账号管理（本机加密）";
        Size = new Size(1000, 600);
        MinimumSize = new Size(840, 500);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        list = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            HideSelection = false,
            MultiSelect = false,
            Dock = DockStyle.Fill,
        };
        list.Columns.Add("当前", 68, HorizontalAlignment.Center);
        list.Columns.Add("状态", 58, HorizontalAlignment.Center);
        list.Columns.Add("邮箱", 275);
        list.Columns.Add("今日剩余", 98, HorizontalAlignment.Center);
        list.Columns.Add("域名", 180);
        list.Columns.Add("备注", 215);
        list.SelectedIndexChanged += (s, e) => UpdateButtonStates();
        list.DoubleClick += (s, e) =>
        {
            if (!busy && SelectedId is not null) EditSelected();
        };

        btnAdd = NewButton("添加…", AddAccount);
        btnEdit = NewButton("编辑…", EditSelected);
        btnDelete = NewButton("删除", DeleteSelected);
        btnMoveUp = NewButton("上移", () => MoveSelected(-1));
        btnMoveDown = NewButton("下移", () => MoveSelected(1));
        btnToggle = NewButton("禁用", ToggleSelected);
        btnActivate = NewButton("设为当前并登录", () => _ = ActivateSelectedAsync());
        btnRefresh = NewButton("刷新额度", () => _ = RefreshProfilesAsync());
        btnClose = NewButton("关闭", Close);
        btnClose.DialogResult = DialogResult.Cancel;
        CancelButton = btnClose;

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            WrapContents = true,
            Padding = new Padding(10, 6, 10, 6),
        };
        buttons.Controls.AddRange(new Control[]
        {
            btnAdd, btnEdit, btnDelete, btnMoveUp, btnMoveDown, btnToggle, btnActivate, btnRefresh, btnClose,
        });

        lblStatus = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 30,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(12, 0, 12, 0),
            BackColor = SystemColors.Control,
            Text = "选择账号后可编辑、排序或设为当前登录账号。",
        };

        lblInfo = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            ForeColor = SystemColors.ControlText,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "密码清单使用 Windows DPAPI 加密保存在本机；仅当前电脑的当前 Windows 用户可解密。" +
                   "自动切换按下列顺序尝试已启用的账号，不会上传任何账号信息。",
        };

        var warningFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = false,
            Visible = false,
        };
        lblVaultWarning = new Label
        {
            AutoSize = true,
            ForeColor = Color.Firebrick,
            Margin = new Padding(0, 5, 8, 0),
        };
        btnRebuild = NewButton("备份旧文件并重建空清单…", RebuildUnreadableVault);
        warningFlow.Controls.Add(lblVaultWarning);
        warningFlow.Controls.Add(btnRebuild);

        lblPath = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            ForeColor = SystemColors.GrayText,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0),
        };

        var top = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(10, 8, 10, 2),
        };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        top.Controls.Add(lblInfo, 0, 0);
        top.Controls.Add(warningFlow, 0, 1);
        top.Controls.Add(lblPath, 0, 2);
        top.Controls.Add(new Label
        {
            Text = "提示：双击条目可快速编辑；“设为当前并登录”会立即用该账号发起 zlib 登录。",
            AutoSize = false,
            Dock = DockStyle.Fill,
            ForeColor = SystemColors.GrayText,
            TextAlign = ContentAlignment.MiddleLeft,
        }, 0, 3);

        Controls.Add(list);
        Controls.Add(lblStatus);
        Controls.Add(buttons);
        Controls.Add(top);

        manager.StateChanged += OnManagerStateChanged;
        Shown += (s, e) => RenderList();
        FormClosed += (s, e) => manager.StateChanged -= OnManagerStateChanged;
        RenderList();
    }

    private void OnManagerStateChanged()
    {
        if (IsDisposed || Disposing) return;
        try
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() =>
                {
                    if (!busy && !IsDisposed) RenderList();
                }));
            }
            else if (!busy)
            {
                RenderList();
            }
        }
        catch { }
    }

    private string? SelectedId => list.SelectedItems.Count == 1
        ? list.SelectedItems[0].Tag as string
        : null;

    private void RenderList()
    {
        var selectedId = SelectedId;
        var summaries = manager.GetAccountSummaries();
        list.BeginUpdate();
        try
        {
            list.Items.Clear();
            foreach (var account in summaries)
            {
                var quota = !account.Enabled
                    ? "已禁用"
                    : account.QuotaKnown && account.Remaining.HasValue
                        ? $"{account.Remaining.Value}/{account.Allowed ?? 0}"
                        : "未知";
                var item = new ListViewItem(account.IsActive ? "● 当前" : "")
                {
                    Tag = account.Id,
                    ForeColor = account.Enabled ? SystemColors.ControlText : SystemColors.GrayText,
                };
                item.SubItems.Add(account.Enabled ? "启用" : "禁用");
                item.SubItems.Add(account.Email);
                item.SubItems.Add(quota);
                item.SubItems.Add(account.Domain.Length > 0 ? account.Domain : EmptyHint);
                item.SubItems.Add(account.Note.Length > 0 ? account.Note : EmptyHint);
                list.Items.Add(item);
            }

            if (selectedId != null)
            {
                var match = list.Items.Cast<ListViewItem>().FirstOrDefault(i => (string?)i.Tag == selectedId);
                if (match != null) match.Selected = true;
            }
            else if (list.Items.Count > 0)
            {
                list.Items[0].Selected = true;
            }
        }
        finally
        {
            list.EndUpdate();
        }

        var snapshot = manager.GetStateSnapshot();
        lblInfo.Text =
            "密码清单使用 Windows DPAPI 加密，仅当前电脑的当前 Windows 用户可解密，不会上传。\n" +
            $"自动切换按下列顺序尝试已启用的账号：共 {snapshot.TotalAccounts} 个，启用 {snapshot.EnabledAccounts} 个。";
        lblPath.Text = "清单文件：" + snapshot.AccountsPath;

        var hasWarning = snapshot.VaultLoadError != null;
        lblVaultWarning.Text = snapshot.VaultLoadError ?? "";
        btnRebuild.Visible = hasWarning;
        ((FlowLayoutPanel)lblVaultWarning.Parent!).Visible = hasWarning;
        UpdateButtonStates();
    }

    private void UpdateButtonStates()
    {
        var id = SelectedId;
        var hasSelection = id != null;
        var index = -1;
        if (hasSelection && list.SelectedItems.Count == 1)
            index = list.SelectedItems[0].Index;
        var summaries = manager.GetAccountSummaries();
        var selected = hasSelection ? summaries.FirstOrDefault(a => a.Id == id) : null;

        btnAdd.Enabled = !busy;
        btnEdit.Enabled = !busy && hasSelection;
        btnDelete.Enabled = !busy && hasSelection;
        btnMoveUp.Enabled = !busy && hasSelection && index > 0;
        btnMoveDown.Enabled = !busy && hasSelection && index >= 0 && index < list.Items.Count - 1;
        btnToggle.Enabled = !busy && selected != null;
        btnToggle.Text = selected is { Enabled: false } ? "启用" : "禁用";
        btnActivate.Enabled = !busy && selected != null;
        btnRefresh.Enabled = !busy;
        btnClose.Enabled = !busy;
        btnRebuild.Enabled = !busy;
    }

    private void SetStatus(string text, bool isError = false)
    {
        lblStatus.Text = text;
        lblStatus.ForeColor = isError ? Color.Firebrick : SystemColors.ControlText;
    }

    private void AddAccount()
    {
        if (busy) return;
        using var dlg = new AccountEditForm(null);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            manager.SaveAccount(null, dlg.Email, dlg.Password, dlg.Domain, dlg.Note, dlg.AccountEnabled);
            SetStatus($"已添加账号 {dlg.Email}。密码已加密保存。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        RenderList();
    }

    private void EditSelected()
    {
        if (busy) return;
        var id = SelectedId;
        if (id == null) return;
        var existing = manager.GetAccountForEdit(id);
        if (existing == null) { RenderList(); return; }
        using var dlg = new AccountEditForm(existing);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            manager.SaveAccount(id, dlg.Email, dlg.Password, dlg.Domain, dlg.Note, dlg.AccountEnabled);
            SetStatus($"已更新账号 {dlg.Email}。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        RenderList();
    }

    private void DeleteSelected()
    {
        if (busy) return;
        var id = SelectedId;
        if (id == null) return;
        var account = manager.GetAccountSummaries().FirstOrDefault(a => a.Id == id);
        if (account == null) return;
        var confirm = MessageBox.Show(
            this,
            $"确定从加密清单删除账号 {account.Email}？\n\n这不会删除已下载的文件，也不会自动退出当前登录会话。",
            "删除账号",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;
        try
        {
            if (manager.DeleteAccount(id)) SetStatus($"已删除账号 {account.Email}。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "删除失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        RenderList();
    }

    private void MoveSelected(int delta)
    {
        if (busy) return;
        var id = SelectedId;
        if (id == null) return;
        try
        {
            if (manager.MoveAccount(id, delta)) SetStatus("已调整账号顺序；自动切换将按新顺序尝试。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "调整失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        RenderList();
    }

    private void ToggleSelected()
    {
        if (busy) return;
        var id = SelectedId;
        if (id == null) return;
        var account = manager.GetAccountSummaries().FirstOrDefault(a => a.Id == id);
        if (account == null) return;
        try
        {
            if (manager.SetAccountEnabled(id, !account.Enabled))
                SetStatus(account.Enabled ? $"已禁用 {account.Email}。" : $"已启用 {account.Email}。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "修改失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        RenderList();
    }

    private async Task ActivateSelectedAsync()
    {
        if (busy) return;
        var id = SelectedId;
        if (id == null) return;
        var account = manager.GetAccountSummaries().FirstOrDefault(a => a.Id == id);
        if (account == null) return;

        busy = true;
        UpdateButtonStates();
        SetStatus($"正在使用 {account.Email} 登录…");
        try
        {
            var result = await manager.SetActiveAccountAndLoginAsync(id);
            SetStatus(result.Ok ? result.Message : "切换失败：" + result.Message, !result.Ok);
        }
        catch (Exception ex)
        {
            SetStatus("切换失败：" + ex.Message, true);
        }
        finally
        {
            busy = false;
            RenderList();
        }
    }

    private async Task RefreshProfilesAsync()
    {
        if (busy) return;
        busy = true;
        UpdateButtonStates();
        SetStatus("正在刷新当前登录账户的额度…");
        try
        {
            await manager.RefreshProfileAsync(waitIfBusy: true);
            var snap = manager.GetStateSnapshot();
            if (snap.Session == SessionState.LoggedIn && snap.Profile != null)
            {
                var remaining = snap.Profile.QuotaKnown && snap.Profile.DailyRemaining.HasValue
                    ? $"{snap.Profile.DailyRemaining.Value}/{snap.Profile.DailyAllowed ?? 0}"
                    : "未知";
                SetStatus($"已刷新：{snap.Profile.Email}，今日剩余下载 {remaining}。");
            }
            else if (snap.Session == SessionState.NotLoggedIn)
            {
                SetStatus("当前未登录；下载时会自动尝试已保存的启用账号。");
            }
            else
            {
                SetStatus(snap.Error ?? "刷新失败。", true);
            }
        }
        catch (Exception ex)
        {
            SetStatus("刷新失败：" + ex.Message, true);
        }
        finally
        {
            busy = false;
            RenderList();
        }
    }

    private void RebuildUnreadableVault()
    {
        if (busy) return;
        var confirm = MessageBox.Show(
            this,
            "旧清单无法解密或已损坏。继续会把旧文件重命名为 .unreadable-时间 备份（仍为加密数据），然后新建空清单。\n\n确定继续？",
            "重建账号清单",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;
        try
        {
            var backup = manager.ResetUnreadableVault();
            SetStatus(backup == null
                ? "已新建空账号清单。"
                : $"已备份旧文件到 {Path.GetFileName(backup)} 并新建空清单。");
        }
        catch (Exception ex)
        {
            SetStatus("重建失败：" + ex.Message, true);
        }
        RenderList();
    }

    private static Button NewButton(string text, Action onClick)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(6, 3, 6, 3),
            Margin = new Padding(2, 2, 2, 2),
        };
        b.Click += (s, e) => onClick();
        return b;
    }
}

/// <summary>Add/edit one saved account. The password box is masked by default.</summary>
public sealed class AccountEditForm : Form
{
    private readonly TextBox txtEmail;
    private readonly TextBox txtPassword;
    private readonly TextBox txtDomain;
    private readonly TextBox txtNote;
    private readonly CheckBox chkEnabled;
    private readonly CheckBox chkShowPassword;

    public string Email => txtEmail.Text.Trim();
    public string Password => txtPassword.Text;
    public string Domain => txtDomain.Text.Trim();
    public string Note => txtNote.Text.Trim();
    public bool AccountEnabled => chkEnabled.Checked;

    public AccountEditForm(SavedAccount? existing)
    {
        Text = existing == null ? "添加账号" : "编辑账号";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        txtEmail = new TextBox { Dock = DockStyle.Fill, Text = existing?.Email ?? "" };
        txtPassword = new TextBox
        {
            Dock = DockStyle.Fill,
            UseSystemPasswordChar = true,
            Text = existing?.Password ?? "",
        };
        txtDomain = new TextBox
        {
            Dock = DockStyle.Fill,
            Text = existing?.Domain ?? "",
            PlaceholderText = "可留空；留空时使用主窗口当前的登录域名",
        };
        txtNote = new TextBox { Dock = DockStyle.Fill, Text = existing?.Note ?? "" };
        chkEnabled = new CheckBox
        {
            Text = "启用此账号（允许自动切换和自动登录）",
            Checked = existing?.Enabled ?? true,
            AutoSize = true,
        };
        chkShowPassword = new CheckBox { Text = "显示密码", AutoSize = true, Margin = new Padding(8, 3, 0, 0) };
        chkShowPassword.CheckedChanged += (s, e) =>
            txtPassword.UseSystemPasswordChar = !chkShowPassword.Checked;

        var passwordPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0),
        };
        passwordPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        passwordPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        passwordPanel.Controls.Add(txtPassword, 0, 0);
        passwordPanel.Controls.Add(chkShowPassword, 1, 0);

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 7,
            Padding = new Padding(14),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 7; i++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        grid.Controls.Add(MakeLabel("邮箱:"), 0, 0);
        grid.Controls.Add(txtEmail, 1, 0);
        grid.Controls.Add(MakeLabel("密码:"), 0, 1);
        grid.Controls.Add(passwordPanel, 1, 1);
        grid.Controls.Add(MakeLabel("登录域名:"), 0, 2);
        grid.Controls.Add(txtDomain, 1, 2);
        grid.Controls.Add(MakeLabel("备注:"), 0, 3);
        grid.Controls.Add(txtNote, 1, 3);
        grid.Controls.Add(chkEnabled, 1, 4);

        var hint = new Label
        {
            Text = "密码使用 Windows DPAPI 加密后保存，仅当前电脑的当前 Windows 用户可解密。切换账号时会在本机调用 zlib 登录，不会将清单上传到网络。",
            AutoSize = true,
            MaximumSize = new Size(410, 0),
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(0, 8, 0, 0),
        };
        grid.Controls.Add(hint, 1, 5);

        var ok = new Button { Text = "保 存", AutoSize = true, Padding = new Padding(14, 4, 14, 4) };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, Padding = new Padding(14, 4, 14, 4) };
        ok.Click += (s, e) =>
        {
            if (Email.Length == 0)
            {
                MessageBox.Show(this, "请输入邮箱。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                txtEmail.Focus();
                return;
            }
            if (Password.Length == 0)
            {
                MessageBox.Show(this, "请输入密码。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                txtPassword.Focus();
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(14, 8, 14, 10),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);

        Controls.Add(grid);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;
        ClientSize = new Size(540, 390);
    }

    private static Label MakeLabel(string text) =>
        new()
        {
            Text = text,
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 2, 6, 2),
        };
}
