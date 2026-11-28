using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace CdBurner.Core.BluRayVideo;

/// <summary>
/// Renders a 1080p HDMV Blu-ray Top Menu background image and builds the Blu-ray Interactive Graphics (IG) display set
/// (<c>0x18</c> Interactive Composition Segment, <c>0x14</c> Palette Definition, <c>0x15</c> Object Definitions, <c>0x80</c> End)
/// for a 1-page Top Menu with <c>PLAY FILM</c> and optional <c>PLAY WITH SUBTITLES</c> buttons.
/// </summary>
public static class BdmvIgMenuEncoder
{
    /// <summary>Segment type: interactive composition (ICS).</summary>
    public const byte InteractiveCompositionSegment = 0x18;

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
        IReadOnlyList<byte[]> Commands);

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
            using var footerFont = PickSansFont(18f, FontStyle.Regular);
            using var ivory = new SolidBrush(Color.FromArgb(245, 240, 230));
            using var gold = new SolidBrush(Color.FromArgb(218, 178, 96));
            using var muted = new SolidBrush(Color.FromArgb(175, 180, 190));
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

            g.DrawString("USE DIRECTIONAL KEYS & ENTER TO SELECT", footerFont, muted, new PointF(140, CanvasHeight - 115));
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
        var buttons = new List<ButtonArt>();
        var objects = new List<(ushort ObjectId, byte[] Pixels, int Width, int Height)>();

        const int btnW = 460;
        const int btnH = 74;
        const int btnX = 140;
        int btn1Y = hasSubtitles ? 650 : 710;
        int btn2Y = 744;

        var playCmds = new List<byte[]>
        {
            BdmvBinaryWriters.SetStreamCommand(audioStream: 1, pgStream: hasSubtitles ? 1 : null, pgDisplay: hasSubtitles ? false : null),
            BdmvBinaryWriters.JumpTitleCommand(1),
        };
        var playBitmaps = RenderButtonStates("PLAY FILM", btnW, btnH);
        buttons.Add(new ButtonArt(
            Id: 1,
            X: btnX,
            Y: btn1Y,
            Width: btnW,
            Height: btnH,
            UpperId: hasSubtitles ? (ushort)2 : (ushort)1,
            LowerId: hasSubtitles ? (ushort)2 : (ushort)1,
            LeftId: 1,
            RightId: 1,
            NormalObjId: 0,
            SelectedObjId: 1,
            ActivatedObjId: 2,
            Commands: playCmds));
        objects.Add((0, playBitmaps.NormalPixels, btnW, btnH));
        objects.Add((1, playBitmaps.SelectedPixels, btnW, btnH));
        objects.Add((2, playBitmaps.ActivatedPixels, btnW, btnH));

        if (hasSubtitles)
        {
            var subCmds = new List<byte[]>
            {
                BdmvBinaryWriters.SetStreamCommand(audioStream: 1, pgStream: 1, pgDisplay: true),
                BdmvBinaryWriters.JumpTitleCommand(1),
            };
            var subBitmaps = RenderButtonStates("PLAY WITH SUBTITLES", btnW, btnH);
            buttons.Add(new ButtonArt(
                Id: 2,
                X: btnX,
                Y: btn2Y,
                Width: btnW,
                Height: btnH,
                UpperId: 1,
                LowerId: 1,
                LeftId: 2,
                RightId: 2,
                NormalObjId: 3,
                SelectedObjId: 4,
                ActivatedObjId: 5,
                Commands: subCmds));
            objects.Add((3, subBitmaps.NormalPixels, btnW, btnH));
            objects.Add((4, subBitmaps.SelectedPixels, btnW, btnH));
            objects.Add((5, subBitmaps.ActivatedPixels, btnW, btnH));
        }

        byte[] icsBody = BuildInteractiveCompositionSegment(videoW, videoH, frameRate, buttons);
        byte[] pdsBody = BuildMenuPaletteSegment();

        var segments = new List<PgsSegment>
        {
            new(InteractiveCompositionSegment, pts90k, dts90k, icsBody),
            new(PgsSubtitleEncoder.PaletteSegment, pts90k, 0, pdsBody),
        };
        foreach (var (objId, pixels, w, h) in objects)
        {
            foreach (byte[] odsBody in PgsSubtitleEncoder.ObjectBodies(objId, pixels, w, h))
            {
                segments.Add(new PgsSegment(PgsSubtitleEncoder.ObjectSegment, pts90k, 0, odsBody));
            }
        }
        segments.Add(new PgsSegment(PgsSubtitleEncoder.EndSegment, pts90k, 0, Array.Empty<byte>()));
        return [new PgsDisplaySet(pts90k, segments)];
    }

    // Palette indexes used for menu buttons (0 = transparent, 1..5 = opaque/translucent studio tones).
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

    private static RenderedButtonBitmaps RenderButtonStates(string label, int width, int height)
    {
        byte[] normal = RenderSingleButton(label, width, height, state: 0);
        byte[] selected = RenderSingleButton(label, width, height, state: 1);
        byte[] activated = RenderSingleButton(label, width, height, state: 2);
        return new RenderedButtonBitmaps(normal, selected, activated, width, height);
    }

    private static byte[] RenderSingleButton(string label, int width, int height, int state)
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
                g.FillRectangle(barBrush, 2, 2, 8, height - 4);
            }

            using var font = PickSansFont(24f, FontStyle.Bold);
            using var textBrush = new SolidBrush(textCol);
            using var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
            string display = state == 1 ? $">  {label}" : $"   {label}";
            g.DrawString(display, font, textBrush, new RectangleF(24, 0, width - 36, height), sf);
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
        IReadOnlyList<ButtonArt> buttons)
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
        w.U8(1);                       // num_pages = 1

        // Page 0
        w.U8(0);                       // page_id = 0
        w.U8(0);                       // page_version = 0
        w.Zeros(8);                    // uo_mask_table (all operations allowed)
        w.U8(0); w.U8(0);              // in_effects: num_windows=0, num_effects=0
        w.U8(0); w.U8(0);              // out_effects: num_windows=0, num_effects=0
        w.U8(0);                       // animation_frame_rate_code = 0
        w.U16(buttons[0].Id);          // default_selected_button_id_ref
        w.U16(0);                      // default_activated_button_id_ref (none)
        w.U8(0);                       // palette_id_ref = 0
        w.U8((byte)buttons.Count);     // num_bogs (one BOG per button so all show together)

        foreach (var btn in buttons)
        {
            w.U16(btn.Id);             // default_valid_button_id_ref
            w.U8(1);                   // num_buttons = 1
            w.U16(btn.Id);             // button_id
            w.U16(btn.Id);             // numeric_select_value
            w.U8(0);                   // auto_action_flag=0 + 7 reserved bits
            w.U16((ushort)btn.X);
            w.U16((ushort)btn.Y);
            w.U16(btn.UpperId);
            w.U16(btn.LowerId);
            w.U16(btn.LeftId);
            w.U16(btn.RightId);
            w.U16(btn.NormalObjId);
            w.U16(btn.NormalObjId);
            w.U8(0);                   // normal_repeat_flag = 0
            w.U8(0xFF);                // selected_sound_id_ref = none
            w.U16(btn.SelectedObjId);
            w.U16(btn.SelectedObjId);
            w.U8(0);                   // selected_repeat_flag = 0
            w.U8(0xFF);                // activated_sound_id_ref = none
            w.U16(btn.ActivatedObjId);
            w.U16(btn.ActivatedObjId);
            w.U16((ushort)btn.Commands.Count);
            foreach (byte[] cmd in btn.Commands)
            {
                w.Bytes(cmd);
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
