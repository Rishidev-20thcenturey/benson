using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Benson.Core.Networking;
using Benson.Core.State;
using Benson.Linux.App;

namespace Benson.Linux.UI;

/// <summary>
/// The tray (StatusNotifierItem) icon and menu. GNOME shows it with the AppIndicator extension, which
/// Ubuntu enables by default; KDE, Xfce, Cinnamon and MATE show it natively.
/// </summary>
internal sealed class TrayController : IDisposable
{
    private readonly LinuxBensonApplication _app;
    private readonly AppState _state;
    private readonly TrayIcon _icon;
    private readonly NativeMenuItem _listening;

    private TrayController(LinuxBensonApplication app, AppState state)
    {
        _app = app;
        _state = state;
        var menu = new NativeMenu();
        menu.Items.Add(Item("Type a command", () => _app.ToggleCommandBar()));
        _listening = new NativeMenuItem { Header = "Listening", ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = state.IsWakeListeningEnabled };
        _listening.Click += (_, _) => _app.ToggleListening();
        menu.Items.Add(_listening);
        menu.Items.Add(Item("Stop", () => _app.Stop()));
        menu.Items.Add(Item("New session", () => _app.NewSession()));
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(Item("Settings", () => _app.ShowSettingsWindow()));
        menu.Items.Add(Item("Quit Benson", () => _app.RequestQuit()));

        _icon = new TrayIcon
        {
            ToolTipText = "Benson",
            Menu = menu,
            IsVisible = true
        };
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Benson/Assets/icon.png"));
            _icon.Icon = new WindowIcon(stream);
        }
        catch
        {
        }
        _icon.Clicked += (_, _) => _app.ToggleSettings();
        if (Application.Current is { } current)
            TrayIcon.SetIcons(current, new TrayIcons { _icon });
        Refresh();
    }

    public static TrayController? TryCreate(LinuxBensonApplication app, AppState state)
    {
        try { return new TrayController(app, state); }
        catch { return null; }
    }

    private static NativeMenuItem Item(string header, Action onClick)
    {
        var item = new NativeMenuItem { Header = header };
        item.Click += (_, _) =>
        {
            try { onClick(); } catch { }
        };
        return item;
    }

    public void Refresh()
    {
        Dispatcher.UIThread.Post(() =>
        {
            bool listening = _state.IsWakeListeningEnabled && !_state.IsListeningPausedForLock;
            _listening.IsChecked = _state.IsWakeListeningEnabled;
            string label = DiagnosticsReport.TrayAccessibilityLabel(_state.Phase, listening);
            string? extra = DiagnosticsReport.TrayTooltip(
                _state.ActiveWatcherSummary,
                _app.MicFailure,
                _state.LastErrorMessage,
                _state.LastErrorAt,
                _state.AvailableUpdateTag,
                _state.IsListeningPausedForLock,
                _state.IsSessionAwake);
            _icon.ToolTipText = extra is null ? label : $"{label}\n{extra}";
        });
    }

    public void Dispose()
    {
        try
        {
            _icon.IsVisible = false;
            _icon.Dispose();
        }
        catch
        {
        }
    }
}
