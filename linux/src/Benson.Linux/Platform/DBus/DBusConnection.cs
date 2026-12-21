using Tmds.DBus.Protocol;

namespace Benson.Linux.Platform.DBus;

/// <summary>Writes the body of a method call.</summary>
internal delegate void BodyWriter(ref MessageWriter writer);

/// <summary>
/// Thin wrapper over a Tmds.DBus.Protocol connection: method calls with timeouts, property access and
/// signal subscriptions. Used for the session bus (portals, Secret Service, logind) and the AT-SPI bus.
/// </summary>
internal sealed class DBusConnection : IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    private readonly Connection _connection;
    private bool _disposed;

    private DBusConnection(Connection connection)
    {
        _connection = connection;
    }

    public Connection Raw => _connection;
    public string? UniqueName => _connection.UniqueName;

    public static async Task<DBusConnection?> ConnectSessionAsync(TimeSpan? timeout = null)
    {
        string? address = Address.Session;
        if (string.IsNullOrEmpty(address)) return null;
        return await ConnectAsync(address, timeout).ConfigureAwait(false);
    }

    public static async Task<DBusConnection?> ConnectSystemAsync(TimeSpan? timeout = null)
    {
        string? address = Address.System;
        if (string.IsNullOrEmpty(address)) return null;
        return await ConnectAsync(address, timeout).ConfigureAwait(false);
    }

    public static async Task<DBusConnection?> ConnectAsync(string address, TimeSpan? timeout = null)
    {
        var conn = new Connection(address);
        try
        {
            await conn.ConnectAsync().AsTask().WaitAsync(timeout ?? TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            return new DBusConnection(conn);
        }
        catch
        {
            conn.Dispose();
            return null;
        }
    }

    public Task<T> CallAsync<T>(
        string destination,
        string path,
        string @interface,
        string member,
        string? signature,
        BodyWriter? body,
        MessageValueReader<T> reader,
        TimeSpan? timeout = null)
    {
        MessageBuffer message = BuildCall(destination, path, @interface, member, signature, body);
        return _connection.CallMethodAsync(message, reader).WaitAsync(timeout ?? DefaultTimeout);
    }

    public Task CallVoidAsync(
        string destination,
        string path,
        string @interface,
        string member,
        string? signature,
        BodyWriter? body,
        TimeSpan? timeout = null)
    {
        MessageBuffer message = BuildCall(destination, path, @interface, member, signature, body);
        return _connection.CallMethodAsync(message).WaitAsync(timeout ?? DefaultTimeout);
    }

    private MessageBuffer BuildCall(string destination, string path, string @interface, string member, string? signature, BodyWriter? body)
    {
        // One writer variable throughout: CreateMessage hands its buffer to the message, and Dispose must see that.
        MessageWriter writer = _connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination, path, @interface, member, signature, MessageFlags.None);
            body?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    public Task<VariantValue> GetPropertyAsync(string destination, string path, string @interface, string property, TimeSpan? timeout = null) =>
        CallAsync(
            destination,
            path,
            "org.freedesktop.DBus.Properties",
            "Get",
            "ss",
            (ref MessageWriter w) =>
            {
                w.WriteString(@interface);
                w.WriteString(property);
            },
            static (Message m, object? _) => m.GetBodyReader().ReadVariantValue(),
            timeout);

    public Task<Dictionary<string, VariantValue>> GetAllPropertiesAsync(string destination, string path, string @interface, TimeSpan? timeout = null) =>
        CallAsync(
            destination,
            path,
            "org.freedesktop.DBus.Properties",
            "GetAll",
            "s",
            (ref MessageWriter w) => w.WriteString(@interface),
            static (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue(),
            timeout);

    public Task SetBoolPropertyAsync(string destination, string path, string @interface, string property, bool value, TimeSpan? timeout = null) =>
        CallVoidAsync(
            destination,
            path,
            "org.freedesktop.DBus.Properties",
            "Set",
            "ssv",
            (ref MessageWriter w) =>
            {
                w.WriteString(@interface);
                w.WriteString(property);
                w.WriteVariantBool(value);
            },
            timeout);

    /// <summary>Process ID of a bus connection (works on any bus run by dbus-daemon or dbus-broker).</summary>
    public async Task<int> GetConnectionPidAsync(string busName, TimeSpan? timeout = null)
    {
        try
        {
            uint pid = await CallAsync(
                "org.freedesktop.DBus",
                "/org/freedesktop/DBus",
                "org.freedesktop.DBus",
                "GetConnectionUnixProcessID",
                "s",
                (ref MessageWriter w) => w.WriteString(busName),
                static (Message m, object? _) => m.GetBodyReader().ReadUInt32(),
                timeout).ConfigureAwait(false);
            return (int)pid;
        }
        catch
        {
            return 0;
        }
    }

    public async Task<bool> NameHasOwnerAsync(string name, TimeSpan? timeout = null)
    {
        try
        {
            return await CallAsync(
                "org.freedesktop.DBus",
                "/org/freedesktop/DBus",
                "org.freedesktop.DBus",
                "NameHasOwner",
                "s",
                (ref MessageWriter w) => w.WriteString(name),
                static (Message m, object? _) => m.GetBodyReader().ReadBool(),
                timeout).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Subscribes to a signal. The handler receives the raw message on a thread-pool thread.</summary>
    public async Task<IDisposable> WatchSignalAsync<T>(MatchRule rule, MessageValueReader<T> reader, Action<T> handler)
    {
        return await _connection.AddMatchAsync(
            rule,
            reader,
            (Exception? ex, T value, object? _, object? _) =>
            {
                if (ex is null)
                {
                    try { handler(value); } catch { }
                }
            },
            (object?)null,
            (object?)null,
            false,
            ObserverFlags.None).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _connection.Dispose(); } catch { }
    }
}
