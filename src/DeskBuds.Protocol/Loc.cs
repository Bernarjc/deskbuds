using System.Globalization;

namespace DeskBuds;

/// <summary>
/// Idioma da interface: português ou inglês, escolhido uma vez ao iniciar o app.
/// Cada texto fica no código com as duas versões lado a lado: <c>Loc.T("Conectar", "Connect")</c>.
/// Sem escolha explícita, segue o idioma do Windows (português só quando ele está em português).
/// </summary>
public static class Loc
{
    public const string Automatic = "auto";
    public const string Portuguese = "pt";
    public const string English = "en";

    /// <summary>Idioma em uso: <see cref="Portuguese"/> ou <see cref="English"/>.</summary>
    public static string Current { get; private set; } = Portuguese;

    public static bool IsEnglish => Current == English;

    public static string T(string pt, string en) => IsEnglish ? en : pt;

    /// <param name="setting">auto, pt ou en (valor salvo nas preferências).</param>
    public static void Use(string? setting) => Current = Resolve(setting, CultureInfo.CurrentUICulture);

    public static string Resolve(string? setting, CultureInfo windowsLanguage) => setting switch
    {
        Portuguese => Portuguese,
        English => English,
        _ => windowsLanguage.TwoLetterISOLanguageName == "pt" ? Portuguese : English,
    };
}
