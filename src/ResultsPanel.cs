using System.Text.RegularExpressions;

namespace ZlibGui;

/// <summary>Shows a book list with check boxes plus a "download checked" button.</summary>
public class ResultsPanel : UserControl
{
    private readonly ListView list;
    private readonly Button btnDownload;
    private readonly Label lblSummary;
    private readonly TextBox txtTitles;
    private readonly TextBox txtTranslation;
    private readonly Button btnCopy;
    private CancellationTokenSource? translateCts;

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
            UpdateTitleBoxes();
        };

        btnDownload = new Button
        {
            Text = "下载已勾选",
            AutoSize = true,
            Padding = new Padding(12, 6, 12, 6),
            Anchor = AnchorStyles.Right,
            Margin = new Padding(6, 0, 4, 0),
        };
        btnDownload.Click += async (s, e) => await DownloadCheckedAsync();

        lblSummary = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            Padding = new Padding(8, 4, 8, 4),
            TextAlign = ContentAlignment.MiddleLeft,
        };

        // First box: titles of the clicked/selected books (read-only, copyable).
        txtTitles = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            Dock = DockStyle.Fill,
            BackColor = SystemColors.Window,
            ForeColor = SystemColors.WindowText,
        };
        // Second box: Chinese translation of those titles (Chinese stays as-is).
        txtTranslation = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            Dock = DockStyle.Fill,
            BackColor = SystemColors.Window,
            ForeColor = SystemColors.WindowText,
        };

        btnCopy = new Button
        {
            Text = "复制",
            AutoSize = true,
            Padding = new Padding(4, 0, 4, 0),
            Margin = new Padding(4, 0, 0, 2),
            TabStop = true,
        };
        btnCopy.Click += (s, e) => CopySelectedTitles();

        var titleCell = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            Margin = new Padding(2, 0, 6, 2),
        };
        titleCell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        titleCell.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        titleCell.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        titleCell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        titleCell.Controls.Add(new Label
        {
            Text = "点击选中的书名（可复制）",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0),
            ForeColor = Color.DimGray,
        }, 0, 0);
        titleCell.Controls.Add(btnCopy, 1, 0);
        titleCell.Controls.Add(txtTitles, 0, 1);
        titleCell.SetColumnSpan(txtTitles, 2);

        var transCell = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(2, 0, 6, 2),
        };
        transCell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        transCell.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        transCell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        transCell.Controls.Add(new Label
        {
            Text = "中文翻译（中文保持不变）",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0),
            ForeColor = Color.DimGray,
        }, 0, 0);
        transCell.Controls.Add(txtTranslation, 0, 1);

        // footer: title box + translation box + download button (right),
        // with the status summary underneath.
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            ColumnCount = 3,
            RowCount = 2,
            Height = 132,
            Padding = new Padding(4, 4, 4, 2),
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
        footer.Controls.Add(titleCell, 0, 0);
        footer.Controls.Add(transCell, 1, 0);
        footer.Controls.Add(btnDownload, 2, 0);
        footer.Controls.Add(lblSummary, 0, 1);
        footer.SetColumnSpan(lblSummary, 3);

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
        ResetTitleBoxes();
        lblSummary.Text = books.Count == 0
            ? "没有结果。"
            : $"共 {books.Count} 本。勾选后点“下载已勾选”。";
    }

    // ---------------- selected titles / translation ----------------

    private void CopySelectedTitles()
    {
        if (string.IsNullOrEmpty(txtTitles.Text))
        {
            lblSummary.Text = "请先在列表中点击选择书名。";
            return;
        }
        try
        {
            Clipboard.SetText(txtTitles.Text);
            lblSummary.Text = "书名已复制到剪贴板，可直接粘贴查询。";
        }
        catch (Exception ex)
        {
            lblSummary.Text = "复制失败：" + ex.Message;
        }
    }

    private void CancelTranslation()
    {
        var cts = translateCts;
        translateCts = null;
        try { cts?.Cancel(); } catch { }
    }

    private void ResetTitleBoxes()
    {
        CancelTranslation();
        txtTitles.Text = "";
        txtTranslation.Text = "";
    }

    private void UpdateTitleBoxes()
    {
        CancelTranslation();

        var selected = list.SelectedItems.Cast<ListViewItem>()
            .OrderBy(i => i.Index)
            .Select(i => i.Tag)
            .OfType<Book>()
            .Where(b => !string.IsNullOrWhiteSpace(b.Name))
            .ToList();

        txtTitles.Text = string.Join(Environment.NewLine, selected.Select(b => b.Name.Trim()));
        if (selected.Count == 0)
        {
            txtTranslation.Text = "";
            return;
        }

        var lines = new List<string>(selected.Count);
        var pending = new List<int>();
        foreach (var b in selected)
        {
            if (Translator.IsChinese(b!.Name, b.Language))
                lines.Add(b.Name.Trim());
            else
            {
                lines.Add("正在翻译…");
                pending.Add(lines.Count - 1);
            }
        }
        txtTranslation.Text = string.Join(Environment.NewLine, lines);
        if (pending.Count == 0) return;

        var cts = new CancellationTokenSource();
        translateCts = cts;
        _ = FillTranslationsAsync(selected, lines, pending, cts);
    }

    private async Task FillTranslationsAsync(List<Book> selected, List<string> lines, List<int> pending, CancellationTokenSource cts)
    {
        try
        {
            foreach (var index in pending)
            {
                cts.Token.ThrowIfCancellationRequested();
                var book = selected[index];
                string translated;
                try
                {
                    translated = await Translator.TranslateToChineseAsync(book.Name, book.Language, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    translated = $"翻译失败：{book.Name.Trim()}（{ex.Message}）";
                }
                if (cts.IsCancellationRequested) return;
                lines[index] = translated;
                SetTranslationText(string.Join(Environment.NewLine, lines));
            }
        }
        catch (OperationCanceledException)
        {
            // A newer selection replaced this request.
        }
        finally
        {
            if (ReferenceEquals(translateCts, cts)) translateCts = null;
            cts.Dispose();
        }
    }

    private void SetTranslationText(string text)
    {
        if (IsDisposed || Disposing || txtTranslation.IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<string>(SetTranslationText), text); } catch { }
            return;
        }
        txtTranslation.Text = text;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) CancelTranslation();
        base.Dispose(disposing);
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
