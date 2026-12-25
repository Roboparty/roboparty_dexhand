using System.Text;
using Avalonia;
using Avalonia.Media;

namespace RpHand.Studio;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Iron Law 6.3: Register GBK/GB18030 code pages BEFORE Avalonia startup
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                RenderingMode =
                [
                    Win32RenderingMode.AngleEgl,
                    Win32RenderingMode.Wgl,
                    Win32RenderingMode.Software,
                ],
            })
            .With(new X11PlatformOptions
            {
                RenderingMode =
                [
                    X11RenderingMode.Glx,
                    X11RenderingMode.Egl,
                    X11RenderingMode.Software,
                ],
            })
            .With(new FontManagerOptions
            {
                DefaultFamilyName = OperatingSystem.IsLinux() ? "Noto Sans CJK SC" : "Microsoft YaHei UI",
                FontFallbacks =
                [
                    new FontFallback { FontFamily = new FontFamily("Noto Sans CJK SC") },
                    new FontFallback { FontFamily = new FontFamily("Noto Sans SC") },
                    new FontFallback { FontFamily = new FontFamily("PingFang SC") },
                    new FontFallback { FontFamily = new FontFamily("Segoe UI") },
                    new FontFallback { FontFamily = new FontFamily("Inter") },
                ],
            })
            .WithInterFont()
            .LogToTrace();
}
