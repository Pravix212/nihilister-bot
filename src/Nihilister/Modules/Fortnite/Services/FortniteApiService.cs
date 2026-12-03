using System.Collections.Concurrent;
using Newtonsoft.Json;
using Nihilister.Modules.Fortnite.Models;

namespace Nihilister.Modules.Fortnite.Services;

public sealed class FortniteApiService : INService
{
    private const string BASE_URL = "https://fortnite-api.com";

    private readonly IBotCredsProvider _creds;
    private readonly IHttpClientFactory _httpFactory;

    // In-memory caches
    private readonly SemaphoreSlim _catalogLock = new(1, 1);
    private Dictionary<string, FnCosmetic>? _cosmeticsById;
    private List<FnCosmetic>? _cosmeticsList;
    private DateTime _catalogLoadedAt = DateTime.MinValue;

    private FnShopData? _cachedShop;
    private DateTime _shopLoadedAt = DateTime.MinValue;

    private FnMapData? _cachedMap;
    private DateTime _mapLoadedAt = DateTime.MinValue;

    private FnNewsData? _cachedNews;
    private DateTime _newsLoadedAt = DateTime.MinValue;

    // Notable exclusive / OG cosmetic IDs (lowercase)
    private static readonly HashSet<string> NotableExclusiveIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "cid_028_athena_commando_f",                  // Renegade Raider
        "cid_017_athena_commando_m",                  // Aerial Assault Trooper
        "cid_035_athena_commando_m_medieval",         // Black Knight
        "cid_052_athena_commando_f_psblue",           // Blue Team Leader
        "cid_085_athena_commando_m_twitch",           // Havoc
        "cid_114_athena_commando_f_tacticalwoodland", // Trailblazer
        "cid_175_athena_commando_m_celestial",        // Galaxy
        "cid_313_athena_commando_m_kpopfashion",      // IKONIK
        "cid_342_athena_commando_m_streetracermetallic", // Honor Guard
        "cid_371_athena_commando_m_speedymidnight",   // Stealth Reflex
        "cid_386_athena_commando_m_streetopsstealth", // Reflex
        "cid_434_athena_commando_f_stealthhonor",     // Wonder
        "cid_479_athena_commando_f_davinci",          // Glow
        "cid_516_athena_commando_m_blackwidowrogue",  // Rogue Spider Knight
        "cid_703_athena_commando_m_cyclone",          // Travis Scott
        "cid_704_athena_commando_f_lollipoplama",     // Astro Jack
        "cid_850_athena_commando_f_skullbritecube",   // Wildcat
        "cid_029_athena_commando_f_halloween",        // Ghoul Trooper
        "cid_030_athena_commando_m_halloween",        // Skull Trooper
        "pickaxe_id_013_teslacoil",                   // Raider's Revenge
        "pickaxe_id_294_candycane",                   // Merry Mint Axe
        "glider_id_001",                              // Aerial Assault One
        "glider_warthog",                             // Mako
        "eid_floss",                                  // Floss
        "eid_kpopdance03",                            // Scenario
        "eid_takethel",                               // Take the L
    };

    public FortniteApiService(IBotCredsProvider creds, IHttpClientFactory httpFactory)
    {
        _creds = creds;
        _httpFactory = httpFactory;
    }

    private string GetApiKey()
        => _creds.GetCreds().FortniteApiKey?.Trim() ?? string.Empty;

    private HttpClient CreateClient(bool includeAuth = false)
    {
        var http = _httpFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(25);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NihilisterBot/7.2.7");
        if (includeAuth)
        {
            var key = GetApiKey();
            if (!string.IsNullOrWhiteSpace(key))
                http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", key);
        }
        return http;
    }

    // ========================================================================
    // Player Stats (/v2/stats/br/v2)
    // ========================================================================

    public async Task<(bool Success, string? Error, FnStatsData? Data)> GetStatsByNameAsync(
        string epicName,
        string timeWindow = "lifetime",
        string? accountType = null,
        bool includeImage = true)
    {
        if (string.IsNullOrWhiteSpace(GetApiKey()))
            return (false, "Fortnite API key is not configured in `creds.yml`.", null);

        var url = $"{BASE_URL}/v2/stats/br/v2?name={Uri.EscapeDataString(epicName.Trim())}&timeWindow={Uri.EscapeDataString(timeWindow)}";
        if (!string.IsNullOrWhiteSpace(accountType))
            url += $"&accountType={Uri.EscapeDataString(accountType)}";
        if (includeImage)
            url += "&image=all";

        return await FetchStatsInternalAsync(url);
    }

    public async Task<(bool Success, string? Error, FnStatsData? Data)> GetStatsByAccountIdAsync(
        string accountId,
        string timeWindow = "lifetime",
        bool includeImage = true)
    {
        if (string.IsNullOrWhiteSpace(GetApiKey()))
            return (false, "Fortnite API key is not configured in `creds.yml`.", null);

        var url = $"{BASE_URL}/v2/stats/br/v2/{Uri.EscapeDataString(accountId.Trim())}?timeWindow={Uri.EscapeDataString(timeWindow)}";
        if (includeImage)
            url += "&image=all";

        return await FetchStatsInternalAsync(url);
    }

    private async Task<(bool Success, string? Error, FnStatsData? Data)> FetchStatsInternalAsync(string url)
    {
        try
        {
            using var http = CreateClient(includeAuth: true);
            using var resp = await http.GetAsync(url);
            var body = await resp.Content.ReadAsStringAsync();

            var parsed = JsonConvert.DeserializeObject<FnApiWrapper<FnStatsData>>(body);
            if (!resp.IsSuccessStatusCode || parsed?.Data is null)
            {
                var status = (int)resp.StatusCode;
                var msg = status switch
                {
                    403 => "This player's Fortnite stats are set to **Private**. They can enable them in Fortnite Settings → Account and Privacy → *Public Game Stats*.",
                    404 => "Could not find a Fortnite account with that name (or they haven't played any matches in this time window).",
                    401 => "Fortnite API key was rejected (401 Unauthorized).",
                    429 => "Fortnite API rate limit reached. Please try again in a few seconds.",
                    _ => parsed?.Error ?? $"Fortnite API error (HTTP {status})."
                };
                return (false, msg, null);
            }

            return (true, null, parsed.Data);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "FortniteApiService: error fetching stats");
            return (false, $"Failed to contact Fortnite API: {ex.Message}", null);
        }
    }

    // ========================================================================
    // BR Cosmetics Catalog (Cached 6 hours)
    // ========================================================================

    public async Task<Dictionary<string, FnCosmetic>> GetCosmeticsCatalogAsync()
    {
        if (_cosmeticsById is not null && DateTime.UtcNow - _catalogLoadedAt < TimeSpan.FromHours(6))
            return _cosmeticsById;

        await _catalogLock.WaitAsync();
        try
        {
            if (_cosmeticsById is not null && DateTime.UtcNow - _catalogLoadedAt < TimeSpan.FromHours(6))
                return _cosmeticsById;

            using var http = CreateClient(includeAuth: false);
            http.Timeout = TimeSpan.FromSeconds(45);
            // responseFlags=6 => gameplayTags (2) + shopHistory (4)
            var json = await http.GetStringAsync($"{BASE_URL}/v2/cosmetics/br?responseFlags=6");
            var parsed = JsonConvert.DeserializeObject<FnApiWrapper<List<FnCosmetic>>>(json);

            var dict = new Dictionary<string, FnCosmetic>(StringComparer.OrdinalIgnoreCase);
            var list = parsed?.Data ?? new List<FnCosmetic>();
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item.Id))
                    dict[item.Id] = item;
            }

            _cosmeticsById = dict;
            _cosmeticsList = list;
            _catalogLoadedAt = DateTime.UtcNow;
            Log.Information("FortniteApiService: cached {Count} BR cosmetics", dict.Count);
            return dict;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "FortniteApiService: failed to load cosmetics catalog");
            return _cosmeticsById ?? new Dictionary<string, FnCosmetic>(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _catalogLock.Release();
        }
    }

    public async Task<List<FnCosmetic>> SearchCosmeticsAsync(string query, int maxResults = 15)
    {
        await GetCosmeticsCatalogAsync();
        if (_cosmeticsList is null || _cosmeticsList.Count == 0)
            return new();

        var q = query.Trim();
        return _cosmeticsList
            .Where(c => !string.IsNullOrWhiteSpace(c.Name)
                        && (c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                            || c.Id.Equals(q, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(c => c.Name.Equals(q, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            .ThenBy(c => c.Type?.Value == "outfit" ? 0 : 1)
            .ThenBy(c => c.Name.Length)
            .Take(maxResults)
            .ToList();
    }

    // ========================================================================
    // Locker Resolution & Valuation
    // ========================================================================

    public async Task<(FortniteLockerData Enriched, FortniteLockerValuation Valuation)> AnalyzeLockerAsync(
        FortniteLockerData rawLocker)
    {
        var catalog = await GetCosmeticsCatalogAsync();
        var enrichedItems = new List<FortniteOwnedCosmetic>();
        var unmatched = 0;

        foreach (var raw in rawLocker.Items)
        {
            if (!catalog.TryGetValue(raw.CosmeticId, out var meta))
            {
                unmatched++;
                continue;
            }

            var category = NormalizeCategory(meta.Type?.Value, raw.TemplateId);
            var rarityValue = !string.IsNullOrWhiteSpace(meta.Series?.Value)
                ? NormalizeSeriesKey(meta.Series.Value)
                : (meta.Rarity?.Value?.ToLowerInvariant() ?? "common");
            var rarityDisplay = !string.IsNullOrWhiteSpace(meta.Series?.Value)
                ? meta.Series.Value
                : (meta.Rarity?.DisplayValue ?? "Common");

            var (source, isExclusive) = DetermineSourceAndExclusivity(meta);
            var estVBucks = EstimateItemVBucks(category, meta.Rarity?.Value?.ToLowerInvariant() ?? "common", rarityValue, source);

            int daysSinceSeen = -1;
            int shopCount = 0;
            if (meta.ShopHistory is { Count: > 0 })
            {
                shopCount = meta.ShopHistory.Count;
                var lastSeen = meta.ShopHistory.Max();
                daysSinceSeen = Math.Max(0, (int)(DateTime.UtcNow - lastSeen).TotalDays);
            }

            int.TryParse(meta.Introduction?.Chapter, out var chapter);
            int.TryParse(meta.Introduction?.Season, out var season);

            enrichedItems.Add(new FortniteOwnedCosmetic
            {
                TemplateId = raw.TemplateId,
                CosmeticId = meta.Id,
                Name = meta.Name,
                Description = meta.Description ?? string.Empty,
                Category = category,
                Rarity = rarityValue,
                RarityDisplay = rarityDisplay,
                IconUrl = meta.Images?.Icon ?? meta.Images?.SmallIcon ?? meta.Images?.Featured ?? string.Empty,
                FeaturedUrl = meta.Images?.Featured,
                IntroText = meta.Introduction?.Text,
                IntroChapter = chapter,
                IntroSeason = season,
                Source = source,
                EstimatedVBucks = estVBucks,
                DaysSinceLastSeen = daysSinceSeen,
                ShopAppearances = shopCount,
                IsFavorite = raw.IsFavorite,
                IsExclusive = isExclusive,
                RaritySortWeight = GetRaritySortWeight(rarityValue, isExclusive)
            });
        }

        // Sort: Exclusives & Highest rarity first, then Chapter 1/oldest, then name
        enrichedItems = enrichedItems
            .OrderByDescending(i => i.RaritySortWeight)
            .ThenBy(i => i.IntroChapter == 0 ? 99 : i.IntroChapter)
            .ThenBy(i => i.IntroSeason == 0 ? 99 : i.IntroSeason)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        rawLocker.Items = enrichedItems;
        rawLocker.UnmatchedItemCount = unmatched;

        // Build Valuation Breakdown
        var val = new FortniteLockerValuation
        {
            DisplayName = rawLocker.DisplayName,
            TotalCosmetics = enrichedItems.Count
        };

        // Add estimated value for each Battle Pass season owned (if user owns BP items from distinct seasons)
        var ownedBpSeasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in enrichedItems)
        {
            switch (item.Category)
            {
                case "outfit": val.OutfitsCount++; break;
                case "backpack": val.BackBlingsCount++; break;
                case "pickaxe": val.PickaxesCount++; break;
                case "glider": val.GlidersCount++; break;
                case "emote": val.EmotesCount++; break;
                case "wrap": val.WrapsCount++; break;
                default: val.OtherCount++; break;
            }

            if (item.IsExclusive) val.ExclusiveCount++;
            if (item.Source == "Battle Pass")
            {
                val.BattlePassCount++;
                if (item.IntroChapter > 0 && item.IntroSeason > 0)
                    ownedBpSeasons.Add($"C{item.IntroChapter}S{item.IntroSeason}");
            }
            else if (item.Source == "Item Shop")
            {
                val.ItemShopCount++;
            }

            val.ByRarity.TryGetValue(item.RarityDisplay, out var rCount);
            val.ByRarity[item.RarityDisplay] = rCount + 1;

            if (item.EstimatedVBucks > 0)
            {
                val.TotalEstimatedVBucks += item.EstimatedVBucks;
                val.VBucksByCategory.TryGetValue(item.Category, out var cVal);
                val.VBucksByCategory[item.Category] = cVal + item.EstimatedVBucks;
            }
        }

        // Battle Pass seasons valuation (950 V-Bucks per distinct season with BP cosmetics)
        if (ownedBpSeasons.Count > 0)
        {
            long bpVBucks = ownedBpSeasons.Count * 950L;
            val.TotalEstimatedVBucks += bpVBucks;
            val.VBucksByCategory["battlepass"] = bpVBucks;
        }

        val.RarestShopItems = enrichedItems
            .Where(i => i.Category == "outfit" && i.DaysSinceLastSeen > 0)
            .OrderByDescending(i => i.DaysSinceLastSeen)
            .Take(8)
            .ToList();

        val.NotableExclusives = enrichedItems
            .Where(i => i.IsExclusive && (i.Category == "outfit" || i.Category == "pickaxe" || i.Category == "emote" || i.Category == "glider"))
            .OrderByDescending(i => NotableExclusiveIds.Contains(i.CosmeticId))
            .ThenBy(i => i.IntroChapter == 0 ? 99 : i.IntroChapter)
            .ThenBy(i => i.IntroSeason == 0 ? 99 : i.IntroSeason)
            .Take(10)
            .ToList();

        return (rawLocker, val);
    }

    private static string NormalizeCategory(string? typeValue, string templateId)
    {
        var tv = typeValue?.ToLowerInvariant() ?? string.Empty;
        if (tv is "outfit" or "backpack" or "pickaxe" or "glider" or "emote" or "wrap" or "contrail" or "loadingscreen" or "music" or "spray" or "emoji" or "toy")
            return tv;

        if (templateId.StartsWith("AthenaCharacter:", StringComparison.OrdinalIgnoreCase)) return "outfit";
        if (templateId.StartsWith("AthenaBackpack:", StringComparison.OrdinalIgnoreCase)) return "backpack";
        if (templateId.StartsWith("AthenaPickaxe:", StringComparison.OrdinalIgnoreCase)) return "pickaxe";
        if (templateId.StartsWith("AthenaGlider:", StringComparison.OrdinalIgnoreCase)) return "glider";
        if (templateId.StartsWith("AthenaDance:", StringComparison.OrdinalIgnoreCase)) return "emote";
        if (templateId.StartsWith("AthenaItemWrap:", StringComparison.OrdinalIgnoreCase)) return "wrap";
        if (templateId.StartsWith("AthenaSkyDiveContrail:", StringComparison.OrdinalIgnoreCase)) return "contrail";
        if (templateId.StartsWith("AthenaLoadingScreen:", StringComparison.OrdinalIgnoreCase)) return "loadingscreen";
        if (templateId.StartsWith("AthenaMusicPack:", StringComparison.OrdinalIgnoreCase)) return "music";
        return "other";
    }

    private static string NormalizeSeriesKey(string seriesDisplay)
    {
        var s = seriesDisplay.ToLowerInvariant();
        if (s.Contains("marvel")) return "marvel";
        if (s.Contains("dc")) return "dc";
        if (s.Contains("icon")) return "icon";
        if (s.Contains("gaming")) return "gaminglegends";
        if (s.Contains("star wars")) return "starwars";
        if (s.Contains("dark")) return "dark";
        if (s.Contains("frozen")) return "frozen";
        if (s.Contains("lava")) return "lava";
        if (s.Contains("shadow")) return "shadow";
        if (s.Contains("slurp")) return "slurp";
        return "series";
    }

    private static (string Source, bool IsExclusive) DetermineSourceAndExclusivity(FnCosmetic meta)
    {
        var tags = meta.GameplayTags ?? new List<string>();
        bool inNotable = NotableExclusiveIds.Contains(meta.Id);

        if (tags.Any(t => t.Contains("CrewPack", StringComparison.OrdinalIgnoreCase)))
            return ("Fortnite Crew", true);

        if (tags.Any(t => t.Contains("BattlePass", StringComparison.OrdinalIgnoreCase)))
        {
            bool ogBp = meta.Introduction?.Chapter == "1";
            return ("Battle Pass", inNotable || ogBp);
        }

        if (tags.Any(t => t.Contains("StarterPack", StringComparison.OrdinalIgnoreCase)))
            return ("Starter Pack", true);

        if (tags.Any(t => t.Contains("Promo", StringComparison.OrdinalIgnoreCase)
                          || t.Contains("Platform", StringComparison.OrdinalIgnoreCase)
                          || t.Contains("Founders", StringComparison.OrdinalIgnoreCase)))
            return ("Exclusive", true);

        if (tags.Any(t => t.Contains("ItemShop", StringComparison.OrdinalIgnoreCase)) || meta.ShopHistory is { Count: > 0 })
            return ("Item Shop", inNotable);

        if (tags.Any(t => t.Contains("Challenge", StringComparison.OrdinalIgnoreCase)
                          || t.Contains("Event", StringComparison.OrdinalIgnoreCase)
                          || t.Contains("Winterfest", StringComparison.OrdinalIgnoreCase)))
            return ("Event / Free", inNotable);

        return (inNotable ? "Exclusive" : "Other", inNotable);
    }

    private static int EstimateItemVBucks(string category, string baseRarity, string seriesOrRarity, string source)
    {
        // Battle Pass items are accounted for per-season (950 V-Bucks/season) rather than individually.
        if (source is "Battle Pass" or "Event / Free")
            return 0;

        if (source == "Fortnite Crew")
            return category == "outfit" ? 1200 : 0;

        if (source == "Starter Pack")
            return category == "outfit" ? 600 : 0;

        if (source != "Item Shop" && source != "Exclusive")
            return 0;

        bool isSeries = seriesOrRarity is "marvel" or "dc" or "icon" or "gaminglegends" or "starwars" or "dark" or "frozen" or "lava" or "shadow" or "slurp" or "series";

        return category switch
        {
            "outfit" => baseRarity switch
            {
                "legendary" => 2000,
                "epic" => 1500,
                "rare" => 1200,
                "uncommon" => 800,
                _ => isSeries ? 1500 : 1200
            },
            "pickaxe" => baseRarity switch
            {
                "epic" or "legendary" => 1200,
                "rare" => 800,
                "uncommon" => 500,
                _ => isSeries ? 800 : 500
            },
            "glider" => baseRarity switch
            {
                "legendary" => 1500,
                "epic" => 1200,
                "rare" => 800,
                "uncommon" => 500,
                _ => isSeries ? 1000 : 500
            },
            "emote" => baseRarity switch
            {
                "epic" or "legendary" => 800,
                "rare" => 500,
                "uncommon" => 200,
                _ => isSeries ? 500 : 300
            },
            "wrap" => baseRarity switch
            {
                "epic" or "legendary" => 700,
                "rare" => 500,
                _ => 300
            },
            // Many back blings come bundled with outfits; estimate conservatively for standalone shop back blings
            "backpack" => source == "Item Shop" && baseRarity is "uncommon" or "rare" ? 200 : 0,
            "music" => 200,
            _ => 0
        };
    }

    private static int GetRaritySortWeight(string rarity, bool isExclusive)
    {
        int baseWeight = rarity switch
        {
            "legendary" => 90,
            "marvel" or "dc" or "starwars" or "gaminglegends" or "icon" => 85,
            "dark" or "frozen" or "lava" or "shadow" or "slurp" or "series" => 80,
            "epic" => 70,
            "rare" => 50,
            "uncommon" => 30,
            _ => 10
        };
        return isExclusive ? baseWeight + 25 : baseWeight;
    }

    // ========================================================================
    // Item Shop (/v2/shop)
    // ========================================================================

    public async Task<FnShopData?> GetShopAsync()
    {
        if (_cachedShop is not null && DateTime.UtcNow - _shopLoadedAt < TimeSpan.FromMinutes(15))
            return _cachedShop;

        try
        {
            using var http = CreateClient(includeAuth: false);
            var json = await http.GetStringAsync($"{BASE_URL}/v2/shop");
            var parsed = JsonConvert.DeserializeObject<FnApiWrapper<FnShopData>>(json);
            if (parsed?.Data is not null)
            {
                _cachedShop = parsed.Data;
                _shopLoadedAt = DateTime.UtcNow;
            }
            return _cachedShop;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "FortniteApiService: failed to load item shop");
            return _cachedShop;
        }
    }

    // ========================================================================
    // BR Map (/v1/map)
    // ========================================================================

    public async Task<FnMapData?> GetMapAsync()
    {
        if (_cachedMap is not null && DateTime.UtcNow - _mapLoadedAt < TimeSpan.FromHours(1))
            return _cachedMap;

        try
        {
            using var http = CreateClient(includeAuth: false);
            var json = await http.GetStringAsync($"{BASE_URL}/v1/map");
            var parsed = JsonConvert.DeserializeObject<FnApiWrapper<FnMapData>>(json);
            if (parsed?.Data is not null)
            {
                _cachedMap = parsed.Data;
                _mapLoadedAt = DateTime.UtcNow;
            }
            return _cachedMap;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "FortniteApiService: failed to load BR map");
            return _cachedMap;
        }
    }

    // ========================================================================
    // BR News (/v2/news/br)
    // ========================================================================

    public async Task<FnNewsData?> GetNewsAsync()
    {
        if (_cachedNews is not null && DateTime.UtcNow - _newsLoadedAt < TimeSpan.FromMinutes(15))
            return _cachedNews;

        try
        {
            using var http = CreateClient(includeAuth: false);
            var json = await http.GetStringAsync($"{BASE_URL}/v2/news/br");
            var parsed = JsonConvert.DeserializeObject<FnApiWrapper<FnNewsData>>(json);
            if (parsed?.Data is not null)
            {
                _cachedNews = parsed.Data;
                _newsLoadedAt = DateTime.UtcNow;
            }
            return _cachedNews;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "FortniteApiService: failed to load BR news");
            return _cachedNews;
        }
    }
}
