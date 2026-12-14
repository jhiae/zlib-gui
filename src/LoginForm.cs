using System;
using System.Drawing;
using System.Windows.Forms;

namespace ZlibGui;

/// <summary>Email / password / optional domain / optional cookie-file login dialog.</summary>
public class LoginForm : Form
{
    private readonly TextBox txtEmail;
    private readonly TextBox txtPassword;
    private readonly TextBox txtDomain;
    private readonly TextBox txtCookie;
    private readonly CheckBox chkRemember;

    public string Email => txtEmail.Text.Trim();
    public string Password => txtPassword.Text;
    public string Domain => txtDomain.Text.Trim();
    public string? CookieFile => string.IsNullOrWhiteSpace(txtCookie.Text) ? null : txtCookie.Text.Trim();
    public bool RememberAccount => chkRemember.Checked && string.IsNullOrWhiteSpace(CookieFile);

    public LoginForm(string suggestedDomain)
    {
        Text = "zlib 登录";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        txtEmail = new TextBox { Dock = DockStyle.Fill };
        txtPassword = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
        txtDomain = new TextBox { Dock = DockStyle.Fill, Text = suggestedDomain, PlaceholderText = "例如 https://zlib.bz（可留空，使用已保存域名）" };
        txtCookie = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "可选：Netscape 格式 cookie 文件路径（登录报 Authorization failed 时使用）" };
        chkRemember = new CheckBox
        {
            Text = "保存此账号（本机加密，额度不足时自动切换）",
            Checked = true,
            AutoSize = true,
            Margin = new Padding(0, 6, 0, 0),
        };
        bool rememberPreference = true;
        txtCookie.TextChanged += (s, e) =>
        {
            if (!string.IsNullOrWhiteSpace(txtCookie.Text))
            {
                if (chkRemember.Enabled)
                {
                    rememberPreference = chkRemember.Checked;
                    chkRemember.Checked = false;
                    chkRemember.Enabled = false;
                }
            }
            else if (!chkRemember.Enabled)
            {
                chkRemember.Enabled = true;
                chkRemember.Checked = rememberPreference;
            }
        };

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 6,
            Padding = new Padding(14),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (int i = 0; i < 6; i++)
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        grid.Controls.Add(MakeLabel("邮箱:"), 0, 0);
        grid.Controls.Add(txtEmail, 1, 0);
        grid.Controls.Add(new Label { AutoSize = false }, 2, 0);

        grid.Controls.Add(MakeLabel("密码:"), 0, 1);
        grid.Controls.Add(txtPassword, 1, 1);
        grid.Controls.Add(new Label { AutoSize = false }, 2, 1);

        grid.Controls.Add(MakeLabel("登录域名:"), 0, 2);
        grid.Controls.Add(txtDomain, 1, 2);
        grid.Controls.Add(new Label { AutoSize = false }, 2, 2);

        grid.Controls.Add(MakeLabel("Cookie 文件:"), 0, 3);
        grid.Controls.Add(txtCookie, 1, 3);
        var pickCookie = new Button { Text = "浏览…", AutoSize = true, Padding = new Padding(6, 2, 6, 2) };
        pickCookie.Click += (s, e) =>
        {
            using var dlg = new OpenFileDialog { Filter = "cookie 文件 (*.txt)|*.txt|所有文件|*.*", Title = "选择 Netscape 格式 cookie 文件" };
            if (dlg.ShowDialog() == DialogResult.OK) txtCookie.Text = dlg.FileName;
        };
        grid.Controls.Add(pickCookie, 2, 3);

        grid.Controls.Add(chkRemember, 1, 4);
        grid.SetColumnSpan(chkRemember, 2);

        var securityHint = new Label
        {
            Text = "密码清单使用 Windows DPAPI 加密，仅当前电脑的当前 Windows 用户可解密；不会上传，也不会显示在日志中。Cookie 登录无法保存密码。",
            AutoSize = false,
            Dock = DockStyle.Fill,
            ForeColor = SystemColors.GrayText,
            MaximumSize = new Size(400, 0),
            Margin = new Padding(0, 6, 0, 0),
        };
        grid.Controls.Add(securityHint, 1, 5);
        grid.SetColumnSpan(securityHint, 2);
        grid.RowStyles[5] = new RowStyle(SizeType.Absolute, 36);

        var ok = new Button { Text = "登 录", DialogResult = DialogResult.OK, AutoSize = true, Padding = new Padding(14, 4, 14, 4) };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, Padding = new Padding(14, 4, 14, 4) };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(14),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);

        // Fill first, then bottom-docked buttons so the buttons always reserve space.
        Controls.Add(grid);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;

        // size to content
        AcceptButton = ok;
        int w = 570;
        int h = 420;
        ClientSize = new Size(w, h);
    }

    private static Label MakeLabel(string text) =>
        new() { Text = text, AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 2, 6, 2) };
}
