global using UiText = ZapretUI.Services.UiText;
using System.Windows.Markup;

namespace ZapretUI;

[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension(string source) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => UiText.Get(source);
}
