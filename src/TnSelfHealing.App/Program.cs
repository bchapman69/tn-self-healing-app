using Avalonia;

namespace TnSelfHealing.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            // Software rendering keeps ANGLE (av_libglesv2.dll, several MB) out of the install; the screens are simple
            // and it avoids depending on the GPU driver of managed PCs.
            .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] })
            .UsePlatformDetect();
}
