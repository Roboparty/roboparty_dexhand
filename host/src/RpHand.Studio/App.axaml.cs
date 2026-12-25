using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using RpHand.Core.Services;
using RpHand.Studio.Services;
using RpHand.Studio.Views;

namespace RpHand.Studio;

public sealed partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var settings = StudioSettings.Load();
        settings.Theme = ThemeService.NormalizeTheme(settings.Theme);
        settings.Language = LocalizationService.Instance.SetLanguage(settings.Language);

        ThemeService.Instance.ApplyTheme(settings.Theme);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = new MainWindow(settings);
            desktop.MainWindow = mainWindow;

            var args = desktop.Args ?? [];
            if (args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                string? logPath = args
                    .FirstOrDefault(a => a.StartsWith("--self-test-log=", StringComparison.OrdinalIgnoreCase))
                    ?.Substring("--self-test-log=".Length);
                mainWindow.Opened += async (_, _) =>
                {
                    int code = await mainWindow.RunSelfTestAsync(logPath);
                    Environment.ExitCode = code;
                    desktop.Shutdown(code);
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
