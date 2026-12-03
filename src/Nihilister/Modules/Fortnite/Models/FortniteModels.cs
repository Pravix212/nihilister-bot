using Newtonsoft.Json;

namespace Nihilister.Modules.Fortnite.Models;

// ============================================================================
// Persistent Account Linking (stored in data/fortnite_accounts.json, git-ignored)
// ============================================================================

public sealed class FortniteLinkedAccount
{
    public ulong DiscordUserId { get; set; }
    public string EpicAccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>True when authenticated via Epic Games OAuth Device Auth (unlocks Locker, V-Bucks, Account Info).</summary>
    public bool IsOAuthLinked { get; set; }

    /// <summary>AES-256-GCM encrypted Epic deviceId (base64).</summary>
    public string EncryptedDeviceId { get; set; } = string.Empty;

    /// <summary>AES-256-GCM encrypted Epic device secret (base64).</summary>
    public string EncryptedSecret { get; set; } = string.Empty;

    public DateTime LinkedAt { get; set; } = DateTime.UtcNow;
}

public sealed class EpicDeviceCodeSession
{
    public string DeviceCode { get; set; } = string.Empty;
    public string UserCode { get; set; } = string.Empty;
    public string VerificationUri { get; set; } = string.Empty;
    public string VerificationUriComplete { get; set; } = string.Empty;
    public int ExpiresIn { get; set; } = 600;
    public int Interval { get; set; } = 10;
}

public sealed class EpicTokenResponse
{
    [JsonProperty("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonProperty("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonProperty("expires_at")]
    public DateTime? ExpiresAt { get; set; }

    [JsonProperty("account_id")]
    public string AccountId { get; set; } = string.Empty;

    [JsonProperty("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonProperty("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonProperty("errorMessage")]
    public string? ErrorMessage { get; set; }
}

// ============================================================================
// Epic Games MCP Profile Summaries (athena + common_core)
// ============================================================================

public sealed class FortniteAccountSummary
{
    public string AccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public DateTime? AccountCreated { get; set; }

    // V-Bucks breakdown from common_core
    public int TotalVBucks { get; set; }
    public int PurchasedVBucks { get; set; }
    public int EarnedVBucks { get; set; } // Giveaway + Complimentary + Bonus
    public Dictionary<string, int> VBucksByPlatform { get; set; } = new();
    public string CurrentMtxPlatform { get; set; } = "Unknown";

    // Purchases & Gifting from common_core
    public int RefundTicketsRemaining { get; set; }
    public int RefundsUsed { get; set; }
    public int TotalPurchasesInHistory { get; set; }
    public long TotalVBucksSpentInHistory { get; set; }
    public int GiftsSent { get; set; }
    public int GiftsReceived { get; set; }
    public string SupportACreatorCode { get; set; } = string.Empty;

    // Battle Royale progression from athena
    public int AccountLevel { get; set; }
    public int SeasonLevel { get; set; }
    public int BattlePassTier { get; set; }
    public bool HasBattlePass { get; set; }
    public int LifetimeWins { get; set; }
    public int SeasonWins { get; set; }
    public int PastSeasonsCount { get; set; }
    public int TotalCosmeticsOwned { get; set; }
    public int OutfitsOwned { get; set; }
}

public sealed class FortniteLockerData
{
    public string AccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int AccountLevel { get; set; }
    public int SeasonLevel { get; set; }
    public bool HasBattlePass { get; set; }
    public int LifetimeWins { get; set; }
    public int PastSeasonsCount { get; set; }
    public List<FortniteOwnedCosmetic> Items { get; set; } = new();
    public int UnmatchedItemCount { get; set; }
}

public sealed class FortniteOwnedCosmetic
{
    public string TemplateId { get; set; } = string.Empty;
    public string CosmeticId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty; // outfit, backpack, pickaxe, glider, emote, wrap, contrail, loadingscreen, music
    public string Rarity { get; set; } = "common"; // legendary, epic, rare, uncommon, common, marvel, dc, icon, gaminglegends, starwars, dark, frozen, lava, shadow, slurp, lamborghini, etc.
    public string RarityDisplay { get; set; } = "Common";
    public string IconUrl { get; set; } = string.Empty;
    public string? FeaturedUrl { get; set; }
    public string? IntroText { get; set; }
    public int IntroChapter { get; set; }
    public int IntroSeason { get; set; }
    public string Source { get; set; } = "Unknown"; // Item Shop, Battle Pass, Crew, Starter Pack, Exclusive, Free
    public int EstimatedVBucks { get; set; }
    public int DaysSinceLastSeen { get; set; } = -1; // -1 = never in shop / non-shop
    public int ShopAppearances { get; set; }
    public bool IsFavorite { get; set; }
    public bool IsExclusive { get; set; }
    public int RaritySortWeight { get; set; }
}

public sealed class FortniteLockerValuation
{
    public string DisplayName { get; set; } = string.Empty;
    public int TotalCosmetics { get; set; }
    public long TotalEstimatedVBucks { get; set; }
    public double EstimatedUsd => Math.Round(TotalEstimatedVBucks * 0.00899, 2); // ~$8.99 per 1,000 V-Bucks
    public int OutfitsCount { get; set; }
    public int BackBlingsCount { get; set; }
    public int PickaxesCount { get; set; }
    public int GlidersCount { get; set; }
    public int EmotesCount { get; set; }
    public int WrapsCount { get; set; }
    public int OtherCount { get; set; }

    public int ExclusiveCount { get; set; }
    public int BattlePassCount { get; set; }
    public int ItemShopCount { get; set; }

    public Dictionary<string, int> ByRarity { get; set; } = new();
    public Dictionary<string, long> VBucksByCategory { get; set; } = new();
    public List<FortniteOwnedCosmetic> RarestShopItems { get; set; } = new();
    public List<FortniteOwnedCosmetic> NotableExclusives { get; set; } = new();
}

// ============================================================================
// Fortnite-API.com v2 / v1 Response Models
// ============================================================================

public sealed class FnApiWrapper<T>
{
    [JsonProperty("status")]
    public int Status { get; set; }

    [JsonProperty("error")]
    public string? Error { get; set; }

    [JsonProperty("data")]
    public T? Data { get; set; }
}

public sealed class FnStatsData
{
    [JsonProperty("account")]
    public FnAccountRef? Account { get; set; }

    [JsonProperty("battlePass")]
    public FnBattlePassInfo? BattlePass { get; set; }

    [JsonProperty("image")]
    public string? Image { get; set; }

    [JsonProperty("stats")]
    public FnStatsInputs? Stats { get; set; }
}

public sealed class FnAccountRef
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;
}

public sealed class FnBattlePassInfo
{
    [JsonProperty("level")]
    public int Level { get; set; }

    [JsonProperty("progress")]
    public int Progress { get; set; }
}

public sealed class FnStatsInputs
{
    [JsonProperty("all")]
    public FnStatsModes? All { get; set; }

    [JsonProperty("keyboardMouse")]
    public FnStatsModes? KeyboardMouse { get; set; }

    [JsonProperty("gamepad")]
    public FnStatsModes? Gamepad { get; set; }

    [JsonProperty("touch")]
    public FnStatsModes? Touch { get; set; }
}

public sealed class FnStatsModes
{
    [JsonProperty("overall")]
    public FnPlaylistStats? Overall { get; set; }

    [JsonProperty("solo")]
    public FnPlaylistStats? Solo { get; set; }

    [JsonProperty("duo")]
    public FnPlaylistStats? Duo { get; set; }

    [JsonProperty("trio")]
    public FnPlaylistStats? Trio { get; set; }

    [JsonProperty("squad")]
    public FnPlaylistStats? Squad { get; set; }

    [JsonProperty("ltm")]
    public FnPlaylistStats? Ltm { get; set; }
}

public sealed class FnPlaylistStats
{
    [JsonProperty("score")]
    public long Score { get; set; }

    [JsonProperty("scorePerMin")]
    public double ScorePerMin { get; set; }

    [JsonProperty("scorePerMatch")]
    public double ScorePerMatch { get; set; }

    [JsonProperty("wins")]
    public int Wins { get; set; }

    [JsonProperty("top3")]
    public int Top3 { get; set; }

    [JsonProperty("top5")]
    public int Top5 { get; set; }

    [JsonProperty("top6")]
    public int Top6 { get; set; }

    [JsonProperty("top10")]
    public int Top10 { get; set; }

    [JsonProperty("top12")]
    public int Top12 { get; set; }

    [JsonProperty("top25")]
    public int Top25 { get; set; }

    [JsonProperty("kills")]
    public int Kills { get; set; }

    [JsonProperty("killsPerMin")]
    public double KillsPerMin { get; set; }

    [JsonProperty("killsPerMatch")]
    public double KillsPerMatch { get; set; }

    [JsonProperty("deaths")]
    public int Deaths { get; set; }

    [JsonProperty("kd")]
    public double Kd { get; set; }

    [JsonProperty("matches")]
    public int Matches { get; set; }

    [JsonProperty("winRate")]
    public double WinRate { get; set; }

    [JsonProperty("minutesPlayed")]
    public long MinutesPlayed { get; set; }

    [JsonProperty("playersOutlived")]
    public long PlayersOutlived { get; set; }

    [JsonProperty("lastModified")]
    public DateTime? LastModified { get; set; }
}

public sealed class FnCosmetic
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("description")]
    public string? Description { get; set; }

    [JsonProperty("type")]
    public FnValuePair? Type { get; set; }

    [JsonProperty("rarity")]
    public FnValuePair? Rarity { get; set; }

    [JsonProperty("series")]
    public FnSeriesInfo? Series { get; set; }

    [JsonProperty("set")]
    public FnSetInfo? Set { get; set; }

    [JsonProperty("introduction")]
    public FnIntroInfo? Introduction { get; set; }

    [JsonProperty("images")]
    public FnCosmeticImages? Images { get; set; }

    [JsonProperty("variants")]
    public List<FnCosmeticVariant>? Variants { get; set; }

    [JsonProperty("gameplayTags")]
    public List<string>? GameplayTags { get; set; }

    [JsonProperty("shopHistory")]
    public List<DateTime>? ShopHistory { get; set; }

    [JsonProperty("added")]
    public DateTime? Added { get; set; }
}

public sealed class FnValuePair
{
    [JsonProperty("value")]
    public string Value { get; set; } = string.Empty;

    [JsonProperty("displayValue")]
    public string DisplayValue { get; set; } = string.Empty;

    [JsonProperty("backendValue")]
    public string BackendValue { get; set; } = string.Empty;
}

public sealed class FnSeriesInfo
{
    [JsonProperty("value")]
    public string Value { get; set; } = string.Empty;

    [JsonProperty("backendValue")]
    public string BackendValue { get; set; } = string.Empty;
}

public sealed class FnSetInfo
{
    [JsonProperty("value")]
    public string Value { get; set; } = string.Empty;

    [JsonProperty("text")]
    public string Text { get; set; } = string.Empty;
}

public sealed class FnIntroInfo
{
    [JsonProperty("chapter")]
    public string Chapter { get; set; } = string.Empty;

    [JsonProperty("season")]
    public string Season { get; set; } = string.Empty;

    [JsonProperty("text")]
    public string Text { get; set; } = string.Empty;

    [JsonProperty("backendValue")]
    public int BackendValue { get; set; }
}

public sealed class FnCosmeticImages
{
    [JsonProperty("smallIcon")]
    public string? SmallIcon { get; set; }

    [JsonProperty("icon")]
    public string? Icon { get; set; }

    [JsonProperty("featured")]
    public string? Featured { get; set; }
}

public sealed class FnCosmeticVariant
{
    [JsonProperty("channel")]
    public string Channel { get; set; } = string.Empty;

    [JsonProperty("type")]
    public string Type { get; set; } = string.Empty;

    [JsonProperty("options")]
    public List<FnVariantOption>? Options { get; set; }
}

public sealed class FnVariantOption
{
    [JsonProperty("tag")]
    public string Tag { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;
}

public sealed class FnShopData
{
    [JsonProperty("hash")]
    public string Hash { get; set; } = string.Empty;

    [JsonProperty("date")]
    public DateTime Date { get; set; }

    [JsonProperty("vbuckIcon")]
    public string? VbuckIcon { get; set; }

    [JsonProperty("entries")]
    public List<FnShopEntry> Entries { get; set; } = new();
}

public sealed class FnShopEntry
{
    [JsonProperty("regularPrice")]
    public int RegularPrice { get; set; }

    [JsonProperty("finalPrice")]
    public int FinalPrice { get; set; }

    [JsonProperty("devName")]
    public string? DevName { get; set; }

    [JsonProperty("offerId")]
    public string? OfferId { get; set; }

    [JsonProperty("giftable")]
    public bool Giftable { get; set; }

    [JsonProperty("refundable")]
    public bool Refundable { get; set; }

    [JsonProperty("layout")]
    public FnShopLayout? Layout { get; set; }

    [JsonProperty("bundle")]
    public FnShopBundle? Bundle { get; set; }

    [JsonProperty("brItems")]
    public List<FnCosmetic>? BrItems { get; set; }

    [JsonProperty("tracks")]
    public List<FnJamTrack>? Tracks { get; set; }

    [JsonProperty("instruments")]
    public List<FnSimpleItem>? Instruments { get; set; }

    [JsonProperty("cars")]
    public List<FnSimpleItem>? Cars { get; set; }

    [JsonProperty("legoKits")]
    public List<FnSimpleItem>? LegoKits { get; set; }

    public string GetDisplayName()
    {
        if (!string.IsNullOrWhiteSpace(Bundle?.Name))
            return Bundle.Name;
        if (BrItems is { Count: > 0 })
            return BrItems[0].Name;
        if (Tracks is { Count: > 0 })
            return $"{Tracks[0].Title} — {Tracks[0].Artist}";
        if (Cars is { Count: > 0 })
            return Cars[0].Name;
        if (Instruments is { Count: > 0 })
            return Instruments[0].Name;
        if (LegoKits is { Count: > 0 })
            return LegoKits[0].Name;
        return "Shop Item";
    }

    public string? GetImageUrl()
    {
        if (!string.IsNullOrWhiteSpace(Bundle?.Image))
            return Bundle.Image;
        if (BrItems is { Count: > 0 })
            return BrItems[0].Images?.Featured ?? BrItems[0].Images?.Icon ?? BrItems[0].Images?.SmallIcon;
        if (Tracks is { Count: > 0 })
            return Tracks[0].AlbumArt;
        if (Cars is { Count: > 0 })
            return Cars[0].Images?.Large ?? Cars[0].Images?.Small;
        if (Instruments is { Count: > 0 })
            return Instruments[0].Images?.Large ?? Instruments[0].Images?.Small;
        if (LegoKits is { Count: > 0 })
            return LegoKits[0].Images?.Large ?? LegoKits[0].Images?.Small;
        return null;
    }

    public string GetRarity()
    {
        if (BrItems is { Count: > 0 })
            return BrItems[0].Series?.Value?.ToLowerInvariant() ?? BrItems[0].Rarity?.Value?.ToLowerInvariant() ?? "rare";
        if (Cars is { Count: > 0 })
            return Cars[0].Rarity?.Value?.ToLowerInvariant() ?? "epic";
        return "rare";
    }
}

public sealed class FnShopLayout
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = "Featured";

    [JsonProperty("index")]
    public int Index { get; set; }

    [JsonProperty("rank")]
    public int Rank { get; set; }
}

public sealed class FnShopBundle
{
    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("info")]
    public string? Info { get; set; }

    [JsonProperty("image")]
    public string? Image { get; set; }
}

public sealed class FnJamTrack
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("title")]
    public string Title { get; set; } = string.Empty;

    [JsonProperty("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonProperty("albumArt")]
    public string? AlbumArt { get; set; }
}

public sealed class FnSimpleItem
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("rarity")]
    public FnValuePair? Rarity { get; set; }

    [JsonProperty("images")]
    public FnSimpleImages? Images { get; set; }
}

public sealed class FnSimpleImages
{
    [JsonProperty("small")]
    public string? Small { get; set; }

    [JsonProperty("large")]
    public string? Large { get; set; }
}

public sealed class FnMapData
{
    [JsonProperty("images")]
    public FnMapImages? Images { get; set; }

    [JsonProperty("pois")]
    public List<FnPoi>? Pois { get; set; }
}

public sealed class FnMapImages
{
    [JsonProperty("blank")]
    public string? Blank { get; set; }

    [JsonProperty("pois")]
    public string? Pois { get; set; }
}

public sealed class FnPoi
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;
}

public sealed class FnNewsData
{
    [JsonProperty("hash")]
    public string Hash { get; set; } = string.Empty;

    [JsonProperty("date")]
    public DateTime Date { get; set; }

    [JsonProperty("image")]
    public string? Image { get; set; }

    [JsonProperty("motds")]
    public List<FnNewsMotd>? Motds { get; set; }
}

public sealed class FnNewsMotd
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("title")]
    public string Title { get; set; } = string.Empty;

    [JsonProperty("tabTitle")]
    public string? TabTitle { get; set; }

    [JsonProperty("body")]
    public string Body { get; set; } = string.Empty;

    [JsonProperty("image")]
    public string? Image { get; set; }

    [JsonProperty("tileImage")]
    public string? TileImage { get; set; }
}
