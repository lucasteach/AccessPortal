using Microsoft.AspNetCore.Components;

namespace Guichet.Acces.Web.Formatting;

public abstract class LocalizedPageBase : ComponentBase, IDisposable
{
    private bool _disposed;

    [Inject]
    protected UiLanguage Lang { get; set; } = default!;

    protected string T(string fr, string en) => Lang.T(fr, en);

    protected string T(string fr, string en, string es) => Lang.T(fr, en, es);

    protected override void OnInitialized()
    {
        Lang.Changed += HandleLanguageChanged;
        base.OnInitialized();
    }

    protected virtual void OnLanguageChanged()
    {
        _ = InvokeAsync(StateHasChanged);
    }

    protected virtual void DisposeResources()
    {
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Lang.Changed -= HandleLanguageChanged;
        DisposeResources();
        GC.SuppressFinalize(this);
    }

    private void HandleLanguageChanged() => OnLanguageChanged();
}
