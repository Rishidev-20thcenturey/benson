using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Linux.Platform.Apps;
using Benson.Linux.Platform.AtSpi;
using Benson.Linux.Platform.Input;
using Benson.Linux.Platform.Portal;
using Benson.Linux.Platform.Tools;
using Benson.Linux.Platform.Vision;
using Benson.Linux.Platform.X11;

namespace Benson.Linux.Platform;

/// <summary>Input backend used when the session has no usable display or the portal was refused.</summary>
internal sealed class UnavailableInputBackend : IInputBackend
{
    public UnavailableInputBackend(string reason) => Reason = reason;
    public string Reason { get; }
    public string Name => $"unavailable ({Reason})";
    public bool IsAvailable => false;
    public PointD PointerPosition() => PointD.Zero;
    public void MovePointer(PointD point) { }
    public void Button(int button, bool down) { }
    public void Scroll(int verticalClicks, int horizontalClicks) { }
    public void Key(uint keysym, bool down) { }
    public void TypeCodePoint(int codePoint) { }
    public void EndTyping() { }
    public void Flush() { }
    public bool IsCapsLockOn() => false;
    public void Dispose() { }
}

internal sealed class UnavailableFrameSource : IFrameSource
{
    public UnavailableFrameSource(string reason) => Reason = reason;
    public string Reason { get; }
    public string Name => $"unavailable ({Reason})";
    public bool IsAvailable => false;
    public IReadOnlyList<RectD> Displays() => Array.Empty<RectD>();
    public RawFrame? Capture(RectD region, byte[]? reuse = null) => null;
    public void Dispose() { }
}

/// <summary>
/// Builds Benson's Linux engines for the current session: X11 (XTest, XGetImage, XInput2, EWMH) or
/// Wayland (RemoteDesktop and ScreenCast portals), with AT-SPI for app controls in both.
/// </summary>
internal sealed class LinuxPlatform : IDisposable
{
    public required LinuxSession Session { get; init; }
    public required AppCatalog Apps { get; init; }
    public required X11Desktop? Desktop { get; init; }
    public required LinuxAccessibilityEngine Accessibility { get; init; }
    public required LinuxInputInjector Input { get; init; }
    public required LinuxScreenVisionEngine Vision { get; init; }
    public required LinuxSystemToolsEngine Tools { get; init; }
    public required LinuxScreenRecorder Recorder { get; init; }
    public required LinuxWindowTextReader TextReader { get; init; }
    public PortalSession? Portal { get; init; }

    /// <summary>Why input or capture is unavailable, for Settings and diagnostics. Null when both work.</summary>
    public string? Problem { get; init; }

    public static async Task<LinuxPlatform> CreateAsync(
        LinuxSession session,
        bool monitorInput,
        IClipboardBridge clipboard,
        Func<bool> cdpEnabled,
        Func<int> cdpPort,
        PortalOptions? portalOptions = null)
    {
        var catalog = new AppCatalog();
        X11Desktop? desktop = null;
        IInputBackend inputBackend;
        IInputMonitor? monitor = null;
        IFrameSource frames;
        PortalSession? portal = null;
        string? problem = null;

        if (session.Backend == BackendKind.X11)
        {
            var deskConn = X11Connection.TryOpen();
            var inputConn = X11Connection.TryOpen();
            var captureConn = X11Connection.TryOpen();
            if (deskConn is null || inputConn is null || captureConn is null)
            {
                deskConn?.Dispose();
                inputConn?.Dispose();
                captureConn?.Dispose();
                problem = "Could not connect to the X server ($DISPLAY).";
                inputBackend = new UnavailableInputBackend("no X server");
                frames = new UnavailableFrameSource("no X server");
            }
            else
            {
                desktop = new X11Desktop(deskConn);
                var x11Input = new X11InputBackend(inputConn);
                inputBackend = x11Input;
                if (!x11Input.IsAvailable) problem = "The X server has no XTest extension, so Benson cannot click or type.";
                frames = new X11FrameSource(captureConn);
                if (monitorInput) monitor = new X11InputMonitor();
            }
        }
        else if (session.Backend == BackendKind.Portal)
        {
            portal = await PortalSession.TryStartAsync(portalOptions ?? new PortalOptions()).ConfigureAwait(false);
            if (portal is { IsActive: true })
            {
                inputBackend = new PortalInputBackend(portal);
                frames = portal.CreateFrameSource();
                if (frames is UnavailableFrameSource u) problem = u.Reason;
            }
            else
            {
                problem = portal?.Problem ?? "The desktop portal did not grant screen sharing and remote control.";
                inputBackend = new UnavailableInputBackend("portal not granted");
                frames = new UnavailableFrameSource("portal not granted");
            }
            if (monitorInput)
            {
                // Wayland lets apps register shortcuts through the portal (GNOME 48+, KDE); it never lets them watch
                // other input, so Esc twice and mouse-move pause are X11-only.
                if (await PortalShortcutsMonitor.IsSupportedAsync().ConfigureAwait(false))
                    monitor = new PortalShortcutsMonitor();
            }
        }
        else
        {
            problem = "No graphical session (DISPLAY and WAYLAND_DISPLAY are not set).";
            inputBackend = new UnavailableInputBackend("no display");
            frames = new UnavailableFrameSource("no display");
        }

        var ax = new LinuxAccessibilityEngine(session, desktop, () => catalog.Entries);
        var input = new LinuxInputInjector(inputBackend, monitor);
        input.SetSecureInputProvider(ax.IsSecureInputEnabled);
        input.SetFrontmostProvider(() =>
        {
            var f = ax.GetFrontmostApp();
            return (f.AppName, f.ProcessName, ax.FocusedWindowHint(f.Pid));
        });

        var vision = new LinuxScreenVisionEngine(frames, excluded =>
        {
            var rects = new List<RectD>();
            foreach (var (title, app, frame) in ax.VisibleWindows())
            {
                if (app.Pid == Environment.ProcessId) continue;
                if (PrivacyAppPolicy.IsSystemSecurityOrSelf(app.ProcessName, app.Pid) ||
                    PrivacyAppPolicy.IsPrivacyBlocked(app.AppName, app.ProcessName, excluded) ||
                    (!string.IsNullOrEmpty(title) && PrivacyAppPolicy.IsPrivacyBlocked(title, app.ProcessName, excluded)))
                    rects.Add(frame);
            }
            return rects;
        });
        vision.SetCursorProvider(() => input.IsAvailable ? input.CurrentMouseLocation() : null);
        vision.SetFrontWindowProvider(
            () =>
            {
                var f = ax.GetFrontmostApp();
                return desktop is not null && f.MainWindowHandle != IntPtr.Zero
                    ? desktop.Connection.GetWindowFrameRect((nuint)(long)f.MainWindowHandle)
                    : null;
            },
            () =>
            {
                var f = ax.GetFrontmostApp();
                return f.Pid == Environment.ProcessId || PrivacyAppPolicy.IsSystemSecurityOrSelf(f.ProcessName, f.Pid);
            });

        var tools = new LinuxSystemToolsEngine(session, catalog, ax, input, clipboard);
        if (desktop is not null) tools.SetWindowCloser(h => desktop.Close((nuint)(long)h));
        var reader = new LinuxWindowTextReader(ax, tools, cdpEnabled, cdpPort);
        tools.WindowTextReader = reader.ReadFocusedWindowTextAsync;
        var recorder = new LinuxScreenRecorder(session, () => frames.Displays().FirstOrDefault() is { Width: > 0 } d ? d : null);

        return new LinuxPlatform
        {
            Session = session,
            Apps = catalog,
            Desktop = desktop,
            Accessibility = ax,
            Input = input,
            Vision = vision,
            Tools = tools,
            Recorder = recorder,
            TextReader = reader,
            Portal = portal,
            Problem = problem
        };
    }

    public void Dispose()
    {
        try { Recorder.Dispose(); } catch { }
        try { Tools.Dispose(); } catch { }
        try { Vision.Dispose(); } catch { }
        try { Input.Dispose(); } catch { }
        try { Accessibility.Dispose(); } catch { }
        try { Desktop?.Dispose(); } catch { }
        try { Portal?.Dispose(); } catch { }
    }
}
