using Benson.Linux.Platform.DBus;
using Tmds.DBus.Protocol;

namespace Benson.Linux.Platform.Portal;

/// <summary>A portal option value: string, bool, uint32 or an object path.</summary>
internal readonly record struct PortalOption(string Key, object Value);

/// <summary>
/// The xdg-desktop-portal request pattern: every call returns a Request object and the answer arrives as
/// its Response signal (0 = success, 1 = cancelled by the user, 2 = other error). Benson subscribes to
/// the Response path before calling, as the portal documentation requires.
/// </summary>
internal static class PortalRequests
{
    public const string Destination = "org.freedesktop.portal.Desktop";
    public const string ObjectPath = "/org/freedesktop/portal/desktop";

    private static int s_counter;

    public static string NewToken(string prefix) =>
        $"{prefix}{Environment.ProcessId}_{Interlocked.Increment(ref s_counter)}";

    /// <summary>Request object path for a handle token: the caller's unique name without ':' and with '.' as '_'.</summary>
    public static string RequestPath(string uniqueName, string token)
    {
        string sender = uniqueName.TrimStart(':').Replace('.', '_');
        return $"/org/freedesktop/portal/desktop/request/{sender}/{token}";
    }

    public static void WriteOptions(ref MessageWriter w, IReadOnlyList<PortalOption> options)
    {
        var start = w.WriteDictionaryStart();
        foreach (var o in options)
        {
            w.WriteDictionaryEntryStart();
            w.WriteString(o.Key);
            switch (o.Value)
            {
                case string s: w.WriteVariantString(s); break;
                case bool b: w.WriteVariantBool(b); break;
                case uint u: w.WriteVariantUInt32(u); break;
                case int i: w.WriteVariantInt32(i); break;
                case ObjectPath p: w.WriteVariantObjectPath(p.ToString()); break;
                case Variant v: w.WriteVariant(v); break;
                default: throw new ArgumentException($"Unsupported portal option type for {o.Key}");
            }
        }
        w.WriteDictionaryEnd(start);
    }

    public sealed record Response(uint Code, Dictionary<string, VariantValue> Results)
    {
        public bool Ok => Code == 0;
    }

    private static Response ReadResponse(Message m, object? _)
    {
        var r = m.GetBodyReader();
        uint code = r.ReadUInt32();
        var results = r.ReadDictionaryOfStringToVariantValue();
        return new Response(code, results);
    }

    /// <summary>Calls a portal method whose last argument is the options dictionary, and waits for the Response.</summary>
    public static async Task<Response?> CallAsync(
        DBusConnection bus,
        string @interface,
        string member,
        string signature,
        BodyWriter writeLeadingArgs,
        List<PortalOption> options,
        TimeSpan timeout)
    {
        string unique = bus.UniqueName ?? string.Empty;
        string token = NewToken("benson");
        options.Insert(0, new PortalOption("handle_token", token));
        string expectedPath = RequestPath(unique, token);

        var tcs = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Interface = "org.freedesktop.portal.Request",
            Member = "Response",
            Path = expectedPath
        };
        using var sub = await bus.WatchSignalAsync(rule, ReadResponse, resp => tcs.TrySetResult(resp)).ConfigureAwait(false);

        string actualPath = await bus.CallAsync(Destination, ObjectPath, @interface, member, signature,
            (ref MessageWriter w) =>
            {
                writeLeadingArgs(ref w);
                WriteOptions(ref w, options);
            },
            static (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString(),
            TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        IDisposable? extra = null;
        if (actualPath != expectedPath)
        {
            // Old portals returned a different path; listen there too.
            var rule2 = new MatchRule { Type = MessageType.Signal, Interface = "org.freedesktop.portal.Request", Member = "Response", Path = actualPath };
            extra = await bus.WatchSignalAsync(rule2, ReadResponse, resp => tcs.TrySetResult(resp)).ConfigureAwait(false);
        }
        try
        {
            return await tcs.Task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            extra?.Dispose();
        }
    }

    public static async Task<uint?> GetVersionAsync(DBusConnection bus, string @interface)
    {
        try
        {
            var v = await bus.GetPropertyAsync(Destination, ObjectPath, @interface, "version").ConfigureAwait(false);
            return v.Type == VariantValueType.UInt32 ? v.GetUInt32() : null;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<uint?> GetUIntPropertyAsync(DBusConnection bus, string @interface, string property)
    {
        try
        {
            var v = await bus.GetPropertyAsync(Destination, ObjectPath, @interface, property).ConfigureAwait(false);
            return v.Type == VariantValueType.UInt32 ? v.GetUInt32() : null;
        }
        catch
        {
            return null;
        }
    }
}
