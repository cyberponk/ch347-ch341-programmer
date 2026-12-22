using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Ch347.App;

public class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
        {
            var w = new MainWindow(d.Args ?? []);
            d.MainWindow = w;
            KeepRunning(w);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>An unforeseen error must not close the window with unsaved data in it. If they keep coming, it is better to stop.</summary>
    public static void KeepRunning(MainWindow w)
    {
        int left = 20;
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            if (left-- <= 0) return;
            e.Handled = true;
            w.ReportCrash(e.Exception);
        };
    }
}

static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (OperatingSystem.IsWindows() && args is [FilePicker.Arg]) { FilePicker.Run(); return; }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Settings.WriteCrashLog(e.ExceptionObject);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
