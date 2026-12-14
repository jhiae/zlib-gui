namespace ZlibGui;

/// <summary>绿色版路径：优先使用 exe 同目录的 data 文件夹，不可写时退回 %APPDATA%\ZlibGui。</summary>
public static class AppPaths
{
    public static string BaseDir => AppContext.BaseDirectory;

    public static string DataDir { get; } = ResolveDataDir();

    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    public static string FavoritesPath => Path.Combine(DataDir, "favorites.json");
    public static string AccountsPath => Path.Combine(DataDir, "accounts.json");
    public static string HomeDir => Path.Combine(DataDir, "home");

    private static string ResolveDataDir()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "data");
        try
        {
            Directory.CreateDirectory(local);
            var probe = Path.Combine(local, ".write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return local;
        }
        catch
        {
            var roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZlibGui");
            try { Directory.CreateDirectory(roaming); } catch { }
            return roaming;
        }
    }

    /// <summary>把旧版 %APPDATA% 设置、收藏和用户目录下的 zlib 登录会话迁移到 data 目录。</summary>
    public static void MigrateLegacy()
    {
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZlibGui");
        if (!string.Equals(legacy, DataDir, StringComparison.OrdinalIgnoreCase))
        {
            CopyIfMissing(Path.Combine(legacy, "settings.json"), SettingsPath);
            CopyIfMissing(Path.Combine(legacy, "favorites.json"), FavoritesPath);
            CopyIfMissing(Path.Combine(legacy, "accounts.json"), AccountsPath);
        }

        var legacySession = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "zlib");
        var portableSession = Path.Combine(HomeDir, ".config", "zlib");
        if (!Directory.Exists(portableSession) && Directory.Exists(legacySession))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(portableSession)!);
                CopyDirectory(legacySession, portableSession);
            }
            catch { }
        }
    }

    private static void CopyIfMissing(string from, string to)
    {
        try
        {
            if (File.Exists(to) || !File.Exists(from)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to);
        }
        catch { }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), false);
    }
}
