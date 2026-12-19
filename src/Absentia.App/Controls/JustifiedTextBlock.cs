using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Absentia.App.Controls;

/// <summary>
/// 真正会把「显式换行前的行」也撑满宽度的两端对齐文本控件。
/// <para>
/// WPF 的 TextBlock.TextAlignment=Justify 把每个硬换行都视为段落末尾，最后一行不拉伸；
/// 图 1 → 图 2 的反馈就是这个问题。这里只在 Align=Justify 时替换 TextBlock：
/// 按 \n 拆行，除最后一行外，把剩余宽度平均分到相邻字素簇之间。
/// </para>
/// <para>
/// 最后一行保持左对齐（标准两端对齐）；普通 Left/Center/Right 仍由 TextBlock 渲染。
/// 只用于 TextBlock 的 Justify 分支，所以不承担其它对齐 / 空白折叠逻辑。
/// </para>
/// </summary>
public sealed class JustifiedTextBlock : FrameworkElement
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(JustifiedTextBlock),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontFamilyNameProperty = DependencyProperty.Register(
        nameof(FontFamilyName), typeof(string), typeof(JustifiedTextBlock),
        new FrameworkPropertyMetadata("Segoe UI", FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(JustifiedTextBlock),
        new FrameworkPropertyMetadata(12d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(JustifiedTextBlock),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontWeightProperty = DependencyProperty.Register(
        nameof(FontWeight), typeof(FontWeight), typeof(JustifiedTextBlock),
        new FrameworkPropertyMetadata(FontWeights.Normal, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontStyleProperty = DependencyProperty.Register(
        nameof(FontStyle), typeof(FontStyle), typeof(JustifiedTextBlock),
        new FrameworkPropertyMetadata(FontStyles.Normal, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UnderlineProperty = DependencyProperty.Register(
        nameof(Underline), typeof(bool), typeof(JustifiedTextBlock),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string FontFamilyName { get => (string)GetValue(FontFamilyNameProperty); set => SetValue(FontFamilyNameProperty, value); }
    public double FontSize { get => (double)GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public FontWeight FontWeight { get => (FontWeight)GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public FontStyle FontStyle { get => (FontStyle)GetValue(FontStyleProperty); set => SetValue(FontStyleProperty, value); }
    public bool Underline { get => (bool)GetValue(UnderlineProperty); set => SetValue(UnderlineProperty, value); }

    private Typeface MakeTypeface()
    {
        FontFamily family;
        try
        {
            family = new FontFamily(string.IsNullOrWhiteSpace(FontFamilyName) ? "Segoe UI" : FontFamilyName);
        }
        catch
        {
            family = new FontFamily("Segoe UI");
        }
        return new Typeface(family, FontStyle, FontWeight, FontStretches.Normal);
    }

    private FormattedText Format(string text, Typeface typeface, double pixelsPerDip, bool decorations)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            FontSize,
            Foreground ?? Brushes.White,
            pixelsPerDip);
        if (decorations && Underline)
            formatted.SetTextDecorations(TextDecorations.Underline);
        return formatted;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var text = Text ?? string.Empty;
        if (text.Length == 0)
            return new Size(0, 0);

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = MakeTypeface();
        var maxWidth = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(1, availableSize.Width);
        var lines = WrapLines(text, maxWidth, typeface, dpi);
        double width = 0;
        double height = 0;
        foreach (var line in lines)
        {
            var formatted = Format(line, typeface, dpi, false);
            height += formatted.Height;
            width = Math.Max(width, formatted.WidthIncludingTrailingWhitespace);
        }

        var natural = new Size(width, height);
        if (double.IsInfinity(availableSize.Width))
            return natural;
        return new Size(Math.Min(availableSize.Width, width), height);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var text = Text ?? string.Empty;
        if (text.Length == 0 || ActualWidth <= 0)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = MakeTypeface();
        var lines = WrapLines(text, ActualWidth, typeface, dpi);
        var y = 0d;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var formatted = Format(line, typeface, dpi, false);
            var height = formatted.Height;

            if (line.Length > 0)
            {
                // 最后一行不拉伸（标准两端对齐）；前面的每一行都参与拉伸。
                if (i < lines.Count - 1)
                    DrawJustifiedLine(drawingContext, line, typeface, dpi, ActualWidth, y);
                else
                    drawingContext.DrawText(Format(line, typeface, dpi, true), new Point(0, y));
            }

            y += height;
        }
    }

    /// <summary>
    /// 按硬换行拆段，再按字素簇贪心折行（CJK 可逐字断行；有空格时优先在最近空格后断）。
    /// 折行后只有整个文本最后一行不拉伸，其余（包括被折出来的）都参与 Justify。
    /// </summary>
    private List<string> WrapLines(string text, double maxWidth, Typeface typeface, double pixelsPerDip)
    {
        var result = new List<string>();
        foreach (var paragraph in SplitLines(text))
        {
            if (paragraph.Length == 0)
            {
                result.Add(string.Empty);
                continue;
            }

            if (double.IsInfinity(maxWidth) || maxWidth <= 0
                || Format(paragraph, typeface, pixelsPerDip, false).WidthIncludingTrailingWhitespace <= maxWidth)
            {
                result.Add(paragraph);
                continue;
            }

            var clusters = SplitGraphemes(paragraph);
            var start = 0;
            while (start < clusters.Count)
            {
                var end = start;
                var candidate = string.Empty;
                var lastBreak = -1;
                while (end < clusters.Count)
                {
                    var next = candidate + clusters[end];
                    if (end > start && Format(next, typeface, pixelsPerDip, false).WidthIncludingTrailingWhitespace > maxWidth)
                        break;
                    candidate = next;
                    if (string.IsNullOrWhiteSpace(clusters[end]))
                        lastBreak = end;
                    end++;
                }

                if (end < clusters.Count && lastBreak >= start)
                    end = lastBreak + 1;
                if (end == start)
                    end++;
                var line = string.Concat(clusters.Skip(start).Take(end - start)).TrimEnd();
                result.Add(line);
                start = end;
            }
        }
        return result;
    }

    private void DrawJustifiedLine(DrawingContext dc, string line, Typeface typeface,
        double pixelsPerDip, double lineWidth, double y)
    {
        var formatted = Format(line, typeface, pixelsPerDip, true);
        var natural = formatted.WidthIncludingTrailingWhitespace;
        if (natural >= lineWidth || lineWidth <= 0)
        {
            dc.DrawText(formatted, new Point(0, y));
            return;
        }

        var clusters = SplitGraphemes(line);
        if (clusters.Count < 2)
        {
            dc.DrawText(formatted, new Point(0, y));
            return;
        }

        var clusterTexts = new FormattedText[clusters.Count];
        var total = 0d;
        for (var i = 0; i < clusters.Count; i++)
        {
            clusterTexts[i] = Format(clusters[i], typeface, pixelsPerDip, false);
            total += clusterTexts[i].WidthIncludingTrailingWhitespace;
        }

        if (total <= 0 || total >= lineWidth)
        {
            dc.DrawText(formatted, new Point(0, y));
            return;
        }

        // 有空格时优先拉伸空格（西文 / 混排的标准两端对齐）；没有空格时
        // （例如图里这种纯中文机构名）在相邻字素簇之间均匀分配，保证照样撑满宽度。
        var whitespaceClusters = clusters.Count(cluster => cluster.Length > 0 && cluster.All(char.IsWhiteSpace));
        var gap = whitespaceClusters > 0
            ? (lineWidth - total) / whitespaceClusters
            : (lineWidth - total) / (clusters.Count - 1);
        var x = 0d;
        for (var i = 0; i < clusterTexts.Length; i++)
        {
            dc.DrawText(clusterTexts[i], new Point(x, y));
            x += clusterTexts[i].WidthIncludingTrailingWhitespace;
            if (whitespaceClusters > 0 ? clusters[i].All(char.IsWhiteSpace) : i < clusters.Count - 1)
                x += gap;
        }

        if (Underline)
        {
            // 拆成单字簇绘制会切断 TextDecorations，所以自己补一条从行首到行尾的连续下划线。
            var underlineY = y + formatted.Baseline + Math.Max(1d, FontSize * 0.07);
            var pen = new Pen(Foreground ?? Brushes.White, Math.Max(1d, FontSize * 0.05));
            dc.DrawLine(pen, new Point(0, underlineY), new Point(lineWidth, underlineY));
        }
    }

    private static List<string> SplitLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

    private static List<string> SplitGraphemes(string text)
    {
        var clusters = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            clusters.Add(enumerator.GetTextElement());
        return clusters;
    }
}
