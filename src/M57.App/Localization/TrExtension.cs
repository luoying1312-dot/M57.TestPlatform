using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace M57.App.Localization;

/// <summary>
/// XAML 多语言标记扩展：{loc:Tr Main.Btn.Start}
/// 绑定至 Loc.Instance 索引器，支持普通控件、模板、Style Setter、ContextMenu 与 DataGridColumn.Header 的实时热切换。
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }

    public TrExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public string? StringFormat { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]")
        {
            Source = Loc.Instance,
            Mode = BindingMode.OneWay,
        };
        if (!string.IsNullOrEmpty(StringFormat))
            binding.StringFormat = StringFormat;

        if (serviceProvider.GetService(typeof(IProvideValueTarget)) is IProvideValueTarget { TargetObject: Setter })
            return binding;

        return binding.ProvideValue(serviceProvider);
    }
}
