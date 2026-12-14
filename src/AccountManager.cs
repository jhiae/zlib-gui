using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZlibGui;

public delegate Task<(CliResult? Result, Exception? Error)> CliCommandRunner(string args, TimeSpan timeout);
public delegate Task<(CliResult? Result, Exception? Error)> CliDownloadRunner(string args, Action<string> onLine, TimeSpan timeout);

public enum SessionState
{
    Unknown,
    LoggedIn,
    NotLoggedIn,
    Error,
}

public sealed record ProfileInfo(
    string Name,
    string Email,
    bool QuotaKnown,
    int? DailyRemaining,
    int? DailyAllowed,
    int? DailyAmount);

public sealed record AccountStateSnapshot(
    SessionState Session,
    ProfileInfo? Profile,
    string? Error,
    int TotalAccounts,
    int EnabledAccounts,
    string? VaultLoadError,
    string AccountsPath);

public sealed record AccountSummary(
    string Id,
    string Email,
    string Domain,
    string Note,
    bool Enabled,
    bool IsActive,
    bool QuotaKnown,
    int? Remaining,
    int? Allowed);

public sealed record LoginResult(bool Ok, string Message);

public sealed record BookDownloadResult(bool Ok, string Detail);

/// <summary>
/// Owns the encrypted saved-account vault, login/logout operations, quota tracking,
/// and automatic account switching while downloading.
/// </summary>
public sealed class AccountManager
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AccountStore _store;
    private readonly Func<string?> _domainProvider;
    private readonly CliCommandRunner _runCommand;
    private readonly CliDownloadRunner _runDownload;

    private AccountVault _vault;
    private string? _vaultLoadError;
    private SessionState _session = SessionState.Unknown;
    private ProfileInfo? _profile;
    private string? _lastError;
    private DateTime _profileFetchedUtc = DateTime.MinValue;
    private DateTime _quotaDay = DateTime.Today;

    private readonly Dictionary<string, QuotaState> _quotas = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _exhausted = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct QuotaState(bool Known, int Remaining, int Allowed);
    private sealed record Candidate(string Email, SavedAccount? Account);
    private enum AttemptKind { Success, Quota, SessionExpired, Network, Partial, Cancelled, Other }
    private sealed record DownloadAttempt(AttemptKind Kind, string Detail);

    private static readonly Regex PercentRegex = new(@"\s*(\d+)%", RegexOptions.Compiled);
    private static readonly Regex AnsiRegex = new(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])", RegexOptions.Compiled);

    public event Action? StateChanged;

    public string AccountsPath => _store.FilePath;

    public AccountManager(
        Func<string?> domainProvider,
        string? storePath = null,
        CliCommandRunner? commandRunner = null,
        CliDownloadRunner? downloadRunner = null)
    {
        _domainProvider = domainProvider;
        _store = new AccountStore(storePath);
        _runCommand = commandRunner ?? ((args, timeout) => Cli.RunSafelyAsync(args, timeout));
        _runDownload = downloadRunner ?? ((args, onLine, timeout) => Cli.RunDownloadTimeoutAsync(args, onLine, timeout));

        var load = _store.Load();
        _vault = load.Ok ? load.Vault : new AccountVault();
        _vaultLoadError = load.Ok ? null : load.Error;
    }

    // ---------------- state snapshots ----------------

    public AccountStateSnapshot GetStateSnapshot()
    {
        lock (_sync)
        {
            return new AccountStateSnapshot(
                _session,
                _profile,
                _lastError,
                _vault.Accounts.Count,
                _vault.Accounts.Count(a => a.Enabled),
                _vaultLoadError,
                _store.FilePath);
        }
    }

    public IReadOnlyList<AccountSummary> GetAccountSummaries()
    {
        lock (_sync)
        {
            var currentEmail = _profile?.Email;
            var activeId = _vault.ActiveAccountId;
            var list = new List<AccountSummary>(_vault.Accounts.Count);
            foreach (var account in _vault.Accounts)
            {
                var isActive = !string.IsNullOrWhiteSpace(currentEmail)
                    ? EmailsEqual(account.Email, currentEmail)
                    : !string.IsNullOrWhiteSpace(activeId) && account.Id == activeId;
                _quotas.TryGetValue(QuotaKey(account.Email), out var quota);
                list.Add(new AccountSummary(
                    account.Id,
                    account.Email,
                    account.Domain,
                    account.Note,
                    account.Enabled,
                    isActive,
                    quota.Known,
                    quota.Known ? quota.Remaining : null,
                    quota.Known ? quota.Allowed : null));
            }
            return list;
        }
    }

    public SavedAccount? GetAccountForEdit(string id)
    {
        lock (_sync)
        {
            var account = _vault.Accounts.FirstOrDefault(a => a.Id == id);
            return account?.Clone();
        }
    }

    // ---------------- account vault editing ----------------

    public string SaveAccount(string? id, string email, string password, string domain, string note, bool enabled)
    {
        email = (email ?? "").Trim();
        domain = (domain ?? "").Trim();
        note = (note ?? "").Trim();
        password ??= "";
        if (email.Length == 0) throw new ArgumentException("邮箱不能为空。");
        if (password.Length == 0) throw new ArgumentException("密码不能为空。");

        string savedId;
        string? oldEmail = null;
        lock (_sync)
        {
            EnsureVaultWritableLocked();
            var candidate = _vault.Clone();
            SavedAccount? account = null;
            if (!string.IsNullOrWhiteSpace(id))
            {
                account = candidate.Accounts.FirstOrDefault(a => a.Id == id);
                if (account == null) throw new ArgumentException("要编辑的账号不存在。");
            }

            if (candidate.Accounts.Any(a => !ReferenceEquals(a, account) && EmailsEqual(a.Email, email)))
                throw new ArgumentException("清单中已存在该邮箱，请直接编辑已有账号。");

            if (account == null)
            {
                account = new SavedAccount { Id = Guid.NewGuid().ToString("N") };
                candidate.Accounts.Add(account);
            }
            else
            {
                oldEmail = account.Email;
            }

            account.Email = email;
            account.Password = password;
            account.Domain = domain;
            account.Note = note;
            account.Enabled = enabled;

            _store.Save(candidate);
            _vault = candidate;
            savedId = account.Id;
            if (oldEmail != null && !EmailsEqual(oldEmail, email))
            {
                _quotas.Remove(QuotaKey(oldEmail));
                _exhausted.Remove(QuotaKey(oldEmail));
            }
        }

        RaiseStateChanged();
        return savedId;
    }

    public bool DeleteAccount(string id)
    {
        bool removed;
        lock (_sync)
        {
            EnsureVaultWritableLocked();
            var candidate = _vault.Clone();
            var account = candidate.Accounts.FirstOrDefault(a => a.Id == id);
            if (account == null) return false;
            candidate.Accounts.Remove(account);
            if (candidate.ActiveAccountId == id) candidate.ActiveAccountId = null;
            _store.Save(candidate);
            _vault = candidate;
            _quotas.Remove(QuotaKey(account.Email));
            _exhausted.Remove(QuotaKey(account.Email));
            removed = true;
        }

        if (removed) RaiseStateChanged();
        return removed;
    }

    public bool MoveAccount(string id, int delta)
    {
        if (delta == 0) return false;
        bool moved = false;
        lock (_sync)
        {
            EnsureVaultWritableLocked();
            var index = _vault.Accounts.FindIndex(a => a.Id == id);
            if (index < 0) return false;
            var target = index + delta;
            if (target < 0 || target >= _vault.Accounts.Count) return false;
            var candidate = _vault.Clone();
            (candidate.Accounts[index], candidate.Accounts[target]) = (candidate.Accounts[target], candidate.Accounts[index]);
            _store.Save(candidate);
            _vault = candidate;
            moved = true;
        }

        if (moved) RaiseStateChanged();
        return moved;
    }

    public bool SetAccountEnabled(string id, bool enabled)
    {
        bool changed = false;
        lock (_sync)
        {
            EnsureVaultWritableLocked();
            var account = _vault.Accounts.FirstOrDefault(a => a.Id == id);
            if (account == null || account.Enabled == enabled) return false;
            var candidate = _vault.Clone();
            candidate.Accounts.First(a => a.Id == id).Enabled = enabled;
            _store.Save(candidate);
            _vault = candidate;
            changed = true;
        }

        if (changed) RaiseStateChanged();
        return changed;
    }

    public void RememberLogin(string email, string password, string domain)
    {
        email = (email ?? "").Trim();
        domain = (domain ?? "").Trim();
        password ??= "";
        if (email.Length == 0 || password.Length == 0)
            throw new ArgumentException("邮箱和密码不能为空。");

        lock (_sync)
        {
            EnsureVaultWritableLocked();
            var candidate = _vault.Clone();
            var account = candidate.Accounts.FirstOrDefault(a => EmailsEqual(a.Email, email));
            if (account == null)
            {
                account = new SavedAccount
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Email = email,
                };
                candidate.Accounts.Add(account);
            }
            account.Email = email;
            account.Password = password;
            if (domain.Length > 0 || string.IsNullOrWhiteSpace(account.Domain)) account.Domain = domain;
            account.Enabled = true;
            candidate.ActiveAccountId = account.Id;
            _store.Save(candidate);
            _vault = candidate;
        }

        RaiseStateChanged();
    }

    /// <summary>Move an unreadable vault aside (still encrypted) and create a fresh empty list.</summary>
    public string? ResetUnreadableVault()
    {
        string? backup = null;
        lock (_sync)
        {
            try
            {
                if (File.Exists(_store.FilePath))
                {
                    backup = _store.FilePath + ".unreadable-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    int n = 1;
                    while (File.Exists(backup)) backup = _store.FilePath + ".unreadable-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + n++;
                    File.Move(_store.FilePath, backup);
                }
                var fresh = new AccountVault();
                _store.Save(fresh);
                _vault = fresh;
                _vaultLoadError = null;
                _quotas.Clear();
                _exhausted.Clear();
                _profile = null;
                _session = SessionState.Unknown;
                _lastError = null;
                _profileFetchedUtc = DateTime.MinValue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                throw new InvalidOperationException("无法重建账号清单：" + ex.Message, ex);
            }
        }

        RaiseStateChanged();
        return backup;
    }

    // ---------------- login / logout / profile ----------------

    public async Task<ProfileInfo?> RefreshProfileAsync(bool waitIfBusy = true)
    {
        if (waitIfBusy)
        {
            await _gate.WaitAsync();
        }
        else if (!await _gate.WaitAsync(0))
        {
            return GetStateSnapshot().Profile;
        }

        try
        {
            ResetDailyStateIfNeeded();
            await RefreshProfileCoreAsync();
            return GetStateSnapshot().Profile;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LoginResult> LoginWithPasswordAsync(string email, string password, string domain, bool remember)
    {
        email = (email ?? "").Trim();
        domain = (domain ?? "").Trim();
        password ??= "";
        if (email.Length == 0) return new LoginResult(false, "请输入邮箱。");
        if (password.Length == 0) return new LoginResult(false, "请输入密码。");

        await _gate.WaitAsync();
        try
        {
            ResetDailyStateIfNeeded();
            var args = BuildLoginArgs(email, password, domain);
            var (r, ex) = await _runCommand(args, TimeSpan.FromSeconds(60));
            if (ex != null)
            {
                return new LoginResult(false, ex is TimeoutException
                    ? "登录超时（60 秒无响应）。"
                    : "无法启动 zlib.exe：" + ex.Message);
            }
            if (r == null) return new LoginResult(false, "登录没有返回结果。");
            if (r.ExitCode != 0) return new LoginResult(false, DescribeCliError(r, password));

            lock (_sync)
            {
                _profile = null;
                _session = SessionState.Unknown;
                _profileFetchedUtc = DateTime.MinValue;
                _lastError = null;
            }
            await RefreshProfileCoreAsync();

            var warning = "";
            if (remember)
            {
                try
                {
                    RememberLogin(email, password, domain);
                }
                catch (Exception saveEx)
                {
                    warning = " 但未能保存到账号清单：" + Sanitize(saveEx.Message, password);
                }
            }

            RaiseStateChanged();
            return new LoginResult(true, "登录成功。" + warning);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LoginResult> LoginWithCookiesAsync(string cookieFile, string domain)
    {
        cookieFile = (cookieFile ?? "").Trim();
        domain = (domain ?? "").Trim();
        if (cookieFile.Length == 0) return new LoginResult(false, "请选择 Cookie 文件。");

        await _gate.WaitAsync();
        try
        {
            ResetDailyStateIfNeeded();
            var args = "login " + Cli.QuoteArg(cookieFile);
            if (domain.Length > 0) args += " --domain " + Cli.QuoteArg(domain);
            var (r, ex) = await _runCommand(args, TimeSpan.FromSeconds(60));
            if (ex != null)
            {
                return new LoginResult(false, ex is TimeoutException
                    ? "登录超时（60 秒无响应）。"
                    : "无法启动 zlib.exe：" + ex.Message);
            }
            if (r == null) return new LoginResult(false, "登录没有返回结果。");
            if (r.ExitCode != 0) return new LoginResult(false, DescribeCliError(r, null));

            lock (_sync)
            {
                _profile = null;
                _session = SessionState.Unknown;
                _profileFetchedUtc = DateTime.MinValue;
                _lastError = null;
            }
            await RefreshProfileCoreAsync();
            RaiseStateChanged();
            return new LoginResult(true, "Cookie 登录成功。Cookie 登录不会保存密码，也无法自动切换此账号。");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LoginResult> LogoutAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var (r, ex) = await _runCommand("logout", TimeSpan.FromSeconds(30));
            if (ex != null) return new LoginResult(false, "退出登录失败：" + ex.Message);
            if (r == null) return new LoginResult(false, "退出登录没有返回结果。");
            if (r.ExitCode != 0) return new LoginResult(false, "退出登录失败：" + DescribeCliError(r, null));

            lock (_sync)
            {
                _profile = null;
                _session = SessionState.NotLoggedIn;
                _lastError = null;
                _profileFetchedUtc = DateTime.MinValue;
            }
            RaiseStateChanged();
            return new LoginResult(true, "已退出当前登录会话；已保存的账号清单未被删除。");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LoginResult> SetActiveAccountAndLoginAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            ResetDailyStateIfNeeded();
            SavedAccount? account;
            lock (_sync)
            {
                account = _vault.Accounts.FirstOrDefault(a => a.Id == id)?.Clone();
            }
            if (account == null) return new LoginResult(false, "账号不存在。");

            var switched = await SwitchToAccountCoreAsync(account);
            RaiseStateChanged();
            return switched.Ok
                ? new LoginResult(true, $"已切换到 {account.Email}。")
                : new LoginResult(false, switched.Error);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshProfileCoreAsync()
    {
        var (r, ex) = await _runCommand("profile --json", TimeSpan.FromSeconds(30));
        if (ex != null)
        {
            var message = ex is TimeoutException ? "检查登录状态超时。" : "zlib.exe 不可用：" + ex.Message;
            lock (_sync)
            {
                _lastError = message;
                if (_profile == null) _session = SessionState.Error;
            }
            RaiseStateChanged();
            return;
        }
        if (r == null)
        {
            lock (_sync)
            {
                _lastError = "检查登录状态没有返回结果。";
                if (_profile == null) _session = SessionState.Error;
            }
            RaiseStateChanged();
            return;
        }

        if (r.ExitCode == 3 || IsNotLoggedIn(r))
        {
            lock (_sync)
            {
                _session = SessionState.NotLoggedIn;
                _profile = null;
                _lastError = null;
                _profileFetchedUtc = DateTime.MinValue;
            }
            RaiseStateChanged();
            return;
        }

        if (r.ExitCode != 0)
        {
            var err = DescribeCliError(r, null);
            var network = r.ExitCode == 4 || LooksLikeNetworkError(err);
            lock (_sync)
            {
                _lastError = (network ? "额度刷新失败：" : "检查登录状态失败：") + err;
                if (_profile == null) _session = SessionState.Error;
            }
            RaiseStateChanged();
            return;
        }

        ProfileInfo profile;
        try
        {
            profile = ParseProfile(r.Stdout);
        }
        catch
        {
            lock (_sync)
            {
                _lastError = "登录状态返回格式无法解析。";
                if (_profile == null) _session = SessionState.Error;
            }
            RaiseStateChanged();
            return;
        }

        lock (_sync)
        {
            _session = SessionState.LoggedIn;
            _profile = profile;
            _lastError = null;
            _profileFetchedUtc = DateTime.UtcNow;
            ApplyProfileQuotaLocked(profile);

            if (_vaultLoadError == null && !string.IsNullOrWhiteSpace(profile.Email))
            {
                var match = _vault.Accounts.FirstOrDefault(a => EmailsEqual(a.Email, profile.Email));
                if (match != null && _vault.ActiveAccountId != match.Id)
                {
                    var candidate = _vault.Clone();
                    candidate.ActiveAccountId = match.Id;
                    try
                    {
                        _store.Save(candidate);
                        _vault = candidate;
                    }
                    catch
                    {
                        // Remembering the active-account hint is best effort.
                    }
                }
            }
        }
        RaiseStateChanged();
    }

    private async Task<(bool Ok, string Error, bool Network)> SwitchToAccountCoreAsync(SavedAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.Password))
            return (false, "该账号未保存密码，无法自动登录。", false);

        var domains = new List<string>();
        var accountDomain = (account.Domain ?? "").Trim();
        var currentDomain = (_domainProvider() ?? "").Trim();
        if (accountDomain.Length > 0) domains.Add(accountDomain);
        if (currentDomain.Length > 0 && !domains.Contains(currentDomain, StringComparer.OrdinalIgnoreCase))
            domains.Add(currentDomain);
        if (domains.Count == 0) domains.Add("");

        string lastError = "登录失败。";
        bool lastNetwork = false;

        for (int i = 0; i < domains.Count; i++)
        {
            var args = BuildLoginArgs(account.Email, account.Password, domains[i]);
            var (r, ex) = await _runCommand(args, TimeSpan.FromSeconds(60));
            if (ex != null)
            {
                if (ex is TimeoutException)
                    return (false, "登录超时（60 秒无响应）。", true);
                return (false, "无法启动 zlib.exe：" + ex.Message, false);
            }
            if (r == null) return (false, "登录没有返回结果。", false);

            if (r.ExitCode == 0)
            {
                lock (_sync)
                {
                    _profile = null;
                    _session = SessionState.Unknown;
                    _profileFetchedUtc = DateTime.MinValue;
                    _lastError = null;
                }
                await RefreshProfileCoreAsync();

                var snapshot = GetStateSnapshot();
                if (snapshot.Session == SessionState.LoggedIn && snapshot.Profile != null)
                {
                    if (!EmailsEqual(snapshot.Profile.Email, account.Email))
                        return (false, $"登录后的账号与目标不一致（{snapshot.Profile.Email}）。", false);
                    UpdateActiveAccountById(account.Id, bestEffort: true);
                    return (true, "", false);
                }
                if (snapshot.Session == SessionState.Error)
                    return (false, "登录成功，但读取账户额度失败：" + (snapshot.Error ?? "网络问题"), true);
                return (false, "登录成功后未能校验登录会话。", false);
            }

            lastError = DescribeCliError(r, account.Password);
            lastNetwork = r.ExitCode == 4 || LooksLikeNetworkError(lastError);
            var canTryNextDomain = i < domains.Count - 1 &&
                                   (LooksLikeDomainError(lastError) || lastNetwork);
            if (canTryNextDomain) continue;
            break;
        }

        return (false, lastError, lastNetwork);
    }

    private void UpdateActiveAccountById(string id, bool bestEffort)
    {
        lock (_sync)
        {
            if (_vaultLoadError != null)
            {
                if (bestEffort) return;
                EnsureVaultWritableLocked();
            }
            if (_vault.ActiveAccountId == id || _vault.Accounts.All(a => a.Id != id)) return;
            var candidate = _vault.Clone();
            candidate.ActiveAccountId = id;
            try
            {
                _store.Save(candidate);
                _vault = candidate;
            }
            catch
            {
                if (!bestEffort) throw;
            }
        }
    }

    // ---------------- download with automatic switching ----------------

    public async Task<BookDownloadResult> DownloadBookAsync(
        Book book, string downloadDir, Action<int, string>? onProgress = null)
    {
        await _gate.WaitAsync();
        try
        {
            var dayChanged = ResetDailyStateIfNeeded();

            var initial = GetStateSnapshot();
            if (dayChanged ||
                initial.Session != SessionState.LoggedIn ||
                initial.Profile == null ||
                DateTime.UtcNow - GetProfileFetchedUtc() > TimeSpan.FromSeconds(10))
            {
                await RefreshProfileCoreAsync();
            }

            var candidates = BuildCandidates();
            if (candidates.Count == 0)
            {
                var snap = GetStateSnapshot();
                if (snap.TotalAccounts == 0)
                    return new BookDownloadResult(false, "未登录或登录已过期，没有已保存的账号可自动登录。请先登录。");
                return new BookDownloadResult(false,
                    snap.Session == SessionState.NotLoggedIn
                        ? "未登录或登录已过期，且没有已启用的保存账号。"
                        : "没有可用账户。");
            }

            var failures = new List<string>();
            var exhaustedEmails = new List<string>();

            foreach (var candidate in candidates)
            {
                if (IsExhausted(candidate.Email))
                {
                    AddDistinct(exhaustedEmails, candidate.Email);
                    continue;
                }

                if (!IsLoggedInAs(candidate.Email))
                {
                    if (candidate.Account == null)
                    {
                        failures.Add($"{candidate.Email}：未登录且未保存密码");
                        continue;
                    }
                    onProgress?.Invoke(-1, $"正在切换到账户 {candidate.Email}…");
                    var switched = await SwitchToAccountCoreAsync(candidate.Account);
                    if (!switched.Ok)
                    {
                        if (switched.Network)
                            return new BookDownloadResult(false, "自动切换账户失败：" + switched.Error);
                        failures.Add($"{candidate.Email}：{switched.Error}");
                        continue;
                    }
                    if (!IsLoggedInAs(candidate.Email))
                    {
                        failures.Add($"{candidate.Email}：切换后未确认登录状态");
                        continue;
                    }
                    onProgress?.Invoke(-1, $"已切换到账户 {candidate.Email}");
                }

                var quota = GetQuota(candidate.Email);
                if (quota.Known && quota.Remaining <= 0)
                {
                    MarkExhausted(candidate.Email);
                    AddDistinct(exhaustedEmails, candidate.Email);
                    onProgress?.Invoke(-1, $"账户 {candidate.Email} 今日下载额度已用完，自动切换下一个账户…");
                    RaiseStateChanged();
                    continue;
                }

                bool reloginTried = false;
                while (true)
                {
                    var attempt = await ExecuteDownloadAsync(
                        book, downloadDir, candidate.Email, candidate.Account?.Password, onProgress);

                    if (attempt.Kind == AttemptKind.Success)
                        return new BookDownloadResult(true, attempt.Detail);
                    if (attempt.Kind is AttemptKind.Network or AttemptKind.Partial or AttemptKind.Cancelled)
                        return new BookDownloadResult(false, attempt.Detail);

                    if (attempt.Kind == AttemptKind.SessionExpired)
                    {
                        if (reloginTried || candidate.Account == null)
                        {
                            failures.Add($"{candidate.Email}：{attempt.Detail}");
                            break;
                        }
                        reloginTried = true;
                        onProgress?.Invoke(-1, $"账户 {candidate.Email} 登录已过期，正在重新登录…");
                        var re = await SwitchToAccountCoreAsync(candidate.Account);
                        if (!re.Ok)
                        {
                            if (re.Network)
                                return new BookDownloadResult(false, "重新登录失败：" + re.Error);
                            failures.Add($"{candidate.Email}：{re.Error}");
                            break;
                        }
                        var afterLoginQuota = GetQuota(candidate.Email);
                        if (afterLoginQuota.Known && afterLoginQuota.Remaining <= 0)
                        {
                            MarkExhausted(candidate.Email);
                            AddDistinct(exhaustedEmails, candidate.Email);
                            onProgress?.Invoke(-1, $"账户 {candidate.Email} 今日下载额度已用完，自动切换下一个账户…");
                            RaiseStateChanged();
                            break;
                        }
                        continue;
                    }

                    if (attempt.Kind == AttemptKind.Quota)
                    {
                        MarkExhausted(candidate.Email);
                        AddDistinct(exhaustedEmails, candidate.Email);
                        onProgress?.Invoke(-1, $"账户 {candidate.Email} 今日下载额度已用完，自动切换下一个账户…");
                        RaiseStateChanged();
                        break;
                    }

                    failures.Add($"{candidate.Email}：{attempt.Detail}");
                    break;
                }
            }

            var finalSnapshot = GetStateSnapshot();
            if (failures.Count == 0 && exhaustedEmails.Count > 0)
            {
                if (finalSnapshot.TotalAccounts == 0)
                    return new BookDownloadResult(false, "当前账户今日下载额度已用完，且没有保存其他可用账户。");
                return new BookDownloadResult(false,
                    $"所有可用账户的今日下载额度已用完：{string.Join("、", exhaustedEmails)}。");
            }

            if (failures.Count > 0)
            {
                var message = "没有可用账户：" + string.Join("；", failures);
                if (exhaustedEmails.Count > 0)
                    message += $"。今日下载额度已用完：{string.Join("、", exhaustedEmails)}";
                return new BookDownloadResult(false, Clip(message, 420));
            }

            return new BookDownloadResult(false, "未能完成下载：没有可用账户。");
        }
        catch (Exception ex)
        {
            return new BookDownloadResult(false, "下载失败：" + Clip(ex.Message, 280));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DownloadAttempt> ExecuteDownloadAsync(
        Book book,
        string downloadDir,
        string candidateEmail,
        string? passwordToRedact,
        Action<int, string>? onProgress)
    {
        var args = $"download {Cli.QuoteArg(book.Id)} --json --dir {Cli.QuoteArg(downloadDir)}";
        string lastLine = "";
        var (r, ex) = await _runDownload(args, line =>
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lastLine = line.Trim();
            var match = PercentRegex.Match(line);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var percent))
                onProgress?.Invoke(percent, lastLine);
        }, TimeSpan.FromMinutes(15));

        if (ex is TimeoutException) return new DownloadAttempt(AttemptKind.Network, "下载超时（15 分钟无响应）。");
        if (ex != null) return new DownloadAttempt(AttemptKind.Other, "无法启动下载：" + ex.Message);
        if (r == null) return new DownloadAttempt(AttemptKind.Other, "下载没有返回结果。");

        switch (r.ExitCode)
        {
            case 0:
            {
                string saved = book.Name;
                try
                {
                    var parsed = Cli.ParseDownload(r.Stdout);
                    if (!string.IsNullOrWhiteSpace(parsed.path)) saved = parsed.path!;
                }
                catch { }
                ApplyDownloadSuccessQuota(candidateEmail);
                RaiseStateChanged();
                await RefreshProfileCoreAsync();
                return new DownloadAttempt(AttemptKind.Success, saved);
            }
            case 3:
                lock (_sync)
                {
                    _session = SessionState.NotLoggedIn;
                    _profile = null;
                    _profileFetchedUtc = DateTime.MinValue;
                    _lastError = null;
                }
                RaiseStateChanged();
                return new DownloadAttempt(AttemptKind.SessionExpired, "未登录或登录已过期");
            case 4:
                return new DownloadAttempt(AttemptKind.Network,
                    "网络/镜像问题，请检查连接（点“检测域名”）。");
            case 5:
                return new DownloadAttempt(AttemptKind.Partial, "书籍已保存，但投递失败。");
            case 130:
                return new DownloadAttempt(AttemptKind.Cancelled, "已取消。");
            default:
            {
                var error = ExtractCliError(r, lastLine, passwordToRedact);
                if (IsQuotaError(error))
                    return new DownloadAttempt(AttemptKind.Quota, error);
                if (LooksLikeNetworkError(error))
                    return new DownloadAttempt(AttemptKind.Network, "网络/镜像问题，请检查连接（点“检测域名”）。");
                if (LooksLikeSessionError(error))
                {
                    lock (_sync)
                    {
                        _session = SessionState.NotLoggedIn;
                        _profile = null;
                        _profileFetchedUtc = DateTime.MinValue;
                    }
                    RaiseStateChanged();
                    return new DownloadAttempt(AttemptKind.SessionExpired, error);
                }

                await RefreshProfileCoreAsync();
                if (GetStateSnapshot().Session == SessionState.NotLoggedIn)
                    return new DownloadAttempt(AttemptKind.SessionExpired, error);
                var quota = GetQuota(candidateEmail);
                if (quota.Known && quota.Remaining <= 0)
                    return new DownloadAttempt(AttemptKind.Quota, error);
                return new DownloadAttempt(AttemptKind.Other, error);
            }
        }
    }

    private List<Candidate> BuildCandidates()
    {
        lock (_sync)
        {
            var enabled = _vault.Accounts
                .Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.Email))
                .Select(a => a.Clone())
                .ToList();
            var currentEmail = _session == SessionState.NotLoggedIn ? null : _profile?.Email;
            var candidates = new List<Candidate>();

            if (!string.IsNullOrWhiteSpace(currentEmail))
            {
                var matching = enabled.FirstOrDefault(a => EmailsEqual(a.Email, currentEmail));
                candidates.Add(new Candidate(currentEmail, matching?.Clone()));
            }

            var remaining = enabled
                .Where(a => string.IsNullOrWhiteSpace(currentEmail) || !EmailsEqual(a.Email, currentEmail))
                .ToList();

            if (string.IsNullOrWhiteSpace(currentEmail))
            {
                var active = enabled.FirstOrDefault(a => a.Id == _vault.ActiveAccountId);
                if (active != null)
                {
                    candidates.Add(new Candidate(active.Email, active.Clone()));
                    remaining.RemoveAll(a => a.Id == active.Id);
                }
            }

            foreach (var account in remaining)
                candidates.Add(new Candidate(account.Email, account.Clone()));

            return candidates;
        }
    }

    // ---------------- quota / parsing helpers ----------------

    private bool ResetDailyStateIfNeeded()
    {
        lock (_sync)
        {
            var today = DateTime.Today;
            if (_quotaDay == today) return false;
            _quotaDay = today;
            _quotas.Clear();
            _exhausted.Clear();
            return true;
        }
    }

    private void ApplyProfileQuotaLocked(ProfileInfo profile)
    {
        var key = QuotaKey(profile.Email);
        if (profile.QuotaKnown && profile.DailyRemaining.HasValue)
        {
            var remaining = Math.Max(0, profile.DailyRemaining.Value);
            var allowed = profile.DailyAllowed ?? profile.DailyAmount ?? 0;
            _quotas[key] = new QuotaState(true, remaining, allowed);
            if (remaining <= 0) _exhausted.Add(key);
            else _exhausted.Remove(key);
        }
        else
        {
            _quotas.Remove(key);
        }
    }

    private void ApplyDownloadSuccessQuota(string email)
    {
        lock (_sync)
        {
            var key = QuotaKey(email);
            if (!_quotas.TryGetValue(key, out var current) || !current.Known) return;
            var remaining = Math.Max(0, current.Remaining - 1);
            _quotas[key] = current with { Remaining = remaining };
            if (remaining <= 0) _exhausted.Add(key);
            else _exhausted.Remove(key);
            if (_profile != null && EmailsEqual(_profile.Email, email))
                _profile = _profile with { QuotaKnown = true, DailyRemaining = remaining };
        }
    }

    private QuotaState GetQuota(string email)
    {
        lock (_sync)
        {
            return _quotas.TryGetValue(QuotaKey(email), out var quota)
                ? quota
                : new QuotaState(false, 0, 0);
        }
    }

    private bool IsExhausted(string email)
    {
        lock (_sync)
        {
            return _exhausted.Contains(QuotaKey(email));
        }
    }

    private void MarkExhausted(string email)
    {
        lock (_sync)
        {
            _exhausted.Add(QuotaKey(email));
        }
    }

    private bool IsLoggedInAs(string email)
    {
        lock (_sync)
        {
            return _session == SessionState.LoggedIn &&
                   _profile != null &&
                   EmailsEqual(_profile.Email, email);
        }
    }

    private DateTime GetProfileFetchedUtc()
    {
        lock (_sync) return _profileFetchedUtc;
    }

    private static ProfileInfo ParseProfile(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string GetString(string key) =>
            root.TryGetProperty(key, out var v)
                ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString())
                : "";

        int? GetInt(string key)
        {
            if (!root.TryGetProperty(key, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
            if (v.ValueKind == JsonValueKind.String &&
                int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return null;
        }

        var remaining = GetInt("daily_remaining");
        var allowed = GetInt("daily_allowed");
        var amount = GetInt("daily_amount");
        bool quotaKnown;
        if (root.TryGetProperty("quota_known", out var knownEl))
        {
            quotaKnown = knownEl.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => bool.TryParse(knownEl.GetString(), out var parsed) && parsed,
                _ => false,
            };
        }
        else
        {
            quotaKnown = remaining.HasValue && allowed.HasValue;
        }

        var email = GetString("email").Trim();
        var name = GetString("name").Trim();
        if (name.Length == 0) name = email;
        return new ProfileInfo(name, email, quotaKnown, remaining, allowed, amount);
    }

    private static string BuildLoginArgs(string email, string password, string domain)
    {
        var sb = new StringBuilder("login --email ");
        sb.Append(Cli.QuoteArg(email));
        sb.Append(" --password ");
        sb.Append(Cli.QuoteArg(password));
        if (!string.IsNullOrWhiteSpace(domain))
        {
            sb.Append(" --domain ");
            sb.Append(Cli.QuoteArg(domain.Trim()));
        }
        return sb.ToString();
    }

    private static string DescribeCliError(CliResult result, string? password)
    {
        var message = ExtractCliError(result, "", password);
        if (message.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
            message = message[6..].Trim();
        return message;
    }

    private static string ExtractCliError(CliResult result, string lastLine, string? password)
    {
        var stderrLines = (result.Stderr ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(CleanAnsi)
            .Where(l => l.Length > 0)
            .ToList();

        string? chosen = null;
        for (int i = stderrLines.Count - 1; i >= 0; i--)
        {
            var line = stderrLines[i];
            if (LooksLikeErrorLine(line))
            {
                chosen = line;
                break;
            }
        }
        if (chosen == null)
        {
            for (int i = stderrLines.Count - 1; i >= 0; i--)
            {
                if (!LooksLikeProgressLine(stderrLines[i]))
                {
                    chosen = stderrLines[i];
                    break;
                }
            }
        }
        if (chosen == null && !string.IsNullOrWhiteSpace(lastLine) && !LooksLikeProgressLine(lastLine))
            chosen = CleanAnsi(lastLine.Trim());
        if (chosen == null)
        {
            var stdoutLines = (result.Stdout ?? "")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (stdoutLines.Length > 0) chosen = CleanAnsi(stdoutLines[^1]);
        }
        if (chosen == null) chosen = $"退出码 {result.ExitCode}";

        return Clip(Sanitize(chosen, password), 320);
    }

    private static bool LooksLikeErrorLine(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("Error", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("error:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("✗") ||
               trimmed.StartsWith("×") ||
               trimmed.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("reached", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("rejected", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeProgressLine(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("Downloading:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Recorded ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Warning:", StringComparison.OrdinalIgnoreCase) ||
               PercentRegex.IsMatch(trimmed) && !trimmed.Contains("limit", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNotLoggedIn(CliResult result)
    {
        var text = (result.Stderr ?? "") + "\n" + (result.Stdout ?? "");
        return text.Contains("not logged in", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("session expired", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("please sign in", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsQuotaError(string message)
    {
        var text = message.ToLowerInvariant();
        if (text.Contains("daily limit") ||
            text.Contains("daily download limit") ||
            text.Contains("download limit") ||
            text.Contains("download quota") ||
            text.Contains("quota exceeded") ||
            text.Contains("quota reached") ||
            text.Contains("too many downloads"))
            return true;

        if ((text.Contains("limit reached") || text.Contains("limit exceeded")) &&
            (text.Contains("download") || text.Contains("daily") || text.Contains("today")))
            return true;

        if (text.Contains("下载额度") &&
            (text.Contains("用完") || text.Contains("不足") || text.Contains("上限") || text.Contains("限制")))
            return true;
        if (text.Contains("今日") && text.Contains("下载") &&
            (text.Contains("上限") || text.Contains("用完") || text.Contains("限制")))
            return true;
        return false;
    }

    private static bool LooksLikeNetworkError(string message)
    {
        var text = message.ToLowerInvariant();
        return text.Contains("network request") ||
               text.Contains("connection reset") ||
               text.Contains("connection refused") ||
               text.Contains("connection aborted") ||
               text.Contains("no such host") ||
               text.Contains("server misbehaving") ||
               text.Contains("unexpected eof") ||
               text.Contains("timed out") ||
               text.Contains("timeout") ||
               text.Contains("deadline exceeded") ||
               text.Contains("tls handshake") ||
               text.Contains("diamwall") ||
               text.Contains("bot protection") ||
               text.Contains("could not resolve") ||
               text.Contains("network is unreachable") ||
               text.Contains("check your connection");
    }

    private static bool LooksLikeDomainError(string message)
    {
        var text = message.ToLowerInvariant();
        return text.Contains("not usable") ||
               text.Contains("allowed z-library domain") ||
               text.Contains("domain is not configured") ||
               text.Contains("zlib_domain") ||
               text.Contains("redirects to") ||
               text.Contains("no usable domain");
    }

    private static bool LooksLikeSessionError(string message)
    {
        var text = message.ToLowerInvariant();
        return text.Contains("saved session expired") ||
               text.Contains("not logged in") ||
               text.Contains("invalid credentials") ||
               text.Contains("please login");
    }

    private static string CleanAnsi(string text) => AnsiRegex.Replace(text, "").Trim();

    private static string Sanitize(string? text, string? password)
    {
        var result = text ?? "";
        if (!string.IsNullOrEmpty(password))
            result = result.Replace(password, "***", StringComparison.Ordinal);
        return result;
    }

    private static string Clip(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        return text[..Math.Max(0, maxLength - 1)] + "…";
    }

    private static void AddDistinct(List<string> list, string value)
    {
        if (!list.Any(v => EmailsEqual(v, value))) list.Add(value);
    }

    private static string QuotaKey(string? email) => (email ?? "").Trim().ToLowerInvariant();

    private static bool EmailsEqual(string? a, string? b) =>
        string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    private void EnsureVaultWritableLocked()
    {
        if (_vaultLoadError != null) throw new InvalidOperationException(_vaultLoadError);
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }
}
