using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ZlibGui;

public sealed class SavedAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Email { get; set; } = "";
    public string Password { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Note { get; set; } = "";
    public bool Enabled { get; set; } = true;

    public SavedAccount Clone() => new()
    {
        Id = Id,
        Email = Email,
        Password = Password,
        Domain = Domain,
        Note = Note,
        Enabled = Enabled,
    };
}

public sealed class AccountVault
{
    public int Version { get; set; } = 1;
    public List<SavedAccount> Accounts { get; set; } = new();
    public string? ActiveAccountId { get; set; }

    public AccountVault Clone() => new()
    {
        Version = Version,
        Accounts = Accounts.Select(a => a.Clone()).ToList(),
        ActiveAccountId = ActiveAccountId,
    };
}

public sealed record VaultLoadResult(bool Ok, AccountVault Vault, bool HadFile, string Error);

/// <summary>
/// Encrypted local account vault. The complete list (including emails and passwords)
/// is serialized and encrypted with Windows DPAPI for the current user before writing.
/// </summary>
public sealed class AccountStore
{
    private const string ProtectionName = "windows-dpapi-currentuser";
    private readonly string _path;

    private static readonly JsonSerializerOptions InnerJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions EnvelopeJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private sealed class VaultEnvelope
    {
        public int Version { get; set; } = 1;
        public string Protection { get; set; } = ProtectionName;
        public string Ciphertext { get; set; } = "";
    }

    public string FilePath => _path;

    public AccountStore(string? path = null)
    {
        _path = path ?? AppPaths.AccountsPath;
    }

    public VaultLoadResult Load()
    {
        if (!File.Exists(_path))
            return new VaultLoadResult(true, new AccountVault(), false, "");

        try
        {
            var envelope = JsonSerializer.Deserialize<VaultEnvelope>(
                File.ReadAllText(_path, Encoding.UTF8), EnvelopeJson);
            if (envelope == null ||
                envelope.Version != 1 ||
                !string.Equals(envelope.Protection, ProtectionName, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(envelope.Ciphertext))
            {
                return LoadFailure();
            }

            var protectedBytes = Convert.FromBase64String(envelope.Ciphertext);
            var plainBytes = Dpapi.Unprotect(protectedBytes);
            try
            {
                var vault = JsonSerializer.Deserialize<AccountVault>(plainBytes, InnerJson) ?? new AccountVault();
                Normalize(vault);
                return new VaultLoadResult(true, vault, true, "");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch
        {
            return LoadFailure();
        }
    }

    public void Save(AccountVault vault)
    {
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(vault, InnerJson);
        byte[]? protectedBytes = null;
        string? tempPath = null;
        try
        {
            protectedBytes = Dpapi.Protect(plainBytes);
            var envelope = new VaultEnvelope
            {
                Version = 1,
                Protection = ProtectionName,
                Ciphertext = Convert.ToBase64String(protectedBytes),
            };
            var json = JsonSerializer.Serialize(envelope, EnvelopeJson);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            tempPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            File.Move(tempPath, _path, true);
            tempPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new InvalidOperationException("无法保存加密账号清单：" + ex.Message, ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
            if (protectedBytes != null) CryptographicOperations.ZeroMemory(protectedBytes);
            if (tempPath != null)
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static VaultLoadResult LoadFailure() =>
        new(false, new AccountVault(), true,
            "无法读取加密账号清单。文件可能已损坏，或复制自另一台电脑/另一个 Windows 用户；原文件未被修改。");

    private static void Normalize(AccountVault vault)
    {
        vault.Version = 1;
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<SavedAccount>();

        foreach (var raw in vault.Accounts ?? new List<SavedAccount>())
        {
            if (raw == null) continue;
            var email = (raw.Email ?? "").Trim();
            if (email.Length == 0) continue;

            var id = string.IsNullOrWhiteSpace(raw.Id) || !seenIds.Add(raw.Id)
                ? NewUniqueId(seenIds)
                : raw.Id;
            seenIds.Add(id);

            normalized.Add(new SavedAccount
            {
                Id = id,
                Email = email,
                Password = raw.Password ?? "",
                Domain = (raw.Domain ?? "").Trim(),
                Note = (raw.Note ?? "").Trim(),
                Enabled = raw.Enabled,
            });
        }

        vault.Accounts = normalized;
        if (vault.ActiveAccountId != null && vault.Accounts.All(a => a.Id != vault.ActiveAccountId))
            vault.ActiveAccountId = null;
    }

    private static string NewUniqueId(HashSet<string> seen)
    {
        string id;
        do { id = Guid.NewGuid().ToString("N"); } while (!seen.Add(id));
        return id;
    }
}
