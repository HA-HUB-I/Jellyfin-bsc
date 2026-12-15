using System;
using System.IO;
using System.Collections.Generic;
using SkiaSharp;

namespace Jellyfin.Plugin.BulsatcomChannel.Epg
{
    /// <summary>
    /// Renders a poster card (channel logo, programme title, channel name and airing time) with SkiaSharp,
    /// which Jellyfin already ships. Used for programmes that have no real poster, so that every
    /// broadcast in the guide still has a recognisable picture.
    /// </summary>
    public static class PosterCard
    {
        private const int Width = 400;
        private const int Height = 600;

        public static byte[] Render(string title, string channelTitle, string timeText, string? logoPath)
        {
            using var surface = SKSurface.Create(new SKImageInfo(Width, Height));
            var canvas = surface.Canvas;

            // Background: stable colour per channel.
            var hue = Math.Abs(StableHash(channelTitle)) % 360;
            using (var bg = new SKPaint { IsAntialias = true })
            {
                bg.Shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0), new SKPoint(0, Height),
                    new[] { SKColor.FromHsv(hue, 55, 38), SKColor.FromHsv(hue, 70, 14) },
                    null, SKShaderTileMode.Clamp);
                canvas.DrawRect(0, 0, Width, Height, bg);
            }

            // Big logo plate: the channel must be recognisable at a glance.
            var plate = new SKRect(28, 28, Width - 28, 348);
            using (var plateBg = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, 240) })
            {
                canvas.DrawRoundRect(plate, 22, 22, plateBg);
            }

            if (!string.IsNullOrEmpty(logoPath) && File.Exists(logoPath))
            {
                try
                {
                    using var bmp = SKBitmap.Decode(logoPath);
                    if (bmp != null)
                    {
                        var box = new SKRect(plate.Left + 22, plate.Top + 22, plate.Right - 22, plate.Bottom - 22);
                        var scale = Math.Min(box.Width / bmp.Width, box.Height / bmp.Height);
                        var w = bmp.Width * scale;
                        var h = bmp.Height * scale;
                        var dest = new SKRect(box.MidX - w / 2, box.MidY - h / 2, box.MidX + w / 2, box.MidY + h / 2);
                        using var paint = new SKPaint { IsAntialias = true };
                        using var img = SKImage.FromBitmap(bmp);
                        canvas.DrawImage(img, dest, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
                    }
                }
                catch
                {
                    // A broken logo must not break the card.
                }
            }
            else
            {
                // No logo file: show the channel name large instead.
                using var nameFont = new SKFont(FindTypeface(channelTitle, SKFontStyleWeight.Bold), 40);
                using var namePaint = new SKPaint { IsAntialias = true, Color = new SKColor(30, 30, 30) };
                var nameLines = Wrap(channelTitle, nameFont, plate.Width - 40, 3);
                var nTop = plate.MidY - (nameLines.Count * 48) / 2f;
                for (var i = 0; i < nameLines.Count; i++)
                {
                    canvas.DrawText(nameLines[i], (Width - nameFont.MeasureText(nameLines[i])) / 2, nTop + (i + 1) * 48 - 10, nameFont, namePaint);
                }
            }

            // What is on: smaller title under the logo.
            using var titleFont = new SKFont(FindTypeface(title, SKFontStyleWeight.Bold), 28);
            using var titlePaint = new SKPaint { IsAntialias = true, Color = SKColors.White };
            var lines = Wrap(title, titleFont, Width - 56, 4);
            var lineHeight = 36f;
            var areaTop = 372f;
            var areaHeight = Height - areaTop - 20;
            var top = areaTop + (areaHeight - lines.Count * lineHeight) / 2;
            for (var i = 0; i < lines.Count; i++)
            {
                var tw = titleFont.MeasureText(lines[i]);
                canvas.DrawText(lines[i], (Width - tw) / 2, top + (i + 1) * lineHeight - 6, titleFont, titlePaint);
            }

            if (!string.IsNullOrWhiteSpace(timeText))
            {
                using var smallFont = new SKFont(FindTypeface(timeText, SKFontStyleWeight.Normal), 22);
                using var smallPaint = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, 200) };
                DrawCentered(canvas, timeText, smallFont, smallPaint, Height - 18);
            }

            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 90);
            return data.ToArray();
        }

        private static void DrawCentered(SKCanvas canvas, string text, SKFont font, SKPaint paint, float y)
        {
            canvas.DrawText(text, (Width - font.MeasureText(text)) / 2, y, font, paint);
        }

        private static string Fit(string text, SKFont font, float maxWidth)
        {
            if (font.MeasureText(text) <= maxWidth)
            {
                return text;
            }

            while (text.Length > 1 && font.MeasureText(text + "…") > maxWidth)
            {
                text = text.Substring(0, text.Length - 1);
            }

            return text + "…";
        }

        private static List<string> Wrap(string text, SKFont font, float maxWidth, int maxLines)
        {
            var lines = new List<string>();
            var current = string.Empty;
            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = current.Length == 0 ? word : current + " " + word;
                if (font.MeasureText(candidate) <= maxWidth)
                {
                    current = candidate;
                    continue;
                }

                if (current.Length > 0)
                {
                    lines.Add(current);
                }

                current = font.MeasureText(word) <= maxWidth ? word : Fit(word, font, maxWidth);
                if (lines.Count == maxLines - 1)
                {
                    break;
                }
            }

            if (current.Length > 0 && lines.Count < maxLines)
            {
                lines.Add(current);
            }

            if (lines.Count == maxLines && text.Length > string.Join(" ", lines).Length)
            {
                lines[maxLines - 1] = Fit(lines[maxLines - 1] + "…", font, maxWidth);
            }

            return lines;
        }

        /// <summary>Picks a typeface that has Cyrillic glyphs (falls back to whatever matches the first letter).</summary>
        private static SKTypeface FindTypeface(string sample, SKFontStyleWeight weight)
        {
            var style = new SKFontStyle(weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
            var preferred = SKTypeface.FromFamilyName("DejaVu Sans", style);
            if (preferred != null && !string.IsNullOrEmpty(sample) && preferred.ContainsGlyph(sample[0]))
            {
                return preferred;
            }

            var match = SKFontManager.Default.MatchCharacter(null, style, null, string.IsNullOrEmpty(sample) ? 'А' : sample[0]);
            return match ?? preferred ?? SKTypeface.Default;
        }

        private static int StableHash(string s)
        {
            unchecked
            {
                var h = 17;
                foreach (var c in s)
                {
                    h = (h * 31) + c;
                }

                return h;
            }
        }
    }
}
