using System.Text;
using Avalonia;
using Avalonia.Fonts.Inter;
using NeoXtractor.Gui.Settings;

namespace NeoXtractor.Gui;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--archive-worker", var pipeName])
        {
            Workers.ArchiveWorkerHost.Run(pipeName);
            return;
        }
        if (args is ["--export-queue-worker", var queuePipe])
        {
            Workers.ExportQueueHost.Run(queuePipe);
            return;
        }
        TrySetConsoleEncoding();
        var backend = ReadBackendPreference();
        BuildAvaloniaApp(backend).StartWithClassicDesktopLifetime(args);
    }

    private static void TrySetConsoleEncoding()
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (IOException)
        {
            // Launched without an attached console; log sinks still receive lines.
        }
    }

    /// <summary>Entry point used by the XAML previewer, which has no settings file.</summary>
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(GraphicsBackend.Auto);

    private static AppBuilder BuildAvaloniaApp(int backend) =>
        GraphicsBackend.Apply(
            AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace(),
            backend);

    /// <summary>
    /// Reads the backend preference before Avalonia starts. Rendering modes are
    /// fixed while the windowing system initialises, so the setting cannot be
    /// applied from inside the running application.
    /// </summary>
    private static int ReadBackendPreference()
    {
        try
        {
            return new SettingsManager().Get("graphics.backend", GraphicsBackend.Auto);
        }
        catch (Exception)
        {
            return GraphicsBackend.Auto;
        }
    }
}
