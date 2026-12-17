using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Emby.Plugin.DanmuApi.Danmu
{
    public class AssOptions
    {
        public int FontSize { get; set; } = 52;
        public double ScrollSeconds { get; set; } = 12.0;
        public double StaticSeconds { get; set; } = 5.0;
        public int MaxRows { get; set; } = 18;
        public int AreaPercent { get; set; } = 100;
        public double OffsetSeconds { get; set; } = 0.0;
        public int OpacityPercent { get; set; } = 100;
    }

    /// <summary>
    /// Converts dandanplay-style danmu comments to an ASS subtitle file.
    /// Direct port of the Kodi plugin's ass.py (v0.2.7), including the
    /// opacity fix: the alpha is applied to all four style colours
    /// (fill, secondary, outline, shadow) plus a per-dialogue override,
    /// otherwise the opaque black outline keeps danmu looking solid
    /// no matter how far the fill fades.
    /// </summary>
    public static class AssConverter
    {
        public const int PlayResX = 1920;
        public const int PlayResY = 1080;

        private static readonly Regex AlphaRegex = new Regex("&H[0-9A-Fa-f]{2}");

        private struct Parsed
        {
            public double Time;
            public int Mode;
            public int Color;
            public string Text;
        }

        private static string AssTime(double seconds)
        {
            if (seconds < 0) seconds = 0;
            var totalCenti = (int)Math.Round(seconds * 100);
            int h, rem, m, s, c;
            h = Math.DivRem(totalCenti, 360000, out rem);
            m = Math.DivRem(rem, 6000, out rem);
            s = Math.DivRem(rem, 100, out c);
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}.{3:00}", h, m, s, c);
        }

        private static double TextWidth(string text, int fontSize)
        {
            var width = 0.0;
            foreach (var ch in text)
            {
                if (ch > 0xFF) width += fontSize;            // CJK / full-width
                else if (ch < 128) width += fontSize * 0.55; // ASCII
                else width += fontSize * 0.85;
            }
            return width;
        }

        private static string Escape(string text)
        {
            text = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            // ASS override blocks use {}; neutralise them.
            text = text.Replace("{", "｛").Replace("}", "｝");
            text = text.Replace("\\", "＼");
            return text.Trim();
        }

        private static string ColorTag(int colorDec)
        {
            if (colorDec == 0 || colorDec == 16777215) return string.Empty;
            var r = (colorDec >> 16) & 0xFF;
            var g = (colorDec >> 8) & 0xFF;
            var b = colorDec & 0xFF;
            return string.Format(CultureInfo.InvariantCulture, "{{\\c&H{0:X2}{1:X2}{2:X2}&}}", b, g, r);
        }

        private static bool TryParseComment(CommentDto comment, out Parsed parsed)
        {
            parsed = new Parsed();
            var p = comment.P ?? string.Empty;
            var parts = p.Split(',');
            double t;
            if (parts.Length == 0 ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out t))
            {
                return false;
            }

            var mode = 1;
            var color = 16777215;
            if (parts.Length > 1)
            {
                double m;
                if (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out m))
                {
                    mode = (int)m;
                }
            }
            if (parts.Length > 2)
            {
                var raw = parts[2].Split('[')[0];
                double col;
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out col))
                {
                    color = (int)col;
                }
            }

            var text = Escape(comment.M);
            if (text.Length == 0) return false;
            parsed = new Parsed { Time = t, Mode = mode, Color = color, Text = text };
            return true;
        }

        private static int IndexOfMin(double[] values)
        {
            var best = 0;
            for (var i = 1; i < values.Length; i++)
            {
                if (values[i] < values[best]) best = i;
            }
            return best;
        }

        public static string CommentsToAss(List<CommentDto> comments, AssOptions options, out int lineCount)
        {
            options = options ?? new AssOptions();
            var fontSize = options.FontSize;
            var opacity = Math.Max(10, Math.Min(100, options.OpacityPercent));
            // ASS alpha is inverted: 00 = opaque, FF = fully transparent.
            var alpha = ((int)Math.Round((100 - opacity) * 255 / 100.0)).ToString("X2", CultureInfo.InvariantCulture);
            var rowHeight = (int)(fontSize * 1.4);
            var usableHeight = PlayResY * Math.Max(10, Math.Min(100, options.AreaPercent)) / 100;
            var autoRows = Math.Max(1, usableHeight / rowHeight);
            var rows = options.MaxRows > 0 ? Math.Min(autoRows, options.MaxRows) : autoRows;

            var parsed = new List<Parsed>();
            foreach (var comment in comments ?? new List<CommentDto>())
            {
                Parsed item;
                if (TryParseComment(comment, out item)) parsed.Add(item);
            }
            parsed.Sort((a, b) => a.Time.CompareTo(b.Time));

            var alphaTag = opacity < 100
                ? "{\\1a&H" + alpha + "&\\2a&H" + alpha + "&\\3a&H" + alpha + "&\\4a&H" + alpha + "&}"
                : string.Empty;

            var sb = new StringBuilder();
            sb.Append("[Script Info]\n");
            sb.Append("Title: Danmu from danmu_api\n");
            sb.Append("ScriptType: v4.00+\n");
            sb.Append("PlayResX: ").Append(PlayResX).Append('\n');
            sb.Append("PlayResY: ").Append(PlayResY).Append('\n');
            sb.Append("WrapStyle: 2\n");
            sb.Append("ScaledBorderAndShadow: yes\n\n");
            sb.Append("[V4+ Styles]\n");
            sb.Append("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, " +
                      "OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, " +
                      "ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, " +
                      "Alignment, MarginL, MarginR, MarginV, Encoding\n");
            sb.Append(StyleLine("Danmu", fontSize, alpha, 7)).Append('\n');
            sb.Append(StyleLine("DanmuTop", fontSize, alpha, 8)).Append('\n');
            sb.Append(StyleLine("DanmuBottom", fontSize, alpha, 2)).Append('\n');
            sb.Append("\n[Events]\n");
            sb.Append("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");

            var scrollFree = new double[rows];
            var topFree = new double[rows];
            var bottomFree = new double[rows];
            var lines = new List<string>();

            foreach (var item in parsed)
            {
                var start = item.Time + options.OffsetSeconds;
                if (start < 0) continue;
                var colorTag = ColorTag(item.Color);
                if (item.Mode == 5) // top static
                {
                    var row = IndexOfMin(topFree);
                    if (topFree[row] > start) continue;
                    var y = row * rowHeight + 4;
                    var end = start + options.StaticSeconds;
                    topFree[row] = end;
                    lines.Add(string.Format(CultureInfo.InvariantCulture,
                        "Dialogue: 0,{0},{1},DanmuTop,,0,0,0,,{{\\pos({2},{3})}}{4}{5}{6}",
                        AssTime(start), AssTime(end), PlayResX / 2, y, alphaTag, colorTag, item.Text));
                }
                else if (item.Mode == 4) // bottom static
                {
                    var row = IndexOfMin(bottomFree);
                    if (bottomFree[row] > start) continue;
                    var y = PlayResY - row * rowHeight - 4;
                    var end = start + options.StaticSeconds;
                    bottomFree[row] = end;
                    lines.Add(string.Format(CultureInfo.InvariantCulture,
                        "Dialogue: 0,{0},{1},DanmuBottom,,0,0,0,,{{\\pos({2},{3})}}{4}{5}{6}",
                        AssTime(start), AssTime(end), PlayResX / 2, y, alphaTag, colorTag, item.Text));
                }
                else // scrolling (mode 1 and anything else)
                {
                    var width = TextWidth(item.Text, fontSize);
                    var row = IndexOfMin(scrollFree);
                    if (scrollFree[row] > start) continue;
                    var y = row * rowHeight + 4;
                    var end = start + options.ScrollSeconds;
                    var speed = (PlayResX + width) / options.ScrollSeconds;
                    scrollFree[row] = start + (speed > 0 ? width / speed : options.ScrollSeconds);
                    lines.Add(string.Format(CultureInfo.InvariantCulture,
                        "Dialogue: 0,{0},{1},Danmu,,0,0,0,,{{\\move({2},{3},{4},{3})}}{5}{6}{7}",
                        AssTime(start), AssTime(end), PlayResX, y, -(int)width - 10,
                        alphaTag, colorTag, item.Text));
                }
            }

            foreach (var line in lines) sb.Append(line).Append('\n');
            lineCount = lines.Count;
            return sb.ToString();
        }

        private static string StyleLine(string name, int fontSize, string alpha, int alignment)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "Style: {0},SimHei,{1},&H{2}FFFFFF,&H{2}FFFFFF,&H{2}000000,&H{2}000000," +
                "0,0,0,0,100,100,0,0,1,2,0,{3},0,0,0,1",
                name, fontSize, alpha, alignment);
        }

        /// <summary>
        /// Rewrite style colour alphas in a server-provided ASS text
        /// (same fix as the Kodi plugin): all four colour fields of Style
        /// lines get the configured opacity, otherwise the opaque outline
        /// keeps the danmu looking solid.
        /// </summary>
        public static string ApplyOpacityToAss(string assText, int opacityPercent)
        {
            var opacity = Math.Max(10, Math.Min(100, opacityPercent));
            if (opacity >= 100 || string.IsNullOrEmpty(assText)) return assText;
            var alpha = ((int)Math.Round((100 - opacity) * 255 / 100.0)).ToString("X2", CultureInfo.InvariantCulture);
            var outLines = new List<string>();
            foreach (var rawLine in Regex.Split(assText, "\r\n|\r|\n"))
            {
                var line = rawLine;
                if (line.StartsWith("Style:", StringComparison.Ordinal))
                {
                    var fields = line.Split(',');
                    for (var idx = 3; idx <= 6 && idx < fields.Length; idx++)
                    {
                        fields[idx] = AlphaRegex.Replace(fields[idx].Trim(), "&H" + alpha, 1);
                    }
                    line = string.Join(",", fields);
                }
                outLines.Add(line);
            }
            return string.Join("\n", outLines.ToArray()) + "\n";
        }

        /// <summary>
        /// Rebuild an existing danmu ASS at a different font size
        /// without the raw comments (server-provided ASS, or backfill
        /// from a small sidecar with no XML): style font sizes are
        /// replaced and every \pos / \move y coordinate is scaled by
        /// the same ratio so rows keep their spacing. Dialogues whose
        /// scaled row would fall off the bottom of the 1080p canvas
        /// are dropped, mirroring the row cap a fresh conversion at
        /// the larger size would apply. Prefer regenerating from
        /// comments when they are available; this is the fallback.
        /// </summary>
        public static string RescaleFontSize(string assText, int newFontSize)
        {
            if (string.IsNullOrEmpty(assText) || newFontSize <= 0) return assText;
            var oldFontSize = 0;
            foreach (var rawLine in Regex.Split(assText, "\r\n|\r|\n"))
            {
                if (!rawLine.StartsWith("Style:", StringComparison.Ordinal)) continue;
                var fields = rawLine.Split(',');
                int size;
                if (fields.Length > 2 &&
                    int.TryParse(fields[2].Trim(), out size) && size > 0)
                {
                    oldFontSize = size;
                    break;
                }
            }
            if (oldFontSize <= 0 || oldFontSize == newFontSize) return assText;
            var ratio = (double)newFontSize / oldFontSize;

            var outLines = new List<string>();
            foreach (var rawLine in Regex.Split(assText, "\r\n|\r|\n"))
            {
                var line = rawLine;
                if (line.StartsWith("Style:", StringComparison.Ordinal))
                {
                    var fields = line.Split(',');
                    if (fields.Length > 2)
                    {
                        fields[2] = newFontSize.ToString(CultureInfo.InvariantCulture);
                        line = string.Join(",", fields);
                    }
                    outLines.Add(line);
                    continue;
                }
                if (line.StartsWith("Dialogue:", StringComparison.Ordinal))
                {
                    var drop = false;
                    line = Regex.Replace(line,
                        @"\\pos\(\s*(-?\d+)\s*,\s*(-?\d+)\s*\)",
                        m =>
                        {
                            var y = (int)Math.Round(
                                int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * ratio);
                            if (y > PlayResY - 10) drop = true;
                            return "\\pos(" + m.Groups[1].Value + "," +
                                   y.ToString(CultureInfo.InvariantCulture) + ")";
                        });
                    line = Regex.Replace(line,
                        @"\\move\(\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)",
                        m =>
                        {
                            var y1 = (int)Math.Round(
                                int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * ratio);
                            var y2 = (int)Math.Round(
                                int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) * ratio);
                            if (y1 > PlayResY - 10) drop = true;
                            return "\\move(" + m.Groups[1].Value + "," +
                                   y1.ToString(CultureInfo.InvariantCulture) + "," +
                                   m.Groups[3].Value + "," +
                                   y2.ToString(CultureInfo.InvariantCulture);
                        });
                    if (drop) continue;
                }
                outLines.Add(line);
            }
            return string.Join("\n", outLines.ToArray()) + "\n";
        }

        /// <summary>
        /// Parse a saved Bilibili-format danmu XML sidecar
        /// (&lt;d p="time,mode,color,..."&gt;text&lt;/d&gt;) back into
        /// comments, so the TV track can be backfilled locally with
        /// no danmu_api call. Returns an empty list on bad input.
        /// </summary>
        public static List<CommentDto> ParseDanmuXml(string xml)
        {
            var comments = new List<CommentDto>();
            if (string.IsNullOrEmpty(xml)) return comments;
            foreach (Match match in Regex.Matches(xml,
                "<d\\s+p=\"([^\"]*)\"[^>]*>(.*?)</d>",
                RegexOptions.Singleline))
            {
                var text = match.Groups[2].Value
                    .Replace("&lt;", "<").Replace("&gt;", ">")
                    .Replace("&quot;", "\"").Replace("&apos;", "'")
                    .Replace("&amp;", "&");
                if (text.Trim().Length == 0) continue;
                comments.Add(new CommentDto { P = match.Groups[1].Value, M = text });
            }
            return comments;
        }
    }
}
