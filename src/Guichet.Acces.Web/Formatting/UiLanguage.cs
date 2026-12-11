using Guichet.Acces.Application.Localization;

namespace Guichet.Acces.Web.Formatting;

public sealed class UiLanguage
{
    public string Code { get; private set; } = GuichetLocalizer.DefaultLanguage;

    public bool IsFrench => string.Equals(Code, "fr", StringComparison.OrdinalIgnoreCase);

    public bool IsEnglish => string.Equals(Code, "en", StringComparison.OrdinalIgnoreCase);

    public bool IsSpanish => string.Equals(Code, "es", StringComparison.OrdinalIgnoreCase);

    public event Action? Changed;

    public void Set(string? code)
    {
        var normalized = GuichetLocalizer.Normalize(code);
        if (string.Equals(Code, normalized, StringComparison.Ordinal))
        {
            return;
        }

        Code = normalized;
        Changed?.Invoke();
    }

    public string Toggle()
    {
        var next = Code switch
        {
            "fr" => "en",
            "en" => "es",
            _ => "fr"
        };
        Set(next);
        return Code;
    }

    public string T(string fr, string en) => IsFrench ? fr : en;

    public string T(string fr, string en, string es) => Code switch
    {
        "en" => en,
        "es" => es,
        _ => fr
    };

    public string L(string key, params object[] args) =>
        GuichetLocalizer.Get(key, Code, args);
}
