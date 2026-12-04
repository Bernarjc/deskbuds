using Microsoft.UI.Xaml.Markup;

namespace DeskBuds.App.Localization;

/// <summary>
/// Texto bilíngue no XAML: <c>Text="{l:T Pt='Conectar', En='Connect'}"</c>.
/// O idioma é fixado ao iniciar o app (trocar exige reiniciar).
/// </summary>
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed partial class T : MarkupExtension
{
    public string Pt { get; set; } = string.Empty;

    public string En { get; set; } = string.Empty;

    protected override object ProvideValue() => Loc.T(Pt, En);
}
