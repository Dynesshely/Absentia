using System.Windows.Markup;

namespace Absentia.App.Localization;

/// <summary>
/// XAML 标记扩展：<c>Text="{loc:Loc Key}"</c> 或 <c>Text="{loc:Loc Key=SomeKey}"</c>。
/// 语言只在启动时确定，所以这里返回一次性字符串即可（切换语言后重启生效）。
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.Get(Key);
}
