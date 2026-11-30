using Avalonia;
using VDesk.Domain;
using VDesk.Infrastructure.Windows;

namespace VDesk.App.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            try
            {
                NtfsAclHardener.HardenDirectory(AppBranding.DataDirectory);
                var logPath = Path.Combine(AppBranding.DataDirectory, "crash.log");
                var safeText = $"[{DateTimeOffset.Now:O}] {SecurityValidator.RedactSensitiveText(ex.ToString())}{Environment.NewLine}";
                File.AppendAllText(logPath, safeText);
                NtfsAclHardener.HardenFile(logPath);
            }
            catch
            {
                // Never throw from crash logger
            }

            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
