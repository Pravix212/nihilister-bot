using System.Text;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Nihilister.Modules.Fortnite.Models;
using Nihilister.Modules.Fortnite.Services;

namespace Nihilister.Modules.Fortnite;

public sealed class Fortnite(
    FortniteApiService api,
    FortniteEpicAuthService epicAuth,
    FortniteImageService images) : NadekoModule
{
    private const int LOCKER_PAGE_SIZE = 30;
    private const int SHOP_PAGE_SIZE = 15;

    private static readonly Color FnBlue = new(0x2B, 0x9F, 0xF8);
    private static readonly Color FnGold = new(0xF5, 0xB8, 0x2E);
    private static readonly Color FnPurple = new(0x9B, 0x59, 0xB6);

    // ========================================================================
    // 1. Epic Games OAuth Login / Logout / Quick Link
    // ========================================================================

    [Cmd]
    public async Task FnLogin()
    {
        await ctx.Channel.TriggerTypingAsync();

        var (ok, err, session) = await epicAuth.StartDeviceCodeLoginAsync(ctx.User.Id);
        if (!ok || session is null)
        {
            await Response().Error($"❌ Could not start Epic Games login: {err}").SendAsync();
            return;
        }

        var loginEmbed = CreateEmbed()
            .WithColor(FnBlue)
            .WithTitle("🎮 Sign in with Epic Games")
            .WithDescription(
                "Click the button below to log in with your **Epic Games** account and link it to Nihilister.\n\n" +
                $"**Activation Code:** `{session.UserCode}`\n" +
                $"**Direct Link:** [epicgames.com/activate]({session.VerificationUriComplete})\n\n" +
                "• Unlocks `.fnlocker`, `.fnvalue`, `.fnaccount` (V-Bucks), and automatic `.fnstats`.\n" +
                "• Your device credentials are encrypted at rest and never shared.\n" +
                "• You can revoke access anytime with `.fnlogout`.\n" +
                $"• *This link expires in {Math.Min(session.ExpiresIn, 300) / 60} minutes.*")
            .WithFooter("Waiting for you to confirm login on Epic Games...");

        var components = new ComponentBuilder()
            .WithButton("Sign in with Epic Games", style: ButtonStyle.Link, url: session.VerificationUriComplete, emote: new Emoji("🔗"))
            .Build();

        IUserMessage promptMsg;
        bool sentViaDm = ctx.Channel is IDMChannel;

        if (sentViaDm)
        {
            promptMsg = await ctx.Channel.SendMessageAsync(embed: loginEmbed.Build(), components: components);
        }
        else
        {
            try
            {
                var dm = await ctx.User.CreateDMChannelAsync();
                promptMsg = await dm.SendMessageAsync(embed: loginEmbed.Build(), components: components);
                sentViaDm = true;
                await Response()
                    .Confirm("📬 I've sent your private **Epic Games login link** to your DMs! Click the link there to finish signing in.")
                    .SendAsync();
            }
            catch (HttpException)
            {
                await Response()
                    .Error("❌ I couldn't DM you the private Epic Games login link. Please enable **Direct Messages** from server members temporarily, or run `.fnlogin` directly in my DMs.")
                    .SendAsync();
                return;
            }
        }

        var cts = epicAuth.RegisterLoginPoll(ctx.User.Id);

        // Poll in background so we don't block the command handler thread
        _ = Task.Run(async () =>
        {
            var (loginOk, loginErr, account) = await epicAuth.PollAndCompleteLoginAsync(ctx.User.Id, session, cts.Token);
            try
            {
                if (loginOk && account is not null)
                {
                    var doneEmbed = CreateEmbed()
                        .WithOkColor()
                        .WithTitle("✅ Epic Games Account Linked!")
                        .WithDescription(
                            $"Successfully signed in as **{account.DisplayName}**!\n\n" +
                            "You can now use all Fortnite commands:\n" +
                            "• `.fnlocker` — Visual collage of your skins, pickaxes, emotes & more\n" +
                            "• `.fnvalue` — Estimated locker value & rarest skins breakdown\n" +
                            "• `.fnaccount` — Live V-Bucks balance, refund tickets & Battle Pass info\n" +
                            "• `.fnstats` — Lifetime & seasonal Battle Royale stats\n" +
                            "• `.fnlogout` — Unlink and revoke your session anytime")
                        .WithFooter($"Account ID: {MaskAccountId(account.EpicAccountId)}");

                    await promptMsg.ModifyAsync(m =>
                    {
                        m.Embed = doneEmbed.Build();
                        m.Components = new ComponentBuilder().Build();
                    });
                }
                else
                {
                    var failEmbed = CreateEmbed()
                        .WithErrorColor()
                        .WithTitle("❌ Epic Games Login Not Completed")
                        .WithDescription(loginErr ?? "Login timed out or failed. Run `.fnlogin` to try again.");

                    await promptMsg.ModifyAsync(m =>
                    {
                        m.Embed = failEmbed.Build();
                        m.Components = new ComponentBuilder().Build();
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Fortnite.FnLogin: failed updating login prompt message");
            }
        });
    }

    [Cmd]
    public async Task FnLogout()
    {
        epicAuth.CancelPendingLogin(ctx.User.Id);
        var removed = await epicAuth.UnlinkAccountAsync(ctx.User.Id);
        if (!removed)
        {
            await Response().Error("You don't have a linked Epic Games account.").SendAsync();
            return;
        }

        await Response()
            .Confirm("✅ Unlinked your Epic Games account and revoked the stored session.")
            .SendAsync();
    }

    [Cmd]
    public async Task FnLink([Leftover] string epicName)
    {
        if (string.IsNullOrWhiteSpace(epicName))
        {
            await Response().Error("Please provide your Epic Games display name. Example: `.fnlink Ninja`").SendAsync();
            return;
        }

        await ctx.Channel.TriggerTypingAsync();
        var (ok, err, stats) = await api.GetStatsByNameAsync(epicName.Trim(), "lifetime", includeImage: false);
        if (!ok || stats?.Account is null)
        {
            await Response().Error($"❌ Could not link **{epicName}**: {err}").SendAsync();
            return;
        }

        epicAuth.LinkUsernameOnly(ctx.User.Id, stats.Account.Id, stats.Account.Name);
        await Response()
            .Confirm($"✅ Linked your Discord profile to Epic username **{stats.Account.Name}** for `.fnstats`!\n" +
                     "*(Want `.fnlocker`, `.fnvalue`, and V-Bucks in `.fnaccount` too? Sign in with `.fnlogin`!)*")
            .SendAsync();
    }

    // ========================================================================
    // 2. Battle Royale Stats (.fnstats)
    // ========================================================================

    [Cmd]
    public async Task FnStats([Leftover] string? input = null)
    {
        await ctx.Channel.TriggerTypingAsync();

        string timeWindow = "lifetime";
        string? targetQuery = input?.Trim();

        // Parse optional trailing "season" or "lifetime" keyword
        if (!string.IsNullOrWhiteSpace(targetQuery))
        {
            var tokens = targetQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 1 && (tokens[0].Equals("season", StringComparison.OrdinalIgnoreCase)
                                       || tokens[0].Equals("lifetime", StringComparison.OrdinalIgnoreCase)))
            {
                timeWindow = tokens[0].ToLowerInvariant();
                targetQuery = null;
            }
            else if (tokens.Length >= 2 && (tokens[^1].Equals("season", StringComparison.OrdinalIgnoreCase)
                                            || tokens[^1].Equals("lifetime", StringComparison.OrdinalIgnoreCase)))
            {
                timeWindow = tokens[^1].ToLowerInvariant();
                targetQuery = string.Join(' ', tokens[..^1]);
            }
        }

        // Resolve player: mention -> linked account, empty -> caller's linked account, otherwise Epic username
        string? lookupAccountId = null;
        string? lookupName = null;

        if (string.IsNullOrWhiteSpace(targetQuery))
        {
            var linked = epicAuth.GetLinkedAccount(ctx.User.Id);
            if (linked is null)
            {
                await Response()
                    .Error("You haven't linked an Epic account yet! Use `.fnlogin` (full access) or `.fnlink <username>`, or pass a player name like `.fnstats Ninja`.")
                    .SendAsync();
                return;
            }
            lookupAccountId = linked.EpicAccountId;
            lookupName = linked.DisplayName;
        }
        else if (MentionUtils.TryParseUser(targetQuery, out var mentionedId))
        {
            var linked = epicAuth.GetLinkedAccount(mentionedId);
            if (linked is null)
            {
                await Response()
                    .Error("That user hasn't linked their Epic Games account yet.")
                    .SendAsync();
                return;
            }
            lookupAccountId = linked.EpicAccountId;
            lookupName = linked.DisplayName;
        }
        else
        {
            lookupName = targetQuery;
        }

        var (ok, err, lifetimeData) = !string.IsNullOrWhiteSpace(lookupAccountId)
            ? await api.GetStatsByAccountIdAsync(lookupAccountId, timeWindow, includeImage: true)
            : await api.GetStatsByNameAsync(lookupName!, timeWindow, includeImage: true);

        if (!ok || lifetimeData is null)
        {
            await Response().Error($"❌ {err}").SendAsync();
            return;
        }

        // Keep cached lifetime & season responses for smooth dropdown switching
        FnStatsData? cachedLifetime = timeWindow == "lifetime" ? lifetimeData : null;
        FnStatsData? cachedSeason = timeWindow == "season" ? lifetimeData : null;
        string resolvedId = lifetimeData.Account?.Id ?? lookupAccountId ?? string.Empty;
        string resolvedName = lifetimeData.Account?.Name ?? lookupName ?? "Player";

        string activeTab = timeWindow == "season" ? "season_overall" : "overall";
        var embed = BuildStatsEmbed(lifetimeData, activeTab, timeWindow);
        var menu = BuildStatsMenu(ctx.User.Id, activeTab);

        var inter = _inter.Create(
            ctx.User.Id,
            menu,
            async smc =>
            {
                var selected = smc.Data.Values.First();
                await smc.DeferAsync();

                FnStatsData? dataToUse;
                string windowLabel;

                if (selected == "season_overall")
                {
                    windowLabel = "season";
                    if (cachedSeason is null)
                    {
                        var res = !string.IsNullOrWhiteSpace(resolvedId)
                            ? await api.GetStatsByAccountIdAsync(resolvedId, "season", includeImage: true)
                            : await api.GetStatsByNameAsync(resolvedName, "season", includeImage: true);
                        cachedSeason = res.Success ? res.Data : null;
                    }
                    dataToUse = cachedSeason;
                }
                else
                {
                    windowLabel = "lifetime";
                    if (cachedLifetime is null)
                    {
                        var res = !string.IsNullOrWhiteSpace(resolvedId)
                            ? await api.GetStatsByAccountIdAsync(resolvedId, "lifetime", includeImage: true)
                            : await api.GetStatsByNameAsync(resolvedName, "lifetime", includeImage: true);
                        cachedLifetime = res.Success ? res.Data : null;
                    }
                    dataToUse = cachedLifetime;
                }

                var updatedEmbed = dataToUse is not null
                    ? BuildStatsEmbed(dataToUse, selected, windowLabel)
                    : CreateEmbed()
                        .WithErrorColor()
                        .WithTitle($"🎮 {resolvedName} — Current Season")
                        .WithDescription("No matches recorded for this time window yet.");

                var updatedMenu = BuildStatsMenu(ctx.User.Id, selected);
                await smc.Message.ModifyAsync(m =>
                {
                    m.Embed = updatedEmbed.Build();
                    m.Components = new ComponentBuilder().WithSelectMenu(updatedMenu).Build();
                });
            },
            singleUse: false);

        await Response().Embed(embed).Interactions(inter).SendAsync();
    }

    private SelectMenuBuilder BuildStatsMenu(ulong userId, string active)
    {
        return new SelectMenuBuilder()
            .WithCustomId($"fn_stats_tab:{userId}")
            .WithPlaceholder("Switch stats view...")
            .AddOption("📊 Lifetime Overall", "overall", "All modes combined (Lifetime)", isDefault: active == "overall")
            .AddOption("🗓️ Current Season", "season_overall", "All modes combined (Current Season)", isDefault: active == "season_overall")
            .AddOption("🧑 Solo", "solo", "Lifetime Solo stats", isDefault: active == "solo")
            .AddOption("👥 Duo", "duo", "Lifetime Duo stats", isDefault: active == "duo")
            .AddOption("🔫 Squad", "squad", "Lifetime Squad stats", isDefault: active == "squad")
            .AddOption("⌨️ By Input", "inputs", "Keyboard & Mouse vs Controller vs Touch", isDefault: active == "inputs");
    }

    private EmbedBuilder BuildStatsEmbed(FnStatsData data, string tab, string window)
    {
        var name = data.Account?.Name ?? "Player";
        var all = data.Stats?.All;

        var eb = CreateEmbed()
            .WithColor(FnBlue)
            .WithTitle($"🎮 {name} — Fortnite Battle Royale Stats");

        if (tab == "inputs")
        {
            eb.WithDescription($"**Input Breakdown** • Battle Pass Level `{data.BattlePass?.Level ?? 0}`");
            AddInputField(eb, "⌨️ Keyboard & Mouse", data.Stats?.KeyboardMouse?.Overall);
            AddInputField(eb, "🎮 Controller / Gamepad", data.Stats?.Gamepad?.Overall);
            AddInputField(eb, "📱 Touch / Mobile", data.Stats?.Touch?.Overall);
        }
        else
        {
            var (label, s) = tab switch
            {
                "solo"           => ("Solo (Lifetime)", all?.Solo),
                "duo"            => ("Duo (Lifetime)", all?.Duo),
                "squad"          => ("Squad (Lifetime)", all?.Squad),
                "season_overall" => ("Current Season (Overall)", all?.Overall),
                _                => ("Lifetime Overall", all?.Overall)
            };

            if (s is null)
            {
                eb.WithDescription($"No stats recorded for **{label}**.");
            }
            else
            {
                var hours = s.MinutesPlayed / 60.0;
                eb.WithDescription(
                    $"**{label}**  •  Battle Pass Lv. `{data.BattlePass?.Level ?? 0}`  •  Playtime `{hours:N1} hrs`")
                  .AddField("🏆 Wins", $"`{s.Wins:N0}`\nWin Rate: **{s.WinRate:N2}%**", true)
                  .AddField("💀 Eliminations", $"`{s.Kills:N0}`\nK/D: **{s.Kd:N2}** ({s.KillsPerMatch:N2}/match)", true)
                  .AddField("🎯 Matches", $"`{s.Matches:N0}`\nDeaths: **{s.Deaths:N0}**", true)
                  .AddField("📈 Placements",
                      $"Top 3/5/10: `{s.Top3:N0}` / `{s.Top5:N0}` / `{s.Top10:N0}`\nTop 6/12/25: `{s.Top6:N0}` / `{s.Top12:N0}` / `{s.Top25:N0}`", true)
                  .AddField("⭐ Score & Survival",
                      $"Score: `{s.Score:N0}` (`{s.ScorePerMatch:N1}`/match)\nOutlived: `{s.PlayersOutlived:N0}`", true);
            }
        }

        if (!string.IsNullOrWhiteSpace(data.Image) && tab is "overall" or "season_overall")
            eb.WithImageUrl(data.Image);

        var lastMod = all?.Overall?.LastModified;
        eb.WithFooter(lastMod.HasValue
            ? $"Window: {window} • Last match: {lastMod.Value:MMM dd, yyyy} • Use dropdown to switch views"
            : $"Window: {window} • Powered by Fortnite-API.com");

        return eb;
    }

    private static void AddInputField(EmbedBuilder eb, string title, FnPlaylistStats? s)
    {
        if (s is null || s.Matches == 0)
        {
            eb.AddField(title, "*No matches played*", true);
            return;
        }

        eb.AddField(title,
            $"Wins: `{s.Wins:N0}` ({s.WinRate:N1}%)\n" +
            $"Kills: `{s.Kills:N0}` (K/D `{s.Kd:N2}`)\n" +
            $"Matches: `{s.Matches:N0}` (`{s.MinutesPlayed / 60.0:N1}h`)",
            true);
    }

    // ========================================================================
    // 3. Epic Account Info & V-Bucks (.fnaccount / .fnvbucks)
    // ========================================================================

    [Cmd]
    public async Task FnAccount(IUser? user = null)
    {
        var target = user ?? ctx.User;
        await ctx.Channel.TriggerTypingAsync();

        var (ok, err, summary) = await epicAuth.GetAccountSummaryAsync(target.Id);
        if (!ok || summary is null)
        {
            var hint = target.Id == ctx.User.Id
                ? $"❌ {err}"
                : $"❌ **{target.Username}** hasn't signed in with Epic Games (`.fnlogin`).";
            await Response().Error(hint).SendAsync();
            return;
        }

        var vbBreakdown = new StringBuilder();
        vbBreakdown.AppendLine($"**Total Balance:** `{summary.TotalVBucks:N0}` V-Bucks");
        vbBreakdown.AppendLine($"• Purchased: `{summary.PurchasedVBucks:N0}` • Earned/Shared: `{summary.EarnedVBucks:N0}`");
        if (summary.VBucksByPlatform.Count > 0)
        {
            var platParts = summary.VBucksByPlatform
                .OrderByDescending(kv => kv.Value)
                .Select(kv => $"{kv.Key}: `{kv.Value:N0}`");
            vbBreakdown.AppendLine($"• Platforms: {string.Join(" | ", platParts)}");
        }

        var eb = CreateEmbed()
            .WithColor(FnBlue)
            .WithAuthor($"{summary.DisplayName} — Epic Games Account", target.GetAvatarUrl() ?? target.GetDefaultAvatarUrl())
            .AddField("💰 V-Bucks Balance", vbBreakdown.ToString(), false)
            .AddField("🎖️ Battle Royale Progress",
                $"• **Account Level:** `{summary.AccountLevel:N0}`\n" +
                $"• **Season Level:** `{summary.SeasonLevel:N0}` (Tier `{summary.BattlePassTier}`)\n" +
                $"• **Battle Pass:** {(summary.HasBattlePass ? "✅ Owned" : "❌ Free Pass")}\n" +
                $"• **Lifetime Wins:** `{summary.LifetimeWins:N0}` (Season: `{summary.SeasonWins:N0}`)\n" +
                $"• **Seasons Played:** `{summary.PastSeasonsCount + 1}`",
                true)
            .AddField("🎒 Locker & History",
                $"• **Outfits Owned:** `{summary.OutfitsOwned:N0}`\n" +
                $"• **Total Cosmetics:** `{summary.TotalCosmeticsOwned:N0}`\n" +
                $"• **Refund Tickets:** `{summary.RefundTicketsRemaining}` / `3` *(used: {summary.RefundsUsed})*\n" +
                $"• **Gifts:** `{summary.GiftsSent}` sent • `{summary.GiftsReceived}` received\n" +
                $"• **Creator Code:** `{(string.IsNullOrWhiteSpace(summary.SupportACreatorCode) ? "None" : summary.SupportACreatorCode)}`",
                true)
            .WithFooter(
                $"Account ID: {MaskAccountId(summary.AccountId)}" +
                (summary.AccountCreated.HasValue ? $" • Created: {summary.AccountCreated.Value:MMM dd, yyyy}" : "") +
                $" • Active Platform: {summary.CurrentMtxPlatform}");

        await Response().Embed(eb).SendAsync();
    }

    // ========================================================================
    // 4. Visual Locker Collage (.fnlocker)
    // ========================================================================

    [Cmd]
    public async Task FnLocker([Leftover] string? input = null)
    {
        IUser target = ctx.User;
        string category = "outfit";

        if (!string.IsNullOrWhiteSpace(input))
        {
            var parts = input.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                if (MentionUtils.TryParseUser(part, out var uid))
                {
                    target = (ctx.Guild is not null ? await ctx.Guild.GetUserAsync(uid) : null)
                             ?? (IUser?)await ctx.Client.GetUserAsync(uid)
                             ?? ctx.User;
                }
                else
                {
                    var mapped = ParseLockerCategory(part);
                    if (mapped is not null)
                        category = mapped;
                }
            }
        }

        await ctx.Channel.TriggerTypingAsync();

        var (ok, err, rawLocker) = await epicAuth.GetRawLockerAsync(target.Id);
        if (!ok || rawLocker is null)
        {
            var hint = target.Id == ctx.User.Id
                ? $"❌ {err}"
                : $"❌ **{target.Username}** hasn't signed in with Epic Games (`.fnlogin`).";
            await Response().Error(hint).SendAsync();
            return;
        }

        var (locker, valuation) = await api.AnalyzeLockerAsync(rawLocker);
        await SendInteractiveLockerAsync(locker, valuation, category, page: 0);
    }

    private async Task SendInteractiveLockerAsync(
        FortniteLockerData locker,
        FortniteLockerValuation valuation,
        string initialCategory,
        int page)
    {
        string currentCategory = initialCategory;
        int currentPage = page;

        async Task<(EmbedBuilder Embed, MemoryStream ImageStream, ComponentBuilder Components)> RenderStateAsync()
        {
            var filtered = FilterLockerCategory(locker.Items, currentCategory);
            var totalPages = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)LOCKER_PAGE_SIZE));
            currentPage = Math.Clamp(currentPage, 0, totalPages - 1);

            var pageSlice = filtered.Skip(currentPage * LOCKER_PAGE_SIZE).Take(LOCKER_PAGE_SIZE).ToList();
            var catLabel = GetCategoryLabel(currentCategory);

            var imgStream = await images.RenderLockerGridAsync(
                locker.DisplayName,
                catLabel,
                pageSlice,
                filtered.Count,
                currentPage,
                totalPages,
                valuation.TotalEstimatedVBucks,
                valuation.EstimatedUsd);

            var eb = CreateEmbed()
                .WithColor(FnPurple)
                .WithTitle($"🎒 {locker.DisplayName}'s Fortnite Locker — {catLabel}")
                .WithDescription(
                    $"**{filtered.Count:N0}** {catLabel.ToLowerInvariant()}  •  " +
                    $"Total Cosmetics: **{valuation.TotalCosmetics:N0}**  •  " +
                    $"Est. Value: **{valuation.TotalEstimatedVBucks:N0} V-Bucks** (`~${valuation.EstimatedUsd:N2}`)")
                .WithImageUrl("attachment://locker.png")
                .WithFooter($"Page {currentPage + 1} / {totalPages} • Account Lv. {locker.AccountLevel:N0} • Use dropdown & buttons to browse");

            var cb = new ComponentBuilder()
                .WithSelectMenu(BuildLockerCategoryMenu(ctx.User.Id, currentCategory, valuation), row: 0)
                .WithButton("◀ Prev", $"fn_locker_prev:{ctx.User.Id}", ButtonStyle.Secondary, disabled: currentPage <= 0, row: 1)
                .WithButton($"Page {currentPage + 1}/{totalPages}", $"fn_locker_noop:{ctx.User.Id}", ButtonStyle.Primary, disabled: true, row: 1)
                .WithButton("Next ▶", $"fn_locker_next:{ctx.User.Id}", ButtonStyle.Secondary, disabled: currentPage >= totalPages - 1, row: 1);

            return (eb, imgStream, cb);
        }

        var (firstEmbed, firstImg, _) = await RenderStateAsync();

        var catMenu = BuildLockerCategoryMenu(ctx.User.Id, currentCategory, valuation);
        var prevBtn = new ButtonBuilder("◀ Prev", $"fn_locker_prev:{ctx.User.Id}", ButtonStyle.Secondary, isDisabled: true);
        var nextBtn = new ButtonBuilder("Next ▶", $"fn_locker_next:{ctx.User.Id}", ButtonStyle.Secondary,
            isDisabled: FilterLockerCategory(locker.Items, currentCategory).Count <= LOCKER_PAGE_SIZE);

        async Task HandleUpdateAsync(SocketMessageComponent smc)
        {
            await smc.DeferAsync();
            var (newEmbed, newImg, newCb) = await RenderStateAsync();
            await using (newImg)
            {
                await smc.Message.ModifyAsync(m =>
                {
                    m.Embed = newEmbed.Build();
                    m.Attachments = new[] { new FileAttachment(newImg, "locker.png") };
                    m.Components = newCb.Build();
                });
            }
        }

        var catInter = _inter.Create(ctx.User.Id, catMenu, async smc =>
        {
            currentCategory = smc.Data.Values.First();
            currentPage = 0;
            await HandleUpdateAsync(smc);
        }, singleUse: false);

        var prevInter = _inter.Create(ctx.User.Id, prevBtn, async smc =>
        {
            currentPage = Math.Max(0, currentPage - 1);
            await HandleUpdateAsync(smc);
        }, singleUse: false, clearAfter: false);

        var nextInter = _inter.Create(ctx.User.Id, nextBtn, async smc =>
        {
            currentPage++;
            await HandleUpdateAsync(smc);
        }, singleUse: false, clearAfter: false);

        await using (firstImg)
        {
            await Response()
                .File(firstImg, "locker.png")
                .Embed(firstEmbed)
                .Interactions(catInter, prevInter, nextInter)
                .SendAsync();
        }
    }

    private static SelectMenuBuilder BuildLockerCategoryMenu(ulong userId, string active, FortniteLockerValuation v)
    {
        return new SelectMenuBuilder()
            .WithCustomId($"fn_locker_cat:{userId}")
            .WithPlaceholder($"Category: {GetCategoryLabel(active)}")
            .AddOption($"👕 Outfits / Skins ({v.OutfitsCount})", "outfit", "All owned character outfits", isDefault: active == "outfit")
            .AddOption($"⛏️ Pickaxes ({v.PickaxesCount})", "pickaxe", "All owned harvesting tools", isDefault: active == "pickaxe")
            .AddOption($"🎒 Back Blings ({v.BackBlingsCount})", "backpack", "All owned back blings", isDefault: active == "backpack")
            .AddOption($"🪂 Gliders ({v.GlidersCount})", "glider", "All owned gliders", isDefault: active == "glider")
            .AddOption($"💃 Emotes ({v.EmotesCount})", "emote", "All owned dances & emotes", isDefault: active == "emote")
            .AddOption($"🎨 Wraps ({v.WrapsCount})", "wrap", "All owned weapon & vehicle wraps", isDefault: active == "wrap")
            .AddOption($"👑 Exclusives & OG ({v.ExclusiveCount})", "exclusive", "Exclusives, OG Chapter 1 & Crew items", isDefault: active == "exclusive")
            .AddOption($"⏳ Rarest Shop Items", "rarest", "Shop cosmetics unseen for the longest time", isDefault: active == "rarest");
    }

    private static List<FortniteOwnedCosmetic> FilterLockerCategory(List<FortniteOwnedCosmetic> items, string category)
    {
        return category switch
        {
            "exclusive" => items.Where(i => i.IsExclusive).ToList(),
            "rarest"    => items.Where(i => i.DaysSinceLastSeen > 0).OrderByDescending(i => i.DaysSinceLastSeen).ToList(),
            _           => items.Where(i => i.Category.Equals(category, StringComparison.OrdinalIgnoreCase)).ToList()
        };
    }

    private static string? ParseLockerCategory(string input) => input.ToLowerInvariant() switch
    {
        "skin" or "skins" or "outfit" or "outfits" => "outfit",
        "pickaxe" or "pickaxes" or "axe" or "harvesting" => "pickaxe",
        "backbling" or "backblings" or "backpack" or "backpacks" or "bb" => "backpack",
        "glider" or "gliders" => "glider",
        "emote" or "emotes" or "dance" or "dances" => "emote",
        "wrap" or "wraps" => "wrap",
        "exclusive" or "exclusives" or "og" or "rare" => "exclusive",
        "rarest" or "unseen" => "rarest",
        _ => null
    };

    private static string GetCategoryLabel(string cat) => cat switch
    {
        "outfit"    => "Outfits",
        "pickaxe"   => "Pickaxes",
        "backpack"  => "Back Blings",
        "glider"    => "Gliders",
        "emote"     => "Emotes",
        "wrap"      => "Wraps",
        "exclusive" => "Exclusives & OG",
        "rarest"    => "Rarest Shop Items",
        _           => "Cosmetics"
    };

    // ========================================================================
    // 5. Locker Value & Rarity Breakdown (.fnvalue / .lockervalue)
    // ========================================================================

    [Cmd]
    public async Task FnValue(IUser? user = null)
    {
        var target = user ?? ctx.User;
        await ctx.Channel.TriggerTypingAsync();

        var lockerTask = epicAuth.GetRawLockerAsync(target.Id);
        var accTask = epicAuth.GetAccountSummaryAsync(target.Id);
        await Task.WhenAll(lockerTask, accTask);

        var (ok, err, rawLocker) = lockerTask.Result;
        if (!ok || rawLocker is null)
        {
            var hint = target.Id == ctx.User.Id
                ? $"❌ {err}"
                : $"❌ **{target.Username}** hasn't signed in with Epic Games (`.fnlogin`).";
            await Response().Error(hint).SendAsync();
            return;
        }

        var (_, val) = await api.AnalyzeLockerAsync(rawLocker);
        var acc = accTask.Result.Success ? accTask.Result.Summary : null;

        var catLines = new StringBuilder();
        catLines.AppendLine($"👕 **Outfits:** `{val.OutfitsCount:N0}` *(~{val.VBucksByCategory.GetValueOrDefault("outfit"):N0} VB)*");
        catLines.AppendLine($"⛏️ **Pickaxes:** `{val.PickaxesCount:N0}` *(~{val.VBucksByCategory.GetValueOrDefault("pickaxe"):N0} VB)*");
        catLines.AppendLine($"🎒 **Back Blings:** `{val.BackBlingsCount:N0}` *(~{val.VBucksByCategory.GetValueOrDefault("backpack"):N0} VB)*");
        catLines.AppendLine($"🪂 **Gliders:** `{val.GlidersCount:N0}` *(~{val.VBucksByCategory.GetValueOrDefault("glider"):N0} VB)*");
        catLines.AppendLine($"💃 **Emotes:** `{val.EmotesCount:N0}` *(~{val.VBucksByCategory.GetValueOrDefault("emote"):N0} VB)*");
        catLines.AppendLine($"🎨 **Wraps:** `{val.WrapsCount:N0}` *(~{val.VBucksByCategory.GetValueOrDefault("wrap"):N0} VB)*");
        if (val.VBucksByCategory.TryGetValue("battlepass", out var bpVb) && bpVb > 0)
            catLines.AppendLine($"🎟️ **Battle Passes:** `~{bpVb:N0} VB`");

        var topRarities = val.ByRarity
            .OrderByDescending(kv => kv.Value)
            .Take(8)
            .Select(kv => $"• **{kv.Key}:** `{kv.Value:N0}`");

        var eb = CreateEmbed()
            .WithColor(FnGold)
            .WithAuthor($"{val.DisplayName}'s Fortnite Locker Value", target.GetAvatarUrl() ?? target.GetDefaultAvatarUrl())
            .WithDescription(
                $"### 💎 Estimated Locker Value: **{val.TotalEstimatedVBucks:N0} V-Bucks** (`~${val.EstimatedUsd:N2} USD`)\n" +
                $"**Total Cosmetics:** `{val.TotalCosmetics:N0}`  •  " +
                $"**Item Shop:** `{val.ItemShopCount:N0}`  •  " +
                $"**Battle Pass:** `{val.BattlePassCount:N0}`  •  " +
                $"**Exclusives/OG:** `{val.ExclusiveCount:N0}`")
            .AddField("📦 Category Breakdown", catLines.ToString(), true)
            .AddField("✨ Rarity & Series", string.Join("\n", topRarities), true);

        if (val.NotableExclusives.Count > 0)
        {
            var exList = string.Join(", ", val.NotableExclusives.Take(8).Select(i => $"**{i.Name}**"));
            eb.AddField("👑 Notable Exclusives & OG Cosmetics", exList, false);
        }

        if (val.RarestShopItems.Count > 0)
        {
            var rareLines = val.RarestShopItems.Take(5)
                .Select(i => $"• **{i.Name}** — `{i.DaysSinceLastSeen:N0}` days since last seen");
            eb.AddField("⏳ Rarest Shop Outfits Owned", string.Join("\n", rareLines), false);
        }

        if (acc is not null)
        {
            eb.AddField("🧾 Account Wallet & Purchase Log",
                $"Current V-Bucks: `{acc.TotalVBucks:N0}`  •  " +
                $"Logged Purchases: `{acc.TotalPurchasesInHistory:N0}` (`{acc.TotalVBucksSpentInHistory:N0}` VB)",
                false);
        }

        eb.WithFooter("Estimated using standard Fortnite Item Shop & Battle Pass V-Bucks pricing • Use .fnlocker to view images");
        await Response().Embed(eb).SendAsync();
    }

    // ========================================================================
    // 6. Live Item Shop (.fnshop)
    // ========================================================================

    [Cmd]
    public async Task FnShop([Leftover] string? sectionQuery = null)
    {
        await ctx.Channel.TriggerTypingAsync();

        var shop = await api.GetShopAsync();
        if (shop is null || shop.Entries.Count == 0)
        {
            await Response().Error("❌ Could not fetch today's Fortnite Item Shop.").SendAsync();
            return;
        }

        // Group shop entries by layout section name
        var sections = shop.Entries
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Layout?.Name) ? "Featured" : e.Layout!.Name)
            .OrderBy(g => g.Min(e => e.Layout?.Rank ?? 999))
            .ThenBy(g => g.Key)
            .ToList();

        // Pick starting section (prefer BR outfits/bundles over Jam Tracks if no query given)
        int selectedIdx = 0;
        if (!string.IsNullOrWhiteSpace(sectionQuery))
        {
            var foundIdx = sections.FindIndex(g => g.Key.Contains(sectionQuery.Trim(), StringComparison.OrdinalIgnoreCase));
            if (foundIdx >= 0) selectedIdx = foundIdx;
        }
        else
        {
            var brIdx = sections.FindIndex(g => !g.Key.Contains("Jam Track", StringComparison.OrdinalIgnoreCase)
                                                && g.Any(e => e.BrItems is { Count: > 0 } || e.Bundle is not null));
            if (brIdx >= 0) selectedIdx = brIdx;
        }

        // Discord select menu max 25 options
        var menuSections = sections.Take(25).ToList();
        if (selectedIdx >= menuSections.Count) selectedIdx = 0;

        int currentSecIdx = selectedIdx;
        int currentPage = 0;

        async Task<(EmbedBuilder Embed, MemoryStream ImageStream, ComponentBuilder Components)> RenderShopStateAsync()
        {
            var sec = menuSections[currentSecIdx];
            var secItems = sec.ToList();
            var totalPages = Math.Max(1, (int)Math.Ceiling(secItems.Count / (double)SHOP_PAGE_SIZE));
            currentPage = Math.Clamp(currentPage, 0, totalPages - 1);

            var slice = secItems.Skip(currentPage * SHOP_PAGE_SIZE).Take(SHOP_PAGE_SIZE).ToList();
            var img = await images.RenderShopGridAsync(sec.Key, shop.Date, slice, currentPage, totalPages);

            var listText = string.Join("\n", slice.Take(10).Select(e =>
                $"• **{e.GetDisplayName()}** — `{(e.FinalPrice > 0 ? $"{e.FinalPrice:N0} V-Bucks" : "Free")}`"));
            if (slice.Count > 10)
                listText += $"\n*...and {slice.Count - 10} more in the image below*";

            var eb = CreateEmbed()
                .WithColor(FnGold)
                .WithTitle($"🛒 Fortnite Item Shop — {sec.Key}")
                .WithDescription(listText)
                .WithImageUrl("attachment://shop.png")
                .WithFooter($"{shop.Date:MMMM dd, yyyy} • {shop.Entries.Count} total offers across {sections.Count} sections • Page {currentPage + 1}/{totalPages}");

            var cb = new ComponentBuilder()
                .WithSelectMenu(BuildShopSectionMenu(ctx.User.Id, menuSections, currentSecIdx), row: 0)
                .WithButton("◀ Prev", $"fn_shop_prev:{ctx.User.Id}", ButtonStyle.Secondary, disabled: currentPage <= 0, row: 1)
                .WithButton($"Page {currentPage + 1}/{totalPages}", $"fn_shop_noop:{ctx.User.Id}", ButtonStyle.Primary, disabled: true, row: 1)
                .WithButton("Next ▶", $"fn_shop_next:{ctx.User.Id}", ButtonStyle.Secondary, disabled: currentPage >= totalPages - 1, row: 1);

            return (eb, img, cb);
        }

        var (firstEmbed, firstImg, _) = await RenderShopStateAsync();

        var secMenu = BuildShopSectionMenu(ctx.User.Id, menuSections, currentSecIdx);
        var prevBtn = new ButtonBuilder("◀ Prev", $"fn_shop_prev:{ctx.User.Id}", ButtonStyle.Secondary, isDisabled: true);
        var nextBtn = new ButtonBuilder("Next ▶", $"fn_shop_next:{ctx.User.Id}", ButtonStyle.Secondary,
            isDisabled: menuSections[currentSecIdx].Count() <= SHOP_PAGE_SIZE);

        async Task HandleShopUpdateAsync(SocketMessageComponent smc)
        {
            await smc.DeferAsync();
            var (newEmbed, newImg, newCb) = await RenderShopStateAsync();
            await using (newImg)
            {
                await smc.Message.ModifyAsync(m =>
                {
                    m.Embed = newEmbed.Build();
                    m.Attachments = new[] { new FileAttachment(newImg, "shop.png") };
                    m.Components = newCb.Build();
                });
            }
        }

        var secInter = _inter.Create(ctx.User.Id, secMenu, async smc =>
        {
            if (int.TryParse(smc.Data.Values.First(), out var idx) && idx >= 0 && idx < menuSections.Count)
            {
                currentSecIdx = idx;
                currentPage = 0;
            }
            await HandleShopUpdateAsync(smc);
        }, singleUse: false);

        var prevInter = _inter.Create(ctx.User.Id, prevBtn, async smc =>
        {
            currentPage = Math.Max(0, currentPage - 1);
            await HandleShopUpdateAsync(smc);
        }, singleUse: false, clearAfter: false);

        var nextInter = _inter.Create(ctx.User.Id, nextBtn, async smc =>
        {
            currentPage++;
            await HandleShopUpdateAsync(smc);
        }, singleUse: false, clearAfter: false);

        await using (firstImg)
        {
            await Response()
                .File(firstImg, "shop.png")
                .Embed(firstEmbed)
                .Interactions(secInter, prevInter, nextInter)
                .SendAsync();
        }
    }

    private static SelectMenuBuilder BuildShopSectionMenu(
        ulong userId,
        List<IGrouping<string, FnShopEntry>> sections,
        int activeIdx)
    {
        var menu = new SelectMenuBuilder()
            .WithCustomId($"fn_shop_sec:{userId}")
            .WithPlaceholder($"Section: {sections[activeIdx].Key}");

        for (int i = 0; i < sections.Count; i++)
        {
            var name = sections[i].Key;
            var label = name.Length > 80 ? name[..78] + "…" : name;
            menu.AddOption(label, i.ToString(), $"{sections[i].Count()} offers", isDefault: i == activeIdx);
        }

        return menu;
    }

    // ========================================================================
    // 7. Cosmetic Search (.fncosmetic / .fnskin)
    // ========================================================================

    [Cmd]
    public async Task FnCosmetic([Leftover] string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            await Response().Error("Please specify a cosmetic name to search. Example: `.fnskin Renegade Raider`").SendAsync();
            return;
        }

        await ctx.Channel.TriggerTypingAsync();
        var matches = await api.SearchCosmeticsAsync(query, 15);
        if (matches.Count == 0)
        {
            await Response().Error($"❌ No Fortnite cosmetic found matching **{query}**.").SendAsync();
            return;
        }

        var first = matches[0];
        var eb = BuildCosmeticEmbed(first);

        if (matches.Count == 1)
        {
            await Response().Embed(eb).SendAsync();
            return;
        }

        var menu = new SelectMenuBuilder()
            .WithCustomId($"fn_cosmetic_pick:{ctx.User.Id}")
            .WithPlaceholder($"Found {matches.Count} matches — switch cosmetic...");

        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var typeDisp = m.Type?.DisplayValue ?? "Cosmetic";
            var rarDisp = m.Series?.Value ?? m.Rarity?.DisplayValue ?? "Common";
            var label = m.Name.Length > 80 ? m.Name[..78] + "…" : m.Name;
            menu.AddOption(label, i.ToString(), $"{rarDisp} {typeDisp}", isDefault: i == 0);
        }

        var inter = _inter.Create(ctx.User.Id, menu, async smc =>
        {
            await smc.DeferAsync();
            if (int.TryParse(smc.Data.Values.First(), out var idx) && idx >= 0 && idx < matches.Count)
            {
                var picked = matches[idx];
                var updatedMenu = new SelectMenuBuilder()
                    .WithCustomId($"fn_cosmetic_pick:{ctx.User.Id}")
                    .WithPlaceholder(picked.Name);
                for (int i = 0; i < matches.Count; i++)
                {
                    var m = matches[i];
                    var label = m.Name.Length > 80 ? m.Name[..78] + "…" : m.Name;
                    updatedMenu.AddOption(label, i.ToString(), $"{m.Series?.Value ?? m.Rarity?.DisplayValue} {m.Type?.DisplayValue}", isDefault: i == idx);
                }

                await smc.Message.ModifyAsync(msg =>
                {
                    msg.Embed = BuildCosmeticEmbed(picked).Build();
                    msg.Components = new ComponentBuilder().WithSelectMenu(updatedMenu).Build();
                });
            }
        }, singleUse: false);

        await Response().Embed(eb).Interactions(inter).SendAsync();
    }

    private EmbedBuilder BuildCosmeticEmbed(FnCosmetic c)
    {
        var rarityDisplay = c.Series?.Value ?? c.Rarity?.DisplayValue ?? "Common";
        var color = (c.Series?.Value ?? c.Rarity?.Value ?? "").ToLowerInvariant() switch
        {
            var s when s.Contains("legendary") => new Color(211, 120, 65),
            var s when s.Contains("epic")      => new Color(177, 91, 226),
            var s when s.Contains("rare")      => new Color(73, 172, 242),
            var s when s.Contains("uncommon")  => new Color(96, 170, 58),
            var s when s.Contains("marvel")    => new Color(197, 51, 52),
            var s when s.Contains("icon")      => new Color(54, 183, 183),
            var s when s.Contains("gaming")    => new Color(84, 71, 212),
            _                                  => FnBlue
        };

        var eb = CreateEmbed()
            .WithColor(color)
            .WithTitle($"{c.Name}")
            .WithDescription(string.IsNullOrWhiteSpace(c.Description) ? "*No description*" : $"*{c.Description}*")
            .AddField("Rarity", rarityDisplay, true)
            .AddField("Type", c.Type?.DisplayValue ?? "Unknown", true)
            .AddField("Set", c.Set?.Value ?? "None", true);

        if (!string.IsNullOrWhiteSpace(c.Introduction?.Text))
            eb.AddField("Introduced", c.Introduction.Text, true);

        if (c.ShopHistory is { Count: > 0 })
        {
            var lastSeen = c.ShopHistory.Max();
            var daysAgo = Math.Max(0, (int)(DateTime.UtcNow - lastSeen).TotalDays);
            eb.AddField("Item Shop History",
                $"Appearances: `{c.ShopHistory.Count}`\nLast seen: `{lastSeen:MMM dd, yyyy}` ({daysAgo:N0}d ago)",
                true);
        }
        else
        {
            eb.AddField("Item Shop History", "Not an Item Shop cosmetic", true);
        }

        if (c.Variants is { Count: > 0 })
        {
            var styleCount = c.Variants.Sum(v => v.Options?.Count ?? 0);
            eb.AddField("Selectable Styles", $"`{styleCount}` styles across `{c.Variants.Count}` channel(s)", true);
        }

        var img = c.Images?.Featured ?? c.Images?.Icon ?? c.Images?.SmallIcon;
        if (!string.IsNullOrWhiteSpace(img))
            eb.WithThumbnailUrl(img);

        eb.WithFooter($"ID: {c.Id} • Fortnite-API.com");
        return eb;
    }

    // ========================================================================
    // 8. Live Map, Random Drop & News (.fnmap / .fndrop / .fnnews)
    // ========================================================================

    [Cmd]
    public async Task FnMap()
    {
        await ctx.Channel.TriggerTypingAsync();
        var map = await api.GetMapAsync();
        if (map?.Images is null)
        {
            await Response().Error("❌ Could not fetch the current Fortnite map.").SendAsync();
            return;
        }

        var pois = map.Pois?.Where(p => !string.IsNullOrWhiteSpace(p.Name)).ToList() ?? new();

        var eb = CreateEmbed()
            .WithColor(FnBlue)
            .WithTitle("🗺️ Current Fortnite Battle Royale Map")
            .WithDescription(pois.Count > 0
                ? $"**{pois.Count} Named Locations:**\n{string.Join(" • ", pois.Select(p => p.Name))}"
                : "Current Battle Royale island map.")
            .WithImageUrl(map.Images.Pois ?? map.Images.Blank)
            .WithFooter("Click the button below to roll a random drop spot!");

        var dropBtn = new ButtonBuilder("🎲 Random Drop Spot", $"fn_map_drop:{ctx.User.Id}", ButtonStyle.Primary);
        var inter = _inter.Create(ctx.User.Id, dropBtn, async smc =>
        {
            if (pois.Count == 0)
            {
                await smc.RespondAsync("No named POIs available right now.", ephemeral: true);
                return;
            }
            var chosen = pois[Random.Shared.Next(pois.Count)];
            await smc.RespondAsync($"🪂 **{smc.User.Username}** — Where we droppin'? **👉 {chosen.Name}!**");
        }, singleUse: false, clearAfter: false);

        await Response().Embed(eb).Interactions(inter).SendAsync();
    }

    [Cmd]
    public async Task FnDrop()
    {
        var map = await api.GetMapAsync();
        var pois = map?.Pois?.Where(p => !string.IsNullOrWhiteSpace(p.Name)).ToList();
        if (pois is null || pois.Count == 0)
        {
            await Response().Error("❌ Could not fetch current Fortnite POIs.").SendAsync();
            return;
        }

        var chosen = pois[Random.Shared.Next(pois.Count)];
        var eb = CreateEmbed()
            .WithColor(FnGold)
            .WithTitle("🪂 Random Drop Spot")
            .WithDescription($"Where we droppin'?\n# 🎯 {chosen.Name}")
            .WithFooter($"Picked randomly from {pois.Count} live POIs • Use .fnmap to see the full island");

        await Response().Embed(eb).SendAsync();
    }

    [Cmd]
    public async Task FnNews()
    {
        await ctx.Channel.TriggerTypingAsync();
        var news = await api.GetNewsAsync();
        var motds = news?.Motds?.Where(m => !string.IsNullOrWhiteSpace(m.Title)).ToList();
        if (motds is null || motds.Count == 0)
        {
            await Response().Error("❌ No Fortnite Battle Royale news available right now.").SendAsync();
            return;
        }

        EmbedBuilder BuildNewsEmbed(int idx)
        {
            var m = motds[idx];
            var eb = CreateEmbed()
                .WithColor(FnBlue)
                .WithTitle($"📰 {m.Title}")
                .WithDescription(m.Body)
                .WithFooter($"News {idx + 1} of {motds.Count} • Updated {news!.Date:MMM dd, yyyy}");
            if (!string.IsNullOrWhiteSpace(m.Image ?? m.TileImage))
                eb.WithImageUrl(m.Image ?? m.TileImage);
            return eb;
        }

        if (motds.Count == 1)
        {
            await Response().Embed(BuildNewsEmbed(0)).SendAsync();
            return;
        }

        SelectMenuBuilder BuildNewsMenu(int activeIdx)
        {
            var menu = new SelectMenuBuilder()
                .WithCustomId($"fn_news_pick:{ctx.User.Id}")
                .WithPlaceholder("Select a news announcement...");
            for (int i = 0; i < Math.Min(motds.Count, 25); i++)
            {
                var label = motds[i].Title.Length > 80 ? motds[i].Title[..78] + "…" : motds[i].Title;
                menu.AddOption(label, i.ToString(), isDefault: i == activeIdx);
            }
            return menu;
        }

        var inter = _inter.Create(ctx.User.Id, BuildNewsMenu(0), async smc =>
        {
            await smc.DeferAsync();
            if (int.TryParse(smc.Data.Values.First(), out var idx) && idx >= 0 && idx < motds.Count)
            {
                await smc.Message.ModifyAsync(msg =>
                {
                    msg.Embed = BuildNewsEmbed(idx).Build();
                    msg.Components = new ComponentBuilder().WithSelectMenu(BuildNewsMenu(idx)).Build();
                });
            }
        }, singleUse: false);

        await Response().Embed(BuildNewsEmbed(0)).Interactions(inter).SendAsync();
    }

    private static string MaskAccountId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length < 10)
            return id;
        return $"{id[..6]}...{id[^4..]}";
    }
}
