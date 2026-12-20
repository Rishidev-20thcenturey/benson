using Benson.Core.Models;
using Benson.Linux.Platform.DBus;
using Tmds.DBus.Protocol;

namespace Benson.Linux.Platform.AtSpi;

/// <summary>An accessible object on the AT-SPI bus: the owning connection and its object path.</summary>
internal readonly record struct AtspiRef(string Bus, string Path)
{
    public const string NullPath = "/org/a11y/atspi/null";
    public bool IsNull => string.IsNullOrEmpty(Bus) || string.IsNullOrEmpty(Path) || Path == NullPath;
    public static readonly AtspiRef Desktop = new("org.a11y.atspi.Registry", "/org/a11y/atspi/accessible/root");
}

/// <summary>AT-SPI state bits (AtspiStateType).</summary>
internal static class AtspiState
{
    public const int Active = 1;
    public const int Checked = 4;
    public const int Collapsed = 5;
    public const int Defunct = 6;
    public const int Editable = 7;
    public const int Enabled = 8;
    public const int Expandable = 9;
    public const int Expanded = 10;
    public const int Focusable = 11;
    public const int Focused = 12;
    public const int Iconified = 15;
    public const int Modal = 16;
    public const int MultiLine = 17;
    public const int Pressed = 20;
    public const int Selectable = 22;
    public const int Selected = 23;
    public const int Sensitive = 24;
    public const int Showing = 25;
    public const int SingleLine = 26;
    public const int Visible = 30;
    public const int ManagesDescendants = 31;
    public const int Checkable = 41;
    public const int ReadOnly = 43;

    public static bool Has(ulong states, int bit) => bit is >= 0 and < 64 && (states & (1UL << bit)) != 0;

    public static ulong FromWords(uint[] words)
    {
        ulong v = 0;
        if (words.Length > 0) v |= words[0];
        if (words.Length > 1) v |= (ulong)words[1] << 32;
        return v;
    }
}

/// <summary>
/// Client for the AT-SPI accessibility bus (the Linux equivalent of UI Automation). It finds the bus
/// through org.a11y.Bus on the session bus and speaks the org.a11y.atspi interfaces directly.
/// </summary>
internal sealed class AtspiClient : IDisposable
{
    private const string AccessibleIface = "org.a11y.atspi.Accessible";
    private const string ComponentIface = "org.a11y.atspi.Component";
    private const string ActionIface = "org.a11y.atspi.Action";
    private const string TextIface = "org.a11y.atspi.Text";
    private const string EditableTextIface = "org.a11y.atspi.EditableText";
    private const string ValueIface = "org.a11y.atspi.Value";

    public static readonly TimeSpan CallTimeout = TimeSpan.FromMilliseconds(900);

    private readonly DBusConnection _bus;
    private readonly Dictionary<string, int> _pidCache = new(StringComparer.Ordinal);
    private bool _disposed;

    private AtspiClient(DBusConnection bus)
    {
        _bus = bus;
    }

    public bool IsConnected => !_disposed;

    /// <summary>
    /// Connects to the accessibility bus. When <paramref name="enableToolkits"/> is set, also sets
    /// org.a11y.Status.IsEnabled, which tells Chromium, Electron and Firefox to publish their trees
    /// (the same switch a screen reader flips).
    /// </summary>
    public static async Task<AtspiClient?> ConnectAsync(bool enableToolkits)
    {
        using var session = await DBusConnection.ConnectSessionAsync().ConfigureAwait(false);
        if (session is null) return null;
        string? address;
        try
        {
            address = await session.CallAsync(
                "org.a11y.Bus",
                "/org/a11y/bus",
                "org.a11y.Bus",
                "GetAddress",
                null,
                null,
                static (Message m, object? _) => m.GetBodyReader().ReadString(),
                TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
        if (string.IsNullOrEmpty(address)) return null;

        if (enableToolkits)
        {
            try
            {
                await session.SetBoolPropertyAsync("org.a11y.Bus", "/org/a11y/bus", "org.a11y.Status", "IsEnabled", true).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var a11y = await DBusConnection.ConnectAsync(address).ConfigureAwait(false);
        return a11y is null ? null : new AtspiClient(a11y);
    }

    public async Task<int> GetProcessIdAsync(string busName)
    {
        lock (_pidCache)
        {
            if (_pidCache.TryGetValue(busName, out int cached)) return cached;
        }
        int pid = await _bus.GetConnectionPidAsync(busName, CallTimeout).ConfigureAwait(false);
        if (pid > 0)
        {
            lock (_pidCache)
            {
                if (_pidCache.Count > 512) _pidCache.Clear();
                _pidCache[busName] = pid;
            }
        }
        return pid;
    }

    public async Task<List<AtspiRef>> GetChildrenAsync(AtspiRef obj)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, AccessibleIface, "GetChildren", null, null, ReadRefArray, CallTimeout).ConfigureAwait(false);
        }
        catch
        {
            return [];
        }
    }

    public async Task<string> GetRoleNameAsync(AtspiRef obj)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, AccessibleIface, "GetRoleName", null, null,
                static (Message m, object? _) => m.GetBodyReader().ReadString(), CallTimeout).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task<ulong> GetStatesAsync(AtspiRef obj)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, AccessibleIface, "GetState", null, null,
                static (Message m, object? _) => AtspiState.FromWords(m.GetBodyReader().ReadArrayOfUInt32()), CallTimeout).ConfigureAwait(false);
        }
        catch
        {
            return 0;
        }
    }

    public async Task<string[]> GetInterfacesAsync(AtspiRef obj)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, AccessibleIface, "GetInterfaces", null, null,
                static (Message m, object? _) => m.GetBodyReader().ReadArrayOfString(), CallTimeout).ConfigureAwait(false);
        }
        catch
        {
            return [];
        }
    }

    public async Task<string> GetNameAsync(AtspiRef obj) => await GetStringPropertyAsync(obj, AccessibleIface, "Name").ConfigureAwait(false);

    public async Task<string> GetDescriptionAsync(AtspiRef obj) => await GetStringPropertyAsync(obj, AccessibleIface, "Description").ConfigureAwait(false);

    public async Task<int> GetChildCountAsync(AtspiRef obj)
    {
        try
        {
            var v = await _bus.GetPropertyAsync(obj.Bus, obj.Path, AccessibleIface, "ChildCount", CallTimeout).ConfigureAwait(false);
            return v.Type == VariantValueType.Int32 ? v.GetInt32() : 0;
        }
        catch
        {
            return 0;
        }
    }

    private async Task<string> GetStringPropertyAsync(AtspiRef obj, string iface, string prop)
    {
        try
        {
            var v = await _bus.GetPropertyAsync(obj.Bus, obj.Path, iface, prop, CallTimeout).ConfigureAwait(false);
            return v.Type == VariantValueType.String ? v.GetString() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>Screen (0) or window (1) relative extents.</summary>
    public async Task<RectD?> GetExtentsAsync(AtspiRef obj, uint coordType = 0)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, ComponentIface, "GetExtents", "u",
                (ref MessageWriter w) => w.WriteUInt32(coordType),
                static (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    r.AlignStruct();
                    int x = r.ReadInt32(), y = r.ReadInt32(), w = r.ReadInt32(), h = r.ReadInt32();
                    return (RectD?)new RectD(x, y, w, h);
                }, CallTimeout).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public async Task<AtspiRef?> GetAccessibleAtPointAsync(AtspiRef obj, int x, int y, uint coordType = 0)
    {
        try
        {
            var r = await _bus.CallAsync(obj.Bus, obj.Path, ComponentIface, "GetAccessibleAtPoint", "iiu",
                (ref MessageWriter w) =>
                {
                    w.WriteInt32(x);
                    w.WriteInt32(y);
                    w.WriteUInt32(coordType);
                },
                static (Message m, object? _) =>
                {
                    var rd = m.GetBodyReader();
                    rd.AlignStruct();
                    return new AtspiRef(rd.ReadString(), rd.ReadObjectPathAsString());
                }, CallTimeout).ConfigureAwait(false);
            return r.IsNull ? null : r;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> GrabFocusAsync(AtspiRef obj)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, ComponentIface, "GrabFocus", null, null,
                static (Message m, object? _) => m.GetBodyReader().ReadBool(), CallTimeout).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    public async Task<int> GetActionCountAsync(AtspiRef obj)
    {
        try
        {
            var v = await _bus.GetPropertyAsync(obj.Bus, obj.Path, ActionIface, "NActions", CallTimeout).ConfigureAwait(false);
            return v.Type == VariantValueType.Int32 ? v.GetInt32() : 0;
        }
        catch
        {
            return 0;
        }
    }

    public async Task<string> GetActionNameAsync(AtspiRef obj, int index)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, ActionIface, "GetName", "i",
                (ref MessageWriter w) => w.WriteInt32(index),
                static (Message m, object? _) => m.GetBodyReader().ReadString(), CallTimeout).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task<bool> DoActionAsync(AtspiRef obj, int index)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, ActionIface, "DoAction", "i",
                (ref MessageWriter w) => w.WriteInt32(index),
                static (Message m, object? _) => m.GetBodyReader().ReadBool(), TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> SetTextContentsAsync(AtspiRef obj, string text)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, EditableTextIface, "SetTextContents", "s",
                (ref MessageWriter w) => w.WriteString(text),
                static (Message m, object? _) => m.GetBodyReader().ReadBool(), TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    public async Task<int> GetCharacterCountAsync(AtspiRef obj)
    {
        try
        {
            var v = await _bus.GetPropertyAsync(obj.Bus, obj.Path, TextIface, "CharacterCount", CallTimeout).ConfigureAwait(false);
            return v.Type == VariantValueType.Int32 ? v.GetInt32() : 0;
        }
        catch
        {
            return 0;
        }
    }

    public async Task<string> GetTextAsync(AtspiRef obj, int start, int end)
    {
        try
        {
            return await _bus.CallAsync(obj.Bus, obj.Path, TextIface, "GetText", "ii",
                (ref MessageWriter w) =>
                {
                    w.WriteInt32(start);
                    w.WriteInt32(end);
                },
                static (Message m, object? _) => m.GetBodyReader().ReadString(), TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task<(int Start, int End)?> GetSelectionAsync(AtspiRef obj, int index = 0)
    {
        try
        {
            int n = await _bus.CallAsync(obj.Bus, obj.Path, TextIface, "GetNSelections", null, null,
                static (Message m, object? _) => m.GetBodyReader().ReadInt32(), CallTimeout).ConfigureAwait(false);
            if (n <= index) return null;
            return await _bus.CallAsync(obj.Bus, obj.Path, TextIface, "GetSelection", "i",
                (ref MessageWriter w) => w.WriteInt32(index),
                static (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    int s = r.ReadInt32();
                    int e = r.ReadInt32();
                    return ((int, int)?)(s, e);
                }, CallTimeout).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public async Task<double?> GetCurrentValueAsync(AtspiRef obj)
    {
        try
        {
            var v = await _bus.GetPropertyAsync(obj.Bus, obj.Path, ValueIface, "CurrentValue", CallTimeout).ConfigureAwait(false);
            return v.Type == VariantValueType.Double ? v.GetDouble() : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> SetCurrentValueAsync(AtspiRef obj, double value)
    {
        try
        {
            await _bus.CallVoidAsync(obj.Bus, obj.Path, "org.freedesktop.DBus.Properties", "Set", "ssv",
                (ref MessageWriter w) =>
                {
                    w.WriteString(ValueIface);
                    w.WriteString("CurrentValue");
                    w.WriteVariantDouble(value);
                }, CallTimeout).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<AtspiRef?> GetApplicationAsync(AtspiRef obj)
    {
        try
        {
            var r = await _bus.CallAsync(obj.Bus, obj.Path, AccessibleIface, "GetApplication", null, null,
                static (Message m, object? _) =>
                {
                    var rd = m.GetBodyReader();
                    rd.AlignStruct();
                    return new AtspiRef(rd.ReadString(), rd.ReadObjectPathAsString());
                }, CallTimeout).ConfigureAwait(false);
            return r.IsNull ? null : r;
        }
        catch
        {
            return null;
        }
    }

    private static List<AtspiRef> ReadRefArray(Message m, object? _)
    {
        var r = m.GetBodyReader();
        var list = new List<AtspiRef>();
        ArrayEnd end = r.ReadArrayStart(DBusType.Struct);
        while (r.HasNext(end))
        {
            r.AlignStruct();
            string bus = r.ReadString();
            string path = r.ReadObjectPathAsString();
            var item = new AtspiRef(bus, path);
            if (!item.IsNull) list.Add(item);
        }
        return list;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bus.Dispose();
    }
}
