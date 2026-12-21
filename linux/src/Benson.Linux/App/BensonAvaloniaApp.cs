using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Benson.Core.State;
using Benson.Linux.Platform;
using Benson.Linux.Platform.Security;

namespace Benson.Linux.App;

/// <summary>The Avalonia application: dark Fluent theme, no main window, and the Benson host created once the UI thread runs.</summary>
internal sealed class BensonAvaloniaApp : Application
{
    public static LinuxPlatform? Platform { get; set; }
    public static LinuxSecretStore? Secrets { get; set; }
    public static AppState? State { get; set; }
    public static InstanceChannel? Channel { get; set; }

    private LinuxBensonApplication? _host;

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
        Name = "Benson";
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && Platform is not null && Secrets is not null && State is not null)
        {
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
            _host = new LinuxBensonApplication(desktop, Platform, Secrets, State, Channel);
            desktop.Exit += (_, _) => _host?.Dispose();
            _host.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
