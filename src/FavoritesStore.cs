using System.Text.Json;

namespace ZlibGui;

/// <summary>本地收藏夹，保存在 %APPDATA%\ZlibGui\favorites.json。</summary>
public static class FavoritesStore
{
    private static readonly string StorePath = AppPaths.FavoritesPath;

    private static readonly JsonSerializerOptions JsonOpts = new() { IncludeFields = true };

    private static readonly List<Book> Books = Load();

    public static List<Book> All => Books;

    public static bool Contains(string id) =>
        !string.IsNullOrEmpty(id) && Books.Any(b => b.Id == id);

    public static void Add(Book book)
    {
        if (string.IsNullOrEmpty(book.Id) || Contains(book.Id)) return;
        Books.Add(book);
        Save();
    }

    public static bool Remove(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        if (Books.RemoveAll(b => b.Id == id) == 0) return false;
        Save();
        return true;
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(Books, JsonOpts));
        }
        catch { }
    }

    private static List<Book> Load()
    {
        try
        {
            if (File.Exists(StorePath))
            {
                var list = JsonSerializer.Deserialize<List<Book>>(File.ReadAllText(StorePath), JsonOpts);
                if (list != null)
                {
                    var seen = new HashSet<string>();
                    return list.Where(b => !string.IsNullOrEmpty(b.Id) && seen.Add(b.Id)).ToList();
                }
            }
        }
        catch { }
        return new List<Book>();
    }
}
