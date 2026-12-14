using System.Text.RegularExpressions;

namespace ZlibGui;

/// <summary>Shows a book list with check boxes plus a "download checked" button.</summary>
public class ResultsPanel : UserControl
{
    private readonly ListView list;
    private readonly Button btnDownload;
    private readonly Label lblSummary;

    /// <summary>Raised as (what, percent 0-100 or -1, detail) during a download.</summary>
    public event Action<string, int, string>? DownloadProgress;
    /// <summary>Raised on finish as (summaryText, anyFailed).</summary>
    public event Action<string, bool>? DownloadFinished;
    /// <summary>Raised as (book, added) when a right-click favorite toggle happens.</summary>
    public event Action<Book, bool>? FavoriteToggled;

    /// <summary>Optional account-aware download handler: (book, directory, progress) → result.</summary>
    public Func<Book, string, Action<int, string>, Task<BookDownloadResult>>? DownloadHandler { get; set; }

    private List<Book> books = new();
    private string downloadDir = "";
    private bool busy;

    public string DownloadDir { get => downloadDir; set => downloadDir = value; }
    public void SetDownloadDir(string dir) => downloadDir = dir;

    public ResultsPanel()
    {
        list = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            CheckBoxes = true,
            HideSelection = false,
            MultiSelect = true,
            Dock = DockStyle.Fill,
        };
        list.Columns.Add("书名", 400);
        list.Columns.Add("作者", 180);
        list.Columns.Add("格式", 48, HorizontalAlignment.Center);
        list.Columns.Add("大小", 80, HorizontalAlignment.Right);
        list.Columns.Add("年份", 56, HorizontalAlignment.Center);
        list.Columns.Add("出版", 140);
        list.Columns.Add("质量", 44, HorizontalAlignment.Center);

        var favMenu = new ContextMenuStrip();
        var menuAdd = new ToolStripMenuItem("加入收藏夹");
        var menuRemove = new ToolStripMenuItem("从收藏夹移除");
        menuAdd.Click += (s, e) =>
        {
            var b = (s as ToolStripMenuItem)?.Tag as Book;
            if (b == null) return;
            if (FavoritesStore.Contains(b.Id)) { lblSummary.Text = "这本书已经在收藏夹里了。"; return; }
            FavoritesStore.Add(b);
            FavoriteToggled?.Invoke(b, true);
            lblSummary.Text = $"已收藏“{b.Name}”，可在“收藏”页勾选下载。";
        };
        menuRemove.Click += (s, e) =>
        {
            var b = (s as ToolStripMenuItem)?.Tag as Book;
            if (b == null) return;
            if (!FavoritesStore.Remove(b.Id)) return;
            FavoriteToggled?.Invoke(b, false);
            lblSummary.Text = $"已从收藏夹移除“{b.Name}”。";
        };
        favMenu.Items.Add(menuAdd);
        favMenu.Items.Add(menuRemove);
        list.MouseDown += (s, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var item = list.GetItemAt(e.X, e.Y);
            list.SelectedItems.Clear();
            if (item != null) item.Selected = true;
        };
        favMenu.Opening += (s, e) =>
        {
            var target = list.SelectedItems.Count == 1 ? list.SelectedItems[0].Tag as Book : null;
            menuAdd.Tag = target;
            menuRemove.Tag = target;
            menuAdd.Enabled = target != null && !FavoritesStore.Contains(target.Id);
            menuRemove.Enabled = target != null && FavoritesStore.Contains(target.Id);
            if (target == null) e.Cancel = true;
        };
        list.ContextMenuStrip = favMenu;

        list.SelectedIndexChanged += (s, e) =>
        {
            if (list.SelectedItems.Count == 1 && list.SelectedItems[0] is { } item)
                lblSummary.Text = item.SubItems[0].Text;
        };

        btnDownload = new Button
        {
            Text = "下载已勾选",
            AutoSize = true,
            Padding = new Padding(12, 6, 12, 6),
        };
        btnDownload.Click += async (s, e) => await DownloadCheckedAsync();

        lblSummary = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            Padding = new Padding(8, 4, 8, 4),
            TextAlign = ContentAlignment.MiddleLeft,
        };

        // footer: summary (fill) + download button (right)
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            ColumnCount = 2,
            RowCount = 1,
            Height = 44,
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(lblSummary, 0, 0);
        footer.Controls.Add(btnDownload, 1, 0);

        // root: list (fills) + footer (auto-height bottom row)
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
        };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(list, 0, 0);
        root.Controls.Add(footer, 0, 1);

        Controls.Add(root);
    }

    public void ShowBooks(IEnumerable<Book> items)
    {
        books = items.ToList();
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var b in books)
        {
            var item = new ListViewItem(b.Name) { Tag = b };
            item.SubItems.Add(b.AuthorLine);
            item.SubItems.Add(b.Extension);
            item.SubItems.Add(b.Size);
            item.SubItems.Add(b.Year);
            item.SubItems.Add(b.Publisher);
            item.SubItems.Add(b.Quality);
            list.Items.Add(item);
        }
        list.EndUpdate();
        lblSummary.Text = books.Count == 0
            ? "没有结果。"
            : $"共 {books.Count} 本。勾选后点“下载已勾选”。";
    }

    private async Task DownloadCheckedAsync()
    {
        if (busy) return;
        var selected = list.Items.Cast<ListViewItem>()
            .Where(i => i.Checked && i.Tag is Book)
            .Select(i => (Book)i.Tag!)
            .ToList();
        if (selected.Count == 0)
        {
            lblSummary.Text = "请先勾选要下载的书。";
            return;
        }
        if (string.IsNullOrWhiteSpace(downloadDir))
        {
            lblSummary.Text = "未设置下载目录。请在顶部设置。";
            return;
        }
        try { Directory.CreateDirectory(downloadDir); }
        catch (Exception e) { lblSummary.Text = $"无法创建下载目录：{e.Message}"; return; }

        busy = true;
        int done = 0, failed = 0;
        var lastErr = "";
        foreach (var b in selected)
        {
            lblSummary.Text = $"正在下载（{done + failed + 1}/{selected.Count}）：{b.Name}";
            var (ok, detail) = await DownloadOneAsync(b);
            if (ok) done++;
            else { failed++; lastErr = detail; }
            if (ok)
                DownloadProgress?.Invoke(b.Name, 100, $"已完成 {done + failed}/{selected.Count} 本");
            else
                DownloadProgress?.Invoke(b.Name, -1, detail);
        }

        var summary = $"下载完成：成功 {done}，失败 {failed}。保存位置：{downloadDir}";
        if (failed > 0) summary += $"。最后错误：{lastErr}";
        lblSummary.Text = summary;
        busy = false;
        DownloadFinished?.Invoke(summary, failed > 0);
    }

    // zlib progress lines look like "10% (0.4 MB / 3.7 MB)"
    private static readonly Regex Pct = new(@"\s*(\d+)%", RegexOptions.Compiled);

    private async Task<(bool ok, string detail)> DownloadOneAsync(Book b)
    {
        if (DownloadHandler != null)
        {
            try
            {
                var result = await DownloadHandler(b, downloadDir, (percent, detail) =>
                {
                    DownloadProgress?.Invoke(b.Name, percent, detail);
                });
                return (result.Ok, result.Detail);
            }
            catch (Exception error)
            {
                return (false, "下载失败：" + error.Message);
            }
        }

        var timeout = TimeSpan.FromMinutes(15);
        var args = $"download {Cli.QuoteArg(b.Id)} --json --dir {Cli.QuoteArg(downloadDir)}";
        string lastLine = "";
        var (r, ex) = await Cli.RunDownloadTimeoutAsync(args, line =>
        {
            lastLine = line;
            var m = Pct.Match(line);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var pct))
                DownloadProgress?.Invoke(b.Name, pct, line.Trim());
        }, timeout);
        if (ex is TimeoutException) return (false, "下载超时（15 分钟无响应）。");

        if (ex != null) return (false, ex.Message);
        switch (r!.ExitCode)
        {
            case 0:
                var (path, _, _) = Cli.ParseDownload(r.Stdout);
                return (true, path ?? b.Name);
            case 3:  return (false, "未登录或登录已过期，请重新登录。");
            case 4:  return (false, "网络/镜像问题，请检查连接（点“检测域名”）。");
            case 5:  return (false, "书籍已保存，但投递失败。");
            case 130: return (false, "已取消。");
            default:
                return (false, lastLine.Trim() == "" ? $"退出码 {r.ExitCode}" : lastLine.Trim());
        }
    }
}
