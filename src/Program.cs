using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace AlbumArtWidget;

public static class Program
{
    [STAThread]
    public static int Main()
    {
        // Only one widget at a time.
        using var singleInstance = new Mutex(initiallyOwned: false, @"Local\AlbumArtWidget.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance) return 0;

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error(e.Exception); e.SetObserved(); };

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => { Log.Error(e.Exception); e.Handled = true; };
        WidgetWindow? widget = null;
        app.Startup += (_, _) =>
        {
            Autostart.RefreshPathIfEnabled();
            widget = new WidgetWindow(WidgetSettings.Load());
            widget.Start();
        };
        app.Exit += (_, _) => widget?.Close();   // take our child window out of the taskbar
        app.SessionEnding += (_, _) => widget?.Close();
        return app.Run();
    }
}

internal static class Log
{
    static readonly object Gate = new();

    public static void Error(Exception? ex)
    {
        if (ex != null) Write("ERROR " + ex + "\r\n");
    }

    public static void Info(string message) => Write(message);

    static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(WidgetSettings.DataDir);
                string path = Path.Combine(WidgetSettings.DataDir, "widget.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 512 * 1024) info.Delete();
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}\r\n");
            }
        }
        catch
        {
            // Logging must never take the widget down.
        }
    }
}
