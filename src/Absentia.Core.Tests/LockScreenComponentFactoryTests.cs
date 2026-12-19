using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>
/// 编辑器「添加组件」「重置为默认布局」「打开时复制快照」都走 <see cref="LockScreenComponentFactory"/>，
/// 这里覆盖它的纯数据规则（不涉及 WPF）。
/// </summary>
public class LockScreenComponentFactoryTests
{
    [Theory]
    [InlineData(ComponentKind.Brand)]
    [InlineData(ComponentKind.Clock)]
    [InlineData(ComponentKind.Date)]
    [InlineData(ComponentKind.Status)]
    [InlineData(ComponentKind.Subtitle)]
    [InlineData(ComponentKind.Hint)]
    [InlineData(ComponentKind.ModeLabel)]
    [InlineData(ComponentKind.Text)]
    public void CreateDefault_returns_a_component_that_can_be_placed_on_the_canvas(ComponentKind kind)
    {
        var component = LockScreenComponentFactory.CreateDefault(kind);

        Assert.Equal(kind, component.Kind);
        Assert.False(string.IsNullOrWhiteSpace(component.Id));
        Assert.True(component.Width > 0);
        Assert.True(component.Height > 0);
        Assert.True(component.FontSize > 0);
        Assert.False(string.IsNullOrWhiteSpace(component.FontFamily));
        Assert.StartsWith("#", component.Color);
        Assert.True(component.Visible);
        Assert.Contains(component.Align, new[] { "Left", "Center", "Right" });
    }

    [Theory]
    [InlineData(ComponentKind.Clock)]
    [InlineData(ComponentKind.Date)]
    public void CreateDefault_gives_clock_and_date_a_format(ComponentKind kind)
    {
        var component = LockScreenComponentFactory.CreateDefault(kind);

        Assert.False(string.IsNullOrWhiteSpace(component.Format));
        // 渲染层会直接拿它去 ToString(format)，格式串必须能解析
        Assert.NotEmpty(new DateTime(2026, 12, 12, 8, 5, 0).ToString(component.Format!));
    }

    [Fact]
    public void CreateDefault_text_component_has_placeholder_content()
    {
        var component = LockScreenComponentFactory.CreateDefault(ComponentKind.Text);

        Assert.False(string.IsNullOrEmpty(component.Text));
    }

    [Fact]
    public void CreateDefault_generates_a_unique_id_each_time()
    {
        var first = LockScreenComponentFactory.CreateDefault(ComponentKind.Text);
        var second = LockScreenComponentFactory.CreateDefault(ComponentKind.Text);

        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public void Clone_copies_every_field_and_keeps_the_original_untouched()
    {
        var original = LockScreenLayout.Default().Components[1];
        original.Align = "Justify";
        original.Bold = true;
        original.Italic = true;
        original.Underline = true;
        var clone = LockScreenComponentFactory.Clone(original);

        Assert.NotSame(original, clone);
        Assert.Equal(original.Id, clone.Id);
        Assert.Equal(original.Kind, clone.Kind);
        Assert.Equal(original.X, clone.X);
        Assert.Equal(original.Y, clone.Y);
        Assert.Equal(original.Width, clone.Width);
        Assert.Equal(original.Height, clone.Height);
        Assert.Equal(original.FontSize, clone.FontSize);
        Assert.Equal(original.FontFamily, clone.FontFamily);
        Assert.Equal(original.Color, clone.Color);
        Assert.Equal(original.Format, clone.Format);
        Assert.Equal(original.Text, clone.Text);
        Assert.Equal(original.Align, clone.Align);
        Assert.Equal(original.Bold, clone.Bold);
        Assert.Equal(original.Italic, clone.Italic);
        Assert.Equal(original.Underline, clone.Underline);
        Assert.Equal(original.Visible, clone.Visible);

        // 改副本不能影响原件（设置窗口「取消」依赖这一点）
        clone.X += 100;
        clone.FontSize = 12;
        clone.Format = "HH:mm:ss";
        clone.Color = "#000000";
        clone.Align = "Right";
        clone.Bold = false;
        clone.Italic = false;
        clone.Underline = false;
        clone.Visible = false;

        Assert.Equal(64d, original.X);
        Assert.Equal(64d, original.FontSize);
        Assert.Equal("HH:mm", original.Format);
        Assert.Equal("#E7E9EC", original.Color);
        Assert.Equal("Justify", original.Align);
        Assert.True(original.Bold);
        Assert.True(original.Italic);
        Assert.True(original.Underline);
        Assert.True(original.Visible);
    }

    [Fact]
    public void Clone_rejects_null() =>
        Assert.Throws<ArgumentNullException>(() => LockScreenComponentFactory.Clone(null!));
}
