using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Nihilister.Modules.Fortnite.Models;
using Nihilister.Services;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Color = SixLabors.ImageSharp.Color;
using Image = SixLabors.ImageSharp.Image;

namespace Nihilister.Modules.Fortnite.Services;

public sealed class FortniteImageService : INService
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly FontProvider _fonts;
    private readonly string _iconCacheDir = System.IO.Path.Combine("data", "fortnite_cache", "icons");
    private readonly SemaphoreSlim _downloadLimiter = new(12, 12);

    public FortniteImageService(IHttpClientFactory httpFactory, FontProvider fonts)
    {
        _httpFactory = httpFactory;
        _fonts = fonts;
        Directory.CreateDirectory(_iconCacheDir);
    }

    // ========================================================================
    // Locker Grid Collage Renderer (FN Stats Style)
    // ========================================================================

    public async Task<MemoryStream> RenderLockerGridAsync(
        string displayName,
        string categoryLabel,
        IReadOnlyList<FortniteOwnedCosmetic> pageItems,
        int totalCategoryCount,
        int pageIndex,
        int totalPages,
        long estimatedVBucks,
        double estimatedUsd)
    {
        const int cols = 6;
        const int tileW = 156;
        const int tileH = 180;
        const int gap = 10;
        const int pad = 20;
        const int headerH = 82;
        const int footerH = 28;

        int count = Math.Max(1, pageItems.Count);
        int rows = (int)Math.Ceiling(count / (double)cols);
        int width = pad * 2 + cols * tileW + (cols - 1) * gap;
        int height = headerH + rows * tileH + Math.Max(0, rows - 1) * gap + pad + footerH;

        // Pre-download all icons in parallel
        var iconMap = await FetchIconsBatchAsync(pageItems.Select(i => i.IconUrl));

        using var canvas = new Image<Rgba32>(width, height, new Rgba32(13, 15, 24, 255));

        canvas.Mutate(ctx =>
        {
            // Background subtle gradient
            var bgBrush = new LinearGradientBrush(
                new PointF(0, 0),
                new PointF(0, height),
                GradientRepetitionMode.None,
                new ColorStop(0f, new Rgba32(16, 20, 34, 255)),
                new ColorStop(1f, new Rgba32(9, 11, 19, 255)));
            ctx.Fill(bgBrush);

            // Header bar
            var headerRect = new RectangleF(0, 0, width, headerH - 8);
            var headerBrush = new LinearGradientBrush(
                new PointF(0, 0),
                new PointF(width, 0),
                GradientRepetitionMode.None,
                new ColorStop(0f, new Rgba32(28, 36, 62, 255)),
                new ColorStop(1f, new Rgba32(19, 24, 42, 255)));
            ctx.Fill(headerBrush, headerRect);

            // Accent line under header
            ctx.Fill(new Rgba32(66, 165, 245, 255), new RectangleF(0, headerH - 8, width, 3));

            // Header title
            var titleFont = GetFittedFont($"{displayName}'s Locker — {categoryLabel}", 26, width - 220);
            ctx.DrawText(new RichTextOptions(titleFont)
            {
                Origin = new PointF(pad, 14),
                FallbackFontFamilies = _fonts.FallBackFonts
            }, $"{displayName}'s Locker — {categoryLabel}", Color.White);

            // Header subtitle
            var subtitle = $"{totalCategoryCount:N0} items  •  Est. Locker Value: {estimatedVBucks:N0} V-Bucks (~${estimatedUsd:N2})";
            var subFont = GetFittedFont(subtitle, 14, width - 220);
            ctx.DrawText(new RichTextOptions(subFont)
            {
                Origin = new PointF(pad, 48),
                FallbackFontFamilies = _fonts.FallBackFonts
            }, subtitle, new Rgba32(178, 192, 218, 255));

            // Page indicator (top-right)
            var pageText = $"Page {pageIndex + 1} / {Math.Max(1, totalPages)}";
            var pageFont = _fonts.NotoSans.CreateFont(16, FontStyle.Bold);
            ctx.DrawText(new RichTextOptions(pageFont)
            {
                Origin = new PointF(width - pad, 30),
                HorizontalAlignment = HorizontalAlignment.Right,
                FallbackFontFamilies = _fonts.FallBackFonts
            }, pageText, new Rgba32(130, 200, 255, 255));

            // Draw tiles
            for (int i = 0; i < pageItems.Count; i++)
            {
                var item = pageItems[i];
                int r = i / cols;
                int c = i % cols;
                int x = pad + c * (tileW + gap);
                int y = headerH + r * (tileH + gap);

                DrawCosmeticTile(
                    ctx,
                    x, y, tileW, tileH,
                    item.Name,
                    item.Rarity,
                    item.IsExclusive ? "OG" : (item.DaysSinceLastSeen >= 500 ? $"{item.DaysSinceLastSeen}d" : null),
                    iconMap.TryGetValue(item.IconUrl ?? string.Empty, out var bytes) ? bytes : null);
            }

            // Footer watermark
            var footFont = _fonts.NotoSans.CreateFont(12, FontStyle.Regular);
            ctx.DrawText(new RichTextOptions(footFont)
            {
                Origin = new PointF(width / 2f, height - 18),
                HorizontalAlignment = HorizontalAlignment.Center,
                FallbackFontFamilies = _fonts.FallBackFonts
            }, "Nihilister Fortnite Module  •  Data via Epic Games & Fortnite-API.com", new Rgba32(120, 130, 155, 255));
        });

        var ms = new MemoryStream();
        await canvas.SaveAsPngAsync(ms);
        ms.Position = 0;
        return ms;
    }

    // ========================================================================
    // Item Shop Collage Renderer
    // ========================================================================

    public async Task<MemoryStream> RenderShopGridAsync(
        string sectionName,
        DateTime shopDate,
        IReadOnlyList<FnShopEntry> entries,
        int pageIndex,
        int totalPages)
    {
        const int cols = 5;
        const int tileW = 180;
        const int tileH = 212;
        const int gap = 12;
        const int pad = 20;
        const int headerH = 82;
        const int footerH = 28;

        int count = Math.Max(1, entries.Count);
        int rows = (int)Math.Ceiling(count / (double)cols);
        int width = pad * 2 + cols * tileW + (cols - 1) * gap;
        int height = headerH + rows * tileH + Math.Max(0, rows - 1) * gap + pad + footerH;

        var urls = entries.Select(e => e.GetImageUrl()).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u!);
        var iconMap = await FetchIconsBatchAsync(urls);

        using var canvas = new Image<Rgba32>(width, height, new Rgba32(13, 15, 24, 255));

        canvas.Mutate(ctx =>
        {
            var bgBrush = new LinearGradientBrush(
                new PointF(0, 0),
                new PointF(0, height),
                GradientRepetitionMode.None,
                new ColorStop(0f, new Rgba32(18, 22, 38, 255)),
                new ColorStop(1f, new Rgba32(9, 11, 19, 255)));
            ctx.Fill(bgBrush);

            var headerRect = new RectangleF(0, 0, width, headerH - 8);
            ctx.Fill(new Rgba32(25, 32, 56, 255), headerRect);
            ctx.Fill(new Rgba32(255, 206, 56, 255), new RectangleF(0, headerH - 8, width, 3));

            var title = $"Item Shop — {sectionName}";
            var titleFont = GetFittedFont(title, 26, width - 200);
            ctx.DrawText(new RichTextOptions(titleFont)
            {
                Origin = new PointF(pad, 14),
                FallbackFontFamilies = _fonts.FallBackFonts
            }, title, Color.White);

            var subtitle = $"{shopDate:MMMM dd, yyyy}  •  Showing {entries.Count} offers";
            var subFont = _fonts.NotoSans.CreateFont(14, FontStyle.Regular);
            ctx.DrawText(new RichTextOptions(subFont)
            {
                Origin = new PointF(pad, 48),
                FallbackFontFamilies = _fonts.FallBackFonts
            }, subtitle, new Rgba32(180, 194, 220, 255));

            var pageFont = _fonts.NotoSans.CreateFont(16, FontStyle.Bold);
            ctx.DrawText(new RichTextOptions(pageFont)
            {
                Origin = new PointF(width - pad, 30),
                HorizontalAlignment = HorizontalAlignment.Right,
                FallbackFontFamilies = _fonts.FallBackFonts
            }, $"Page {pageIndex + 1} / {Math.Max(1, totalPages)}", new Rgba32(255, 220, 90, 255));

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                int r = i / cols;
                int c = i % cols;
                int x = pad + c * (tileW + gap);
                int y = headerH + r * (tileH + gap);

                var imgUrl = entry.GetImageUrl() ?? string.Empty;
                var priceTag = entry.FinalPrice > 0 ? $"{entry.FinalPrice:N0} VB" : "FREE";

                DrawCosmeticTile(
                    ctx,
                    x, y, tileW, tileH,
                    entry.GetDisplayName(),
                    entry.GetRarity(),
                    priceTag,
                    iconMap.TryGetValue(imgUrl, out var bytes) ? bytes : null,
                    isPriceTag: true);
            }

            var footFont = _fonts.NotoSans.CreateFont(12, FontStyle.Regular);
            ctx.DrawText(new RichTextOptions(footFont)
            {
                Origin = new PointF(width / 2f, height - 18),
                HorizontalAlignment = HorizontalAlignment.Center,
                FallbackFontFamilies = _fonts.FallBackFonts
            }, "Nihilister Fortnite Shop  •  Powered by Fortnite-API.com", new Rgba32(120, 130, 155, 255));
        });

        var ms = new MemoryStream();
        await canvas.SaveAsPngAsync(ms);
        ms.Position = 0;
        return ms;
    }

    // ========================================================================
    // Shared Tile Drawing & Icon Downloading
    // ========================================================================

    private void DrawCosmeticTile(
        IImageProcessingContext ctx,
        int x,
        int y,
        int w,
        int h,
        string name,
        string rarity,
        string? badgeText,
        byte[]? iconBytes,
        bool isPriceTag = false)
    {
        var (topColor, botColor, accentColor) = GetRarityPalette(rarity);

        var tileRect = new RectangleF(x, y, w, h);
        var tileBrush = new LinearGradientBrush(
            new PointF(x, y),
            new PointF(x, y + h),
            GradientRepetitionMode.None,
            new ColorStop(0f, topColor),
            new ColorStop(1f, botColor));
        ctx.Fill(tileBrush, tileRect);

        // Draw icon centered in upper area
        int labelH = 34;
        int imgAreaH = h - labelH;
        if (iconBytes is { Length: > 0 })
        {
            try
            {
                using var icon = Image.Load<Rgba32>(iconBytes);
                icon.Mutate(ic => ic.Resize(new ResizeOptions
                {
                    Size = new Size(w - 8, imgAreaH - 4),
                    Mode = ResizeMode.Max
                }));
                int drawX = x + (w - icon.Width) / 2;
                int drawY = y + (imgAreaH - icon.Height) / 2 + 2;
                ctx.DrawImage(icon, new Point(drawX, drawY), 1f);
            }
            catch
            {
                // Ignore corrupt image bytes
            }
        }

        // Bottom name bar
        ctx.Fill(new Rgba32(10, 12, 18, 225), new RectangleF(x, y + h - labelH, w, labelH));
        // Thin rarity accent line above name bar
        ctx.Fill(accentColor, new RectangleF(x, y + h - labelH, w, 3));

        // Tile border
        ctx.Draw(accentColor, 2f, tileRect);

        // Name label
        var displayName = name.Length > 22 ? name[..20] + "…" : name;
        var nameFont = GetFittedFont(displayName, 13, w - 12);
        ctx.DrawText(new RichTextOptions(nameFont)
        {
            Origin = new PointF(x + w / 2f, y + h - labelH / 2f + 1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FallbackFontFamilies = _fonts.FallBackFonts
        }, displayName, Color.White);

        // Optional top-right badge (OG / days / V-Bucks price)
        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            var badgeFont = _fonts.NotoSans.CreateFont(11, FontStyle.Bold);
            var measured = TextMeasurer.MeasureSize(badgeText, new TextOptions(badgeFont));
            float bw = measured.Width + 12;
            float bh = 20;
            float bx = x + w - bw - 5;
            float by = y + 5;

            var pillBg = isPriceTag
                ? new Rgba32(15, 22, 36, 230)
                : new Rgba32(235, 170, 25, 235);
            var pillFg = isPriceTag
                ? new Rgba32(255, 224, 92, 255)
                : new Rgba32(18, 18, 22, 255);

            ctx.Fill(pillBg, new RectangleF(bx, by, bw, bh));
            if (isPriceTag)
                ctx.Draw(new Rgba32(255, 210, 75, 220), 1f, new RectangleF(bx, by, bw, bh));

            ctx.DrawText(new RichTextOptions(badgeFont)
            {
                Origin = new PointF(bx + bw / 2f, by + bh / 2f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FallbackFontFamilies = _fonts.FallBackFonts
            }, badgeText, pillFg);
        }
    }

    private Font GetFittedFont(string text, float preferredSize, float maxWidth)
    {
        var font = _fonts.NotoSans.CreateFont(preferredSize, FontStyle.Bold);
        if (string.IsNullOrEmpty(text))
            return font;

        var size = TextMeasurer.MeasureSize(text, new TextOptions(font) { FallbackFontFamilies = _fonts.FallBackFonts });
        if (size.Width > maxWidth && size.Width > 0)
        {
            var scaled = Math.Max(9f, preferredSize * (maxWidth / size.Width));
            font = _fonts.NotoSans.CreateFont(scaled, FontStyle.Bold);
        }
        return font;
    }

    private static (Rgba32 Top, Rgba32 Bottom, Rgba32 Accent) GetRarityPalette(string rarity)
    {
        return rarity.ToLowerInvariant() switch
        {
            "legendary"     => (new Rgba32(211, 120, 65, 255), new Rgba32(120, 55, 22, 255), new Rgba32(240, 155, 78, 255)),
            "epic"          => (new Rgba32(155, 72, 214, 255), new Rgba32(76, 30, 118, 255), new Rgba32(195, 110, 250, 255)),
            "rare"          => (new Rgba32(50, 134, 214, 255), new Rgba32(22, 62, 118, 255), new Rgba32(78, 178, 255, 255)),
            "uncommon"      => (new Rgba32(78, 165, 65, 255),  new Rgba32(34, 82, 32, 255),  new Rgba32(108, 214, 88, 255)),
            "marvel"        => (new Rgba32(185, 36, 40, 255),  new Rgba32(94, 15, 20, 255),  new Rgba32(240, 65, 68, 255)),
            "dc"            => (new Rgba32(45, 78, 150, 255),  new Rgba32(20, 34, 72, 255),  new Rgba32(95, 145, 240, 255)),
            "icon"          => (new Rgba32(42, 178, 188, 255), new Rgba32(20, 86, 98, 255),  new Rgba32(72, 232, 238, 255)),
            "gaminglegends" => (new Rgba32(82, 74, 198, 255),  new Rgba32(36, 32, 102, 255), new Rgba32(138, 130, 255, 255)),
            "starwars"      => (new Rgba32(36, 56, 108, 255),  new Rgba32(14, 22, 48, 255),  new Rgba32(100, 150, 235, 255)),
            "dark"          => (new Rgba32(168, 42, 180, 255), new Rgba32(68, 15, 82, 255),  new Rgba32(236, 92, 246, 255)),
            "frozen"        => (new Rgba32(92, 185, 235, 255), new Rgba32(38, 92, 134, 255), new Rgba32(162, 230, 255, 255)),
            "lava"          => (new Rgba32(215, 82, 32, 255),  new Rgba32(105, 32, 15, 255), new Rgba32(255, 132, 62, 255)),
            "shadow"        => (new Rgba32(64, 62, 78, 255),   new Rgba32(24, 24, 34, 255),  new Rgba32(150, 148, 175, 255)),
            "slurp"         => (new Rgba32(42, 190, 212, 255), new Rgba32(18, 92, 128, 255), new Rgba32(88, 242, 255, 255)),
            _               => (new Rgba32(95, 104, 122, 255), new Rgba32(48, 52, 64, 255),  new Rgba32(155, 165, 182, 255)),
        };
    }

    private async Task<System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>> FetchIconsBatchAsync(IEnumerable<string> urls)
    {
        var result = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>();
        var uniqueUrls = urls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().ToList();

        var tasks = uniqueUrls.Select(async url =>
        {
            var bytes = await GetIconBytesAsync(url);
            if (bytes is { Length: > 0 })
                result[url] = bytes;
        });

        await Task.WhenAll(tasks);
        return result;
    }

    private async Task<byte[]?> GetIconBytesAsync(string url)
    {
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..24];
            var cachePath = System.IO.Path.Combine(_iconCacheDir, $"{hash}.img");

            if (File.Exists(cachePath))
                return await File.ReadAllBytesAsync(cachePath);

            await _downloadLimiter.WaitAsync();
            try
            {
                if (File.Exists(cachePath))
                    return await File.ReadAllBytesAsync(cachePath);

                using var http = _httpFactory.CreateClient();
                http.Timeout = TimeSpan.FromSeconds(10);
                var data = await http.GetByteArrayAsync(url);
                if (data.Length > 0)
                {
                    _ = File.WriteAllBytesAsync(cachePath, data);
                    return data;
                }
            }
            finally
            {
                _downloadLimiter.Release();
            }
        }
        catch
        {
            // Skip failed icon downloads gracefully
        }

        return null;
    }
}
