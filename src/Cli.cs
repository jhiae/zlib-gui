using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ZlibGui;

public sealed record CliResult(int ExitCode, string Stdout, string Stderr);

/// <summary>Book as parsed from any zlib JSON book object.</summary>
public sealed class Book
{
    public string Id = "";
    public string Name = "";
    public List<string> Authors = new();
    public string Extension = "";
    public string Size = "";
    public string Year = "";
    public string Publisher = "";
    public string Language = "";
    public string Quality = "";
    public string Isbn = "";
    public string Cover = "";
    public string AuthorLine => string.Join(", ", Authors);
}

/// <summary>Runs the zlib CLI and parses its JSON output.</summary>
public static class Cli
{
    public static string? Exe;      // resolved path to zlib.exe
    public static string WorkDir;   // where to launch from

    /// <summary>Quote one argument for the Windows command line used by ProcessStartInfo.Arguments.</summary>
    public static string QuoteArg(string? arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"')) return arg;

        var sb = new StringBuilder(arg.Length + 8);
        sb.Append('"');
        int backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
                continue;
            }
            if (backslashes > 0)
            {
                sb.Append('\\', backslashes);
                backslashes = 0;
            }
            sb.Append(c);
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private static ProcessStartInfo Ps(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Exe ?? "zlib",
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (!string.IsNullOrEmpty(WorkDir))
            psi.WorkingDirectory = WorkDir;
        try
        {
            Directory.CreateDirectory(AppPaths.HomeDir);
            psi.Environment["USERPROFILE"] = AppPaths.HomeDir;
            psi.Environment["HOME"] = AppPaths.HomeDir;
        }
        catch { }
        return psi;
    }

    public static async Task<CliResult> RunAsync(string args, CancellationToken ct = default)
    {
        using var p = Process.Start(Ps(args))!;
        var soTask = p.StandardOutput.ReadToEndAsync(ct);
        var seTask = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        var stdout = await soTask;
        var stderr = await seTask;
        return new CliResult(p.ExitCode, stdout, stderr);
    }

    /// <summary>Run a command, forcing it to end after <paramref name="timeout"/> (throws <see cref="TimeoutException"/>).</summary>
    public static async Task<CliResult> RunAsync(string args, TimeSpan timeout)
    {
        using var p = Process.Start(Ps(args))!;
        var soTask = p.StandardOutput.ReadToEndAsync();
        var seTask = p.StandardError.ReadToEndAsync();
        var exitTask = p.WaitForExitAsync();
        var completed = await Task.WhenAny(exitTask, Task.Delay(timeout));
        if (completed != exitTask)
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("command timed out");
        }
        await exitTask;
        var stdout = await soTask;
        var stderr = await seTask;
        return new CliResult(p.ExitCode, stdout, stderr);
    }

    /// <summary>
    /// Run a download, streaming stderr lines to <paramref name="onLine"/> for
    /// progress updates. Returns the parsed result.
    /// </summary>
    public static async Task<CliResult> RunDownloadAsync(string args, Action<string> onLine, CancellationToken ct = default)
    {
        using var p = Process.Start(Ps(args))!;
        var stdoutSb = new System.Text.StringBuilder();
        var stderrSb = new System.Text.StringBuilder();
        p.OutputDataReceived += (sender, e) => { if (e.Data != null) lock (stdoutSb) stdoutSb.AppendLine(e.Data); };
        p.ErrorDataReceived += (sender, e) => { if (e.Data != null) { lock (stderrSb) stderrSb.AppendLine(e.Data); onLine(e.Data); } };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync(ct);
        p.WaitForExit(); // flush the async reader threads before reading the buffers
        string stdout, stderr;
        lock (stdoutSb) stdout = stdoutSb.ToString();
        lock (stderrSb) stderr = stderrSb.ToString();
        return new CliResult(p.ExitCode, stdout, stderr);
    }

    /// <summary>Download with a hard timeout; kills the process and throws <see cref="TimeoutException"/>.</summary>
    public static async Task<CliResult> RunDownloadAsync(string args, Action<string> onLine, TimeSpan timeout)
    {
        using var p = Process.Start(Ps(args))!;
        var stdoutSb = new System.Text.StringBuilder();
        var stderrSb = new System.Text.StringBuilder();
        p.OutputDataReceived += (sender, e) => { if (e.Data != null) lock (stdoutSb) stdoutSb.AppendLine(e.Data); };
        p.ErrorDataReceived += (sender, e) => { if (e.Data != null) { lock (stderrSb) stderrSb.AppendLine(e.Data); onLine(e.Data); } };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        var exitTask = p.WaitForExitAsync();
        var completed = await Task.WhenAny(exitTask, Task.Delay(timeout));
        if (completed != exitTask)
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("download timed out");
        }
        await exitTask;
        p.WaitForExit();
        string stdout, stderr;
        lock (stdoutSb) stdout = stdoutSb.ToString();
        lock (stderrSb) stderr = stderrSb.ToString();
        return new CliResult(p.ExitCode, stdout, stderr);
    }

    /// <summary>Like <see cref="RunDownloadAsync"/> but never throws on launch failure.</summary>
    public static async Task<(CliResult? Result, Exception? Error)> RunDownloadSafeAsync(string args, Action<string> onLine, CancellationToken ct = default)
    {
        try
        {
            var r = await RunDownloadAsync(args, onLine, ct);
            return (r, null);
        }
        catch (Exception e)
        {
            return (null, e);
        }
    }

    /// <summary>Run a command; returns null result plus exception on launch failure.</summary>
    public static async Task<(CliResult? Result, Exception? Error)> RunSafelyAsync(string args, CancellationToken ct = default)
    {
        try
        {
            var r = await RunAsync(args, ct);
            return (r, null);
        }
        catch (Exception e)
        {
            return (null, e);
        }
    }

    /// <summary>Download with timeout; returns (result, null) on success or (null, error) on failure.</summary>
    public static async Task<(CliResult? Result, Exception? Error)> RunDownloadTimeoutAsync(
        string args, Action<string> onLine, TimeSpan timeout)
    {
        try
        {
            var r = await RunDownloadAsync(args, onLine, timeout);
            return (r, null);
        }
        catch (Exception e)
        {
            return (null, e);
        }
    }

    /// <summary>
    /// Run a command with a hard timeout. A command that exceeds
    /// <paramref name="timeout"/> returns a null result and a <see cref="TimeoutException"/>
    /// (the process is killed), so the UI can retry instead of hanging.
    /// </summary>
    public static async Task<(CliResult? Result, Exception? Error)> RunSafelyAsync(string args, TimeSpan timeout)
    {
        try
        {
            var r = await RunAsync(args, timeout);
            return (r, null);
        }
        catch (TimeoutException)
        {
            return (null, new TimeoutException("timed out"));
        }
        catch (Exception e)
        {
            return (null, e);
        }
    }

    // ---- JSON helpers ----

    public static List<Book> ParseBooks(string json, out int page, out int totalPages)
    {
        page = 0; totalPages = 0;
        var list = new List<Book>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("page", out var pg)) page = pg.GetInt32();
        if (root.TryGetProperty("total_pages", out var tp)) totalPages = tp.GetInt32();
        var booksEl = root.TryGetProperty("books", out var b) ? b : root;
        if (booksEl.ValueKind != JsonValueKind.Array) return list;
        foreach (var el in booksEl.EnumerateArray())
            list.Add(ParseBook(el));
        return list;
    }

    private static Book ParseBook(JsonElement el)
    {
        var b = new Book();
        b.Id = el.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "";
        b.Name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        if (el.TryGetProperty("authors", out var au) && au.ValueKind == JsonValueKind.Array)
            foreach (var a in au.EnumerateArray())
                b.Authors.Add(a.GetString() ?? "");
        b.Extension = Prop(el, "extension");
        b.Size = Prop(el, "size");
        b.Year = Prop(el, "year");
        b.Publisher = Prop(el, "publisher");
        b.Language = Prop(el, "language");
        b.Quality = Prop(el, "quality");
        b.Isbn = Prop(el, "isbn");
        b.Cover = Prop(el, "cover");
        return b;
    }

    private static string Prop(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) ? (v.GetString() ?? v.ToString()) : "";

    /// <summary>Parse the download result JSON {id,name,path,size}.</summary>
    public static (string? path, string? name, string? size) ParseDownload(string json)
    {
        string? path = null, name = null, size = null;
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        path = r.TryGetProperty("path", out var p) ? p.GetString() : null;
        name = r.TryGetProperty("name", out var n) ? n.GetString() : null;
        size = r.TryGetProperty("size", out var s) ? s.ToString() : null;
        return (path, name, size);
    }
}
