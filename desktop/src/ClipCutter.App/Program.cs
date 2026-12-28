using Avalonia;
using ClipCutter.Core.Services;

namespace ClipCutter;

internal static class Program
{
    public static string? StartupFilePath { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        AppLogger.Initialize();
        AppLogger.Info("Startup", $"Clip Cutter starting. Args={args.Length}, OS={Environment.OSVersion}");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            AppLogger.Error("AppDomain", $"Unhandled exception (IsTerminating={e.IsTerminating}).", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLogger.Error("TaskScheduler", "Unobserved task exception.", e.Exception);
            e.SetObserved();
        };

        try
        {
            if (args.Length > 0 && File.Exists(args[0]))
                StartupFilePath = Path.GetFullPath(args[0]);

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Startup", "Fatal exception in Main.", ex);
            throw;
        }
        finally
        {
            AppLogger.Info("Shutdown", "Clip Cutter exited.");
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
