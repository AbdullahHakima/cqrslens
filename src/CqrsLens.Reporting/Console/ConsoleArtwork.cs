using System.Globalization;
using System.Text;

namespace CqrsLens;

public static class ConsoleArtwork {
    public static bool ShouldUseColor(TextWriter writer, bool? explicitColor) => ConsoleColorPolicy.ShouldUseColor(writer, explicitColor);
    public static bool ShouldShowBanner(TextWriter writer, bool? explicitBanner, bool gitHubAnnotations)
        => ConsoleColorPolicy.ShouldShowBanner(writer, explicitBanner, gitHubAnnotations);
    public static string RenderLogoBanner(string version, bool useColor, bool? ascii = null) => ConsoleLogoRenderer.Render(version, useColor,
            ConsolePalette.Resolve(), ConsoleGlyphs.Resolve(ascii), ConsoleWidth.Resolve());
    public static string RenderLogoBanner(string version, bool useColor, int width, bool? ascii = null) => ConsoleLogoRenderer.Render(version, useColor,
            ConsolePalette.Resolve(), ConsoleGlyphs.Resolve(ascii), width);
    public static IReadOnlyList<string> RenderAsciiTextLines(string text, int maxCharsPerLine = 12) => AsciiTextRenderer.RenderLines(text, maxCharsPerLine);
    public static string RenderWatermarkStamp(string watermark, bool useColor = false)
        => WatermarkStampRenderer.Render(watermark, useColor, ConsolePalette.Resolve(), ConsoleGlyphs.Unicode);
    public static string RenderWatermarkStamp(string watermark, bool useColor, bool? ascii) => WatermarkStampRenderer.Render(watermark, useColor,
            ConsolePalette.Resolve(), ConsoleGlyphs.Resolve(ascii));
    public static string RenderSummaryCard(AnalysisResult result, string outputPath, bool useColor,
        bool? ascii = null) => ConsoleSummaryCardRenderer.Render(result, useColor,
            ConsolePalette.Resolve(), ConsoleGlyphs.Resolve(ascii), ConsoleWidth.Resolve());
    public static string RenderSummaryCard(AnalysisResult result, string outputPath, bool useColor,
        int width, bool? ascii = null) => ConsoleSummaryCardRenderer.Render(result, useColor, ConsolePalette.Resolve(), ConsoleGlyphs.Resolve(ascii), width);
    public static string FormatProgressBar(ScanProgress progress, bool useColor, int barWidth = 24,
        bool? ascii = null) => ConsoleProgressBarRenderer.Format(progress, useColor, ConsolePalette.Resolve(), ConsoleGlyphs.Resolve(ascii), barWidth);
    public static string Colorize(string text, byte r, byte g, byte b, bool bold = false) => AnsiColor.Colorize(text, r, g, b, bold);
    private static string Repeat(string glyph, int count)
        => count <= 0 ? string.Empty : glyph.Length == 1 ? new string(glyph[0], count) : string.Concat(Enumerable.Repeat(glyph, count));

    internal static class AnsiColor {
        internal static string Colorize(string text, byte r, byte g, byte b, bool bold = false) {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return bold ? $"\x1b[1;38;2;{r};{g};{b}m{text}\x1b[0m" : $"\x1b[38;2;{r};{g};{b}m{text}\x1b[0m";
        }
        internal static string Colorize(string text, (byte R, byte G, byte B) color, bool bold = false) => Colorize(text, color.R, color.G, color.B, bold);
        internal static int VisibleLength(string text) {
            var length = 0;
            for (var i = 0; i < text.Length; i++) {
                if (text[i] != '\x1b') { length++; continue; }
                // Skip a CSI sequence: ESC [ ... final-byte.
                i++;
                if (i < text.Length && text[i] == '[') {
                    i++;
                    while (i < text.Length && (text[i] < '@' || text[i] > '~')) i++;
                }
            }
            return length;
        }
        internal static void AppendGradientLine(StringBuilder sb, string line, (byte R, byte G, byte B)[] stops, double offsetBias = 0.0) {
            if (string.IsNullOrEmpty(line)) { sb.AppendLine(); return; }
            var len = Math.Max(1, line.Length - 1);
            for (var i = 0; i < line.Length; i++) {
                var ch = line[i];
                if (ch == ' ') { sb.Append(' '); continue; }
                var t = Math.Clamp((double)i / len * 0.75 + offsetBias, 0.0, 1.0);
                var (r, g, b) = InterpolateStops(stops, t);
                sb.Append($"\x1b[38;2;{r};{g};{b}m{ch}");
            }
            sb.AppendLine("\x1b[0m");
        }
        private static (byte R, byte G, byte B) InterpolateStops((byte R, byte G, byte B)[] stops, double t) {
            if (stops.Length == 0) return (255, 255, 255);
            if (stops.Length == 1 || t <= 0.0) return stops[0];
            if (t >= 1.0) return stops[^1];
            var scaled = t * (stops.Length - 1);
            var idx = Math.Min((int)Math.Floor(scaled), stops.Length - 2);
            var localT = scaled - idx;
            var a = stops[idx];
            var b = stops[idx + 1];
            var r = (byte)Math.Round(a.R + (b.R - a.R) * localT);
            var g = (byte)Math.Round(a.G + (b.G - a.G) * localT);
            var bl = (byte)Math.Round(a.B + (b.B - a.B) * localT);
            return (r, g, bl);
        }
    }

    internal static class AsciiTextRenderer {
        internal static IReadOnlyList<string> RenderLines(string text, int maxCharsPerLine) {
            var normalized = ConsoleText.CollapseWhitespace(text).ToUpperInvariant();
            if (normalized.Length == 0) return Array.Empty<string>();
            maxCharsPerLine = Math.Max(4, maxCharsPerLine);
            var chunks = ConsoleText.ChunkText(normalized, maxCharsPerLine);
            var output = new List<string>(chunks.Count * 6);
            for (var c = 0; c < chunks.Count; c++) {
                if (c > 0) output.Add(string.Empty);
                var chunk = chunks[c];
                var rows = new StringBuilder[5];
                for (var r = 0; r < 5; r++) rows[r] = new StringBuilder();
                for (var i = 0; i < chunk.Length; i++) {
                    if (i > 0) {
                        for (var r = 0; r < 5; r++) rows[r].Append(' ');
                    }
                    var glyph = BlockFont.GetGlyph(chunk[i]);
                    for (var r = 0; r < 5; r++) rows[r].Append(glyph[r]);
                }
                var trimmedRows = rows.Select(r => r.ToString().TrimEnd()).ToArray();
                var chunkWidth = trimmedRows.Max(r => r.Length);
                for (var r = 0; r < 5; r++) output.Add(trimmedRows[r].PadRight(chunkWidth));
            }
            return output;
        }
    }

    internal static class BlockFont {
        private static readonly Dictionary<char, string[]> Glyphs = new() {
            ['A'] = new[] { " ███ ", "█   █", "█████", "█   █", "█   █" }, ['B'] = new[] { "████ ", "█   █", "████ ", "█   █", "████ " },
            ['C'] = new[] { " ████", "█    ", "█    ", "█    ", " ████" }, ['D'] = new[] { "████ ", "█   █", "█   █", "█   █", "████ " },
            ['E'] = new[] { "█████", "█    ", "████ ", "█    ", "█████" }, ['F'] = new[] { "█████", "█    ", "████ ", "█    ", "█    " },
            ['G'] = new[] { " ████", "█    ", "█  ██", "█   █", " ████" }, ['H'] = new[] { "█   █", "█   █", "█████", "█   █", "█   █" },
            ['I'] = new[] { " ███ ", "  █  ", "  █  ", "  █  ", " ███ " }, ['J'] = new[] { "  ███", "    █", "    █", "█   █", " ███ " },
            ['K'] = new[] { "█   █", "█  █ ", "███  ", "█  █ ", "█   █" }, ['L'] = new[] { "█    ", "█    ", "█    ", "█    ", "█████" },
            ['M'] = new[] { "█   █", "██ ██", "█ █ █", "█   █", "█   █" }, ['N'] = new[] { "█   █", "██  █", "█ █ █", "█  ██", "█   █" },
            ['O'] = new[] { " ███ ", "█   █", "█   █", "█   █", " ███ " }, ['P'] = new[] { "████ ", "█   █", "████ ", "█    ", "█    " },
            ['Q'] = new[] { " ███ ", "█   █", "█   █", "█  ██", " ████" }, ['R'] = new[] { "████ ", "█   █", "████ ", "█  █ ", "█   █" },
            ['S'] = new[] { " ████", "█    ", " ███ ", "    █", "████ " }, ['T'] = new[] { "█████", "  █  ", "  █  ", "  █  ", "  █  " },
            ['U'] = new[] { "█   █", "█   █", "█   █", "█   █", " ███ " }, ['V'] = new[] { "█   █", "█   █", "█   █", " █ █ ", "  █  " },
            ['W'] = new[] { "█   █", "█   █", "█ █ █", "██ ██", "█   █" }, ['X'] = new[] { "█   █", " █ █ ", "  █  ", " █ █ ", "█   █" },
            ['Y'] = new[] { "█   █", " █ █ ", "  █  ", "  █  ", "  █  " }, ['Z'] = new[] { "█████", "   █ ", "  █  ", " █   ", "█████" },
            ['0'] = new[] { " ███ ", "█  ██", "█ █ █", "██  █", " ███ " }, ['1'] = new[] { " ██  ", "  █  ", "  █  ", "  █  ", "████ " },
            ['2'] = new[] { "████ ", "    █", " ███ ", "█    ", "█████" }, ['3'] = new[] { "████ ", "    █", " ███ ", "    █", "████ " },
            ['4'] = new[] { "█   █", "█   █", "█████", "    █", "    █" }, ['5'] = new[] { "█████", "█    ", "████ ", "    █", "████ " },
            ['6'] = new[] { " ███ ", "█    ", "████ ", "█   █", " ███ " }, ['7'] = new[] { "█████", "    █", "   █ ", "  █  ", "  █  " },
            ['8'] = new[] { " ███ ", "█   █", " ███ ", "█   █", " ███ " }, ['9'] = new[] { " ███ ", "█   █", " ████", "    █", " ███ " },
            [' '] = new[] { "   ", "   ", "   ", "   ", "   " }, ['-'] = new[] { "     ", "     ", "█████", "     ", "     " },
            ['_'] = new[] { "     ", "     ", "     ", "     ", "█████" }, ['.'] = new[] { "  ", "  ", "  ", "  ", "██" },
            [':'] = new[] { "  ", "██", "  ", "██", "  " }, ['/'] = new[] { "    █", "   █ ", "  █  ", " █   ", "█    " },
            ['!'] = new[] { "██", "██", "██", "  ", "██" }, ['+'] = new[] { "     ", "  █  ", "█████", "  █  ", "     " },
            ['#'] = new[] { " █ █ ", "█████", " █ █ ", "█████", " █ █ " }, ['('] = new[] { "  █", " █ ", " █ ", " █ ", "  █" },
            [')'] = new[] { "█  ", " █ ", " █ ", " █ ", "█  " }, ['&'] = new[] { " ██  ", "█  █ ", " ██  ", "█  █ ", " ██ █" },
        };
        internal static string[] GetGlyph(char c) {
            var upper = char.ToUpperInvariant(c);
            if (Glyphs.TryGetValue(upper, out var glyph)) return glyph;
            return new[] {
                " ███ ", "█   █", $"  {upper}  ", "█   █", " ███ ",
            };
        }
    }

    internal static class BrandMarkGlyphs {
        internal static readonly string[] Rows = {
            "##.......##", "##.......##", ".#########.", "##...#...##", "##.#.#.#.##", "##.#.#.#.##", "##.......##", "##..###..##",
            ".###.#.###.", ".###.#.###.", "..#######..",
        };
    }

    internal static class BrandMarkRenderer {
        internal const int Width = 11;
        internal const int Height = 6;
        internal static IReadOnlyList<string> Render() => HalfBlockCanvas.Compress(BrandMarkGlyphs.Rows);
    }

    internal static class BrandWordmarkGlyphs {
        internal const int Height = 10;
        private static readonly Dictionary<char, string[]> Glyphs = new() {
            ['A'] = new[]
            {
                "...####...", "..######..", ".##....##.", "##......##", "##......##", "##########", "##########", "##......##", "##......##", "##......##",
            }, ['C'] = new[] {
                "..######..", ".########.", "###....###", "##........", "##........", "##........", "##........", "###....###", ".########.", "..######..",
            }, ['N'] = new[] {
                "##......##", "###.....##", "####....##", "##.##...##", "##..##..##", "##...##.##", "##....####", "##.....###", "##......##", "##......##",
            }, ['O'] = new[] {
                "..######..", ".########.", "###....###", "##......##", "##......##", "##......##", "##......##", "###....###", ".########.", "..######..",
            }, ['T'] = new[] {
                ".########.", "##########", "##..##..##", "....##....", "....##....", "....##....", "....##....", "....##....", "....##....", "....##....",
            }, ['U'] = new[] {
                "##......##", "##......##", "##......##", "##......##", "##......##", "##......##", "##......##", "###....###", ".########.", "..######..",
            }, [' '] = new[] { "....", "....", "....", "....", "....", "....", "....", "....", "....", "....", },
        };
        internal static string[] Get(char glyph) => Glyphs.TryGetValue(char.ToUpperInvariant(glyph), out var rows) ? rows : Glyphs[' '];
    }

    internal static class BrandWordmarkRenderer {
        private const int GlyphWidth = 10;
        internal static int Measure(string text, int letterGap = 1) => string.IsNullOrEmpty(text)
                ? 0 : text.Length * GlyphWidth + (text.Length - 1) * letterGap;
        internal static IReadOnlyList<string> Render(string text, int letterGap = 1) {
            if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
            var pixelRows = new string[BrandWordmarkGlyphs.Height];
            var sb = new StringBuilder();
            for (var row = 0; row < pixelRows.Length; row++) {
                sb.Clear();
                for (var i = 0; i < text.Length; i++) {
                    if (i > 0) sb.Append(' ', letterGap);
                    sb.Append(BrandWordmarkGlyphs.Get(text[i])[row]);
                }
                pixelRows[row] = sb.ToString();
            }
            return HalfBlockCanvas.Compress(pixelRows);
        }
    }

    internal static class ConsoleColorPolicy {
        internal static bool ShouldUseColor(TextWriter writer, bool? explicitColor) {
            if (explicitColor.HasValue) return explicitColor.Value;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))) return false;
            if (string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase)) return false;
            if (ReferenceEquals(writer, Console.Error)) return !Console.IsErrorRedirected;
            return ReferenceEquals(writer, Console.Out) && !Console.IsOutputRedirected;
        }
        internal static bool ShouldShowBanner(TextWriter writer, bool? explicitBanner, bool gitHubAnnotations) {
            if (explicitBanner.HasValue) return explicitBanner.Value;
            if (gitHubAnnotations) return false;
            return ReferenceEquals(writer, Console.Out) && !Console.IsOutputRedirected;
        }
    }

    internal sealed record ConsoleGlyphs(string Pass, string Warn, string Fail, string Bullet, string Separator, string Ellipsis,
        string BarFilled, string BarEmpty, string Horizontal, string Vertical,
        string TopLeft, string TopRight, string BottomLeft, string BottomRight, string LeftTee, string RightTee,
        string DoubleHorizontal, string DoubleVertical, string DoubleTopLeft, string DoubleTopRight,
        string DoubleBottomLeft, string DoubleBottomRight, string DoubleLeftTee, string DoubleRightTee, string StampMark, bool SupportsBlockArt) {
        public static ConsoleGlyphs Unicode { get; } = new("✔", "▲", "✖", "◆", "·", "…", "█", "░", "─", "│",
            "╭", "╮", "╰", "╯", "├", "┤", "═", "║", "╔", "╗", "╚", "╝", "╟", "╢", "◈", true);
        public static ConsoleGlyphs Ascii { get; } = new("+", "!", "x", "*", "-", "...", "#", "-", "-", "|",
            "+", "+", "+", "+", "+", "+", "=", "|", "+", "+", "+", "+", "+", "+", "*", false);
        public static ConsoleGlyphs Resolve(bool? ascii = null) => (ascii ?? ReadAsciiEnvironmentVariable()) ? Ascii : Unicode;
        private static bool ReadAsciiEnvironmentVariable() {
            var value = Environment.GetEnvironmentVariable("CQRSLENS_ASCII");
            if (string.IsNullOrWhiteSpace(value)) return false;
            return value.Trim().ToLowerInvariant() switch { "1" or "true" or "yes" or "on" => true, _ => false, };
        }
    }

    internal static class ConsoleLogoRenderer {
        private const string Wordmark = "NOCTUA"; private const string Tagline = "A lens for the CQRS codebase you already have.";
        private const int MarkGap = 4; private const int CompactGap = 3;
        internal static string Render(string version, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs, int width) {
            var sb = new StringBuilder();
            foreach (var line in Compose(version, useColor, palette, glyphs, width)) sb.AppendLine(line);
            return sb.ToString();
        }
        private static IReadOnlyList<string> Compose(string version, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs, int width) {
            // Half-block glyphs are East-Asian-Ambiguous and have no single-width
            // equivalent, so a CJK terminal gets a text masthead instead of art.
            if (!glyphs.SupportsBlockArt) return TextMasthead(version, useColor, palette, glyphs, width);
            var mark = BrandMarkRenderer.Render();
            var wordmark = BrandWordmarkRenderer.Render(Wordmark);
            var wordmarkWidth = BrandWordmarkRenderer.Measure(Wordmark);
            var compactWidth = BrandMarkRenderer.Width + CompactGap + Tagline.Length;
            var lines = new List<string>();
            var taglineInLockup = false;
            var versionInLockup = false;
            if (width >= BrandMarkRenderer.Width + MarkGap + wordmarkWidth) {
                lines.AddRange(SideBySide(mark, wordmark, MarkGap, palette.Accent, palette.Ink, useColor));
            } else if (width >= wordmarkWidth) {
                lines.AddRange(Paint(wordmark, palette.Ink, useColor));
            } else if (width >= compactWidth) {
                lines.AddRange(CompactLockup(mark, useColor, palette));
                taglineInLockup = true;
            } else { lines.Add(BuildTextLockup(version, useColor, palette, glyphs, width)); versionInLockup = true; }
            if (taglineInLockup) return lines;
            var lockupWidth = lines.Max(line => AnsiColor.VisibleLength(line));
            if (lines.Count > 1) lines.Add(string.Empty);
            lines.Add(Center(BuildTagline(version, width, useColor, palette, glyphs, includeVersion: !versionInLockup), lockupWidth));
            return lines;
        }
        private static IReadOnlyList<string> TextMasthead(string version, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs, int width) {
            var head = $"{glyphs.Bullet} {Wordmark}";
            var tagline = $"{Tagline} {glyphs.Separator} v{version}";
            var fittedHead = head.Length <= width ? head : ConsoleText.Truncate(head, width, glyphs.Ellipsis);
            var fittedTagline = tagline.Length <= width ? tagline : ConsoleText.Truncate(tagline, width, glyphs.Ellipsis);
            return new[] {
                useColor ? AnsiColor.Colorize(fittedHead, palette.Accent, bold: true) : fittedHead,
                useColor ? AnsiColor.Colorize(fittedTagline, palette.InkMuted) : fittedTagline,
            };
        }
        private static IReadOnlyList<string> CompactLockup(IReadOnlyList<string> mark, bool useColor, ConsolePalette palette) {
            var right = new[] { (Text: Wordmark, Color: palette.Ink, Bold: true), (Text: Tagline, Color: palette.InkMuted, Bold: false), };
            var markWidth = mark.Max(line => line.Length);
            var height = Math.Max(mark.Count, right.Length);
            var markOffset = (height - mark.Count) / 2;
            var rightOffset = (height - right.Length) / 2;
            var lines = new List<string>(height);
            for (var row = 0; row < height; row++) {
                var markIndex = row - markOffset;
                var markLine = markIndex >= 0 && markIndex < mark.Count ? mark[markIndex]
                    : string.Empty;
                var rightIndex = row - rightOffset;
                var rightText = rightIndex >= 0 && rightIndex < right.Length ? right[rightIndex].Text : string.Empty;
                var rightColor = rightIndex >= 0 && rightIndex < right.Length ? right[rightIndex].Color : palette.Ink;
                var bold = rightIndex >= 0 && rightIndex < right.Length && right[rightIndex].Bold;
                var plain = (markLine.PadRight(markWidth) + new string(' ', CompactGap) + rightText).TrimEnd();
                lines.Add(useColor ? PaintTwoTone(plain, markWidth + CompactGap, palette.Accent, rightColor, bold) : plain);
            }
            return lines;
        }
        private static string BuildTextLockup(string version, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs, int width) {
            var head = $"{glyphs.Bullet} {Wordmark}";
            var tail = $" {glyphs.Separator} v{version}";
            var text = head + tail;
            if (text.Length > width) {
                text = head.Length <= width ? head : ConsoleText.Truncate(head, width, glyphs.Ellipsis);
                return useColor ? AnsiColor.Colorize(text, palette.Accent, bold: true) : text;
            }
            if (!useColor) return text;
            return AnsiColor.Colorize(head, palette.Accent, bold: true) + AnsiColor.Colorize(tail, palette.InkMuted);
        }
        private static string BuildTagline(string version, int width, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs, bool includeVersion) {
            var rule = glyphs.Horizontal + glyphs.Horizontal;
            var suffix = includeVersion ? $" {glyphs.Separator} v{version}" : string.Empty;
            var decorated = $"{rule} {glyphs.Bullet} {Tagline}{suffix}";
            // Below the decorated width the tagline collapses to bare text, then truncates.
            if (decorated.Length > width) {
                var plain = ConsoleText.Truncate(Tagline, width, glyphs.Ellipsis);
                return useColor ? AnsiColor.Colorize(plain, palette.InkMuted) : plain;
            }
            if (!useColor) return decorated;
            return AnsiColor.Colorize(rule + " ", palette.Rule) + AnsiColor.Colorize(glyphs.Bullet + " ", palette.Accent) +
                   AnsiColor.Colorize(Tagline, palette.InkMuted) + (includeVersion
                       ? AnsiColor.Colorize($" {glyphs.Separator} ", palette.Rule) + AnsiColor.Colorize($"v{version}", palette.Accent) : string.Empty);
        }
        private static IReadOnlyList<string> SideBySide(IReadOnlyList<string> left, IReadOnlyList<string> right, int gap,
            (byte R, byte G, byte B) leftColor, (byte R, byte G, byte B) rightColor, bool useColor) {
            var leftWidth = left.Max(line => line.Length);
            var rightWidth = right.Max(line => line.Length);
            var height = Math.Max(left.Count, right.Count);
            var leftOffset = (height - left.Count) / 2;
            var rightOffset = (height - right.Count) / 2;
            var lines = new List<string>(height);
            for (var row = 0; row < height; row++) {
                var leftLine = row >= leftOffset && row - leftOffset < left.Count ? left[row - leftOffset]
                    : string.Empty;
                var rightLine = row >= rightOffset && row - rightOffset < right.Count ? right[row - rightOffset]
                    : string.Empty;
                var text = leftLine.PadRight(leftWidth) + new string(' ', gap) + rightLine.PadRight(rightWidth);
                lines.Add(useColor ? PaintTwoTone(text, leftWidth + gap, leftColor, rightColor, bold: false) : text.TrimEnd());
            }
            return lines;
        }
        private static string PaintTwoTone(string text, int split, (byte R, byte G, byte B) headColor, (byte R, byte G, byte B) tailColor, bool bold) {
            var trimmed = text.TrimEnd();
            var cut = Math.Min(split, trimmed.Length);
            var head = trimmed[..cut];
            var tail = trimmed[cut..];
            return AnsiColor.Colorize(head, headColor) + AnsiColor.Colorize(tail, tailColor, bold);
        }
        private static IReadOnlyList<string> Paint(IReadOnlyList<string> lines, (byte R, byte G, byte B) color, bool useColor)
            => lines.Select(line => line.TrimEnd()).Select(line => useColor ? AnsiColor.Colorize(line, color) : line).ToList();
        private static string Center(string text, int width) {
            var visible = AnsiColor.VisibleLength(text);
            if (visible >= width) return text;
            return new string(' ', (width - visible) / 2) + text;
        }
    }

    internal sealed record ConsolePalette((byte R, byte G, byte B) Ink, (byte R, byte G, byte B) InkDim, (byte R, byte G, byte B) InkMuted,
        (byte R, byte G, byte B) Accent, (byte R, byte G, byte B) Rule, (byte R, byte G, byte B) Command,
        (byte R, byte G, byte B) Query, (byte R, byte G, byte B) Warn, (byte R, byte G, byte B) Error, (byte R, byte G, byte B) Pass) {
        public static ConsolePalette Dark { get; } = new((245, 239, 221), (216, 208, 185), (184, 171, 140),
            (237, 189, 106), (43, 72, 113), (127, 172, 240), (90, 198, 189), (240, 171, 85), (227, 100, 96), (101, 194, 129));
        public static ConsolePalette Light { get; } = new((14, 44, 84), (26, 56, 97), (43, 72, 113),
            (23, 82, 164), (43, 72, 113), (23, 82, 164), (0, 103, 96), (134, 76, 0), (156, 37, 42), (23, 103, 55));
        public static ConsolePalette Resolve() => IsLightBackground() ? Light : Dark;
        private static bool IsLightBackground() {
            var spec = Environment.GetEnvironmentVariable("COLORFGBG");
            if (string.IsNullOrWhiteSpace(spec)) return false;
            // Format is "fg;bg" or "fg;default;bg"; the background is the last segment.
            var parts = spec.Split(';');
            if (!int.TryParse(parts[^1], out var background)) return false;
            // 0-6 and 8 are dark backgrounds; 7 and 9-15 are light ones.
            return background == 7 || background >= 9;
        }
    }

    internal static class ConsoleProgressBarRenderer {
        internal static string Format(ScanProgress progress, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs, int barWidth) {
            barWidth = Math.Max(8, barWidth);
            var ratio = progress.Total <= 0 ? 1.0 : Math.Clamp((double)progress.Completed / progress.Total, 0.0, 1.0);
            var filled = (int)Math.Round(ratio * barWidth);
            var empty = Math.Max(0, barWidth - filled);
            var percent = (int)Math.Round(ratio * 100);
            var filledBar = Repeat(glyphs.BarFilled, filled);
            var emptyBar = Repeat(glyphs.BarEmpty, empty);
            var detailText = string.IsNullOrWhiteSpace(progress.Detail) ? "" : progress.Detail.Replace("·", glyphs.Separator, StringComparison.Ordinal);
            var detail = detailText.Length == 0 ? "" : $" ({detailText})";
            var plain = $"  [{filledBar}{emptyBar}] {percent,3}% {glyphs.Separator} {progress.Phase}{detail}";
            if (!useColor) return plain;
            var coloredBar = AnsiColor.Colorize(filledBar, palette.Accent) + AnsiColor.Colorize(emptyBar, palette.Rule);
            var coloredPct = AnsiColor.Colorize($"{percent,3}%", palette.Ink, bold: true);
            var coloredPhase = AnsiColor.Colorize(progress.Phase, palette.InkDim) + (detail.Length > 0 ? AnsiColor.Colorize(detail, palette.InkMuted) : "");
            return $"  [{coloredBar}] {coloredPct} {glyphs.Separator} {coloredPhase}";
        }
    }

    internal static class ConsoleSummaryCardRenderer {
        private const int MaxCardWidth = 78; private const int MinValueWidth = 6;
        private const int MinLabelWidth = 6;
        internal static string Render(AnalysisResult result, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs, int width) {
            var overview = new ReportOverview(result);
            var dot = glyphs.Separator;
            var isZeroCqrsSystem = result.Requests.Count == 0 && result.Handlers.Count == 0 &&
                                   result.Behaviors.Count == 0 && (result.SystemEntrypoints.Count > 0 || result.ServiceProfiles.Count > 0);
            var rows = new List<(string Label, string Value)> { ("Projects", Count(result.Projects.Count)), };
            if (result.ArchitectureStyles.Count > 0) rows.Add(("Architecture Styles", string.Join(", ", result.ArchitectureStyles)));
            if (result.SolutionStyles.Count > 0) rows.Add(("Solutions", $"{result.SolutionStyles.Count} (styles per solution in the report)"));
            if (result.Workspace is { } workspace) rows.Add(("Workspace", WorkspaceTopologyRenderer.Summary(workspace)));
            var hasNonEfStores = result.DataStores.Count > result.DbContexts.Count ||
                result.DataStores.Any(d => d.Kind is not DataStoreKind.EfCore and not DataStoreKind.Ef6);
            if (isZeroCqrsSystem) {
                rows.Add(("System Entrypoints", Count(result.SystemEntrypoints.Count)));
                rows.Add(("Integration Flows", Count(result.IntegrationFlows.Count)));
                if (result.Validators.Count > 0) rows.Add(("Validators", Count(result.Validators.Count)));
                if (result.DbContexts.Count == 0 && result.DataStores.Count > 0) {
                    rows.Add(("Data Stores", Count(result.DataStores.Count)));
                } else {
                    rows.Add(("EF Core DbContexts", Count(result.DbContexts.Count)));
                    if (hasNonEfStores) rows.Add(("Data Stores", Count(result.DataStores.Count)));
                }
            } else {
                rows.Add(("Requests (Commands / Queries)", Count(result.Requests.Count)));
                rows.Add(("Handlers", Count(result.Handlers.Count)));
                rows.Add(("Validators", Count(result.Validators.Count)));
                rows.Add(("Pipeline Behaviors", Count(result.Behaviors.Count)));
                rows.Add(("EF Core DbContexts", Count(result.DbContexts.Count)));
                if (hasNonEfStores) rows.Add(("Data Stores", Count(result.DataStores.Count)));
            }
            rows.Add(($"Scanner {dot} Timing", $"{result.ScannerName} {dot} {result.ElapsedMilliseconds} ms"));
            var (statusIcon, statusText, statusColor) = Status(overview, dot, palette, glyphs);
            var labelWidth = rows.Max(row => row.Label.Length);
            var valueWidth = rows.Max(row => row.Value.Length);
            var inner = FitInner(labelWidth, valueWidth, width, out labelWidth, out valueWidth);
            var title = $"NOCTUA {dot} ARCHITECTURE SUMMARY";
            var subtitle = new DirectoryInfo(result.RootPath).Name;
            var sb = new StringBuilder();
            AppendRule(sb, glyphs.TopLeft, glyphs.TopRight, inner, useColor, palette, glyphs);
            AppendTextRow(sb, title, inner, useColor, palette.Ink, bold: true, palette, glyphs);
            AppendTextRow(sb, subtitle, inner, useColor, palette.InkMuted, bold: false, palette, glyphs);
            AppendRule(sb, glyphs.LeftTee, glyphs.RightTee, inner, useColor, palette, glyphs);
            foreach (var (label, value) in rows) AppendValueRow(sb, label, value, labelWidth, valueWidth, useColor, palette, glyphs);
            AppendRule(sb, glyphs.LeftTee, glyphs.RightTee, inner, useColor, palette, glyphs);
            AppendStatusRow(sb, statusIcon, statusText, statusColor, inner, useColor, palette, glyphs);
            AppendRule(sb, glyphs.BottomLeft, glyphs.BottomRight, inner, useColor, palette, glyphs);
            return sb.ToString().TrimEnd('\r', '\n');
        }
        private static (string Icon, string Text, (byte R, byte G, byte B) Color) Status(ReportOverview overview, string dot,
            ConsolePalette palette, ConsoleGlyphs glyphs) {
            var (errors, warnings) = (overview.Errors, overview.Warnings);
            if (!overview.Complete && errors == 0 && warnings == 0)
                return (glyphs.Warn, $"Scan incomplete {dot} review diagnostics", palette.Warn);
            if (errors > 0) {
                return (glyphs.Fail, $"{Count(errors)} error(s) {dot} {Count(warnings)} warning(s)", palette.Error);
            }
            if (warnings > 0)
                return (glyphs.Warn, $"{Count(warnings)} warning(s) {dot} no errors", palette.Warn);
            return (glyphs.Pass, $"Passed {dot} no findings", palette.Pass);
        }
        private static int FitInner(int labelWidth, int valueWidth, int width, out int fittedLabelWidth, out int fittedValueWidth) {
            var maxInner = Math.Max(24, Math.Min(width - 2, MaxCardWidth) - 2);
            var inner = Math.Min(labelWidth + valueWidth + 6, maxInner);
            var budget = Math.Max(MinLabelWidth + MinValueWidth, inner - 6);
            if (labelWidth + valueWidth > budget) {
                var overflow = labelWidth + valueWidth - budget;
                var reducedValue = Math.Max(MinValueWidth, valueWidth - overflow);
                overflow -= valueWidth - reducedValue;
                valueWidth = reducedValue;
                labelWidth = Math.Max(MinLabelWidth, labelWidth - overflow);
            }
            fittedLabelWidth = labelWidth;
            fittedValueWidth = valueWidth;
            return labelWidth + valueWidth + 6;
        }
        private static void AppendRule(StringBuilder sb, string left, string right, int inner, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs) {
            var line = left + Repeat(glyphs.Horizontal, inner) + right;
            sb.AppendLine(useColor ? AnsiColor.Colorize(line, palette.Rule) : line);
        }
        private static void AppendTextRow(StringBuilder sb, string text, int inner,
            bool useColor, (byte R, byte G, byte B) color, bool bold, ConsolePalette palette, ConsoleGlyphs glyphs) {
            var content = "  " + ConsoleText.Truncate(text, inner - 2, glyphs.Ellipsis).PadRight(inner - 2);
            sb.Append(useColor ? AnsiColor.Colorize(glyphs.Vertical, palette.Rule) : glyphs.Vertical);
            sb.Append(useColor ? AnsiColor.Colorize(content, color, bold) : content);
            sb.AppendLine(useColor ? AnsiColor.Colorize(glyphs.Vertical, palette.Rule) : glyphs.Vertical);
        }
        private static void AppendValueRow(StringBuilder sb, string label, string value, int labelWidth, int valueWidth, bool useColor, ConsolePalette palette,
            ConsoleGlyphs glyphs) {
            var labelText = ConsoleText.Truncate(label, labelWidth, glyphs.Ellipsis).PadRight(labelWidth);
            var valueText = ConsoleText.Truncate(value, valueWidth, glyphs.Ellipsis).PadLeft(valueWidth);
            sb.Append(useColor ? AnsiColor.Colorize(glyphs.Vertical, palette.Rule) : glyphs.Vertical);
            sb.Append("  ");
            sb.Append(useColor ? AnsiColor.Colorize(labelText, palette.InkMuted) : labelText);
            sb.Append("  ");
            sb.Append(useColor ? AnsiColor.Colorize(valueText, palette.Ink, bold: true) : valueText);
            sb.Append("  ");
            sb.AppendLine(useColor ? AnsiColor.Colorize(glyphs.Vertical, palette.Rule) : glyphs.Vertical);
        }
        private static void AppendStatusRow(StringBuilder sb, string icon, string text,
            (byte R, byte G, byte B) color, int inner, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs) {
            var padded = ConsoleText.Truncate($"  {icon} {text}", inner, glyphs.Ellipsis).PadRight(inner);
            sb.Append(useColor ? AnsiColor.Colorize(glyphs.Vertical, palette.Rule) : glyphs.Vertical);
            sb.Append(useColor ? AnsiColor.Colorize(padded, color, bold: true) : padded);
            sb.AppendLine(useColor ? AnsiColor.Colorize(glyphs.Vertical, palette.Rule) : glyphs.Vertical);
        }
        private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
    }

    internal static class ConsoleText {
        internal static string CollapseWhitespace(string? text) {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            var prevSpace = false;
            foreach (var ch in text.Trim()) {
                if (char.IsWhiteSpace(ch) || char.IsControl(ch)) {
                    if (!prevSpace) { sb.Append(' '); prevSpace = true; }
                } else { sb.Append(ch); prevSpace = false; }
            }
            return sb.ToString();
        }
        internal static List<string> ChunkText(string text, int maxCharsPerLine) {
            var result = new List<string>();
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var current = new StringBuilder();
            foreach (var word in words) {
                if (word.Length > maxCharsPerLine) {
                    if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
                    for (var i = 0; i < word.Length; i += maxCharsPerLine) {
                        var sliceLen = Math.Min(maxCharsPerLine, word.Length - i);
                        result.Add(word.Substring(i, sliceLen));
                    }
                    continue;
                }
                if (current.Length == 0) {
                    current.Append(word);
                } else if (current.Length + 1 + word.Length <= maxCharsPerLine) {
                    current.Append(' ').Append(word);
                } else { result.Add(current.ToString()); current.Clear(); current.Append(word); }
            }
            if (current.Length > 0) result.Add(current.ToString());
            return result;
        }
        internal static string CenterPad(string text, int width) {
            if (text.Length >= width) return text[..width];
            var totalPad = width - text.Length;
            var leftPad = totalPad / 2;
            var rightPad = totalPad - leftPad;
            return new string(' ', leftPad) + text + new string(' ', rightPad);
        }
        internal static string Truncate(string text, int width, string ellipsis) {
            if (width <= 0) return string.Empty;
            if (text.Length <= width) return text;
            var marker = ellipsis.Length < width ? ellipsis : string.Empty;
            return text[..(width - marker.Length)] + marker;
        }
    }

    internal static class ConsoleWidth {
        internal const int Fallback = 100;
        internal const int Minimum = 40;
        internal static int Resolve(int? explicitWidth = null) {
            if (explicitWidth.HasValue) return Math.Max(Minimum, explicitWidth.Value);
            // COLUMNS is the conventional override and is what CI harnesses set.
            var columns = Environment.GetEnvironmentVariable("COLUMNS");
            if (int.TryParse(columns, out var parsed) && parsed > 0) return Math.Max(Minimum, parsed);
            try {
                if (!Console.IsOutputRedirected) return Math.Max(Minimum, Console.WindowWidth);
            } catch (IOException) {
                // No console handle; fall through to the default.
            } catch (PlatformNotSupportedException) {
                // Platform without a console window; fall through to the default.
            }
            return Fallback;
        }
    }

    internal static class HalfBlockCanvas {
        private const char Upper = '▀'; private const char Lower = '▄';
        private const char Full = '█';
        internal static IReadOnlyList<string> Compress(IReadOnlyList<string> rows) {
            var lines = new List<string>((rows.Count + 1) / 2);
            for (var y = 0; y < rows.Count; y += 2) {
                var top = rows[y];
                var bottom = y + 1 < rows.Count ? rows[y + 1] : string.Empty;
                var width = Math.Max(top.Length, bottom.Length);
                var sb = new StringBuilder(width);
                for (var x = 0; x < width; x++) {
                    var upper = x < top.Length && top[x] == '#';
                    var lower = x < bottom.Length && bottom[x] == '#';
                    sb.Append(upper && lower ? Full : upper ? Upper : lower ? Lower : ' ');
                }
                lines.Add(sb.ToString());
            }
            return lines;
        }
    }

    internal static class WatermarkStampRenderer {
        internal static string Render(string watermark, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs) {
            // Saffron origin mark fading into papyrus ink: the same two-tone used by
            // the banner lockup, so the stamp reads as part of the same plate.
            var gradient = new[] { palette.Accent, palette.Ink };
            var clean = ConsoleText.CollapseWhitespace(watermark);
            if (string.IsNullOrEmpty(clean)) return string.Empty;
            // The block font is drawn with full blocks, which are East-Asian-Ambiguous
            // too, so ASCII mode keeps the frame and drops the glyph art inside it.
            var artLines = glyphs.SupportsBlockArt ? AsciiTextRenderer.RenderLines(clean, maxCharsPerLine: 12) : new List<string>();
            var caption = $"{glyphs.StampMark} WATERMARK {glyphs.Separator} {clean.ToUpperInvariant()} {glyphs.StampMark}";
            var innerWidth = caption.Length;
            foreach (var line in artLines) { if (line.Length > innerWidth) innerWidth = line.Length; }
            innerWidth += 4; // 2 spaces padding on each side
            var sb = new StringBuilder();
            var topBorder = glyphs.DoubleTopLeft + Repeat(glyphs.DoubleHorizontal, innerWidth) + glyphs.DoubleTopRight;
            var divider = glyphs.DoubleLeftTee + Repeat(glyphs.Horizontal, innerWidth) + glyphs.DoubleRightTee;
            var bottomBorder = glyphs.DoubleBottomLeft + Repeat(glyphs.DoubleHorizontal, innerWidth) + glyphs.DoubleBottomRight;
            var framedLines = new List<string> { topBorder };
            foreach (var line in artLines) framedLines.Add(glyphs.DoubleVertical + ConsoleText.CenterPad(line, innerWidth) + glyphs.DoubleVertical);
            if (artLines.Count > 0) framedLines.Add(divider);
            framedLines.Add(glyphs.DoubleVertical + ConsoleText.CenterPad(caption, innerWidth) + glyphs.DoubleVertical);
            framedLines.Add(bottomBorder);
            for (var i = 0; i < framedLines.Count; i++) {
                if (useColor) {
                    var bias = framedLines.Count <= 1 ? 0.0 : (double)i / (framedLines.Count - 1) * 0.25;
                    AnsiColor.AppendGradientLine(sb, framedLines[i], gradient, bias);
                } else
                    sb.AppendLine(framedLines[i]);
            }
            return sb.ToString().TrimEnd('\r', '\n');
        }
    }
}
