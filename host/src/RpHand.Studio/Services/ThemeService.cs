using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;

namespace RpHand.Studio.Services;

public sealed class ThemeService
{
    public static ThemeService Instance { get; } = new();

    public static readonly IReadOnlyList<string> SupportedThemeKeys =
    [
        "modern_blue",
        "modern_light",
        "modern_dark",
    ];

    private static readonly Uri BaseUri = new("avares://RPHandStudio/");

    private static readonly IReadOnlyDictionary<string, (Uri ResourceUri, ThemeVariant Variant)> ThemeMap =
        new Dictionary<string, (Uri, ThemeVariant)>(StringComparer.OrdinalIgnoreCase)
        {
            ["modern_blue"] = (new Uri("avares://RPHandStudio/Themes/ModernBlue.axaml"), ThemeVariant.Light),
            ["modern_light"] = (new Uri("avares://RPHandStudio/Themes/ModernLight.axaml"), ThemeVariant.Light),
            ["modern_dark"] = (new Uri("avares://RPHandStudio/Themes/ModernDark.axaml"), ThemeVariant.Dark),
        };

    private IResourceProvider? _activeThemeDictionary;
    private string _currentTheme = "modern_blue";

    public event EventHandler<string>? ThemeChanged;

    public string CurrentTheme => _currentTheme;

    public bool IsDark => string.Equals(_currentTheme, "modern_dark", StringComparison.OrdinalIgnoreCase);

    public static string NormalizeTheme(string? themeKey)
    {
        string raw = (themeKey ?? string.Empty).Trim().ToLowerInvariant();
        return ThemeMap.ContainsKey(raw) ? raw : "modern_blue";
    }

    public string ApplyTheme(string? themeKey)
    {
        string normalized = NormalizeTheme(themeKey);
        var (resourceUri, variant) = ThemeMap[normalized];

        var app = Application.Current;
        if (app is not null)
        {
            var merged = app.Resources.MergedDictionaries;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(merged[i], _activeThemeDictionary))
                {
                    merged.RemoveAt(i);
                    continue;
                }

                if (merged[i] is ResourceInclude inc &&
                    inc.Source?.OriginalString.Contains("/Themes/Modern", StringComparison.OrdinalIgnoreCase) == true)
                {
                    merged.RemoveAt(i);
                }
            }

            var include = new ResourceInclude(BaseUri)
            {
                Source = resourceUri,
            };
            merged.Add(include);
            _activeThemeDictionary = include;
            app.RequestedThemeVariant = variant;
        }

        bool changed = !string.Equals(_currentTheme, normalized, StringComparison.Ordinal);
        _currentTheme = normalized;
        if (changed)
            ThemeChanged?.Invoke(this, _currentTheme);

        return _currentTheme;
    }
}
