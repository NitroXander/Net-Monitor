using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using System.Xml.Linq;

namespace NetMonitor.CrossPlatform;

public sealed class AvaloniaApp : Avalonia.Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Name = "NetMonitor";
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
            var args = desktop.Args ?? Environment.GetCommandLineArgs().Skip(1).ToArray();
            var index = Array.IndexOf(args, "--socket");
            if (index >= 0 && index + 1 < args.Length)
                NetMonitor.App.Infrastructure.ServiceClient.SocketPath = args[index + 1];
            var app = new NetMonitor.App.App();
            app.InitializeComponent();
            app.Start(args);
        }
        base.OnFrameworkInitializationCompleted();
    }
}

public static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<AvaloniaApp>().UsePlatformDetect().WithInterFont().LogToTrace();
}
