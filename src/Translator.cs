using System.Net;
using System.Text.Json;

namespace ZlibGui;

/// <summary>
/// Translates non-Chinese book titles into Simplified Chinese.
/// Chinese titles are returned unchanged. Uses the free, key-less
/// MyMemory translation API; only the selected book title text is sent.
/// </summary>
public static class Translator
{
    private const string Endpoint = "https://api.mymemory.translated.net/get";

    private static readonly HttpClient Http = CreateClient();
    private static readonly Dictionary<string, string> Cache = new(StringComparer.Ordinal);
    private static readonly object CacheGate = new();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "zlib-gui/1.1");
        return http;
    }

    /// <summary>Whether the title is already written in Chinese and should be kept as-is.</summary>
    public static bool IsChinese(string? title, string? language = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;

        bool hasHan = false, hasKana = false, hasHangul = false;
        foreach (char c in title)
        {
            if (c >= '\u3040' && c <= '\u30FF') hasKana = true;                        // Hiragana / Katakana
            else if (c >= '\uAC00' && c <= '\uD7AF' || c >= '\u1100' && c <= '\u11FF' || c >= '\u3130' && c <= '\u318F') hasHangul = true;
            else if (c >= '\u4E00' && c <= '\u9FFF' || c >= '\u3400' && c <= '\u4DBF' || c >= '\uF900' && c <= '\uFAFF') hasHan = true;
        }
        if (hasKana || hasHangul) return false;
        if (!hasHan) return false;

        // Some Japanese titles consist only of Kanji; the catalogue language
        // field tells them apart from Chinese titles.
        var lang = (language ?? "").Trim().ToLowerInvariant();
        if (lang.StartsWith("japanese") || lang == "ja" || lang == "jp") return false;
        return true;
    }

    /// <summary>Translate a title to Simplified Chinese; Chinese titles are returned unchanged.</summary>
    public static async Task<string> TranslateToChineseAsync(string title, string? language = null, CancellationToken ct = default)
    {
        title = (title ?? "").Trim();
        if (title.Length == 0 || IsChinese(title, language)) return title;

        lock (CacheGate)
        {
            if (Cache.TryGetValue(title, out var cached)) return cached;
        }

        var translated = await QueryAsync(title, ct).ConfigureAwait(false);
        lock (CacheGate)
        {
            if (Cache.Count >= 2000) Cache.Clear();
            Cache[title] = translated;
        }
        return translated;
    }

    private static async Task<string> QueryAsync(string text, CancellationToken ct)
    {
        var url = Endpoint + "?q=" + Uri.EscapeDataString(text) + "&langpair=autodetect%7Czh-CN";
        using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new Exception($"翻译服务返回 HTTP {(int)response.StatusCode}");

        string translated;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var status = ReadStatus(root);
            if (status != "200")
            {
                var detail = root.TryGetProperty("responseDetails", out var d) ? d.GetString() : null;
                throw new Exception(string.IsNullOrWhiteSpace(detail) ? $"翻译服务状态 {status}" : detail);
            }
            translated = root.TryGetProperty("responseData", out var data) && data.TryGetProperty("translatedText", out var tt)
                ? tt.GetString() ?? ""
                : "";
        }
        catch (JsonException)
        {
            throw new Exception("翻译服务返回了无法识别的内容");
        }

        translated = WebUtility.HtmlDecode(translated).Trim();
        if (translated.Length == 0) throw new Exception("翻译服务没有返回结果");
        if (translated.StartsWith("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase) ||
            translated.StartsWith("PLEASE SELECT", StringComparison.OrdinalIgnoreCase))
            throw new Exception("今日免费翻译额度已用完，请稍后再试");
        return translated;
    }

    private static string ReadStatus(JsonElement root)
    {
        if (!root.TryGetProperty("responseStatus", out var st)) return "";
        return st.ValueKind switch
        {
            JsonValueKind.Number => st.GetInt32().ToString(),
            JsonValueKind.String => st.GetString() ?? "",
            _ => st.ToString(),
        };
    }
}
