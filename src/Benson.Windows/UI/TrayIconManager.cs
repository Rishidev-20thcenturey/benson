using Benson.Core.Models;
using Benson.Core.State;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;
using WpfThreading = System.Windows.Threading;

namespace Benson.Windows.UI;

/// <summary>
/// Windows system tray (notification area) icon and dynamic context menu manager.
/// Renders crisp 32×32 status-badged icons and destroys prior HICON handles to prevent GDI leaks.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly AppState _appState;
    private readonly WpfThreading.Dispatcher _dispatcher;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _commandBarItem;
    private readonly Forms.ToolStripMenuItem _stopItem;
    private readonly Drawing.Icon? _baseIcon;

    private Drawing.Icon? _currentIcon;
    private IntPtr _currentHIcon;
    private string _lastIconKey = string.Empty;
    private bool _disposed;

    public TrayIconManager(
        AppState appState,
        Action onToggleSettings,
        Action onShowCommandBar,
        Action onEmergencyStop,
        Action onNewSession,
        Action onQuit,
        WpfThreading.Dispatcher? dispatcher = null)
    {
        _appState = appState;
        _dispatcher = dispatcher ?? Wpf.Application.Current?.Dispatcher ?? WpfThreading.Dispatcher.CurrentDispatcher;

        _baseIcon = TryLoadBaseIcon();

        _menu = new Forms.ContextMenuStrip
        {
            ShowImageMargin = false,
            Renderer = new Forms.ToolStripProfessionalRenderer(new DarkMenuColorTable()),
            BackColor = Drawing.Color.FromArgb(26, 28, 34),
            ForeColor = Drawing.Color.FromArgb(242, 244, 248)
        };

        _commandBarItem = new Forms.ToolStripMenuItem(string.Empty, null, (_, _) => onShowCommandBar());
        _stopItem = new Forms.ToolStripMenuItem(string.Empty, null, (_, _) => onEmergencyStop());
        var newSessionItem = new Forms.ToolStripMenuItem("New Session", null, (_, _) => onNewSession());
        var settingsItem = new Forms.ToolStripMenuItem("Settings", null, (_, _) => onToggleSettings());
        var quitItem = new Forms.ToolStripMenuItem("Quit Benson", null, (_, _) => onQuit());

        _menu.Items.Add(_commandBarItem);
        _menu.Items.Add(_stopItem);
        _menu.Items.Add(newSessionItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(settingsItem);
        _menu.Items.Add(quitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "Benson",
            ContextMenuStrip = _menu,
            Visible = false
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                onToggleSettings();
        };
        _menu.Opening += (_, _) => RefreshMenuLabelsCore();

        RefreshMenuLabelsCore();
        UpdatePhaseCore(_appState.Phase, _appState.IsWakeListeningEnabled, _appState.IsSessionAwake);
        _notifyIcon.Visible = true;
    }

    public void UpdatePhase(JarvisPhase phase, bool wakeEnabled, bool awake)
    {
        RunOnUi(() => UpdatePhaseCore(phase, wakeEnabled, awake));
    }

    public void RefreshMenuLabels()
    {
        RunOnUi(RefreshMenuLabelsCore);
    }

    private void RefreshMenuLabelsCore()
    {
        if (_disposed) return;
        _commandBarItem.Text = $"Command Bar ({_appState.CommandBarHotkey.DisplayName()})";
        _stopItem.Text = $"Stop ({_appState.AbortHotkey.DisplayName()})";
    }

    private void UpdatePhaseCore(JarvisPhase phase, bool wakeEnabled, bool awake)
    {
        if (_disposed) return;
        string key = $"{phase}|{(wakeEnabled ? 1 : 0)}|{(awake ? 1 : 0)}";
        if (_lastIconKey == key) return;
        _lastIconKey = key;

        Drawing.Color dotColor;
        string tip;
        if (!wakeEnabled)
        {
            dotColor = Drawing.Color.FromArgb(142, 142, 147); // Muted gray
            tip = "Benson \u2014 Listening paused";
        }
        else
        {
            switch (phase)
            {
                case JarvisPhase.Listening:
                    dotColor = Drawing.Color.FromArgb(58, 199, 255); // Cyan
                    tip = "Benson \u2014 Listening";
                    break;
                case JarvisPhase.Thinking:
                    dotColor = Drawing.Color.FromArgb(130, 142, 255); // Indigo
                    tip = "Benson \u2014 Thinking";
                    break;
                case JarvisPhase.Acting:
                    dotColor = Drawing.Color.FromArgb(46, 148, 255); // Azure
                    tip = "Benson \u2014 Working";
                    break;
                case JarvisPhase.Confirming:
                    dotColor = Drawing.Color.FromArgb(255, 179, 64); // Amber
                    tip = "Benson \u2014 Confirm action";
                    break;
                case JarvisPhase.Error:
                    dotColor = Drawing.Color.FromArgb(255, 82, 82); // Red
                    tip = "Benson \u2014 Error";
                    break;
                default:
                    dotColor = awake
                        ? Drawing.Color.FromArgb(56, 208, 118)  // Bright green (awake session)
                        : Drawing.Color.FromArgb(48, 180, 96);  // Green (standby)
                    tip = awake ? "Benson \u2014 Active session" : "Benson \u2014 Standby";
                    break;
            }
        }

        _notifyIcon.Text = tip.Length <= 63 ? tip : tip[..63];
        SwapIcon(RenderStatusIcon(dotColor, !wakeEnabled));
    }

    private void SwapIcon((Drawing.Icon Icon, IntPtr HIcon) next)
    {
        var oldIcon = _currentIcon;
        var oldHIcon = _currentHIcon;

        _currentIcon = next.Icon;
        _currentHIcon = next.HIcon;
        _notifyIcon.Icon = _currentIcon;

        oldIcon?.Dispose();
        WpfHelpers.DestroyIconSafe(oldHIcon);
    }

    private (Drawing.Icon Icon, IntPtr HIcon) RenderStatusIcon(Drawing.Color dotColor, bool dimmed)
    {
        using var bmp = new Drawing.Bitmap(32, 32, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            g.InterpolationMode = Drawing2D.InterpolationMode.HighQualityBicubic;
            g.Clear(Drawing.Color.Transparent);

            if (_baseIcon is not null)
            {
                g.DrawIcon(_baseIcon, new Drawing.Rectangle(1, 1, 29, 29));
                if (dimmed)
                {
                    using var veil = new Drawing.SolidBrush(Drawing.Color.FromArgb(90, 18, 20, 26));
                    g.FillEllipse(veil, 1, 1, 29, 29);
                }
            }
            else
            {
                using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(dimmed ? 190 : 245, 18, 22, 30));
                g.FillEllipse(bgBrush, 1, 1, 29, 29);

                using var orbBrush = new Drawing2D.LinearGradientBrush(
                    new Drawing.Point(4, 4),
                    new Drawing.Point(27, 27),
                    dimmed ? Drawing.Color.FromArgb(140, 150, 165) : Drawing.Color.FromArgb(110, 210, 255),
                    dimmed ? Drawing.Color.FromArgb(85, 92, 104) : Drawing.Color.FromArgb(32, 118, 248));
                g.FillEllipse(orbBrush, 6, 6, 19, 19);

                using var ringPen = new Drawing.Pen(Drawing.Color.FromArgb(70, 255, 255, 255), 1.4f);
                g.DrawEllipse(ringPen, 2, 2, 27, 27);

                // Minimal tilted pointer glyph inside orb
                Drawing.PointF[] ptr =
                [
                    new(12.2f, 10.6f),
                    new(20.6f, 14.3f),
                    new(16.9f, 16.0f),
                    new(15.1f, 19.8f)
                ];
                using var ptrBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(235, 14, 28, 48));
                g.FillPolygon(ptrBrush, ptr);
            }

            // Bottom-right status indicator dot with dark cutout ring
            using var cutoutBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(250, 16, 18, 24));
            g.FillEllipse(cutoutBrush, 19, 19, 12, 12);
            using var dotBrush = new Drawing.SolidBrush(dotColor);
            g.FillEllipse(dotBrush, 21, 21, 8, 8);
        }

        IntPtr hIcon = bmp.GetHicon();
        var icon = Drawing.Icon.FromHandle(hIcon);
        return (icon, hIcon);
    }

    private static Drawing.Icon? TryLoadBaseIcon()
    {
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Resources", "AppIcon.ico");
            if (File.Exists(path))
                return new Drawing.Icon(path, new Drawing.Size(32, 32));
        }
        catch { }
        return null;
    }

    private void RunOnUi(Action action)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        void Cleanup()
        {
            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Icon = null;
                _notifyIcon.Dispose();
                _menu.Dispose();
            }
            catch { }
            _currentIcon?.Dispose();
            _currentIcon = null;
            WpfHelpers.DestroyIconSafe(_currentHIcon);
            _currentHIcon = IntPtr.Zero;
            _baseIcon?.Dispose();
        }
        if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished && !_dispatcher.CheckAccess())
            _dispatcher.Invoke(Cleanup);
        else
            Cleanup();
    }

    private sealed class DarkMenuColorTable : Forms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Bg = Drawing.Color.FromArgb(26, 28, 34);
        private static readonly Drawing.Color Border = Drawing.Color.FromArgb(58, 62, 72);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(52, 130, 240);

        public override Drawing.Color MenuBorder => Border;
        public override Drawing.Color MenuItemBorder => Hover;
        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color MenuItemSelectedGradientBegin => Hover;
        public override Drawing.Color MenuItemSelectedGradientEnd => Hover;
        public override Drawing.Color ToolStripDropDownBackground => Bg;
        public override Drawing.Color SeparatorDark => Border;
        public override Drawing.Color SeparatorLight => Bg;
        public override Drawing.Color ImageMarginGradientBegin => Bg;
        public override Drawing.Color ImageMarginGradientMiddle => Bg;
        public override Drawing.Color ImageMarginGradientEnd => Bg;
    }
}
