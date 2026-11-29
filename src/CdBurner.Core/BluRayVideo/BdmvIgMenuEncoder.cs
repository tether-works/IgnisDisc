using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace CdBurner.Core.BluRayVideo;

/// <summary>Buffer size budgets enforced when encoding a Blu-ray HDMV Interactive Graphics display set.</summary>
/// <param name="MaxCodedBytes">Maximum coded segment bytes in the IG display set (default 1 MiB Blu-ray CDB).</param>
/// <param name="MaxDecodedBitmapBytes">Maximum total uncompressed 8-bit bitmap bytes across all unique ODS objects (default 16 MiB Blu-ray object buffer).</param>
/// <param name="MaxIcsBytes">Maximum single-segment ICS body length in bytes (default 65,519 so the PES packet length fits in 16 bits).</param>
public sealed record BdmvIgBudgetLimits(
    int MaxCodedBytes = BdmvIgMenuEncoder.MaxCodedDataBufferBytes,
    int MaxDecodedBitmapBytes = BdmvIgMenuEncoder.MaxDecodedObjectBufferBytes,
    int MaxIcsBytes = BdmvIgMenuEncoder.MaxIcsSegmentBodyBytes)
{
    /// <summary>Default Blu-ray Disc Part 3 HDMV Interactive Graphics buffer budgets.</summary>
    public static BdmvIgBudgetLimits BluRayDefault { get; } = new();
}

/// <summary>Measured buffer footprint of an encoded Blu-ray HDMV Interactive Graphics display set.</summary>
public sealed record BdmvIgBudgetSummary(
    int PageCount,
    int ScenePageCount,
    int ObjectCount,
    int IcsBytes,
    int CodedDataBytes,
    long DecodedBitmapBytes);

/// <summary>
/// Renders a 1080p HDMV Blu-ray Top Menu background image and builds Blu-ray Interactive Graphics (IG) display sets
/// (<c>0x18</c> Interactive Composition Segment, <c>0x14</c> Palette Definition, <c>0x15</c> Object Definitions, <c>0x80</c> End)
/// for both the 1-page Top Menu and multi-page menus with Scene Selection pages and a Subtitles Off/On toggle.
/// </summary>
public static class BdmvIgMenuEncoder
{
    /// <summary>Segment type: interactive composition (ICS).</summary>
    public const byte InteractiveCompositionSegment = 0x18;

    /// <summary>Maximum chapters placed on one scene-selection page.</summary>
    public const int ChaptersPerScenePage = 8;

    /// <summary>GPR storing the zero-based <c>PlayListMark</c> index selected from the menu.</summary>
    public const int ChapterMarkGpr = 0;

    /// <summary>GPR storing persisted subtitle state (<c>0</c> = off, <c>1</c> = on).</summary>
    public const int SubtitleEnabledGpr = 1;

    /// <summary>Blu-ray IG coded data buffer budget (1 MiB).</summary>
    public const int MaxCodedDataBufferBytes = 1_048_576;

    /// <summary>Blu-ray IG decoded object buffer budget (16 MiB).</summary>
    public const int MaxDecodedObjectBufferBytes = 16_777_216;

    /// <summary>Maximum single-segment ICS body length so its PES packet length (body + 16) fits in 16 bits.</summary>
    public const int MaxIcsSegmentBodyBytes = 65_519;

    /// <summary>Maximum pages representable in an 8-bit <c>num_pages</c> field.</summary>
    public const int MaxMenuPages = 255;

    /// <summary>Maximum button overlap groups per page in an 8-bit <c>num_bogs</c> field.</summary>
    public const int MaxBogsPerPage = 255;

    /// <summary>Button ID for <c>PLAY FILM</c> on the Main Menu.</summary>
    public const ushort PlayButtonId = 1;

    /// <summary>Button ID for <c>SCENES</c> on the Main Menu.</summary>
    public const ushort ScenesButtonId = 2;

    /// <summary>Button ID for the <c>SUBTITLES: OFF/ON</c> toggle on the Main Menu.</summary>
    public const ushort SubtitlesButtonId = 3;

    /// <summary>Invisible auto-action button ID on Page 0 that synchronizes the Main Menu page with <c>GPR[1]</c>.</summary>
    public const ushort SubtitleSyncRouterButtonId = 99;

    /// <summary>First chapter button ID on each Scene Selection page (<c>10..17</c>).</summary>
    public const ushort FirstSceneButtonId = 10;

    /// <summary>Button ID for <c>PREV</c> on Scene Selection pages.</summary>
    public const ushort PrevPageButtonId = 20;

    /// <summary>Button ID for <c>MAIN MENU</c> on Scene Selection pages.</summary>
    public const ushort MainMenuButtonId = 21;

    /// <summary>Button ID for <c>NEXT</c> on Scene Selection pages.</summary>
    public const ushort NextPageButtonId = 22;

    private const int CanvasWidth = 1920;
    private const int CanvasHeight = 1080;

    /// <summary>Specification of one rendered IG button state image and its navigation links.</summary>
    private sealed record ButtonArt(
        ushort Id,
        int X,
        int Y,
        int Width,
        int Height,
        ushort UpperId,
        ushort LowerId,
        ushort LeftId,
        ushort RightId,
        ushort NormalObjId,
        ushort SelectedObjId,
        ushort ActivatedObjId,
        IReadOnlyList<byte[]> Commands,
        ushort NumericSelectValue = 0xFFFF,
        bool AutoAction = false);

    private sealed record BogArt(ushort DefaultValidButtonId, IReadOnlyList<ButtonArt> Buttons);

    private sealed record PageArt(byte PageId, ushort DefaultSelectedButtonId, IReadOnlyList<BogArt> Bogs);

    private sealed record ObjectEntry(ushort ObjectId, byte[] Pixels, int Width, int Height);

    private sealed record RenderedButtonBitmaps(
        byte[] NormalPixels,
        byte[] SelectedPixels,
        byte[] ActivatedPixels,
        int Width,
        int Height);

    /// <summary>
    /// Renders the 1920×1080 menu backdrop PNG to <paramref name="outputPngPath"/>. If
    /// <paramref name="backgroundImagePath"/> is supplied and readable, it is fitted across the frame behind a dark
    /// cinematic gradient vignette so typography and interactive buttons stay legible.
    /// </summary>
    public static void RenderBackdropPng(
        string outputPngPath,
        string title,
        string? subtitle,
        string? backgroundImagePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPngPath);
        string safeTitle = string.IsNullOrWhiteSpace(title) ? "BLU-RAY VIDEO" : title.Trim();
        string? safeSubtitle = string.IsNullOrWhiteSpace(subtitle) ? null : subtitle.Trim();

        using var bmp = new Bitmap(CanvasWidth, CanvasHeight, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.FromArgb(255, 11, 13, 18));

            if (!string.IsNullOrWhiteSpace(backgroundImagePath) && File.Exists(backgroundImagePath))
            {
                try
                {
                    using var bg = new Bitmap(backgroundImagePath);
                    float scale = Math.Max((float)CanvasWidth / bg.Width, (float)CanvasHeight / bg.Height);
                    float drawW = bg.Width * scale;
                    float drawH = bg.Height * scale;
                    float drawX = (CanvasWidth - drawW) / 2f;
                    float drawY = (CanvasHeight - drawH) / 2f;
                    g.DrawImage(bg, drawX, drawY, drawW, drawH);
                }
                catch
                {
                    // Fall back to dark studio gradient if image file cannot be decoded.
                }
            }

            // Left-to-right & bottom-up dark vignette so title + buttons read cleanly against any artwork.
            using (var lr = new LinearGradientBrush(
                new Rectangle(0, 0, CanvasWidth, CanvasHeight),
                Color.FromArgb(230, 8, 10, 14),
                Color.FromArgb(55, 8, 10, 14),
                LinearGradientMode.Horizontal))
            {
                g.FillRectangle(lr, 0, 0, CanvasWidth, CanvasHeight);
            }
            using (var tb = new LinearGradientBrush(
                new Rectangle(0, CanvasHeight / 2, CanvasWidth, CanvasHeight / 2),
                Color.FromArgb(0, 8, 10, 14),
                Color.FromArgb(225, 6, 8, 12),
                LinearGradientMode.Vertical))
            {
                g.FillRectangle(tb, 0, CanvasHeight / 2, CanvasWidth, CanvasHeight / 2);
            }

            // Subtle hairline border frame inset 72 px.
            using (var borderPen = new Pen(Color.FromArgb(70, 212, 175, 95), 1.5f))
            {
                g.DrawRectangle(borderPen, 72, 64, CanvasWidth - 144, CanvasHeight - 128);
            }

            // Title block in upper-left safe zone.
            using var titleFont = PickSerifOrSansFont(68f, FontStyle.Bold);
            using var subtitleFont = PickSansFont(24f, FontStyle.Bold);
            using var ivory = new SolidBrush(Color.FromArgb(245, 240, 230));
            using var gold = new SolidBrush(Color.FromArgb(218, 178, 96));
            using var shadow = new SolidBrush(Color.FromArgb(180, 0, 0, 0));

            var titleRect = new RectangleF(136, 165, 1180, 220);
            g.DrawString(safeTitle, titleFont, shadow, new RectangleF(titleRect.X + 3, titleRect.Y + 4, titleRect.Width, titleRect.Height));
            g.DrawString(safeTitle, titleFont, ivory, titleRect);

            if (safeSubtitle != null)
            {
                var subSize = g.MeasureString(safeTitle, titleFont, (int)titleRect.Width);
                float subY = 175 + Math.Min(210f, subSize.Height) + 12f;
                g.DrawString(safeSubtitle.ToUpperInvariant(), subtitleFont, gold, new PointF(140, subY));
                using var rulePen = new Pen(Color.FromArgb(180, 218, 178, 96), 2f);
                g.DrawLine(rulePen, 140, subY + 44, 520, subY + 44);
            }
            else
            {
                using var rulePen = new Pen(Color.FromArgb(180, 218, 178, 96), 2f);
                g.DrawLine(rulePen, 140, 310, 520, 310);
            }
        }

        string? dir = Path.GetDirectoryName(outputPngPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        bmp.Save(outputPngPath, ImageFormat.Png);
    }

    private static Font PickSerifOrSansFont(float sizePx, FontStyle style)
    {
        foreach (string family in new[] { "Georgia", "Palatino Linotype", "Times New Roman", "Segoe UI" })
        {
            try
            {
                var f = new Font(family, sizePx, style, GraphicsUnit.Pixel);
                if (string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase))
                {
                    return f;
                }
                f.Dispose();
            }
            catch
            {
                // Try next font family.
            }
        }
        return new Font(FontFamily.GenericSerif, sizePx, style, GraphicsUnit.Pixel);
    }

    private static Font PickSansFont(float sizePx, FontStyle style)
    {
        foreach (string family in new[] { "Segoe UI Semibold", "Segoe UI", "Arial" })
        {
            try
            {
                var f = new Font(family, sizePx, style, GraphicsUnit.Pixel);
                if (string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase))
                {
                    return f;
                }
                f.Dispose();
            }
            catch
            {
                // Try next font family.
            }
        }
        return new Font(FontFamily.GenericSansSerif, sizePx, style, GraphicsUnit.Pixel);
    }

    /// <summary>
    /// Builds the IG display set for a 1-page Top Menu (<c>PLAY FILM</c> and, when <paramref name="hasSubtitles"/> is
    /// true, <c>PLAY WITH SUBTITLES</c>). Each button sits in its own BOG so both render simultaneously.
    /// </summary>
    public static IReadOnlyList<PgsDisplaySet> BuildTopMenuDisplaySets(
        BdmvVideoFormat format,
        BdmvFrameRate frameRate,
        bool hasSubtitles,
        long pts90k,
        long dts90k)
    {
        var (videoW, videoH) = BdmvBinaryWriters.VideoSize(format);
        bool is720p = videoH <= 720;
        int btnW = is720p ? 340 : 460;
        int btnH = is720p ? 52 : 74;
        int btnX = is720p ? 94 : 140;
        int btn1Y = is720p ? (hasSubtitles ? 420 : 460) : (hasSubtitles ? 650 : 710);
        int btn2Y = is720p ? 486 : 744;
        float fontPx = is720p ? 18f : 24f;

        var objects = new List<ObjectEntry>();
        ushort nextObjId = 0;

        (ushort Normal, ushort Selected, ushort Activated) AddButtonObjects(string label)
        {
            var bmps = RenderButtonStates(label, btnW, btnH, fontPx);
            ushort n = nextObjId++;
            ushort s = nextObjId++;
            ushort a = nextObjId++;
            objects.Add(new ObjectEntry(n, bmps.NormalPixels, btnW, btnH));
            objects.Add(new ObjectEntry(s, bmps.SelectedPixels, btnW, btnH));
            objects.Add(new ObjectEntry(a, bmps.ActivatedPixels, btnW, btnH));
            return (n, s, a);
        }

        var bogs = new List<BogArt>();
        var playObjs = AddButtonObjects("PLAY FILM");
        var playCmds = hasSubtitles
            ? new List<byte[]>
            {
                BdmvBinaryWriters.MoveCommand(SubtitleEnabledGpr, 0),
                BdmvBinaryWriters.JumpTitleCommand(1),
            }
            : new List<byte[]>
            {
                BdmvBinaryWriters.JumpTitleCommand(1),
            };
        var playBtn = new ButtonArt(
            Id: 1,
            X: btnX,
            Y: btn1Y,
            Width: btnW,
            Height: btnH,
            UpperId: hasSubtitles ? (ushort)2 : (ushort)1,
            LowerId: hasSubtitles ? (ushort)2 : (ushort)1,
            LeftId: 1,
            RightId: 1,
            NormalObjId: playObjs.Normal,
            SelectedObjId: playObjs.Selected,
            ActivatedObjId: playObjs.Activated,
            Commands: playCmds,
            NumericSelectValue: 1);
        bogs.Add(new BogArt(1, [playBtn]));

        if (hasSubtitles)
        {
            var subObjs = AddButtonObjects("PLAY WITH SUBTITLES");
            var subCmds = new List<byte[]>
            {
                BdmvBinaryWriters.MoveCommand(SubtitleEnabledGpr, 1),
                BdmvBinaryWriters.JumpTitleCommand(1),
            };
            var subBtn = new ButtonArt(
                Id: 2,
                X: btnX,
                Y: btn2Y,
                Width: btnW,
                Height: btnH,
                UpperId: 1,
                LowerId: 1,
                LeftId: 2,
                RightId: 2,
                NormalObjId: subObjs.Normal,
                SelectedObjId: subObjs.Selected,
                ActivatedObjId: subObjs.Activated,
                Commands: subCmds,
                NumericSelectValue: 2);
            bogs.Add(new BogArt(2, [subBtn]));
        }

        var pages = new List<PageArt> { new(PageId: 0, DefaultSelectedButtonId: 1, Bogs: bogs) };
        return EncodeDisplaySet(videoW, videoH, frameRate, pages, objects, scenePageCount: 0, pts90k, dts90k, BdmvIgBudgetLimits.BluRayDefault, out _);
    }

    /// <summary>
    /// Builds a single IG display set containing a multi-page HDMV menu: Page 0 Main Menu (<c>PLAY FILM</c>, optional
    /// <c>SCENES</c> when more than one chapter is provided, and optional <c>SUBTITLES: OFF/ON</c> persisting in
    /// <c>GPR[1]</c>), followed by Scene Selection Pages <c>1..K</c> (up to 8 named chapters per page with
    /// <c>PREV</c>, <c>NEXT</c>, and <c>MAIN MENU</c> navigation). Enforces Blu-ray IG coded-data, decoded-bitmap, and
    /// ICS segment budgets.
    /// </summary>
    public static IReadOnlyList<PgsDisplaySet> BuildMultiPageMenuDisplaySets(
        BdmvVideoFormat format,
        BdmvFrameRate frameRate,
        IReadOnlyList<BdmvMenuScene> scenes,
        bool hasSubtitles,
        long pts90k,
        long dts90k,
        BdmvIgBudgetLimits? budgetLimits = null) =>
        BuildMultiPageMenuDisplaySets(format, frameRate, scenes, hasSubtitles, pts90k, dts90k, out _, budgetLimits);

    /// <summary>
    /// Builds a multi-page HDMV Interactive Graphics display set and returns the measured buffer usage in
    /// <paramref name="budget"/>.
    /// </summary>
    public static IReadOnlyList<PgsDisplaySet> BuildMultiPageMenuDisplaySets(
        BdmvVideoFormat format,
        BdmvFrameRate frameRate,
        IReadOnlyList<BdmvMenuScene> scenes,
        bool hasSubtitles,
        long pts90k,
        long dts90k,
        out BdmvIgBudgetSummary budget,
        BdmvIgBudgetLimits? budgetLimits = null)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        var limits = budgetLimits ?? BdmvIgBudgetLimits.BluRayDefault;
        var (videoW, videoH) = BdmvBinaryWriters.VideoSize(format);
        bool is720p = videoH <= 720;

        bool hasScenePages = scenes.Count > 1;
        int scenePageCount = hasScenePages ? (scenes.Count + ChaptersPerScenePage - 1) / ChaptersPerScenePage : 0;
        int totalPages = 1 + scenePageCount + (hasSubtitles ? 1 : 0);
        if (totalPages > MaxMenuPages)
        {
            throw new InvalidDataException($"Menu requires {totalPages} IG pages, exceeding the Blu-ray maximum of {MaxMenuPages}.");
        }
        byte mainOnPageId = (byte)(scenePageCount + 1);

        int mainBtnW = is720p ? 340 : 460;
        int mainBtnH = is720p ? 52 : 74;
        int mainBtnX = is720p ? 94 : 140;
        int mainBtnStep = is720p ? 66 : 94;
        float mainFontPx = is720p ? 18f : 24f;

        int sceneBtnW = is720p ? 380 : 540;
        int sceneBtnH = is720p ? 48 : 68;
        int sceneCol0X = is720p ? 94 : 140;
        int sceneCol1X = is720p ? 496 : 710;
        int sceneTopY = is720p ? 290 : 440;
        int sceneRowStep = is720p ? 58 : 84;
        float sceneFontPx = is720p ? 15f : 20f;

        int navY = is720p ? 550 : 820;
        int navH = is720p ? 46 : 64;
        int prevX = is720p ? 94 : 140;
        int prevNextW = is720p ? 160 : 220;
        int mainMenuNavX = is720p ? 278 : 400;
        int mainMenuNavW = is720p ? 200 : 280;
        int nextX = is720p ? 502 : 720;

        var objects = new List<ObjectEntry>();
        ushort nextObjId = 0;

        (ushort Normal, ushort Selected, ushort Activated) AddButtonObjects(string label, int width, int height, float fontPx)
        {
            var bmps = RenderButtonStates(label, width, height, fontPx);
            if (nextObjId > ushort.MaxValue - 3)
            {
                throw new InvalidDataException("Interactive Graphics display set exceeded the 16-bit ODS object ID limit.");
            }
            ushort n = nextObjId++;
            ushort s = nextObjId++;
            ushort a = nextObjId++;
            objects.Add(new ObjectEntry(n, bmps.NormalPixels, width, height));
            objects.Add(new ObjectEntry(s, bmps.SelectedPixels, width, height));
            objects.Add(new ObjectEntry(a, bmps.ActivatedPixels, width, height));
            return (n, s, a);
        }

        // Pre-check decoded bitmap budget before rendering hundreds of chapter bitmaps on oversized inputs.
        long mainButtonCount = 1 + (hasScenePages ? 1 : 0) + (hasSubtitles ? 2 : 0);
        long estimatedDecoded = mainButtonCount * 3L * mainBtnW * mainBtnH;
        if (hasSubtitles)
        {
            estimatedDecoded += 1; // 1x1 transparent router object
        }
        if (hasScenePages)
        {
            estimatedDecoded += (long)scenes.Count * 3L * sceneBtnW * sceneBtnH;
            estimatedDecoded += 3L * mainMenuNavW * navH;
            if (scenePageCount > 1)
            {
                estimatedDecoded += 2L * 3L * prevNextW * navH;
            }
        }
        if (estimatedDecoded > limits.MaxDecodedBitmapBytes)
        {
            throw new InvalidDataException(
                $"Blu-ray IG decoded bitmap budget exceeded: {estimatedDecoded:N0} bytes needed for {scenes.Count} scenes (limit {limits.MaxDecodedBitmapBytes:N0} bytes).");
        }

        // Shared Main Menu button objects.
        var playObjs = AddButtonObjects("PLAY FILM", mainBtnW, mainBtnH, mainFontPx);
        (ushort Normal, ushort Selected, ushort Activated) scenesObjs = hasScenePages
            ? AddButtonObjects("SCENES", mainBtnW, mainBtnH, mainFontPx)
            : default;
        (ushort Normal, ushort Selected, ushort Activated) subsOffObjs = hasSubtitles
            ? AddButtonObjects("SUBTITLES: OFF", mainBtnW, mainBtnH, mainFontPx)
            : default;
        (ushort Normal, ushort Selected, ushort Activated) subsOnObjs = hasSubtitles
            ? AddButtonObjects("SUBTITLES: ON", mainBtnW, mainBtnH, mainFontPx)
            : default;

        ushort routerObjId = 0;
        if (hasSubtitles)
        {
            routerObjId = nextObjId++;
            objects.Add(new ObjectEntry(routerObjId, [PalClear], 1, 1));
        }

        // Shared Scene Selection navigation button objects.
        (ushort Normal, ushort Selected, ushort Activated) mainMenuNavObjs = hasScenePages
            ? AddButtonObjects("MAIN MENU", mainMenuNavW, navH, sceneFontPx)
            : default;
        (ushort Normal, ushort Selected, ushort Activated) prevNavObjs = scenePageCount > 1
            ? AddButtonObjects("PREV", prevNextW, navH, sceneFontPx)
            : default;
        (ushort Normal, ushort Selected, ushort Activated) nextNavObjs = scenePageCount > 1
            ? AddButtonObjects("NEXT", prevNextW, navH, sceneFontPx)
            : default;

        PageArt BuildMainPage(byte pageId, bool subtitlesOn, bool includeRouter)
        {
            var visibleIds = new List<ushort> { PlayButtonId };
            if (hasScenePages)
            {
                visibleIds.Add(ScenesButtonId);
            }
            if (hasSubtitles)
            {
                visibleIds.Add(SubtitlesButtonId);
            }

            int startY = visibleIds.Count switch
            {
                1 => is720p ? 460 : 710,
                2 => is720p ? 404 : 620,
                _ => is720p ? 354 : 540,
            };

            var bogs = new List<BogArt>();
            for (int i = 0; i < visibleIds.Count; i++)
            {
                ushort id = visibleIds[i];
                ushort upper = visibleIds[(i - 1 + visibleIds.Count) % visibleIds.Count];
                ushort lower = visibleIds[(i + 1) % visibleIds.Count];
                int y = startY + i * mainBtnStep;

                (ushort Normal, ushort Selected, ushort Activated) objs;
                IReadOnlyList<byte[]> cmds;
                if (id == PlayButtonId)
                {
                    objs = playObjs;
                    cmds =
                    [
                        BdmvBinaryWriters.MoveCommand(ChapterMarkGpr, 0),
                        BdmvBinaryWriters.JumpTitleCommand(1),
                    ];
                }
                else if (id == ScenesButtonId)
                {
                    objs = scenesObjs;
                    cmds =
                    [
                        BdmvBinaryWriters.SetButtonPageCommand(buttonId: FirstSceneButtonId, pageId: 1, skipEffects: true),
                    ];
                }
                else
                {
                    objs = subtitlesOn ? subsOnObjs : subsOffObjs;
                    uint nextState = subtitlesOn ? 0u : 1u;
                    byte nextPage = subtitlesOn ? (byte)0 : mainOnPageId;
                    cmds =
                    [
                        BdmvBinaryWriters.MoveCommand(SubtitleEnabledGpr, nextState),
                        BdmvBinaryWriters.SetButtonPageCommand(buttonId: SubtitlesButtonId, pageId: nextPage, skipEffects: true),
                    ];
                }

                var btn = new ButtonArt(
                    Id: id,
                    X: mainBtnX,
                    Y: y,
                    Width: mainBtnW,
                    Height: mainBtnH,
                    UpperId: upper,
                    LowerId: lower,
                    LeftId: id,
                    RightId: id,
                    NormalObjId: objs.Normal,
                    SelectedObjId: objs.Selected,
                    ActivatedObjId: objs.Activated,
                    Commands: cmds,
                    NumericSelectValue: (ushort)(i + 1));
                bogs.Add(new BogArt(id, [btn]));
            }

            if (includeRouter)
            {
                // Auto-action router button: on fresh menu entry (returning from the film), jumps to the
                // Subtitles-On Main Menu page when GPR[1] == 1, otherwise selects PLAY FILM on Page 0.
                var routerBtn = new ButtonArt(
                    Id: SubtitleSyncRouterButtonId,
                    X: 0,
                    Y: 0,
                    Width: 1,
                    Height: 1,
                    UpperId: PlayButtonId,
                    LowerId: PlayButtonId,
                    LeftId: PlayButtonId,
                    RightId: PlayButtonId,
                    NormalObjId: routerObjId,
                    SelectedObjId: routerObjId,
                    ActivatedObjId: routerObjId,
                    Commands:
                    [
                        BdmvBinaryWriters.CompareCommand(HdmvCompareOp.Equal, SubtitleEnabledGpr, 1),
                        BdmvBinaryWriters.SetButtonPageCommand(buttonId: PlayButtonId, pageId: mainOnPageId, skipEffects: true),
                        BdmvBinaryWriters.SetButtonPageCommand(buttonId: PlayButtonId, pageId: null, skipEffects: true),
                    ],
                    NumericSelectValue: 0xFFFF,
                    AutoAction: true);
                bogs.Add(new BogArt(SubtitleSyncRouterButtonId, [routerBtn]));
            }

            ushort defaultSelected = includeRouter ? SubtitleSyncRouterButtonId : PlayButtonId;
            return new PageArt(pageId, defaultSelected, bogs);
        }

        var pages = new List<PageArt> { BuildMainPage(pageId: 0, subtitlesOn: false, includeRouter: hasSubtitles) };

        // Scene Selection pages 1..K.
        for (int p = 1; p <= scenePageCount; p++)
        {
            int startIdx = (p - 1) * ChaptersPerScenePage;
            int count = Math.Min(ChaptersPerScenePage, scenes.Count - startIdx);
            bool hasPrev = p > 1;
            bool hasNext = p < scenePageCount;

            var navIds = new List<ushort>();
            if (hasPrev)
            {
                navIds.Add(PrevPageButtonId);
            }
            navIds.Add(MainMenuButtonId);
            if (hasNext)
            {
                navIds.Add(NextPageButtonId);
            }

            var bogs = new List<BogArt>(count + navIds.Count);
            const int rowsPerCol = 4;

            for (int i = 0; i < count; i++)
            {
                var scene = scenes[startIdx + i];
                if (scene.MarkIndex < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(scenes), $"Scene mark index {scene.MarkIndex} must be non-negative.");
                }

                int col = i / rowsPerCol;
                int row = i % rowsPerCol;
                ushort btnId = (ushort)(FirstSceneButtonId + i);

                ushort upperId = row > 0
                    ? (ushort)(FirstSceneButtonId + col * rowsPerCol + row - 1)
                    : (col == 0 ? navIds[0] : navIds[^1]);

                bool hasNextRowInCol = row + 1 < rowsPerCol && col * rowsPerCol + row + 1 < count;
                ushort lowerId = hasNextRowInCol
                    ? (ushort)(FirstSceneButtonId + col * rowsPerCol + row + 1)
                    : (col == 0 ? navIds[0] : navIds[^1]);

                ushort sideId;
                if (col == 1)
                {
                    sideId = (ushort)(FirstSceneButtonId + row);
                }
                else if (count > rowsPerCol)
                {
                    int targetRow = Math.Min(row, count - rowsPerCol - 1);
                    sideId = (ushort)(FirstSceneButtonId + rowsPerCol + targetRow);
                }
                else
                {
                    sideId = btnId;
                }

                string sceneLabel = FormatSceneLabel(scene);
                var objs = AddButtonObjects(sceneLabel, sceneBtnW, sceneBtnH, sceneFontPx);
                var cmds = new List<byte[]>
                {
                    BdmvBinaryWriters.MoveCommand(ChapterMarkGpr, (uint)scene.MarkIndex),
                    BdmvBinaryWriters.JumpTitleCommand(1),
                };

                var btn = new ButtonArt(
                    Id: btnId,
                    X: col == 0 ? sceneCol0X : sceneCol1X,
                    Y: sceneTopY + row * sceneRowStep,
                    Width: sceneBtnW,
                    Height: sceneBtnH,
                    UpperId: upperId,
                    LowerId: lowerId,
                    LeftId: sideId,
                    RightId: sideId,
                    NormalObjId: objs.Normal,
                    SelectedObjId: objs.Selected,
                    ActivatedObjId: objs.Activated,
                    Commands: cmds,
                    NumericSelectValue: (ushort)(i + 1));
                bogs.Add(new BogArt(btnId, [btn]));
            }

            ushort col0Bottom = (ushort)(FirstSceneButtonId + Math.Min(rowsPerCol - 1, count - 1));
            ushort col1Bottom = count > rowsPerCol ? (ushort)(FirstSceneButtonId + count - 1) : col0Bottom;
            ushort col0Top = FirstSceneButtonId;
            ushort col1Top = count > rowsPerCol ? (ushort)(FirstSceneButtonId + rowsPerCol) : col0Top;

            for (int n = 0; n < navIds.Count; n++)
            {
                ushort navId = navIds[n];
                ushort leftId = navIds[(n - 1 + navIds.Count) % navIds.Count];
                ushort rightId = navIds[(n + 1) % navIds.Count];
                bool rightAnchor = navId == NextPageButtonId && count > rowsPerCol;
                ushort upId = rightAnchor ? col1Bottom : col0Bottom;
                ushort downId = rightAnchor ? col1Top : col0Top;

                int x;
                int w;
                (ushort Normal, ushort Selected, ushort Activated) objs;
                IReadOnlyList<byte[]> cmds;
                if (navId == PrevPageButtonId)
                {
                    x = prevX;
                    w = prevNextW;
                    objs = prevNavObjs;
                    cmds = [BdmvBinaryWriters.SetButtonPageCommand(buttonId: FirstSceneButtonId, pageId: p - 1, skipEffects: true)];
                }
                else if (navId == NextPageButtonId)
                {
                    x = nextX;
                    w = prevNextW;
                    objs = nextNavObjs;
                    cmds = [BdmvBinaryWriters.SetButtonPageCommand(buttonId: FirstSceneButtonId, pageId: p + 1, skipEffects: true)];
                }
                else
                {
                    x = mainMenuNavX;
                    w = mainMenuNavW;
                    objs = mainMenuNavObjs;
                    cmds = hasSubtitles
                        ? [
                            BdmvBinaryWriters.CompareCommand(HdmvCompareOp.Equal, SubtitleEnabledGpr, 1),
                            BdmvBinaryWriters.SetButtonPageCommand(buttonId: PlayButtonId, pageId: mainOnPageId, skipEffects: true),
                            BdmvBinaryWriters.SetButtonPageCommand(buttonId: PlayButtonId, pageId: 0, skipEffects: true),
                        ]
                        : [BdmvBinaryWriters.SetButtonPageCommand(buttonId: PlayButtonId, pageId: 0, skipEffects: true)];
                }

                var btn = new ButtonArt(
                    Id: navId,
                    X: x,
                    Y: navY,
                    Width: w,
                    Height: navH,
                    UpperId: upId,
                    LowerId: downId,
                    LeftId: leftId,
                    RightId: rightId,
                    NormalObjId: objs.Normal,
                    SelectedObjId: objs.Selected,
                    ActivatedObjId: objs.Activated,
                    Commands: cmds,
                    NumericSelectValue: 0xFFFF);
                bogs.Add(new BogArt(navId, [btn]));
            }

            pages.Add(new PageArt((byte)p, FirstSceneButtonId, bogs));
        }

        if (hasSubtitles)
        {
            pages.Add(BuildMainPage(pageId: mainOnPageId, subtitlesOn: true, includeRouter: false));
        }

        return EncodeDisplaySet(videoW, videoH, frameRate, pages, objects, scenePageCount, pts90k, dts90k, limits, out budget);
    }

    private static string FormatSceneLabel(BdmvMenuScene scene)
    {
        string raw = string.IsNullOrWhiteSpace(scene.Label)
            ? $"Chapter {scene.MarkIndex + 1}"
            : scene.Label.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        return $"{scene.MarkIndex + 1:D2}  {raw}";
    }

    private static IReadOnlyList<PgsDisplaySet> EncodeDisplaySet(
        int videoW,
        int videoH,
        BdmvFrameRate frameRate,
        IReadOnlyList<PageArt> pages,
        IReadOnlyList<ObjectEntry> objects,
        int scenePageCount,
        long pts90k,
        long dts90k,
        BdmvIgBudgetLimits limits,
        out BdmvIgBudgetSummary budget)
    {
        if (pages.Count is < 1 or > MaxMenuPages)
        {
            throw new InvalidDataException($"IG menu page count {pages.Count} is outside 1..{MaxMenuPages}.");
        }
        foreach (var page in pages)
        {
            if (page.Bogs.Count is < 1 or > MaxBogsPerPage)
            {
                throw new InvalidDataException($"IG page {page.PageId} has {page.Bogs.Count} BOGs (allowed 1..{MaxBogsPerPage}).");
            }
            foreach (var bog in page.Bogs)
            {
                foreach (var btn in bog.Buttons)
                {
                    if (btn.X < 0 || btn.Y < 0 || btn.X + btn.Width > videoW || btn.Y + btn.Height > videoH)
                    {
                        throw new InvalidDataException(
                            $"IG page {page.PageId} button {btn.Id} ({btn.X},{btn.Y} {btn.Width}x{btn.Height}) falls outside {videoW}x{videoH}.");
                    }
                }
            }
        }

        long decodedBytes = 0;
        foreach (var obj in objects)
        {
            decodedBytes += (long)obj.Width * obj.Height;
        }
        if (decodedBytes > limits.MaxDecodedBitmapBytes)
        {
            throw new InvalidDataException(
                $"Blu-ray IG decoded bitmap budget exceeded: {decodedBytes:N0} bytes (limit {limits.MaxDecodedBitmapBytes:N0} bytes).");
        }

        byte[] icsBody = BuildInteractiveCompositionSegment(videoW, videoH, frameRate, pages);
        if (icsBody.Length > limits.MaxIcsBytes)
        {
            throw new InvalidDataException(
                $"Blu-ray IG composition segment exceeds budget: {icsBody.Length:N0} bytes (limit {limits.MaxIcsBytes:N0} bytes).");
        }

        static long DecodeTicks(int width, int height) =>
            Math.Max(10L, (long)Math.Ceiling(90_000.0 * 8.0 * width * height / 128_000_000.0));

        // BD-ROM Part 3 §9.14.2 IG T-STD schedule:
        // DTS(ICS) == PTS(PDS) <= DTS(ODS_0) < PTS(ODS_0) <= ... <= PTS(ODS_last) == PTS(END) < PTS(ICS).
        long decodeStart = dts90k > 0 ? dts90k : Math.Max(0, pts90k - 9_000);
        long pdsPts = decodeStart;
        long cursor = pdsPts;

        byte[] pdsBody = BuildMenuPaletteSegment();
        var segments = new List<PgsSegment>
        {
            new(InteractiveCompositionSegment, pts90k, decodeStart, icsBody),
            new(PgsSubtitleEncoder.PaletteSegment, pdsPts, 0, pdsBody),
        };
        foreach (var obj in objects)
        {
            var bodies = PgsSubtitleEncoder.ObjectBodies(obj.ObjectId, obj.Pixels, obj.Width, obj.Height).ToList();
            long totalObjTicks = DecodeTicks(obj.Width, obj.Height);
            long perFrag = Math.Max(10L, totalObjTicks / Math.Max(1, bodies.Count));
            for (int f = 0; f < bodies.Count; f++)
            {
                long fragDts = cursor;
                long fragTicks = f == bodies.Count - 1
                    ? Math.Max(10L, totalObjTicks - perFrag * f)
                    : perFrag;
                long fragPts = fragDts + fragTicks;
                segments.Add(new PgsSegment(PgsSubtitleEncoder.ObjectSegment, fragPts, fragDts, bodies[f]));
                cursor = fragPts;
            }
        }
        long endPts = cursor;
        const long compositionMargin = 450;
        long icsPts = Math.Max(pts90k, endPts + compositionMargin);
        segments[0] = segments[0] with { Pts90k = icsPts, Dts90k = decodeStart };
        segments.Add(new PgsSegment(PgsSubtitleEncoder.EndSegment, endPts, 0, Array.Empty<byte>()));

        int codedBytes = 0;
        foreach (var seg in segments)
        {
            codedBytes += 3 + seg.Body.Length;
        }
        if (codedBytes > limits.MaxCodedBytes)
        {
            throw new InvalidDataException(
                $"Blu-ray IG coded data buffer budget exceeded: {codedBytes:N0} bytes (limit {limits.MaxCodedBytes:N0} bytes).");
        }

        budget = new BdmvIgBudgetSummary(
            PageCount: pages.Count,
            ScenePageCount: scenePageCount,
            ObjectCount: objects.Count,
            IcsBytes: icsBody.Length,
            CodedDataBytes: codedBytes,
            DecodedBitmapBytes: decodedBytes);
        return [new PgsDisplaySet(icsPts, segments)];
    }

    // Palette indexes used for menu buttons (0 = transparent, 1..6 = opaque/translucent studio tones).
    private const byte PalClear = 0;
    private const byte PalNormalBg = 1;
    private const byte PalSelectedBg = 2;
    private const byte PalGold = 3;
    private const byte PalIvory = 4;
    private const byte PalMuted = 5;
    private const byte PalActivatedBg = 6;

    /// <summary>BT.709 limited-range YCrCbA palette matching <see cref="PgsSubtitleEncoder.PaletteBody"/> entry format.</summary>
    public static byte[] BuildMenuPaletteSegment() =>
    [
        0, 0,                          // palette_id = 0, version = 0
        PalClear, 16, 128, 128, 0,     // transparent
        PalNormalBg, 22, 128, 128, 195, // dark charcoal translucent pill
        PalSelectedBg, 34, 130, 125, 235, // lifted charcoal-warm pill
        PalGold, 182, 146, 86, 255,    // brushed gold (#DAB260)
        PalIvory, 232, 129, 125, 255,  // warm ivory (#F5F0E6)
        PalMuted, 178, 128, 128, 255,  // light silver-grey (#BAC0CA)
        PalActivatedBg, 152, 144, 94, 245, // warm amber flash on press
    ];

    private static RenderedButtonBitmaps RenderButtonStates(string label, int width, int height, float fontPx)
    {
        byte[] normal = RenderSingleButton(label, width, height, state: 0, fontPx);
        byte[] selected = RenderSingleButton(label, width, height, state: 1, fontPx);
        byte[] activated = RenderSingleButton(label, width, height, state: 2, fontPx);
        return new RenderedButtonBitmaps(normal, selected, activated, width, height);
    }

    private static byte[] RenderSingleButton(string label, int width, int height, int state, float fontPx)
    {
        // Draw into an indexed-like ARGB canvas with distinct flat colours and map strictly to palette indices.
        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.None;
            g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
            g.Clear(Color.Transparent);

            Color fill = state == 2 ? Color.FromArgb(255, 190, 145, 50)
                : state == 1 ? Color.FromArgb(255, 40, 40, 44)
                : Color.FromArgb(255, 16, 16, 20);
            Color border = state == 1 ? Color.FromArgb(255, 218, 178, 96)
                : state == 2 ? Color.FromArgb(255, 245, 240, 230)
                : Color.FromArgb(255, 120, 120, 130);
            Color textCol = state == 1 ? Color.FromArgb(255, 245, 240, 230)
                : state == 2 ? Color.FromArgb(255, 16, 16, 20)
                : Color.FromArgb(255, 186, 192, 202);

            using var bgBrush = new SolidBrush(fill);
            g.FillRectangle(bgBrush, 1, 1, width - 2, height - 2);

            using var borderPen = new Pen(border, state == 1 ? 3f : 1.5f);
            g.DrawRectangle(borderPen, 1, 1, width - 3, height - 3);

            if (state == 1)
            {
                using var barBrush = new SolidBrush(Color.FromArgb(255, 218, 178, 96));
                g.FillRectangle(barBrush, 2, 2, Math.Max(4, Math.Min(8, width / 24)), height - 4);
            }

            using var font = PickSansFont(fontPx, FontStyle.Bold);
            using var textBrush = new SolidBrush(textCol);
            using var sf = new StringFormat(StringFormatFlags.NoWrap)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
            };
            int padLeft = Math.Max(14, Math.Min(24, width / 12));
            string display = state == 1 ? $">  {label}" : $"   {label}";
            g.DrawString(display, font, textBrush, new RectangleF(padLeft, 0, Math.Max(16, width - padLeft - 12), height), sf);
        }

        byte[] pixels = new byte[width * height];
        var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] row = new byte[width * 4];
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                for (int x = 0; x < width; x++)
                {
                    int b = row[4 * x], gr = row[4 * x + 1], r = row[4 * x + 2], a = row[4 * x + 3];
                    if (a < 64)
                    {
                        pixels[y * width + x] = PalClear;
                    }
                    else if (r > 230 && gr > 225 && b > 210)
                    {
                        pixels[y * width + x] = PalIvory;
                    }
                    else if (r > 200 && gr > 160 && b < 130)
                    {
                        pixels[y * width + x] = PalGold;
                    }
                    else if (r > 170 && gr > 130 && b < 80)
                    {
                        pixels[y * width + x] = PalActivatedBg;
                    }
                    else if (r > 150 && gr > 150 && b > 150)
                    {
                        pixels[y * width + x] = PalMuted;
                    }
                    else if (r >= 32)
                    {
                        pixels[y * width + x] = PalSelectedBg;
                    }
                    else
                    {
                        pixels[y * width + x] = PalNormalBg;
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return pixels;
    }

    /// <summary>Builds the exact binary <c>0x18</c> Interactive Composition Segment body per Blu-ray HDMV IG spec.</summary>
    private static byte[] BuildInteractiveCompositionSegment(
        int videoWidth,
        int videoHeight,
        BdmvFrameRate frameRate,
        IReadOnlyList<PageArt> pages)
    {
        var w = new BeWriter();
        // video_descriptor (5 bytes)
        w.U16((ushort)videoWidth);
        w.U16((ushort)videoHeight);
        w.U8((byte)((int)frameRate << 4));
        // composition_descriptor (3 bytes): composition_number=0, state=2 (epoch start -> 0x80)
        w.U16(0);
        w.U8(0x80);
        // sequence_descriptor (1 byte): first_in_seq=1, last_in_seq=1 -> 0xC0
        w.U8(0xC0);

        // interactive_composition_data_length (3 bytes, patched after writing body)
        int lenAt = w.Position;
        w.Zeros(3);
        int bodyStart = w.Position;

        w.U8(0x00);                    // stream_model=0 (multiplexed), ui_model=0 (always on)
        w.Zeros(5);                    // composition_timeout_pts (33 bits + 7 reserved)
        w.Zeros(5);                    // selection_timeout_pts (33 bits + 7 reserved)
        w.Zeros(3);                    // user_timeout_duration (24 bits)
        w.U8((byte)pages.Count);       // num_pages

        foreach (var page in pages)
        {
            w.U8(page.PageId);
            w.U8(0);                   // page_version = 0
            w.Zeros(8);                // uo_mask_table (all operations allowed)
            w.U8(0); w.U8(0);          // in_effects: num_windows=0, num_effects=0
            w.U8(0); w.U8(0);          // out_effects: num_windows=0, num_effects=0
            w.U8(0);                   // animation_frame_rate_code = 0
            w.U16(page.DefaultSelectedButtonId);
            w.U16(0);                  // default_activated_button_id_ref (none)
            w.U8(0);                   // palette_id_ref = 0
            w.U8((byte)page.Bogs.Count);

            foreach (var bog in page.Bogs)
            {
                w.U16(bog.DefaultValidButtonId);
                w.U8((byte)bog.Buttons.Count);
                foreach (var btn in bog.Buttons)
                {
                    w.U16(btn.Id);
                    w.U16(btn.NumericSelectValue);
                    w.U8((byte)(btn.AutoAction ? 0x80 : 0x00)); // auto_action_flag (bit 7) + 7 reserved bits
                    w.U16((ushort)btn.X);
                    w.U16((ushort)btn.Y);
                    w.U16(btn.UpperId);
                    w.U16(btn.LowerId);
                    w.U16(btn.LeftId);
                    w.U16(btn.RightId);
                    w.U16(btn.NormalObjId);
                    w.U16(btn.NormalObjId);
                    w.U8(0);           // normal_repeat_flag = 0
                    w.U8(0xFF);        // selected_sound_id_ref = none
                    w.U16(btn.SelectedObjId);
                    w.U16(btn.SelectedObjId);
                    w.U8(0);           // selected_repeat_flag = 0
                    w.U8(0xFF);        // activated_sound_id_ref = none
                    w.U16(btn.ActivatedObjId);
                    w.U16(btn.ActivatedObjId);
                    w.U16((ushort)btn.Commands.Count);
                    foreach (byte[] cmd in btn.Commands)
                    {
                        w.Bytes(cmd);
                    }
                }
            }
        }

        uint bodyLen = (uint)(w.Position - bodyStart);
        byte[] bytes = w.ToArray();
        bytes[lenAt] = (byte)(bodyLen >> 16);
        bytes[lenAt + 1] = (byte)(bodyLen >> 8);
        bytes[lenAt + 2] = (byte)bodyLen;
        return bytes;
    }
}
