using System.Diagnostics;
using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Linux.Platform.Apps;
using Benson.Linux.Platform.X11;

namespace Benson.Linux.Platform.AtSpi;

/// <summary>
/// Reads and drives app controls through AT-SPI, the Linux accessibility bus that GTK, Qt, Chromium,
/// Electron, Firefox and LibreOffice publish to. On X11 the frontmost window comes from the window
/// manager (EWMH); on Wayland it comes from the AT-SPI "active" state.
/// </summary>
internal sealed class LinuxAccessibilityEngine : IAccessibilityEngine, IDisposable
{
    private const int MaxVisitedNodes = 600;
    private const int SnapshotDeadlineMs = 700;
    private const int MaxChildrenPerNode = 60;
    private const int Parallelism = 16;

    private static readonly string[] SensitiveFieldHints =
    [
        "password", "passcode", "pin", "cvv", "cvc", "otp",
        "secret", "api key", "private key", "token", "passphrase"
    ];

    private readonly LinuxSession _session;
    private readonly X11Desktop? _desktop;
    private readonly Func<IReadOnlyList<DesktopEntry>> _entries;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private AtspiClient? _atspi;
    private long _lastConnectAttemptMs = -100_000;
    private readonly Dictionary<int, (AtspiRef Ref, AXNodeSnapshot Snapshot)> _cache = new();
    private HashSet<string> _excludedApps = new(StringComparer.OrdinalIgnoreCase);
    private (long At, RunningAppInfo App, string Title, AtspiRef? Frame)? _frontCache;
    private (long At, AtspiRef? Ref, string Role, RectD? Rect, bool Password)? _focusCache;
    private (long At, List<(string Title, RunningAppInfo App, RectD Frame)> Windows)? _windowsCache;
    private bool _disposed;

    public LinuxAccessibilityEngine(LinuxSession session, X11Desktop? desktop, Func<IReadOnlyList<DesktopEntry>> entries)
    {
        _session = session;
        _desktop = desktop;
        _entries = entries;
    }

    /// <summary>When true, Benson turns on the bus flag that makes browsers publish their accessibility trees.</summary>
    public bool EnableToolkitAccessibility { get; set; } = true;

    public bool HasPermission => GetClient() is not null;

    public string BackendDescription => _desktop is not null ? "AT-SPI + EWMH" : "AT-SPI";

    public void UpdateExcludedApps(IReadOnlySet<string> excluded)
    {
        lock (_lock) _excludedApps = new HashSet<string>(excluded ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
    }

    private HashSet<string> Excluded()
    {
        lock (_lock) return _excludedApps;
    }

    private AtspiClient? GetClient()
    {
        if (_disposed) return null;
        var c = _atspi;
        if (c is not null) return c;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastConnectAttemptMs) < 10_000) return null;
        if (!_connectGate.Wait(0)) return null;
        try
        {
            Interlocked.Exchange(ref _lastConnectAttemptMs, now);
            c = Run(() => AtspiClient.ConnectAsync(EnableToolkitAccessibility), TimeSpan.FromSeconds(5));
            _atspi = c;
            return c;
        }
        catch
        {
            return null;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>Runs async AT-SPI work from the synchronous engine interface without capturing the caller's context.</summary>
    private static T? Run<T>(Func<Task<T>> work, TimeSpan timeout)
    {
        try
        {
            return Task.Run(work).WaitAsync(timeout).GetAwaiter().GetResult();
        }
        catch
        {
            return default;
        }
    }

    // ---------------- frontmost app ----------------

    public RunningAppInfo GetFrontmostApp()
    {
        var front = ResolveFront();
        return front.App;
    }

    private (RunningAppInfo App, string Title, AtspiRef? Frame) ResolveFront()
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (_frontCache is { } fc && now - fc.At < 200) return (fc.App, fc.Title, fc.Frame);
        }

        (RunningAppInfo App, string Title, AtspiRef? Frame) result;
        if (_desktop is not null)
        {
            result = ResolveFrontX11();
        }
        else
        {
            result = Run(ResolveFrontAtspiAsync, TimeSpan.FromSeconds(2));
            if (result.App is null) result = (new RunningAppInfo(0, string.Empty, string.Empty), string.Empty, null);
        }

        lock (_lock) _frontCache = (now, result.App, result.Title, result.Frame);
        return result;
    }

    private (RunningAppInfo, string, AtspiRef?) ResolveFrontX11()
    {
        try
        {
            nuint win = _desktop!.ActiveWindow();
            var info = _desktop.Describe(win);
            if (info is null) return (new RunningAppInfo(0, string.Empty, string.Empty), string.Empty, null);
            string proc = AppIdentity.ProcessName(info.Pid);
            string name = AppIdentity.FriendlyName(info.WmInstance, info.WmClass, proc, SafeEntries());
            return (new RunningAppInfo(info.Pid, name, proc.Length > 0 ? proc : info.WmInstance, (IntPtr)(long)win), info.Title, null);
        }
        catch
        {
            return (new RunningAppInfo(0, string.Empty, string.Empty), string.Empty, null);
        }
    }

    private async Task<(RunningAppInfo, string, AtspiRef?)> ResolveFrontAtspiAsync()
    {
        var client = GetClient();
        if (client is null) return (new RunningAppInfo(0, string.Empty, string.Empty), string.Empty, null);
        var apps = await client.GetChildrenAsync(AtspiRef.Desktop).ConfigureAwait(false);
        foreach (var app in apps)
        {
            var frames = await client.GetChildrenAsync(app).ConfigureAwait(false);
            foreach (var frame in frames.Take(12))
            {
                ulong st = await client.GetStatesAsync(frame).ConfigureAwait(false);
                if (!AtspiState.Has(st, AtspiState.Active)) continue;
                int pid = await client.GetProcessIdAsync(app.Bus).ConfigureAwait(false);
                string title = await client.GetNameAsync(frame).ConfigureAwait(false);
                string appName = await client.GetNameAsync(app).ConfigureAwait(false);
                string proc = AppIdentity.ProcessName(pid);
                string friendly = AppIdentity.FriendlyName(appName, appName, proc, SafeEntries());
                return (new RunningAppInfo(pid, friendly, proc.Length > 0 ? proc : appName), title, frame);
            }
        }
        return (new RunningAppInfo(0, string.Empty, string.Empty), string.Empty, null);
    }

    private IReadOnlyList<DesktopEntry> SafeEntries()
    {
        try { return _entries(); }
        catch { return Array.Empty<DesktopEntry>(); }
    }

    public string FocusedWindowHint(int pid)
    {
        var front = ResolveFront();
        if (pid <= 0 || front.App.Pid == pid) return front.Title;
        return string.Empty;
    }

    private bool IsBlocked(RunningAppInfo app, string title)
    {
        var excluded = Excluded();
        return PrivacyAppPolicy.IsSystemSecurityOrSelf(app.ProcessName, app.Pid) ||
               PrivacyAppPolicy.IsPrivacyBlocked(app.AppName, app.ProcessName, excluded) ||
               (!string.IsNullOrEmpty(title) && PrivacyAppPolicy.IsPrivacyBlocked(title, app.ProcessName, excluded));
    }

    /// <summary>The AT-SPI frame for the frontmost window: same process, active state, then matching title.</summary>
    private async Task<AtspiRef?> FindFrontFrameAsync(AtspiClient client, RunningAppInfo app, string title)
    {
        var front = ResolveFront();
        if (front.Frame is { } known) return known;
        if (app.Pid <= 0) return null;

        var apps = await client.GetChildrenAsync(AtspiRef.Desktop).ConfigureAwait(false);
        var candidates = new List<AtspiRef>();
        foreach (var a in apps)
        {
            int pid = await client.GetProcessIdAsync(a.Bus).ConfigureAwait(false);
            if (pid == app.Pid) candidates.Add(a);
        }
        AtspiRef? byTitle = null, firstShowing = null;
        foreach (var a in candidates)
        {
            var frames = await client.GetChildrenAsync(a).ConfigureAwait(false);
            foreach (var f in frames.Take(20))
            {
                ulong st = await client.GetStatesAsync(f).ConfigureAwait(false);
                if (AtspiState.Has(st, AtspiState.Active)) return f;
                if (!AtspiState.Has(st, AtspiState.Showing)) continue;
                firstShowing ??= f;
                if (byTitle is null && title.Length > 0)
                {
                    string name = await client.GetNameAsync(f).ConfigureAwait(false);
                    if (name.Length > 0 && (title.Contains(name, StringComparison.Ordinal) || name.Contains(title, StringComparison.Ordinal)))
                        byTitle = f;
                }
            }
        }
        return byTitle ?? firstShowing;
    }

    // ---------------- snapshot ----------------

    private sealed class NodeData
    {
        public AtspiRef Ref;
        public int Depth;
        public string RoleName = string.Empty;
        public string Name = string.Empty;
        public ulong States;
        public int ChildCount;
    }

    public AccessibilitySnapshot CaptureFrontmostSnapshot(int maxElements = 90, int maxDepth = 9, IReadOnlySet<string>? excludedAppNames = null)
    {
        int cap = Math.Clamp(maxElements, 1, 250);
        int depthCap = Math.Clamp(maxDepth, 1, 24);
        var (app, title, _) = ResolveFront();
        RectD? windowFrame = null;
        if (_desktop is not null && app.MainWindowHandle != IntPtr.Zero)
            windowFrame = _desktop.Connection.GetWindowFrameRect((nuint)(long)app.MainWindowHandle);

        var excluded = excludedAppNames is not null ? new HashSet<string>(excludedAppNames, StringComparer.OrdinalIgnoreCase) : Excluded();
        if (app.Pid <= 0)
            return Publish(new AccessibilitySnapshot(app.Pid, app.AppName, app.ProcessName, title, windowFrame, [], [], false, false), new());

        if (PrivacyAppPolicy.IsSystemSecurityOrSelf(app.ProcessName, app.Pid) ||
            PrivacyAppPolicy.IsPrivacyBlocked(app.AppName, app.ProcessName, excluded) ||
            (!string.IsNullOrEmpty(title) && PrivacyAppPolicy.IsPrivacyBlocked(title, app.ProcessName, excluded)))
        {
            return Publish(new AccessibilitySnapshot(app.Pid, app.AppName, app.ProcessName, string.Empty, windowFrame, [], [], IsPrivacyBlocked: true), new());
        }

        var client = GetClient();
        if (client is null)
            return Publish(new AccessibilitySnapshot(app.Pid, app.AppName, app.ProcessName, title, windowFrame, [], [], false, false), new());

        var result = Run(() => BuildSnapshotAsync(client, app, title, windowFrame, cap, depthCap), TimeSpan.FromMilliseconds(SnapshotDeadlineMs + 1500));
        if (result.Snapshot is null)
            return Publish(new AccessibilitySnapshot(app.Pid, app.AppName, app.ProcessName, title, windowFrame, [], [], false, false), new());
        return Publish(result.Snapshot, result.Cache ?? new());
    }

    private AccessibilitySnapshot Publish(AccessibilitySnapshot snap, Dictionary<int, (AtspiRef, AXNodeSnapshot)> cache)
    {
        lock (_lock)
        {
            _cache.Clear();
            foreach (var kv in cache) _cache[kv.Key] = kv.Value;
        }
        return snap;
    }

    private async Task<(AccessibilitySnapshot? Snapshot, Dictionary<int, (AtspiRef, AXNodeSnapshot)>? Cache)> BuildSnapshotAsync(
        AtspiClient client, RunningAppInfo app, string title, RectD? windowFrame, int cap, int depthCap)
    {
        var frame = await FindFrontFrameAsync(client, app, title).ConfigureAwait(false);
        if (frame is not { } root)
            return (new AccessibilitySnapshot(app.Pid, app.AppName, app.ProcessName, title, windowFrame, [], [], false, false), new());

        var sw = Stopwatch.StartNew();
        var gate = new SemaphoreSlim(Parallelism);
        var level = new List<NodeData> { new() { Ref = root, Depth = 0 } };
        var visited = new List<NodeData>(256);
        int visitCount = 0;

        while (level.Count > 0 && visitCount < MaxVisitedNodes && sw.ElapsedMilliseconds < SnapshotDeadlineMs)
        {
            if (visitCount + level.Count > MaxVisitedNodes) level = level.Take(MaxVisitedNodes - visitCount).ToList();
            visitCount += level.Count;

            await Task.WhenAll(level.Select(async n =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var roleT = client.GetRoleNameAsync(n.Ref);
                    var nameT = client.GetNameAsync(n.Ref);
                    var stateT = client.GetStatesAsync(n.Ref);
                    var countT = client.GetChildCountAsync(n.Ref);
                    await Task.WhenAll(roleT, nameT, stateT, countT).ConfigureAwait(false);
                    n.RoleName = roleT.Result;
                    n.Name = nameT.Result;
                    n.States = stateT.Result;
                    n.ChildCount = countT.Result;
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);

            visited.AddRange(level);
            if (sw.ElapsedMilliseconds >= SnapshotDeadlineMs) break;

            var expand = level.Where(n =>
            {
                if (n.Depth >= depthCap || n.ChildCount <= 0) return false;
                if (n.Depth > 0 && !AtspiState.Has(n.States, AtspiState.Showing)) return false;
                if (AtspiState.Has(n.States, AtspiState.Defunct)) return false;
                var info = AtspiRoles.Classify(n.RoleName, AtspiState.Has(n.States, AtspiState.Editable));
                if (info.IsLeaf || info.Kind == AtspiRoleKind.Ignored) return false;
                if (AtspiRoles.IsPasswordRole(n.RoleName)) return false;
                // Closed menus and combo boxes list every item; walk them only when open.
                if (info.Role is "MenuItem" or "ComboBox" && !AtspiState.Has(n.States, AtspiState.Expanded) && n.Depth > 0)
                    return false;
                return true;
            }).ToList();

            var next = new List<NodeData>();
            var childLists = await Task.WhenAll(expand.Select(async n =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var kids = await client.GetChildrenAsync(n.Ref).ConfigureAwait(false);
                    return (n, kids);
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);
            foreach (var (parent, kids) in childLists)
            {
                foreach (var k in kids.Take(MaxChildrenPerNode))
                    next.Add(new NodeData { Ref = k, Depth = parent.Depth + 1 });
            }
            level = next;
        }

        // Candidates: listed roles with a name or input role, skipping the window itself.
        var candidates = new List<(NodeData Node, AtspiRoleInfo Info, bool Sensitive)>();
        var passwordNodes = new List<NodeData>();
        foreach (var n in visited)
        {
            if (n.Depth == 0) continue;
            bool editable = AtspiState.Has(n.States, AtspiState.Editable);
            if (AtspiRoles.IsPasswordRole(n.RoleName))
            {
                passwordNodes.Add(n);
                continue;
            }
            var info = AtspiRoles.Classify(n.RoleName, editable);
            if (info.Kind is AtspiRoleKind.Container or AtspiRoleKind.Ignored)
            {
                if (!(info.Role == "Document" && info.IsTextInput)) continue;
            }
            if (!AtspiState.Has(n.States, AtspiState.Showing)) continue;
            bool sensitive = ContainsSensitiveHint(n.Name);
            if (info.Kind == AtspiRoleKind.ContentLeaf && (n.Name.Trim().Length < 2 || n.Name.Length > 80)) continue;
            if (info.Kind == AtspiRoleKind.Interactive && n.Name.Trim().Length == 0 && !info.IsTextInput && info.Role is not ("CheckBox" or "Switch" or "RadioButton")) continue;
            if (sensitive && info.IsTextInput) passwordNodes.Add(n);
            candidates.Add((n, info, sensitive));
        }

        // Interactive first, then content, in tree order; keep a few more than the cap since some are off screen.
        var ordered = candidates.Where(c => c.Info.Kind == AtspiRoleKind.Interactive || c.Info.Role == "Document")
            .Concat(candidates.Where(c => c.Info.Kind == AtspiRoleKind.ContentLeaf))
            .Take(cap + 40)
            .ToList();

        bool screenCoords = !_session.IsWayland;
        var extents = await Task.WhenAll(ordered.Select(async c =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { return await client.GetExtentsAsync(c.Node.Ref, screenCoords ? 0u : 1u).ConfigureAwait(false); }
            finally { gate.Release(); }
        })).ConfigureAwait(false);

        var secureRects = new List<RectD>();
        var passwordExtents = await Task.WhenAll(passwordNodes.Take(12).Select(p => client.GetExtentsAsync(p.Ref, screenCoords ? 0u : 1u))).ConfigureAwait(false);
        foreach (var pr in passwordExtents)
        {
            if (pr is { Width: >= 4, Height: >= 4 } r)
                secureRects.Add(OffsetIfWindowRelative(r, windowFrame, screenCoords));
        }

        var nodes = new List<AXNodeSnapshot>(Math.Min(cap, 96));
        var cache = new Dictionary<int, (AtspiRef, AXNodeSnapshot)>();
        int nextId = 1;
        var textReads = new List<(int Index, NodeData Node)>();
        for (int i = 0; i < ordered.Count && nodes.Count < cap; i++)
        {
            var (n, info, sensitive) = ordered[i];
            if (extents[i] is not { Width: >= 4, Height: >= 4 } raw) continue;
            var r = OffsetIfWindowRelative(raw, windowFrame, screenCoords);
            if (windowFrame is { } wf && !wf.InsetBy(-4, -4).Intersects(r)) continue;
            if (r.Width > 6000 || r.Height > 6000) continue;

            string safeTitle = sensitive ? "[Sensitive Field]" : PrivacyRedactor.RedactText(n.Name.Trim());
            if (safeTitle.Length > 100) safeTitle = safeTitle[..100];
            string? value = null;
            if (info.Role is "CheckBox" or "Switch" or "RadioButton")
                value = AtspiState.Has(n.States, AtspiState.Checked) || AtspiState.Has(n.States, AtspiState.Pressed) ? "on" : "off";

            bool? expanded = AtspiState.Has(n.States, AtspiState.Expandable)
                ? AtspiState.Has(n.States, AtspiState.Expanded)
                : null;
            bool? selected = AtspiState.Has(n.States, AtspiState.Selectable) ? AtspiState.Has(n.States, AtspiState.Selected) : null;
            bool? enabled = AtspiState.Has(n.States, AtspiState.Enabled) || AtspiState.Has(n.States, AtspiState.Sensitive) ? true : false;

            int id = nextId++;
            var snap = new AXNodeSnapshot(
                id,
                info.Role,
                safeTitle,
                value,
                (int)Math.Round(r.X),
                (int)Math.Round(r.Y),
                (int)Math.Round(r.Width),
                (int)Math.Round(r.Height),
                AtspiState.Has(n.States, AtspiState.Focused),
                enabled,
                selected,
                expanded);
            nodes.Add(snap);
            cache[id] = (n.Ref, snap);
            if (info.IsTextInput && !sensitive && info.Role is "Edit" or "ComboBox" or "Spinner")
                textReads.Add((nodes.Count - 1, n));
        }

        // Current text of input fields (short, redacted), like the Windows value pattern.
        if (textReads.Count > 0 && sw.ElapsedMilliseconds < SnapshotDeadlineMs + 300)
        {
            var values = await Task.WhenAll(textReads.Take(20).Select(async t =>
            {
                int count = await client.GetCharacterCountAsync(t.Node.Ref).ConfigureAwait(false);
                if (count <= 0) return (t.Index, (string?)null);
                string text = await client.GetTextAsync(t.Node.Ref, 0, Math.Min(count, 120)).ConfigureAwait(false);
                return (t.Index, (string?)text);
            })).ConfigureAwait(false);
            foreach (var (idx, text) in values)
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                string safe = PrivacyRedactor.RedactText(text.Trim());
                if (safe.Length > 80) safe = safe[..80];
                var updated = nodes[idx] with { Value = safe };
                nodes[idx] = updated;
                cache[updated.Id] = (cache[updated.Id].Item1, updated);
            }
        }

        bool secureInput = visited.Any(v => AtspiState.Has(v.States, AtspiState.Focused) && AtspiRoles.IsPasswordRole(v.RoleName));
        var snapshot = new AccessibilitySnapshot(app.Pid, app.AppName, app.ProcessName, title, windowFrame, nodes, secureRects, false, secureInput);
        return (snapshot, cache);
    }

    private static RectD OffsetIfWindowRelative(RectD r, RectD? windowFrame, bool screenCoords) =>
        screenCoords || windowFrame is not { } wf ? r : new RectD(r.X + wf.X, r.Y + wf.Y, r.Width, r.Height);

    private static bool ContainsSensitiveHint(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string low = name.Trim().ToLowerInvariant();
        foreach (string hint in SensitiveFieldHints)
        {
            if (hint == "pin")
            {
                if (SafetyGate.ContainsWholePhrase(hint, low)) return true;
            }
            else if (low.Contains(hint, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public AXNodeSnapshot? CachedNode(int id)
    {
        AtspiRef r;
        AXNodeSnapshot snap;
        lock (_lock)
        {
            if (!_cache.TryGetValue(id, out var entry)) return null;
            (r, snap) = entry;
        }
        var client = GetClient();
        if (client is null || _session.IsWayland) return snap;
        var fresh = Run(() => client.GetExtentsAsync(r, 0), TimeSpan.FromMilliseconds(600));
        if (fresh is { Width: >= 2, Height: >= 2 } f)
        {
            var refreshed = snap with { X = (int)Math.Round(f.X), Y = (int)Math.Round(f.Y), W = (int)Math.Round(f.Width), H = (int)Math.Round(f.Height) };
            lock (_lock)
            {
                if (_cache.TryGetValue(id, out var cur) && cur.Ref == r) _cache[id] = (r, refreshed);
            }
            return refreshed;
        }
        return snap;
    }

    // ---------------- focus, hit testing and selection ----------------

    private (AtspiRef? Ref, string Role, RectD? Rect, bool Password) FocusedElement()
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (_focusCache is { } fc && now - fc.At < 300) return (fc.Ref, fc.Role, fc.Rect, fc.Password);
        }
        var client = GetClient();
        if (client is null) return (null, string.Empty, null, false);
        var (app, title, _) = ResolveFront();
        var result = Run(async () =>
        {
            var frame = await FindFrontFrameAsync(client, app, title).ConfigureAwait(false);
            if (frame is not { } root) return ((AtspiRef?)null, string.Empty, (RectD?)null, false);
            var sw = Stopwatch.StartNew();
            var queue = new Queue<(AtspiRef, int)>();
            queue.Enqueue((root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited < 400 && sw.ElapsedMilliseconds < 350)
            {
                var (node, depth) = queue.Dequeue();
                visited++;
                ulong st = await client.GetStatesAsync(node).ConfigureAwait(false);
                if (depth > 0 && !AtspiState.Has(st, AtspiState.Showing)) continue;
                if (AtspiState.Has(st, AtspiState.Focused))
                {
                    string role = await client.GetRoleNameAsync(node).ConfigureAwait(false);
                    var rect = await client.GetExtentsAsync(node, _session.IsWayland ? 1u : 0u).ConfigureAwait(false);
                    string name = await client.GetNameAsync(node).ConfigureAwait(false);
                    bool pwd = AtspiRoles.IsPasswordRole(role) || (AtspiState.Has(st, AtspiState.Editable) && ContainsSensitiveHint(name));
                    return ((AtspiRef?)node, role, rect, pwd);
                }
                if (depth >= 30) continue;
                // Only the branch that holds focus matters, but AT-SPI has no "focused descendant" query, so walk breadth-first.
                foreach (var child in (await client.GetChildrenAsync(node).ConfigureAwait(false)).Take(MaxChildrenPerNode))
                    queue.Enqueue((child, depth + 1));
            }
            return ((AtspiRef?)null, string.Empty, (RectD?)null, false);
        }, TimeSpan.FromSeconds(1));
        lock (_lock) _focusCache = (now, result.Item1, result.Item2 ?? string.Empty, result.Item3, result.Item4);
        return (result.Item1, result.Item2 ?? string.Empty, result.Item3, result.Item4);
    }

    public bool IsSecureInputEnabled()
    {
        try { return FocusedElement().Password; }
        catch { return false; }
    }

    public bool IsFocusedElementTextInput()
    {
        var f = FocusedElement();
        if (f.Ref is null) return false;
        if (f.Password) return true;
        var info = AtspiRoles.Classify(f.Role, editable: true);
        return info.IsTextInput;
    }

    public RectD? GetFocusedElementBounds(IReadOnlySet<string>? excludedAppNames = null, bool privacyShieldEnabled = true)
    {
        var (app, title, _) = ResolveFront();
        if (app.Pid <= 0) return null;
        if (PrivacyAppPolicy.IsSystemSecurityOrSelf(app.ProcessName, app.Pid)) return null;
        var excluded = excludedAppNames ?? Excluded();
        if (privacyShieldEnabled && PrivacyAppPolicy.IsPrivacyBlocked(app.AppName, app.ProcessName, excluded)) return null;
        var f = FocusedElement();
        if (f.Rect is not { Width: >= 2, Height: >= 2 } r) return null;
        if (_session.IsWayland && _desktop is null) return null;
        return r;
    }

    public string? ReadSelectedTextIfSafe()
    {
        var f = FocusedElement();
        if (f.Ref is not { } node || f.Password) return null;
        var (app, title, _) = ResolveFront();
        if (IsBlocked(app, title)) return null;
        var client = GetClient();
        if (client is null) return null;
        var text = Run(async () =>
        {
            var sel = await client.GetSelectionAsync(node).ConfigureAwait(false);
            if (sel is not { } s || s.End <= s.Start) return null;
            return await client.GetTextAsync(node, s.Start, Math.Min(s.End, s.Start + 6000)).ConfigureAwait(false);
        }, TimeSpan.FromSeconds(1));
        if (string.IsNullOrWhiteSpace(text)) return null;
        string cleaned = PrivacyRedactor.RedactText(text.Trim());
        return cleaned.Length <= 4000 ? cleaned : cleaned[..4000];
    }

    public HitTestResult? HitTestElement(PointD globalPoint)
    {
        var client = GetClient();
        if (client is null || _session.IsWayland) return null;
        var (app, title, _) = ResolveFront();
        if (app.Pid <= 0) return null;
        return Run(async () =>
        {
            var frame = await FindFrontFrameAsync(client, app, title).ConfigureAwait(false);
            if (frame is not { } root) return null;
            AtspiRef current = root;
            // Descend: GetAccessibleAtPoint answers one level at a time in most toolkits.
            for (int i = 0; i < 24; i++)
            {
                var hit = await client.GetAccessibleAtPointAsync(current, (int)Math.Round(globalPoint.X), (int)Math.Round(globalPoint.Y), 0).ConfigureAwait(false);
                if (hit is not { } h || h == current) break;
                current = h;
            }
            if (current == root) return null;
            string role = await client.GetRoleNameAsync(current).ConfigureAwait(false);
            string name = await client.GetNameAsync(current).ConfigureAwait(false);
            var rect = await client.GetExtentsAsync(current, 0).ConfigureAwait(false);
            bool pwd = AtspiRoles.IsPasswordRole(role);
            var info = AtspiRoles.Classify(role, false);
            return new HitTestResult(app.Pid, app.AppName, app.ProcessName, info.Role.Length > 0 ? info.Role : role, pwd ? "[Sensitive Field]" : PrivacyRedactor.RedactText(name), rect, pwd);
        }, TimeSpan.FromSeconds(1.5));
    }

    // ---------------- actions ----------------

    public ToolExecResult Press(int id, bool backgroundOnly = false)
    {
        AtspiRef r;
        AXNodeSnapshot snap;
        lock (_lock)
        {
            if (!_cache.TryGetValue(id, out var entry)) return new ToolExecResult(false, $"Element {id} is no longer available; re-read the screen.");
            (r, snap) = entry;
        }
        var client = GetClient();
        if (client is null) return new ToolExecResult(false, "Accessibility bus unavailable");
        var (app, title, _) = ResolveFront();
        if (IsBlocked(app, title)) return new ToolExecResult(false, "Blocked by Privacy Shield");

        bool ok = Run(async () =>
        {
            int n = await client.GetActionCountAsync(r).ConfigureAwait(false);
            if (n > 0)
            {
                var names = new List<string>();
                for (int i = 0; i < Math.Min(n, 8); i++) names.Add(await client.GetActionNameAsync(r, i).ConfigureAwait(false));
                int idx = AtspiRoles.PickPressAction(names);
                if (idx >= 0 && await client.DoActionAsync(r, idx).ConfigureAwait(false)) return true;
            }
            if (snap.Role is "Edit" or "ComboBox" or "Document")
                return await client.GrabFocusAsync(r).ConfigureAwait(false);
            return false;
        }, TimeSpan.FromSeconds(3));
        return ok
            ? new ToolExecResult(true, $"Pressed {snap.Role} \"{snap.Title}\"")
            : new ToolExecResult(false, $"{snap.Role} \"{snap.Title}\" has no press action");
    }

    public ToolExecResult SetValue(int id, string value, bool backgroundOnly = false)
    {
        AtspiRef r;
        AXNodeSnapshot snap;
        lock (_lock)
        {
            if (!_cache.TryGetValue(id, out var entry)) return new ToolExecResult(false, $"Element {id} is no longer available; re-read the screen.");
            (r, snap) = entry;
        }
        if (snap.Title == "[Sensitive Field]") return new ToolExecResult(false, "Blocked: sensitive field");
        var client = GetClient();
        if (client is null) return new ToolExecResult(false, "Accessibility bus unavailable");
        var (app, title, _) = ResolveFront();
        if (IsBlocked(app, title)) return new ToolExecResult(false, "Blocked by Privacy Shield");

        bool ok = Run(async () =>
        {
            var ifaces = await client.GetInterfacesAsync(r).ConfigureAwait(false);
            if (ifaces.Contains("org.a11y.atspi.EditableText") && await client.SetTextContentsAsync(r, value ?? string.Empty).ConfigureAwait(false))
                return true;
            if (ifaces.Contains("org.a11y.atspi.Value") && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d))
                return await client.SetCurrentValueAsync(r, d).ConfigureAwait(false);
            return false;
        }, TimeSpan.FromSeconds(3));
        return ok
            ? new ToolExecResult(true, $"Set {snap.Role} \"{snap.Title}\"")
            : new ToolExecResult(false, $"{snap.Role} \"{snap.Title}\" does not accept a value");
    }

    public bool BackgroundPress(PointD globalPoint)
    {
        var client = GetClient();
        if (client is null || _session.IsWayland) return false;
        var (app, title, _) = ResolveFront();
        if (app.Pid <= 0 || IsBlocked(app, title)) return false;
        return Run(async () =>
        {
            var frame = await FindFrontFrameAsync(client, app, title).ConfigureAwait(false);
            if (frame is not { } root) return false;
            AtspiRef current = root;
            for (int i = 0; i < 24; i++)
            {
                var hit = await client.GetAccessibleAtPointAsync(current, (int)Math.Round(globalPoint.X), (int)Math.Round(globalPoint.Y), 0).ConfigureAwait(false);
                if (hit is not { } h || h == current) break;
                current = h;
            }
            if (current == root) return false;
            string role = await client.GetRoleNameAsync(current).ConfigureAwait(false);
            if (AtspiRoles.IsPasswordRole(role)) return false;
            int n = await client.GetActionCountAsync(current).ConfigureAwait(false);
            if (n <= 0) return false;
            var names = new List<string>();
            for (int i = 0; i < Math.Min(n, 8); i++) names.Add(await client.GetActionNameAsync(current, i).ConfigureAwait(false));
            int idx = AtspiRoles.PickPressAction(names);
            return idx >= 0 && await client.DoActionAsync(current, idx).ConfigureAwait(false);
        }, TimeSpan.FromSeconds(2));
    }

    public AXNodeSnapshot? FindBestMatch(string query, AccessibilitySnapshot? snapshot = null)
    {
        string q = (query ?? string.Empty).Trim();
        if (q.Length == 0) return null;
        var snap = snapshot ?? CaptureFrontmostSnapshot(maxElements: 100, maxDepth: 12);
        if (snap.IsPrivacyBlocked || snap.Nodes.Count == 0) return null;
        return snap.Nodes.FirstOrDefault(n => n.Title.Equals(q, StringComparison.OrdinalIgnoreCase))
               ?? snap.Nodes.FirstOrDefault(n => n.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase))
               ?? snap.Nodes.FirstOrDefault(n => n.Title.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    public AXNodeSnapshot? FindBestTextField(string query, AccessibilitySnapshot? snapshot = null)
    {
        string q = (query ?? string.Empty).Trim();
        var snap = snapshot ?? CaptureFrontmostSnapshot(maxElements: 90, maxDepth: 12);
        if (snap.IsPrivacyBlocked) return null;
        var inputs = snap.Nodes.Where(n => n.Role is "Edit" or "Document" or "ComboBox" or "Spinner").ToList();
        if (inputs.Count == 0) return null;
        if (q.Length == 0) return inputs.FirstOrDefault(n => n.IsFocused) ?? inputs[0];
        return inputs.FirstOrDefault(n => n.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
               ?? inputs.FirstOrDefault(n => (n.Value ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase))
               ?? inputs.FirstOrDefault(n => n.IsFocused)
               ?? inputs[0];
    }

    // ---------------- menus ----------------

    public string? CachedMenuSummary(int pid)
    {
        var (app, title, _) = ResolveFront();
        if (pid > 0 && app.Pid != pid) return null;
        if (IsBlocked(app, title)) return null;
        var items = Run(() => ListMenuBarAsync(app, title), TimeSpan.FromSeconds(2));
        if (items is null || items.Count == 0) return null;
        return string.Join(", ", items.Take(24).Select(i => i.Name));
    }

    private async Task<List<(string Name, AtspiRef Ref)>> ListMenuBarAsync(RunningAppInfo app, string title)
    {
        var result = new List<(string, AtspiRef)>();
        var client = GetClient();
        if (client is null) return result;
        var frame = await FindFrontFrameAsync(client, app, title).ConfigureAwait(false);
        if (frame is not { } root) return result;
        var queue = new Queue<(AtspiRef, int)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        while (queue.Count > 0 && visited < 200)
        {
            var (node, depth) = queue.Dequeue();
            visited++;
            string role = await client.GetRoleNameAsync(node).ConfigureAwait(false);
            if (role == "menu bar")
            {
                foreach (var item in await client.GetChildrenAsync(node).ConfigureAwait(false))
                {
                    string name = await client.GetNameAsync(item).ConfigureAwait(false);
                    if (name.Length > 0) result.Add((name.Replace("_", string.Empty, StringComparison.Ordinal), item));
                }
                return result;
            }
            if (depth < 4)
                foreach (var c in (await client.GetChildrenAsync(node).ConfigureAwait(false)).Take(30))
                    queue.Enqueue((c, depth + 1));
        }
        return result;
    }

    public ToolExecResult InvokeMenuItem(string query, int pid)
    {
        string q = (query ?? string.Empty).Trim();
        if (q.Length == 0) return new ToolExecResult(false, "Empty menu query");
        var (app, title, _) = ResolveFront();
        if (pid > 0 && app.Pid != pid) return new ToolExecResult(false, "That app is no longer in front");
        if (IsBlocked(app, title)) return new ToolExecResult(false, "Blocked by Privacy Shield");
        var client = GetClient();
        if (client is null) return new ToolExecResult(false, "Accessibility bus unavailable");

        var parts = q.Split(['>', '/', '\u203a'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool ok = Run(async () =>
        {
            var top = await ListMenuBarAsync(app, title).ConfigureAwait(false);
            if (top.Count == 0) return false;
            AtspiRef? current = null;
            IEnumerable<(string Name, AtspiRef Ref)> level = top;
            for (int i = 0; i < parts.Length; i++)
            {
                var match = level.FirstOrDefault(m => string.Equals(m.Name, parts[i], StringComparison.OrdinalIgnoreCase));
                if (match.Ref.Bus is null)
                    match = level.FirstOrDefault(m => m.Name.StartsWith(parts[i], StringComparison.OrdinalIgnoreCase));
                if (match.Ref.Bus is null) return false;
                current = match.Ref;
                int n = await client.GetActionCountAsync(match.Ref).ConfigureAwait(false);
                if (n > 0) await client.DoActionAsync(match.Ref, 0).ConfigureAwait(false);
                if (i == parts.Length - 1) return n > 0;
                await Task.Delay(120).ConfigureAwait(false);
                var kids = new List<(string, AtspiRef)>();
                foreach (var child in await client.GetChildrenAsync(match.Ref).ConfigureAwait(false))
                {
                    string name = (await client.GetNameAsync(child).ConfigureAwait(false)).Replace("_", string.Empty, StringComparison.Ordinal);
                    if (name.Length > 0) kids.Add((name, child));
                }
                level = kids;
            }
            return current is not null;
        }, TimeSpan.FromSeconds(4));
        return ok ? new ToolExecResult(true, $"Chose menu item {q}") : new ToolExecResult(false, $"Menu item not found: {q}");
    }

    // ---------------- windows ----------------

    public ToolExecResult ArrangeFrontmostWindow(WindowTileLayout layout)
    {
        if (_desktop is null) return new ToolExecResult(false, "Window tiling needs an X11 session; on Wayland use Super + Left or Right");
        var (app, title, _) = ResolveFront();
        if (app.MainWindowHandle == IntPtr.Zero) return new ToolExecResult(false, "No active window");
        if (IsBlocked(app, title)) return new ToolExecResult(false, "Refused to resize protected or Benson window");
        nuint win = (nuint)(long)app.MainWindowHandle;
        var work = WorkAreaFor(win);
        if (work is not { Width: > 0, Height: > 0 } wa) return new ToolExecResult(false, "Unable to determine the desktop work area");

        if (layout == WindowTileLayout.Maximize)
        {
            _desktop.SetMaximized(win, true);
            return new ToolExecResult(true, "Maximized window");
        }
        double half = Math.Floor(wa.Width / 2);
        var target = layout == WindowTileLayout.LeftHalf
            ? new RectD(wa.X, wa.Y, half, wa.Height)
            : new RectD(wa.X + half, wa.Y, wa.Width - half, wa.Height);
        _desktop.MoveResize(win, target);
        return new ToolExecResult(true, layout == WindowTileLayout.LeftHalf ? "Tiled window to the left half" : "Tiled window to the right half");
    }

    private RectD? WorkAreaFor(nuint window)
    {
        if (_desktop is null) return null;
        var monitors = _desktop.Connection.Monitors();
        var frame = _desktop.Connection.GetWindowFrameRect(window);
        RectD monitor = monitors[0].Bounds;
        if (frame is { } f)
        {
            var center = f.Center;
            foreach (var (b, _) in monitors)
                if (b.Contains(center)) { monitor = b; break; }
        }
        var work = _desktop.WorkArea();
        // _NET_WORKAREA spans all monitors; intersect it with the window's monitor.
        if (work is { } w)
        {
            var inter = w.Intersect(monitor);
            if (!inter.IsEmpty) return inter;
        }
        return monitor;
    }

    public bool FillFrontmostWindowIfCompact(int pid)
    {
        if (_desktop is null) return false;
        var (app, title, _) = ResolveFront();
        if (app.Pid <= 0 || (pid > 0 && app.Pid != pid) || app.MainWindowHandle == IntPtr.Zero) return false;
        if (IsBlocked(app, title)) return false;
        nuint win = (nuint)(long)app.MainWindowHandle;
        if (_desktop.IsMaximized(win)) return false;
        var frame = _desktop.Connection.GetWindowFrameRect(win);
        var work = WorkAreaFor(win);
        if (frame is not { } f || work is not { } wa) return false;
        if (f.Width >= wa.Width * 0.72 && f.Height >= wa.Height * 0.72) return false;
        _desktop.SetMaximized(win, true);
        return true;
    }

    public void ActivateWindow(IntPtr hwnd, string? processName = null)
    {
        if (_desktop is null) return;
        try
        {
            if (hwnd != IntPtr.Zero)
            {
                _desktop.Activate((nuint)(long)hwnd);
                return;
            }
            if (string.IsNullOrWhiteSpace(processName)) return;
            string want = PrivacyAppPolicy.NormalizeProcessName(processName);
            foreach (var w in _desktop.VisibleWindowsTopDown())
            {
                string proc = PrivacyAppPolicy.NormalizeProcessName(AppIdentity.ProcessName(w.Pid));
                if (proc == want || proc.StartsWith(want, StringComparison.Ordinal) ||
                    w.WmInstance.Equals(want, StringComparison.OrdinalIgnoreCase) || w.WmClass.Equals(want, StringComparison.OrdinalIgnoreCase))
                {
                    _desktop.Activate(w.Id);
                    return;
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>Every visible window as (title, app, frame), for the Privacy Shield and the window text reader.</summary>
    public List<(string Title, RunningAppInfo App, RectD Frame)> VisibleWindows()
    {
        // The live frame buffer asks for this on every frame; the window list rarely changes faster than this.
        lock (_lock)
        {
            if (_windowsCache is { } wc && Environment.TickCount64 - wc.At < 300) return wc.Windows;
        }
        var list = new List<(string, RunningAppInfo, RectD)>();
        if (_desktop is null) return list;
        try
        {
            var entries = SafeEntries();
            foreach (var w in _desktop.VisibleWindowsTopDown())
            {
                string proc = AppIdentity.ProcessName(w.Pid);
                string name = AppIdentity.FriendlyName(w.WmInstance, w.WmClass, proc, entries);
                list.Add((w.Title, new RunningAppInfo(w.Pid, name, proc.Length > 0 ? proc : w.WmInstance, (IntPtr)(long)w.Id), w.Frame!.Value));
            }
        }
        catch
        {
        }
        lock (_lock) _windowsCache = (Environment.TickCount64, list);
        return list;
    }

    /// <summary>Text of the frontmost window's document or focused text area, for read_text.</summary>
    public async Task<string?> ReadFrontmostDocumentTextAsync(int maxChars, CancellationToken ct)
    {
        var client = GetClient();
        if (client is null) return null;
        var (app, title, _) = ResolveFront();
        if (app.Pid <= 0 || IsBlocked(app, title)) return null;
        var frame = await FindFrontFrameAsync(client, app, title).ConfigureAwait(false);
        if (frame is not { } root) return null;

        var sw = Stopwatch.StartNew();
        var queue = new Queue<(AtspiRef, int)>();
        queue.Enqueue((root, 0));
        var parts = new List<string>();
        int total = 0;
        int visited = 0;
        while (queue.Count > 0 && visited < 1500 && sw.ElapsedMilliseconds < 2500 && total < maxChars)
        {
            ct.ThrowIfCancellationRequested();
            var (node, depth) = queue.Dequeue();
            visited++;
            var roleT = client.GetRoleNameAsync(node);
            var stateT = client.GetStatesAsync(node);
            await Task.WhenAll(roleT, stateT).ConfigureAwait(false);
            string role = roleT.Result;
            ulong st = stateT.Result;
            if (depth > 0 && !AtspiState.Has(st, AtspiState.Showing)) continue;
            if (AtspiRoles.IsPasswordRole(role)) continue;
            if (role is "text" or "paragraph" or "heading" or "label" or "static" or "link" or "list item" or "table cell" or "terminal" or "entry")
            {
                int count = await client.GetCharacterCountAsync(node).ConfigureAwait(false);
                string text = count > 0
                    ? await client.GetTextAsync(node, 0, Math.Min(count, maxChars - total)).ConfigureAwait(false)
                    : await client.GetNameAsync(node).ConfigureAwait(false);
                // Remove the object-replacement characters that stand for embedded children.
                text = text.Replace("\uFFFC", string.Empty, StringComparison.Ordinal).Trim();
                if (text.Length > 0 && !ContainsSensitiveHint(role == "entry" ? text : null))
                {
                    parts.Add(text);
                    total += text.Length + 1;
                }
                if (role is "terminal" or "entry") continue;
            }
            if (depth < 40)
                foreach (var c in (await client.GetChildrenAsync(node).ConfigureAwait(false)).Take(200))
                    queue.Enqueue((c, depth + 1));
        }
        if (parts.Count == 0) return null;
        string joined = string.Join("\n", parts);
        return joined.Length > maxChars ? joined[..maxChars] : joined;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _atspi?.Dispose(); } catch { }
    }
}
