using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace LingNote;

/// <summary>
/// Phase 3 native vector Mind-Map renderer + Mermaid exporter + automatic Glossary candidate extractor.
/// Zero external browser/WebView dependencies; renders crisp scalable Bezier-curved trees directly in WPF.
/// </summary>
internal static class MindMapView
{
    internal sealed record MindNode(string Label, List<MindNode> Children);

    private static readonly Color[] BranchPalette =
    [
        Color.FromRgb(37, 99, 235),   // Blue
        Color.FromRgb(16, 185, 129),  // Emerald
        Color.FromRgb(139, 92, 246),  // Violet
        Color.FromRgb(245, 158, 11),  // Amber
        Color.FromRgb(236, 72, 153),  // Rose
        Color.FromRgb(6, 182, 212)    // Cyan
    ];

    internal static MindNode ParseMarkdown(string title, string markdown)
    {
        var root = new MindNode(TrimLabel(string.IsNullOrWhiteSpace(title) ? "核心主题" : title, 28), []);
        MindNode? currentH2 = null;
        MindNode? currentH3 = null;

        foreach (string rawLine in (markdown ?? "").Replace("\r", "").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("```") || line.StartsWith("|") || line == "---") continue;

            if (line.StartsWith("## "))
            {
                currentH2 = new MindNode(TrimLabel(CleanInline(line[3..]), 26), []);
                root.Children.Add(currentH2);
                currentH3 = null;
            }
            else if (line.StartsWith("### "))
            {
                currentH2 ??= EnsureDefaultBranch(root);
                currentH3 = new MindNode(TrimLabel(CleanInline(line[4..]), 26), []);
                currentH2.Children.Add(currentH3);
            }
            else if (Regex.IsMatch(line, @"^(?:[-*+]|\d+\.)\s+"))
            {
                string item = Regex.Replace(line, @"^(?:[-*+]|\d+\.)\s+(?:\[[ xX]\]\s*)?", "");
                string cleaned = TrimLabel(CleanInline(item), 34);
                if (cleaned.Length < 2) continue;
                var parent = currentH3 ?? currentH2 ?? EnsureDefaultBranch(root);
                if (parent.Children.Count < 6)
                    parent.Children.Add(new MindNode(cleaned, []));
            }
        }

        if (root.Children.Count == 0 && !string.IsNullOrWhiteSpace(markdown))
        {
            foreach (string para in markdown.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(5))
            {
                string cleaned = TrimLabel(CleanInline(para), 34);
                if (cleaned.Length >= 2) root.Children.Add(new MindNode(cleaned, []));
            }
        }
        return root;
    }

    internal static string ToMermaid(MindNode root)
    {
        var sb = new StringBuilder();
        sb.AppendLine("mindmap");
        sb.AppendLine($"  root(({EscapeMermaid(root.Label)}))");
        foreach (var h2 in root.Children)
        {
            sb.AppendLine($"    {EscapeMermaid(h2.Label)}");
            foreach (var h3 in h2.Children)
            {
                sb.AppendLine($"      {EscapeMermaid(h3.Label)}");
                foreach (var leaf in h3.Children)
                    sb.AppendLine($"        {EscapeMermaid(leaf.Label)}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    internal static FrameworkElement BuildCanvas(MindNode root)
    {
        const double rootW = 190, rootH = 44;
        const double branchW = 186, branchH = 34;
        const double leafW = 240, leafH = 30;
        const double colGap = 62, rowGap = 12, branchGap = 22;

        // Flatten branch subtree heights
        var branchLayouts = new List<(MindNode Branch, List<(MindNode Child, List<MindNode> Leaves)> Subs, double Height)>();
        double totalHeight = 0;
        foreach (var branch in root.Children)
        {
            var subs = new List<(MindNode Child, List<MindNode> Leaves)>();
            double h = 0;
            if (branch.Children.Count == 0)
            {
                h = branchH;
            }
            else
            {
                foreach (var child in branch.Children)
                {
                    if (child.Children.Count == 0)
                    {
                        subs.Add((child, []));
                        h += leafH + rowGap;
                    }
                    else
                    {
                        subs.Add((child, child.Children));
                        h += Math.Max(leafH, child.Children.Count * (leafH + rowGap) - rowGap) + rowGap;
                    }
                }
                h = Math.Max(branchH, h - rowGap);
            }
            branchLayouts.Add((branch, subs, h));
            totalHeight += h + branchGap;
        }
        if (branchLayouts.Count > 0) totalHeight -= branchGap;
        totalHeight = Math.Max(220, totalHeight + 60);

        bool hasDepth3 = branchLayouts.Any(b => b.Subs.Any(s => s.Leaves.Count > 0));
        double totalWidth = 40 + rootW + colGap + branchW + colGap + leafW + (hasDepth3 ? colGap + leafW : 0) + 40;

        var canvas = new Canvas { Width = totalWidth, Height = totalHeight, Background = new SolidColorBrush(Color.FromRgb(250, 251, 252)) };
        double rootX = 28;
        double rootY = (totalHeight - rootH) / 2.0;

        // Draw branches and curves
        double cursorY = 30;
        for (int bIdx = 0; bIdx < branchLayouts.Count; bIdx++)
        {
            var (branch, subs, bHeight) = branchLayouts[bIdx];
            Color color = BranchPalette[bIdx % BranchPalette.Length];
            double bX = rootX + rootW + colGap;
            double bY = cursorY + (bHeight - branchH) / 2.0;

            AddCurve(canvas, rootX + rootW, rootY + rootH / 2, bX, bY + branchH / 2, color, 2.0);
            AddPill(canvas, bX, bY, branchW, branchH, branch.Label,
                Color.FromArgb(24, color.R, color.G, color.B), color, color, FontWeights.SemiBold, 13);

            double subY = cursorY;
            foreach (var (child, leaves) in subs)
            {
                double subBlockH = leaves.Count == 0 ? leafH : Math.Max(leafH, leaves.Count * (leafH + rowGap) - rowGap);
                double cX = bX + branchW + colGap;
                double cY = subY + (subBlockH - leafH) / 2.0;

                AddCurve(canvas, bX + branchW, bY + branchH / 2, cX, cY + leafH / 2, Color.FromArgb(160, color.R, color.G, color.B), 1.4);
                AddPill(canvas, cX, cY, leafW, leafH, child.Label,
                    Colors.White, Color.FromArgb(110, color.R, color.G, color.B), Color.FromRgb(35, 46, 63), FontWeights.Normal, 12.5);

                double lY = subY;
                foreach (var leaf in leaves)
                {
                    double lX = cX + leafW + colGap;
                    AddCurve(canvas, cX + leafW, cY + leafH / 2, lX, lY + leafH / 2, Color.FromArgb(115, color.R, color.G, color.B), 1.2);
                    AddPill(canvas, lX, lY, leafW, leafH, leaf.Label,
                        Colors.White, Color.FromRgb(226, 232, 240), Color.FromRgb(71, 84, 103), FontWeights.Normal, 12);
                    lY += leafH + rowGap;
                }
                subY += subBlockH + rowGap;
            }
            cursorY += bHeight + branchGap;
        }

        // Draw root pill last so it stays crisp on top
        AddPill(canvas, rootX, rootY, rootW, rootH, root.Label,
            Color.FromRgb(18, 99, 241), Color.FromRgb(18, 99, 241), Colors.White, FontWeights.SemiBold, 14);
        return canvas;
    }

    internal static void ExportPng(FrameworkElement element, string filePath)
    {
        element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = new Size(Math.Max(1, element.DesiredSize.Width), Math.Max(1, element.DesiredSize.Height));
        element.Arrange(new Rect(size));
        element.UpdateLayout();

        const double scale = 2.0;
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        rtb.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private static void AddCurve(Canvas canvas, double x1, double y1, double x2, double y2, Color stroke, double thickness)
    {
        double midX = (x1 + x2) / 2.0;
        var figure = new PathFigure { StartPoint = new Point(x1, y1) };
        figure.Segments.Add(new BezierSegment(new Point(midX, y1), new Point(midX, y2), new Point(x2, y2), true));
        var geom = new PathGeometry();
        geom.Figures.Add(figure);
        canvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = geom,
            Stroke = new SolidColorBrush(stroke),
            StrokeThickness = thickness
        });
    }

    private static void AddPill(Canvas canvas, double x, double y, double width, double height, string text,
        Color bg, Color border, Color fg, FontWeight weight, double fontSize)
    {
        var pill = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(10, 0, 10, 0),
            ToolTip = text,
            Child = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = weight,
                Foreground = new SolidColorBrush(fg),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
        Canvas.SetLeft(pill, x);
        Canvas.SetTop(pill, y);
        canvas.Children.Add(pill);
    }

    private static MindNode EnsureDefaultBranch(MindNode root)
    {
        if (root.Children.Count > 0) return root.Children[^1];
        var fallback = new MindNode("核心要点", []);
        root.Children.Add(fallback);
        return fallback;
    }

    private static string CleanInline(string raw)
    {
        string s = Regex.Replace(raw, @"\[(?:\d{1,2}:)?\d{1,2}:\d{2}\]", "");
        s = Regex.Replace(s, @"[`*_~]", "");
        return s.Trim();
    }

    private static string TrimLabel(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..(maxChars - 1)] + "…";

    private static string EscapeMermaid(string text) =>
        text.Replace("(", "（").Replace(")", "）").Replace("[", "【").Replace("]", "】");
}

/// <summary>
/// Discovers domain acronyms, technical terms, and meeting glossary table entries not yet in global preferences.
/// </summary>
internal static class GlossaryExtractor
{
    private static readonly HashSet<string> StopAcronyms = new(StringComparer.OrdinalIgnoreCase)
    {
        "AI", "PC", "TV", "OK", "ID", "UI", "UX", "AM", "PM", "VS", "OR", "AND", "THE", "FOR", "NOT", "TODO", "PDF", "PNG", "JPG"
    };

    internal static string[] DiscoverNewTerms(string? markdown, string[] existingGlossary)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];
        var known = new HashSet<string>(existingGlossary, StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string raw)
        {
            string term = raw.Trim().Trim('*', '`', '“', '”', '"', '\'', '（', '）', '(', ')');
            if (term.Length < 2 || term.Length > 28) return;
            if (StopAcronyms.Contains(term) || known.Contains(term) || !seen.Add(term)) return;
            found.Add(term);
        }

        // 1. Parse explicit "## 术语与人名表" markdown table rows if present
        bool inGlossaryTable = false;
        foreach (string rawLine in markdown.Replace("\r", "").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("## "))
            {
                inGlossaryTable = line.Contains("术语") || line.Contains("人名");
                continue;
            }
            if (inGlossaryTable && line.StartsWith('|'))
            {
                var cols = line.Split('|', StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length >= 1)
                {
                    string col0 = cols[0].Trim();
                    if (!col0.StartsWith("---") && col0 is not ("术语" or "名称" or "缩写" or "术语/人名" or "名词"))
                        TryAdd(col0);
                }
            }
        }

        // 2. Discover technical acronyms / camelCase / mixed model identifiers (e.g. VRAM, FP16, INT8, Bergamot, Quantization)
        foreach (Match m in Regex.Matches(markdown, @"\b(?:[A-Z]{2,}[0-9A-Za-z-]*|[A-Z][a-z]+[A-Z][A-Za-z0-9]*)\b"))
            TryAdd(m.Value);

        return found.Take(10).ToArray();
    }
}
