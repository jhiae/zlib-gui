using System;
using System.Drawing;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace ZlibGui;

public class MainForm : Form
{
    private TextBox txtExe = null!;
    private TextBox txtDownloadDir = null!;
    private ComboBox cmbDomain = null!;
    private Label lblAuth = null!;

    private Label statusBar = null!;
    private ProgressBar statusProgress = null!;

    private TabControl tabs = null!;
    private ResultsPanel searchPanel = null!;
    private TextBox txtQuery = null!;
    private Button btnSearch = null!;
    private readonly Dictionary<string, CheckBox> extChecks = new();
    private ComboBox cmbLang = null!;
    private ComboBox cmbOrder = null!;
    private TextBox txtFromYear = null!;
    private TextBox txtToYear = null!;
    private bool searchBusy;

    private ResultsPanel favoritesPanel = null!;
    private Button btnFirstPage = null!, btnPrevPage = null!, btnNextPage = null!, btnLastPage = null!;
    private TextBox txtPage = null!;
    private Label lblTotalPages = null!;
    private int searchPage = 1;
    private int searchTotalPages;
    private string lastQuery = "";

    private readonly System.Windows.Forms.Timer authTimer = new() { Interval = 30000 };
    private bool authBusy;

    private readonly string SettingsPath = AppPaths.SettingsPath;

    private string DownloadDir = "";
    private string domainPending = "";
    private volatile string currentDomain = "";
    private AccountManager accounts = null!;

    public MainForm()
    {
        AppPaths.MigrateLegacy();
        LoadSettings();
        accounts = new AccountManager(() => currentDomain);
        accounts.StateChanged += OnAccountStateChanged;
        BuildUi();
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        authTimer.Tick += async (s, e) => await RefreshAuthAsync(skipDoctor: true);
        authTimer.Start();
        Shown += async (s, e) => await RefreshAuthAsync();
        FormClosing += (s, e) => { authTimer.Stop(); try { SaveSettings(); } catch { } };
    }

    // ---------------- settings ----------------

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath)).RootElement;
                if (doc.TryGetProperty("exe", out var e)) Cli.Exe = e.GetString();
                if (doc.TryGetProperty("downloadDir", out var d)) DownloadDir = d.GetString() ?? "";
                if (doc.TryGetProperty("domain", out var dom)) domainPending = dom.GetString() ?? "";
            }
        }
        catch { }
        var localExe = Path.Combine(AppContext.BaseDirectory, "zlib.exe");
        if (File.Exists(localExe)) Cli.Exe = localExe;
        else if (string.IsNullOrWhiteSpace(Cli.Exe) || !File.Exists(Cli.Exe)) Cli.Exe = FindZlibExe();
        Cli.WorkDir = Path.GetTempPath();
        if (string.IsNullOrWhiteSpace(DownloadDir))
            DownloadDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "zlib-downloads");
        currentDomain = domainPending;
    }

    private static string FindZlibExe()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "zlib.exe");
        if (File.Exists(local)) return local;
        return "zlib";
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new
            {
                exe = Cli.Exe,
                downloadDir = DownloadDir,
                domain = cmbDomain?.Text ?? "",
            }));
        }
        catch { }
    }

    // ---------------- ui ----------------

    private void BuildUi()
    {
        Text = "Z-Library 图书搜索与下载";
        Size = new Size(1120, 780);
        MinimumSize = new Size(960, 640);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9.5f);

        BuildTabs();

        // Docking order: add the Fill control first, then Bottom, then Top.
        Controls.Add(tabs);
        Controls.Add(BuildStatusBar());
        Controls.Add(BuildSettingsPanel());
    }

    private Control BuildSettingsPanel()
    {
        var panel = new Panel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 8, 10, 6) };
        var table = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Top };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(BuildExeRow(), 0, 0);
        table.Controls.Add(BuildDirRow(), 0, 1);
        table.Controls.Add(BuildLoginRow(), 0, 2);
        lblAuth = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            Height = 26,
            AutoEllipsis = true,
            Margin = new Padding(94, 4, 8, 0),
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = Color.Firebrick,
            Text = "登录状态：正在检查…",
        };
        table.Controls.Add(lblAuth, 0, 3);
        panel.Controls.Add(table);
        return panel;
    }

    private static TableLayoutPanel Row(int cols, params ColumnStyle[] styles)
    {
        var r = new TableLayoutPanel { AutoSize = true, ColumnCount = cols, Margin = new Padding(0, 0, 0, 6) };
        foreach (var s in styles) r.ColumnStyles.Add(s);
        return r;
    }

    private Control BuildExeRow()
    {
        var row = Row(3, new ColumnStyle(SizeType.Absolute, 96), new ColumnStyle(SizeType.Absolute, 620), new ColumnStyle(SizeType.AutoSize));
        txtExe = new TextBox { Dock = DockStyle.Fill, Text = Cli.Exe ?? "" };
        row.Controls.Add(MakeLabel("zlib.exe"), 0, 0);
        row.Controls.Add(txtExe, 1, 0);
        row.Controls.Add(NewButton("浏览…", BrowseExe), 2, 0);
        return row;
    }

    private Control BuildDirRow()
    {
        var row = Row(4, new ColumnStyle(SizeType.Absolute, 96), new ColumnStyle(SizeType.Absolute, 360), new ColumnStyle(SizeType.AutoSize), new ColumnStyle(SizeType.AutoSize));
        txtDownloadDir = new TextBox { Dock = DockStyle.Fill, Text = DownloadDir };
        row.Controls.Add(MakeLabel("下载目录"), 0, 0);
        row.Controls.Add(txtDownloadDir, 1, 0);
        row.Controls.Add(NewButton("浏览…", BrowseDownloadDir), 2, 0);
        row.Controls.Add(NewButton("打开", OpenDownloadDir), 3, 0);
        return row;
    }

    private Control BuildLoginRow()
    {
        var row = Row(6,
            new ColumnStyle(SizeType.Absolute, 96),
            new ColumnStyle(SizeType.Absolute, 250),
            new ColumnStyle(SizeType.AutoSize),
            new ColumnStyle(SizeType.AutoSize),
            new ColumnStyle(SizeType.AutoSize),
            new ColumnStyle(SizeType.AutoSize));
        cmbDomain = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown, Text = domainPending };
        currentDomain = cmbDomain.Text.Trim();
        cmbDomain.TextChanged += (s, e) => currentDomain = cmbDomain.Text.Trim();
        row.Controls.Add(MakeLabel("登录域名"), 0, 0);
        row.Controls.Add(cmbDomain, 1, 0);
        row.Controls.Add(NewButton("检测域名", () => _ = RunDoctorAsync()), 2, 0);
        row.Controls.Add(NewButton("登录", () => _ = RunLoginAsync()), 3, 0);
        row.Controls.Add(NewButton("退出登录", () => _ = RunLogoutAsync()), 4, 0);
        row.Controls.Add(NewButton("账户管理…", OpenAccountsManager), 5, 0);
        return row;
    }

    private static Button NewButton(string text, Action onClick)
    {
        var b = new Button { Text = text, AutoSize = true, Padding = new Padding(8, 2, 8, 2), Margin = new Padding(4, 0, 4, 0) };
        b.Click += (s, e) => onClick();
        return b;
    }

    private static Label MakeLabel(string text) =>
        new() { Text = text, AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };

    private void BrowseExe()
    {
        using var dlg = new OpenFileDialog { Filter = "zlib.exe|zlib.exe", Title = "选择 zlib.exe", FileName = Cli.Exe };
        if (dlg.ShowDialog() == DialogResult.OK)
        {
            Cli.Exe = dlg.FileName;
            txtExe.Text = dlg.FileName;
            SaveSettings();
            _ = RefreshAuthAsync();
        }
    }

    private void BrowseDownloadDir()
    {
        using var dlg = new FolderBrowserDialog { Description = "选择下载目录", SelectedPath = DownloadDir };
        if (dlg.ShowDialog() == DialogResult.OK)
        {
            DownloadDir = dlg.SelectedPath;
            txtDownloadDir.Text = DownloadDir;
            if (searchPanel != null)
            {
                searchPanel.SetDownloadDir(DownloadDir);
                if (favoritesPanel != null) favoritesPanel.SetDownloadDir(DownloadDir);
            }
            SaveSettings();
        }
    }

    private void OpenDownloadDir()
    {
        if (Directory.Exists(DownloadDir))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = DownloadDir, UseShellExecute = true });
            return;
        }
        try { Directory.CreateDirectory(DownloadDir); } catch { }
    }

    private async Task RunLogoutAsync()
    {
        var result = await accounts.LogoutAsync();
        RenderAuthState();
        SetStatus(result.Message, !result.Ok);
    }

    private void OpenAccountsManager()
    {
        using var dlg = new AccountsForm(accounts);
        dlg.ShowDialog(this);
        RenderAuthState();
    }

    // ---------------- tabs ----------------

    private void BuildTabs()
    {
        tabs = new TabControl { Dock = DockStyle.Fill };
        searchPanel = new ResultsPanel { DownloadDir = DownloadDir };
        tabs.TabPages.Add(BuildSearchTab());
        favoritesPanel = new ResultsPanel { DownloadDir = DownloadDir, Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildFavoritesTab());

        WirePanel(searchPanel);
        WirePanel(favoritesPanel);

        searchPanel.FavoriteToggled += OnFavoriteToggled;
        favoritesPanel.FavoriteToggled += OnFavoriteToggled;
        RefreshFavoritesPanel();
    }

    private void WirePanel(ResultsPanel p)
    {
        p.SetDownloadDir(DownloadDir);
        p.DownloadProgress += OnDownloadProgress;
        p.DownloadFinished += OnDownloadFinished;
        p.DownloadHandler = (book, dir, progress) => accounts.DownloadBookAsync(book, dir, progress);
    }

    private TabPage BuildFavoritesTab()
    {
        var page = new TabPage("收藏");
        var header = new Panel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 6, 8, 2) };
        header.Controls.Add(new Label
        {
            Text = "本页是本地收藏夹：在“搜索”页右键任意书籍选“加入收藏夹”，勾选后点下方“下载已勾选”；右键可移除。",
            AutoSize = true,
            Margin = new Padding(0, 4, 0, 0),
        });
        page.Controls.Add(favoritesPanel);
        page.Controls.Add(header);
        return page;
    }

    private void RefreshFavoritesPanel()
    {
        if (favoritesPanel != null) favoritesPanel.ShowBooks(FavoritesStore.All);
    }

    private void OnFavoriteToggled(Book book, bool added) => RefreshFavoritesPanel();

    private TabPage BuildSearchTab()
    {
        var page = new TabPage("搜索");

        var results = searchPanel;
        results.Dock = DockStyle.Fill;

        var topBlock = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(8, 8, 8, 4),
        };
        topBlock.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        topBlock.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        topBlock.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        topBlock.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var qTable = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        qTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 780));
        qTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        txtQuery = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "输入书名、作者或 ISBN，例如：于景华  或  dune" };
        btnSearch = new Button { Text = "搜索", AutoSize = true, Padding = new Padding(16, 2, 16, 2) };
        btnSearch.Click += (s, e) => _ = DoSearchAsync();
        txtQuery.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; _ = DoSearchAsync(); } };
        qTable.Controls.Add(txtQuery, 0, 0);
        qTable.Controls.Add(btnSearch, 1, 0);

        var filters = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Padding = new Padding(0, 4, 0, 0) };
        filters.Controls.Add(FLabel("格式:"));
        foreach (var ext in new[] { "epub", "pdf", "mobi", "azw3" })
        {
            var cb = new CheckBox { Text = ext, AutoSize = true, Margin = new Padding(0, 4, 8, 0) };
            extChecks[ext] = cb;
            filters.Controls.Add(cb);
        }
        filters.Controls.Add(FLabel("语言:"));
        cmbLang = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100, Margin = new Padding(0, 2, 8, 0) };
        cmbLang.Items.AddRange(new object[] { "不限", "Chinese", "English" });
        cmbLang.SelectedIndex = 0;
        filters.Controls.Add(cmbLang);
        filters.Controls.Add(FLabel("年份:"));
        txtFromYear = new TextBox { Width = 50, Margin = new Padding(0, 2, 2, 0) };
        txtToYear = new TextBox { Width = 50, Margin = new Padding(2, 2, 8, 0) };
        filters.Controls.Add(txtFromYear);
        filters.Controls.Add(new Label { Text = "—", AutoSize = true, Margin = new Padding(0, 4, 2, 0) });
        filters.Controls.Add(txtToYear);
        filters.Controls.Add(FLabel("排序:"));
        cmbOrder = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100, Margin = new Padding(0, 2, 0, 0) };
        cmbOrder.Items.AddRange(new object[] { "bestmatch", "popular", "date", "year", "filesize", "title" });
        cmbOrder.SelectedIndex = 0;
        filters.Controls.Add(cmbOrder);

        var nav = new FlowLayoutPanel { AutoSize = true, Padding = new Padding(0, 4, 0, 0) };
        nav.Controls.Add(FLabel("页码:"));
        btnFirstPage = NewButton("首页", () => _ = GoToPageAsync(1));
        btnPrevPage = NewButton("上一页", () => _ = GoToPageAsync(searchPage - 1));
        btnNextPage = NewButton("下一页", () => _ = GoToPageAsync(searchPage + 1));
        btnLastPage = NewButton("末页", () => _ = GoToPageAsync(int.MaxValue));
        nav.Controls.Add(btnFirstPage);
        nav.Controls.Add(btnPrevPage);
        nav.Controls.Add(btnNextPage);
        nav.Controls.Add(btnLastPage);
        nav.Controls.Add(FLabel("跳至:"));
        txtPage = new TextBox { Width = 48, Margin = new Padding(0, 4, 6, 0) };
        txtPage.KeyDown += (s, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            if (int.TryParse(txtPage.Text.Trim(), out var p)) _ = GoToPageAsync(p);
            else SetStatus("请输入正确的页码。", true);
        };
        nav.Controls.Add(txtPage);
        lblTotalPages = new Label { AutoSize = true, Margin = new Padding(8, 6, 0, 0) };
        nav.Controls.Add(lblTotalPages);

        topBlock.Controls.Add(qTable, 0, 0);
        topBlock.Controls.Add(filters, 0, 1);
        topBlock.Controls.Add(nav, 0, 2);
        UpdateSearchNav();

        page.Controls.Add(results);
        page.Controls.Add(topBlock);
        return page;
    }

    private static Label FLabel(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(8, 4, 4, 0) };

    private async Task DoSearchAsync()
    {
        if (searchBusy) return;
        var q = txtQuery.Text.Trim();
        if (q.Length == 0) { SetStatus("请输入检索词。", true); return; }
        if (q != lastQuery) { searchPage = 1; lastQuery = q; }

        var sb = new StringBuilder($"search {Cli.QuoteArg(q)} --json --count 30 --page {searchPage}");
        foreach (var (ext, cb) in extChecks) if (cb.Checked) sb.Append($" --ext {ext}");
        var lang = cmbLang.SelectedItem?.ToString();
        if (lang is not (null or "不限")) sb.Append($" --language {lang}");
        if (int.TryParse(txtFromYear.Text, out var fy)) sb.Append($" --from-year {fy}");
        if (int.TryParse(txtToYear.Text, out var ty)) sb.Append($" --to-year {ty}");
        sb.Append($" --order {cmbOrder.SelectedItem}");

        searchBusy = true;
        btnSearch.Enabled = false;
        string? msg = null;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            SetStatus($"正在搜索 “{q}”（第 {attempt} 次）…");
            var (r, ex) = await Cli.RunSafelyAsync(sb.ToString(), TimeSpan.FromSeconds(90));
            if (ex != null)
            {
                msg = ex is TimeoutException ? "请求超时（90 秒无响应）。" : ex.Message;
            }
            else if (r.ExitCode == 3)
            {
                SetStatus("需要登录：请先点“登录”。", true);
                searchBusy = false; btnSearch.Enabled = true;
                return;
            }
            else if (r.ExitCode != 0)
            {
                msg = FirstLine(r.Stderr) ?? $"退出码 {r.ExitCode}";
            }
            else
            {
                var books = Cli.ParseBooks(r.Stdout, out var pg, out var tp);
                searchPanel.ShowBooks(books);
                searchPage = pg > 0 ? pg : searchPage;
                searchTotalPages = Math.Max(tp, 0);
                UpdateSearchNav();
                SetStatus($"“{q}”：{books.Count} 本{(tp > 1 ? $"（第 {pg}/{tp} 页，可用上方页码按钮翻页）" : "")}。勾选后可下载。");
                msg = null;
                break;
            }
            if (attempt < 2) await Task.Delay(1500);
        }
        searchBusy = false;
        btnSearch.Enabled = true;
        if (msg != null)
            SetStatus($"搜索失败：{msg}。网络偶发受限属正常，请重试；仍失败可先点“检测域名”。", true);
    }

    private async Task GoToPageAsync(int target)
    {
        if (searchBusy) return;
        if (string.IsNullOrWhiteSpace(lastQuery)) { SetStatus("请先搜索，再翻页。", true); return; }
        if (target < 1) target = 1;
        if (searchTotalPages > 0 && target > searchTotalPages) target = searchTotalPages;
        txtPage.Text = target.ToString();
        if (target == searchPage) return;
        searchPage = target;
        await DoSearchAsync();
    }

    private void UpdateSearchNav()
    {
        if (btnFirstPage == null) return;
        btnFirstPage.Enabled = searchPage > 1;
        btnPrevPage.Enabled = searchPage > 1;
        btnNextPage.Enabled = searchTotalPages > 0 && searchPage < searchTotalPages;
        btnLastPage.Enabled = searchTotalPages > 0 && searchPage < searchTotalPages;
        lblTotalPages.Text = searchTotalPages > 0 ? $"共 {searchTotalPages} 页（当前第 {searchPage} 页）" : "共 ? 页";
        txtPage.Text = searchPage.ToString();
    }

    // ---------------- auth / doctor ----------------

    private async Task RefreshAuthAsync(bool skipDoctor = false)
    {
        if (authBusy) return;
        authBusy = true;
        try
        {
            await accounts.RefreshProfileAsync(waitIfBusy: !skipDoctor);
            var snap = accounts.GetStateSnapshot();
            RenderAuthState(snap);
            if (snap.Session == SessionState.NotLoggedIn && !skipDoctor) _ = RunDoctorAsync();
        }
        finally { authBusy = false; }
    }

    private void OnAccountStateChanged()
    {
        if (IsDisposed || Disposing) return;
        try
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(RenderAuthState));
            }
            else
            {
                RenderAuthState();
            }
        }
        catch { }
    }

    private void RenderAuthState() => RenderAuthState(accounts.GetStateSnapshot());

    private void RenderAuthState(AccountStateSnapshot snap)
    {
        if (lblAuth == null || lblAuth.IsDisposed) return;
        var savedText = snap.TotalAccounts > 0
            ? $"  ｜  账号清单 {snap.EnabledAccounts}/{snap.TotalAccounts} 启用"
            : "";
        switch (snap.Session)
        {
            case SessionState.LoggedIn when snap.Profile != null:
            {
                var profile = snap.Profile;
                var remaining = profile.QuotaKnown && profile.DailyRemaining.HasValue
                    ? profile.DailyRemaining.Value.ToString()
                    : "未知";
                var allowed = profile.DailyAllowed.HasValue ? "/" + profile.DailyAllowed.Value : "";
                var stale = string.IsNullOrWhiteSpace(snap.Error) ? "" : "（额度刷新暂失败）";
                lblAuth.Text = $"登录状态：已登录 {profile.Name}（{profile.Email}）  今日剩余下载 {remaining}{allowed}{savedText}{stale}";
                lblAuth.ForeColor = Color.ForestGreen;
                break;
            }
            case SessionState.NotLoggedIn:
                lblAuth.Text = snap.EnabledAccounts > 0
                    ? $"登录状态：未登录 — 下载时会自动尝试 {snap.EnabledAccounts} 个已启用保存账号{savedText}"
                    : "登录状态：未登录 — 请选择域名并点“登录”";
                lblAuth.ForeColor = Color.Firebrick;
                break;
            case SessionState.Error:
                lblAuth.Text = "登录状态：" + (snap.Error ?? "检查失败");
                lblAuth.ForeColor = Color.Firebrick;
                break;
            default:
                lblAuth.Text = "登录状态：正在检查…";
                lblAuth.ForeColor = Color.Firebrick;
                break;
        }
        if (snap.VaultLoadError != null)
        {
            lblAuth.Text += "  ｜  账号清单无法读取";
        }
    }

    private async Task RunDoctorAsync()
    {
        SetStatus("正在检测可用域名…");
        var (r, ex) = await Cli.RunSafelyAsync("doctor --json", TimeSpan.FromSeconds(60));
        if (ex != null) { SetStatus($"域名检测失败：{ex.Message}", true); return; }
        if (string.IsNullOrWhiteSpace(r.Stdout))
        {
            SetStatus("没有检测到可用域名（可能被网络限制）。请检查网络，或在“登录域名”里手填可用地址。", true);
            return;
        }
        try
        {
            // doctor --json prints an array; each item is a domain string or an object with a "domain" field.
            var domains = JsonDocument.Parse(r.Stdout).RootElement.EnumerateArray()
                .Select(e =>
                    e.ValueKind == JsonValueKind.String ? e.GetString()
                    : (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("domain", out var d) ? d.GetString() : null))
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d!.Trim())
                .Distinct()
                .ToList();
            cmbDomain.Items.Clear();
            foreach (var d in domains) cmbDomain.Items.Add(d);
            if (domains.Count > 0)
            {
                cmbDomain.Text = domains[0];
                domainPending = domains[0];
                currentDomain = domains[0];
            }
            SetStatus(domains.Count > 0 ? $"检测到 {domains.Count} 个可用域名，已填入“登录域名”。" : "未检测到可用域名。", domains.Count == 0);
        }
        catch
        {
            SetStatus("域名检测结果解析失败。", true);
        }
    }

    private async Task RunLoginAsync()
    {
        using var dlg = new LoginForm(cmbDomain.Text.Trim());
        if (dlg.ShowDialog() != DialogResult.OK) return;

        SetStatus("正在登录…");
        LoginResult result;
        if (!string.IsNullOrWhiteSpace(dlg.CookieFile))
        {
            result = await accounts.LoginWithCookiesAsync(dlg.CookieFile!, dlg.Domain);
        }
        else
        {
            result = await accounts.LoginWithPasswordAsync(dlg.Email, dlg.Password, dlg.Domain, dlg.RememberAccount);
        }
        if (result.Ok)
        {
            if (!string.IsNullOrWhiteSpace(dlg.Domain))
            {
                domainPending = dlg.Domain;
                cmbDomain.Text = dlg.Domain;
                currentDomain = dlg.Domain;
            }
            RenderAuthState();
            SetStatus(result.Message);
        }
        else
        {
            var msg = result.Message;
            if (msg.Contains("Authorization failed", StringComparison.OrdinalIgnoreCase))
                msg += "。可尝试在登录对话框导入浏览器 cookie，或更换域名";
            SetStatus($"登录失败：{msg}", true);
        }
    }

    // ---------------- status / progress ----------------

    private Control BuildStatusBar()
    {
        var bar = new Panel { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(8, 4, 8, 4) };
        statusBar = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "就绪。",
        };
        statusProgress = new ProgressBar
        {
            Dock = DockStyle.Right,
            Width = 200,
            Height = 18,
            Maximum = 100,
            Visible = false,
        };
        bar.Controls.Add(statusBar);
        bar.Controls.Add(statusProgress);
        return bar;
    }

    private void SetStatus(string msg, bool isError = false)
    {
        statusBar.Text = msg;
        statusBar.ForeColor = isError ? Color.Firebrick : SystemColors.ControlText;
    }

    private void OnDownloadProgress(string what, int percent, string detail)
    {
        if (InvokeRequired) { BeginInvoke(new Action<string, int, string>(OnDownloadProgress), what, percent, detail); return; }
        statusProgress.Visible = true;
        statusProgress.Value = percent > 0 ? percent : 0;
        statusBar.Text = percent > 0 ? $"下载 “{what}” {percent}% — {detail}" : $"下载 “{what}” — {detail}";
    }

    private void OnDownloadFinished(string summary, bool anyFailed)
    {
        if (InvokeRequired) { BeginInvoke(new Action<string, bool>(OnDownloadFinished), summary, anyFailed); return; }
        statusProgress.Visible = false;
        SetStatus(summary, anyFailed);
        _ = RefreshAuthAsync();
    }

    private static string? FirstLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        int i = s.IndexOf('\n');
        return i > 0 ? s[..i].Trim() : s;
    }

}
