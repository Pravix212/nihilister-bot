using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Nihilister.Modules.Fortnite.Models;

namespace Nihilister.Modules.Fortnite.Services;

public sealed class FortniteEpicAuthService : INService
{
    private const string OAUTH_TOKEN_URL = "https://account-public-service-prod.ol.epicgames.com/account/api/oauth/token";
    private const string DEVICE_AUTH_START_URL = "https://account-public-service-prod.ol.epicgames.com/account/api/oauth/deviceAuthorization";
    private const string EXCHANGE_URL = "https://account-public-service-prod.ol.epicgames.com/account/api/oauth/exchange";
    private const string DEVICE_AUTH_BASE_URL = "https://account-public-service-prod.ol.epicgames.com/account/api/public/account";
    private const string MCP_BASE_URL = "https://fortnite-public-service-prod11.ol.epicgames.com/fortnite/api/game/v2/profile";

    // Public Epic Games auth clients (documented in EpicResearch / FortniteEndpointsDocumentation)
    // fortniteNewSwitchGameClient (supports device_code flow)
    private static readonly string SwitchBasicAuth = Convert.ToBase64String(
        Encoding.ASCII.GetBytes("98f7e42c2e3a4f86a74eb43fbb41ed39:0a2449a2-001a-451e-afec-3e812901c4d7"));

    // fortniteAndroidGameClient (supports device_auth creation & Fortnite MCP QueryProfile)
    private static readonly string AndroidBasicAuth = Convert.ToBase64String(
        Encoding.ASCII.GetBytes("3f69e56c7649492c8cc29f1af08a8a12:b51ee9cb12234f50a69efa67ef53812e"));

    // Fallback: fortniteIOSGameClient
    private static readonly string IosBasicAuth = Convert.ToBase64String(
        Encoding.ASCII.GetBytes("3446cd72694c4a4485d81b77adbb2141:9209d4a5e25a457fb9b07489d313b41a"));

    private readonly string _accountsPath = Path.Combine("data", "fortnite_accounts.json");
    private readonly string _keyPath = Path.Combine("data", "fortnite_key.bin");

    private readonly IHttpClientFactory _httpFactory;
    private readonly Lock _fileLock = new();
    private readonly byte[] _encryptionKey;

    private Dictionary<ulong, FortniteLinkedAccount> _accounts = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, (string AccessToken, DateTime ExpiresAt, string AccountId, string DisplayName)> _tokenCache = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, CancellationTokenSource> _activeLoginPolls = new();

    private static readonly string[] CosmeticPrefixes =
    [
        "AthenaCharacter:",
        "AthenaBackpack:",
        "AthenaPickaxe:",
        "AthenaGlider:",
        "AthenaDance:",
        "AthenaItemWrap:",
        "AthenaSkyDiveContrail:",
        "AthenaLoadingScreen:",
        "AthenaMusicPack:",
    ];

    public FortniteEpicAuthService(IHttpClientFactory httpFactory)
    {
        _httpFactory = httpFactory;
        Directory.CreateDirectory("data");
        _encryptionKey = LoadOrCreateKey();
        LoadAccounts();
    }

    // ========================================================================
    // Account Persistence & AES-256-GCM Encryption
    // ========================================================================

    private byte[] LoadOrCreateKey()
    {
        if (File.Exists(_keyPath))
        {
            var existing = File.ReadAllBytes(_keyPath);
            if (existing.Length == 32)
                return existing;
        }

        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(_keyPath, key);
        return key;
    }

    private string Encrypt(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return string.Empty;

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plainBytes.Length];

        using var aes = new AesGcm(_encryptionKey, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        var combined = new byte[nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, combined, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, combined, nonce.Length + tag.Length, cipher.Length);
        return Convert.ToBase64String(combined);
    }

    private string Decrypt(string encoded)
    {
        if (string.IsNullOrEmpty(encoded))
            return string.Empty;

        var combined = Convert.FromBase64String(encoded);
        if (combined.Length < 28)
            return string.Empty;

        var nonce = combined[..12];
        var tag = combined[12..28];
        var cipher = combined[28..];
        var plain = new byte[cipher.Length];

        using var aes = new AesGcm(_encryptionKey, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    private void LoadAccounts()
    {
        lock (_fileLock)
        {
            try
            {
                if (File.Exists(_accountsPath))
                {
                    var json = File.ReadAllText(_accountsPath);
                    _accounts = JsonConvert.DeserializeObject<Dictionary<ulong, FortniteLinkedAccount>>(json) ?? new();
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "FortniteEpicAuthService: failed to load fortnite_accounts.json");
                _accounts = new();
            }
        }
    }

    private void SaveAccounts()
    {
        lock (_fileLock)
        {
            Directory.CreateDirectory("data");
            File.WriteAllText(_accountsPath, JsonConvert.SerializeObject(_accounts, Formatting.Indented));
        }
    }

    public FortniteLinkedAccount? GetLinkedAccount(ulong discordUserId)
    {
        lock (_fileLock)
            return _accounts.TryGetValue(discordUserId, out var acc) ? acc : null;
    }

    public void LinkUsernameOnly(ulong discordUserId, string epicAccountId, string displayName)
    {
        lock (_fileLock)
        {
            if (_accounts.TryGetValue(discordUserId, out var existing) && existing.IsOAuthLinked)
            {
                // Preserve existing OAuth link if same account, otherwise overwrite with username link
                if (existing.EpicAccountId.Equals(epicAccountId, StringComparison.OrdinalIgnoreCase))
                {
                    existing.DisplayName = displayName;
                    SaveAccounts();
                    return;
                }
            }

            _accounts[discordUserId] = new FortniteLinkedAccount
            {
                DiscordUserId = discordUserId,
                EpicAccountId = epicAccountId,
                DisplayName = displayName,
                IsOAuthLinked = false,
                LinkedAt = DateTime.UtcNow
            };
        }
        _tokenCache.TryRemove(discordUserId, out _);
        SaveAccounts();
    }

    public async Task<bool> UnlinkAccountAsync(ulong discordUserId)
    {
        FortniteLinkedAccount? existing;
        lock (_fileLock)
        {
            if (!_accounts.TryGetValue(discordUserId, out existing))
                return false;
            _accounts.Remove(discordUserId);
        }

        SaveAccounts();
        _tokenCache.TryRemove(discordUserId, out _);

        // Best-effort revoke device_auth on Epic's servers
        if (existing.IsOAuthLinked && !string.IsNullOrWhiteSpace(existing.EncryptedDeviceId))
        {
            try
            {
                var deviceId = Decrypt(existing.EncryptedDeviceId);
                var secret = Decrypt(existing.EncryptedSecret);
                var tok = await RedeemDeviceAuthAsync(existing.EpicAccountId, deviceId, secret);
                if (!string.IsNullOrWhiteSpace(tok?.AccessToken))
                {
                    using var http = CreateClient();
                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tok.AccessToken);
                    await http.DeleteAsync($"{DEVICE_AUTH_BASE_URL}/{existing.EpicAccountId}/deviceAuth/{deviceId}");
                }
            }
            catch
            {
                // Ignore revocation errors during logout
            }
        }

        return true;
    }

    // ========================================================================
    // 1-Click Epic Games Device Code OAuth Flow
    // ========================================================================

    private HttpClient CreateClient()
    {
        var http = _httpFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(25);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Fortnite/++Fortnite+Release-31.00-CL-35404393 Android/14");
        return http;
    }

    public async Task<(bool Success, string? Error, EpicDeviceCodeSession? Session)> StartDeviceCodeLoginAsync(ulong discordUserId)
    {
        // Cancel any previous pending login poll for this user
        CancelPendingLogin(discordUserId);

        try
        {
            using var http = CreateClient();

            // 1. Get Switch client_credentials token
            using var ccReq = new HttpRequestMessage(HttpMethod.Post, OAUTH_TOKEN_URL)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials"
                })
            };
            ccReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", SwitchBasicAuth);

            using var ccResp = await http.SendAsync(ccReq);
            var ccBody = await ccResp.Content.ReadAsStringAsync();
            if (!ccResp.IsSuccessStatusCode)
                return (false, $"Epic Games client auth failed (HTTP {(int)ccResp.StatusCode}).", null);

            var ccObj = JObject.Parse(ccBody);
            var ccToken = ccObj["access_token"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(ccToken))
                return (false, "Epic Games did not return a client access token.", null);

            // 2. Request deviceAuthorization code
            using var daReq = new HttpRequestMessage(HttpMethod.Post, DEVICE_AUTH_START_URL)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["prompt"] = "login"
                })
            };
            daReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ccToken);

            using var daResp = await http.SendAsync(daReq);
            var daBody = await daResp.Content.ReadAsStringAsync();
            if (!daResp.IsSuccessStatusCode)
                return (false, $"Failed to start Epic Games device login (HTTP {(int)daResp.StatusCode}).", null);

            var daObj = JObject.Parse(daBody);
            var session = new EpicDeviceCodeSession
            {
                DeviceCode = daObj["device_code"]?.Value<string>() ?? string.Empty,
                UserCode = daObj["user_code"]?.Value<string>() ?? string.Empty,
                VerificationUri = daObj["verification_uri"]?.Value<string>() ?? "https://www.epicgames.com/activate",
                VerificationUriComplete = daObj["verification_uri_complete"]?.Value<string>() ?? string.Empty,
                ExpiresIn = daObj["expires_in"]?.Value<int>() ?? 600,
                Interval = Math.Max(5, daObj["interval"]?.Value<int>() ?? 10)
            };

            if (string.IsNullOrWhiteSpace(session.DeviceCode) || string.IsNullOrWhiteSpace(session.VerificationUriComplete))
                return (false, "Epic Games returned an incomplete login session.", null);

            return (true, null, session);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "FortniteEpicAuthService: StartDeviceCodeLoginAsync failed");
            return (false, $"Error connecting to Epic Games: {ex.Message}", null);
        }
    }

    public CancellationTokenSource RegisterLoginPoll(ulong discordUserId)
    {
        CancelPendingLogin(discordUserId);
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _activeLoginPolls[discordUserId] = cts;
        return cts;
    }

    public void CancelPendingLogin(ulong discordUserId)
    {
        if (_activeLoginPolls.TryRemove(discordUserId, out var existing))
        {
            try { existing.Cancel(); existing.Dispose(); } catch { }
        }
    }

    public async Task<(bool Success, string? Error, FortniteLinkedAccount? Account)> PollAndCompleteLoginAsync(
        ulong discordUserId,
        EpicDeviceCodeSession session,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Min(session.ExpiresIn, 300));
        var delayMs = Math.Clamp(session.Interval, 5, 15) * 1000;

        try
        {
            using var http = CreateClient();
            EpicTokenResponse? switchToken = null;

            // Poll until user confirms login on epicgames.com/activate
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(delayMs, ct);

                using var pollReq = new HttpRequestMessage(HttpMethod.Post, OAUTH_TOKEN_URL)
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["grant_type"] = "device_code",
                        ["device_code"] = session.DeviceCode
                    })
                };
                pollReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", SwitchBasicAuth);

                using var pollResp = await http.SendAsync(pollReq, ct);
                var pollBody = await pollResp.Content.ReadAsStringAsync(ct);

                if (pollResp.IsSuccessStatusCode)
                {
                    switchToken = JsonConvert.DeserializeObject<EpicTokenResponse>(pollBody);
                    if (!string.IsNullOrWhiteSpace(switchToken?.AccessToken))
                        break;
                }
                else
                {
                    var err = JsonConvert.DeserializeObject<EpicTokenResponse>(pollBody);
                    var code = err?.ErrorCode ?? string.Empty;
                    if (code.Contains("authorization_pending", StringComparison.OrdinalIgnoreCase)
                        || code.Contains("slow_down", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (code.Contains("expired", StringComparison.OrdinalIgnoreCase))
                        return (false, "Login link expired before you confirmed it. Run `.fnlogin` again.", null);

                    return (false, err?.ErrorMessage ?? $"Epic login failed ({code}).", null);
                }
            }

            if (switchToken is null || string.IsNullOrWhiteSpace(switchToken.AccessToken))
                return (false, "Login timed out. Run `.fnlogin` again when ready.", null);

            // Exchange Switch token -> Android (or iOS fallback) token to create persistent device_auth
            var (exOk, exErr, targetToken) = await ExchangeToGameClientAsync(http, switchToken.AccessToken, ct);
            if (!exOk || targetToken is null)
                return (false, exErr ?? "Failed to exchange Epic Games login token.", null);

            // Create persistent device_auth
            using var daReq = new HttpRequestMessage(HttpMethod.Post, $"{DEVICE_AUTH_BASE_URL}/{targetToken.AccountId}/deviceAuth")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            daReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetToken.AccessToken);

            using var daResp = await http.SendAsync(daReq, ct);
            var daBody = await daResp.Content.ReadAsStringAsync(ct);
            if (!daResp.IsSuccessStatusCode)
                return (false, $"Failed to create persistent Epic device auth (HTTP {(int)daResp.StatusCode}).", null);

            var daJson = JObject.Parse(daBody);
            var deviceId = daJson["deviceId"]?.Value<string>() ?? string.Empty;
            var secret = daJson["secret"]?.Value<string>() ?? string.Empty;
            var accountId = daJson["accountId"]?.Value<string>() ?? targetToken.AccountId;
            var displayName = !string.IsNullOrWhiteSpace(targetToken.DisplayName)
                ? targetToken.DisplayName
                : switchToken.DisplayName;

            if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(secret))
                return (false, "Epic Games returned invalid device credentials.", null);

            var record = new FortniteLinkedAccount
            {
                DiscordUserId = discordUserId,
                EpicAccountId = accountId,
                DisplayName = displayName,
                IsOAuthLinked = true,
                EncryptedDeviceId = Encrypt(deviceId),
                EncryptedSecret = Encrypt(secret),
                LinkedAt = DateTime.UtcNow
            };

            lock (_fileLock)
                _accounts[discordUserId] = record;
            SaveAccounts();

            var exp = targetToken.ExpiresAt ?? DateTime.UtcNow.AddSeconds(Math.Max(60, targetToken.ExpiresIn));
            _tokenCache[discordUserId] = (targetToken.AccessToken, exp, accountId, displayName);

            return (true, null, record);
        }
        catch (OperationCanceledException)
        {
            return (false, "Login cancelled or timed out.", null);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "FortniteEpicAuthService: PollAndCompleteLoginAsync error");
            return (false, $"Login failed: {ex.Message}", null);
        }
        finally
        {
            _activeLoginPolls.TryRemove(discordUserId, out _);
        }
    }

    private async Task<(bool Success, string? Error, EpicTokenResponse? Token)> ExchangeToGameClientAsync(
        HttpClient http,
        string sourceAccessToken,
        CancellationToken ct)
    {
        // Request exchange code
        using var exReq = new HttpRequestMessage(HttpMethod.Get, EXCHANGE_URL);
        exReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sourceAccessToken);

        using var exResp = await http.SendAsync(exReq, ct);
        var exBody = await exResp.Content.ReadAsStringAsync(ct);
        if (!exResp.IsSuccessStatusCode)
            return (false, $"Failed to create Epic exchange code (HTTP {(int)exResp.StatusCode}).", null);

        var code = JObject.Parse(exBody)["code"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(code))
            return (false, "Epic did not return an exchange code.", null);

        // Try Android client first, then iOS fallback
        foreach (var basicAuth in new[] { AndroidBasicAuth, IosBasicAuth })
        {
            using var tokReq = new HttpRequestMessage(HttpMethod.Post, OAUTH_TOKEN_URL)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "exchange_code",
                    ["exchange_code"] = code
                })
            };
            tokReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuth);

            using var tokResp = await http.SendAsync(tokReq, ct);
            var tokBody = await tokResp.Content.ReadAsStringAsync(ct);
            if (tokResp.IsSuccessStatusCode)
            {
                var tok = JsonConvert.DeserializeObject<EpicTokenResponse>(tokBody);
                if (!string.IsNullOrWhiteSpace(tok?.AccessToken))
                    return (true, null, tok);
            }
        }

        return (false, "Could not redeem Epic Games exchange code.", null);
    }

    private async Task<EpicTokenResponse?> RedeemDeviceAuthAsync(string accountId, string deviceId, string secret)
    {
        using var http = CreateClient();

        foreach (var basicAuth in new[] { AndroidBasicAuth, IosBasicAuth })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, OAUTH_TOKEN_URL)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "device_auth",
                    ["account_id"] = accountId,
                    ["device_id"] = deviceId,
                    ["secret"] = secret
                })
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuth);

            using var resp = await http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode)
            {
                var tok = JsonConvert.DeserializeObject<EpicTokenResponse>(body);
                if (!string.IsNullOrWhiteSpace(tok?.AccessToken))
                    return tok;
            }
        }

        return null;
    }

    private async Task<(bool Success, string? Error, string AccessToken, string AccountId, string DisplayName)> GetValidSessionAsync(ulong discordUserId)
    {
        var acc = GetLinkedAccount(discordUserId);
        if (acc is null || !acc.IsOAuthLinked)
            return (false, "No Epic Games account is logged in. Use `.fnlogin` to sign in with Epic Games.", string.Empty, string.Empty, string.Empty);

        if (_tokenCache.TryGetValue(discordUserId, out var cached) && cached.ExpiresAt > DateTime.UtcNow.AddMinutes(2))
            return (true, null, cached.AccessToken, cached.AccountId, cached.DisplayName);

        string deviceId, secret;
        try
        {
            deviceId = Decrypt(acc.EncryptedDeviceId);
            secret = Decrypt(acc.EncryptedSecret);
        }
        catch
        {
            return (false, "Stored Epic credentials could not be decrypted. Please log in again with `.fnlogin`.", string.Empty, string.Empty, string.Empty);
        }

        var tok = await RedeemDeviceAuthAsync(acc.EpicAccountId, deviceId, secret);
        if (tok is null || string.IsNullOrWhiteSpace(tok.AccessToken))
            return (false, "Your Epic Games session has expired or was revoked. Please sign in again with `.fnlogin`.", string.Empty, string.Empty, string.Empty);

        var displayName = !string.IsNullOrWhiteSpace(tok.DisplayName) ? tok.DisplayName : acc.DisplayName;
        if (!string.Equals(displayName, acc.DisplayName, StringComparison.Ordinal))
        {
            lock (_fileLock)
            {
                if (_accounts.TryGetValue(discordUserId, out var stored))
                    stored.DisplayName = displayName;
            }
            SaveAccounts();
        }

        var exp = tok.ExpiresAt ?? DateTime.UtcNow.AddSeconds(Math.Max(60, tok.ExpiresIn));
        _tokenCache[discordUserId] = (tok.AccessToken, exp, acc.EpicAccountId, displayName);
        return (true, null, tok.AccessToken, acc.EpicAccountId, displayName);
    }

    // ========================================================================
    // MCP Profile Queries (athena & common_core)
    // ========================================================================

    private async Task<(bool Success, string? Error, JObject? Profile)> QueryProfileRawAsync(
        string accessToken,
        string accountId,
        string profileId)
    {
        try
        {
            using var http = CreateClient();
            var url = $"{MCP_BASE_URL}/{accountId}/client/QueryProfile?profileId={profileId}&rvn=-1";
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var resp = await http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                var errMsg = JObject.Parse(body)["errorMessage"]?.Value<string>()
                             ?? $"Epic MCP error (HTTP {(int)resp.StatusCode})";
                return (false, errMsg, null);
            }

            var root = JObject.Parse(body);
            var profile = root["profileChanges"]?[0]?["profile"] as JObject;
            if (profile is null)
                return (false, $"Epic did not return profile data for `{profileId}`.", null);

            return (true, null, profile);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "FortniteEpicAuthService: QueryProfile({ProfileId}) failed", profileId);
            return (false, $"Failed to query Epic profile `{profileId}`: {ex.Message}", null);
        }
    }

    public async Task<(bool Success, string? Error, FortniteLockerData? Locker)> GetRawLockerAsync(ulong discordUserId)
    {
        var session = await GetValidSessionAsync(discordUserId);
        if (!session.Success)
            return (false, session.Error, null);

        var (ok, err, profile) = await QueryProfileRawAsync(session.AccessToken, session.AccountId, "athena");
        if (!ok || profile is null)
            return (false, err, null);

        var locker = ParseAthenaProfile(profile, session.AccountId, session.DisplayName);
        return (true, null, locker);
    }

    public async Task<(bool Success, string? Error, FortniteAccountSummary? Summary)> GetAccountSummaryAsync(ulong discordUserId)
    {
        var session = await GetValidSessionAsync(discordUserId);
        if (!session.Success)
            return (false, session.Error, null);

        var ccTask = QueryProfileRawAsync(session.AccessToken, session.AccountId, "common_core");
        var athenaTask = QueryProfileRawAsync(session.AccessToken, session.AccountId, "athena");
        await Task.WhenAll(ccTask, athenaTask);

        var (ccOk, ccErr, ccProfile) = ccTask.Result;
        var (atOk, _, atProfile) = athenaTask.Result;

        if (!ccOk || ccProfile is null)
            return (false, ccErr ?? "Failed to load Epic Games account data.", null);

        var summary = new FortniteAccountSummary
        {
            AccountId = session.AccountId,
            DisplayName = session.DisplayName,
            AccountCreated = ccProfile["created"]?.Value<DateTime?>()
        };

        // Parse common_core V-Bucks items
        if (ccProfile["items"] is JObject ccItems)
        {
            foreach (var prop in ccItems.Properties())
            {
                if (prop.Value is not JObject item) continue;
                var templateId = item["templateId"]?.Value<string>() ?? string.Empty;
                var qty = item["quantity"]?.Value<int>() ?? 0;
                if (qty == 0) continue;

                if (templateId.StartsWith("Currency:Mtx", StringComparison.OrdinalIgnoreCase))
                {
                    var platform = item["attributes"]?["platform"]?.Value<string>() ?? "Shared";
                    if (templateId.Equals("Currency:MtxDebt", StringComparison.OrdinalIgnoreCase))
                    {
                        summary.TotalVBucks -= qty;
                        continue;
                    }

                    summary.TotalVBucks += qty;
                    if (templateId.Equals("Currency:MtxPurchased", StringComparison.OrdinalIgnoreCase))
                    {
                        summary.PurchasedVBucks += qty;
                        summary.VBucksByPlatform.TryGetValue(platform, out var pAmt);
                        summary.VBucksByPlatform[platform] = pAmt + qty;
                    }
                    else
                    {
                        summary.EarnedVBucks += qty;
                        summary.VBucksByPlatform.TryGetValue("Shared (Earned)", out var sAmt);
                        summary.VBucksByPlatform["Shared (Earned)"] = sAmt + qty;
                    }
                }
            }
        }

        // Parse common_core attributes
        var ccAttrs = ccProfile["stats"]?["attributes"] as JObject;
        if (ccAttrs is not null)
        {
            summary.CurrentMtxPlatform = ccAttrs["current_mtx_platform"]?.Value<string>() ?? "Unknown";
            summary.SupportACreatorCode = ccAttrs["mtx_affiliate"]?.Value<string>() ?? string.Empty;

            if (ccAttrs["mtx_purchase_history"] is JObject ph)
            {
                summary.RefundTicketsRemaining = ph["refundCredits"]?.Value<int>() ?? 0;
                summary.RefundsUsed = ph["refundsUsed"]?.Value<int>() ?? 0;
                if (ph["purchases"] is JArray purchases)
                {
                    summary.TotalPurchasesInHistory = purchases.Count;
                    long spent = 0;
                    foreach (var p in purchases)
                        spent += p["totalMtxPaid"]?.Value<long>() ?? 0;
                    summary.TotalVBucksSpentInHistory = spent;
                }
            }

            if (ccAttrs["gift_history"] is JObject gh)
            {
                summary.GiftsSent = gh["num_sent"]?.Value<int>() ?? 0;
                summary.GiftsReceived = gh["num_received"]?.Value<int>() ?? 0;
            }
        }

        // Merge athena stats
        if (atOk && atProfile is not null)
        {
            var athena = ParseAthenaProfile(atProfile, session.AccountId, session.DisplayName);
            summary.AccountLevel = athena.AccountLevel;
            summary.SeasonLevel = athena.SeasonLevel;
            summary.HasBattlePass = athena.HasBattlePass;
            summary.LifetimeWins = athena.LifetimeWins;
            summary.PastSeasonsCount = athena.PastSeasonsCount;
            summary.TotalCosmeticsOwned = athena.Items.Count;
            summary.OutfitsOwned = athena.Items.Count(i => i.TemplateId.StartsWith("AthenaCharacter:", StringComparison.OrdinalIgnoreCase));

            var atAttrs = atProfile["stats"]?["attributes"] as JObject;
            summary.BattlePassTier = atAttrs?["book_level"]?.Value<int>() ?? athena.SeasonLevel;
            summary.SeasonWins = atAttrs?["season_num_wins"]?.Value<int>() ?? 0;
        }

        return (true, null, summary);
    }

    private static FortniteLockerData ParseAthenaProfile(JObject profile, string accountId, string displayName)
    {
        var attrs = profile["stats"]?["attributes"] as JObject;
        var locker = new FortniteLockerData
        {
            AccountId = accountId,
            DisplayName = displayName,
            AccountLevel = attrs?["accountLevel"]?.Value<int>() ?? 0,
            SeasonLevel = attrs?["level"]?.Value<int>() ?? 0,
            HasBattlePass = attrs?["book_purchased"]?.Value<bool>() ?? false,
            LifetimeWins = attrs?["lifetime_wins"]?.Value<int>() ?? 0,
            PastSeasonsCount = (attrs?["past_seasons"] as JArray)?.Count ?? 0
        };

        if (profile["items"] is JObject items)
        {
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in items.Properties())
            {
                if (prop.Value is not JObject item) continue;
                var templateId = item["templateId"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(templateId)) continue;

                var matchedPrefix = CosmeticPrefixes.FirstOrDefault(p =>
                    templateId.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                if (matchedPrefix is null) continue;

                var cosmeticId = templateId[matchedPrefix.Length..];
                if (string.IsNullOrWhiteSpace(cosmeticId) || !seenIds.Add(cosmeticId))
                    continue;

                var isFav = item["attributes"]?["favorite"]?.Value<bool>() ?? false;
                locker.Items.Add(new FortniteOwnedCosmetic
                {
                    TemplateId = templateId,
                    CosmeticId = cosmeticId,
                    IsFavorite = isFav
                });
            }
        }

        return locker;
    }
}
