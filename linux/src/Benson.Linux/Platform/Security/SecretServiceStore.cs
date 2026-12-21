using Benson.Core;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Linux.Platform.DBus;
using Tmds.DBus.Protocol;

namespace Benson.Linux.Platform.Security;

/// <summary>
/// API keys in the desktop keyring through the freedesktop Secret Service (GNOME Keyring, KWallet's
/// secret service, KeePassXC). Items carry the attributes service=com.kenveroworks.benson.byok and
/// account=&lt;provider&gt;, so they show up as "Benson API key" in Passwords and Keys. Keys never touch disk
/// outside the keyring.
/// </summary>
internal sealed class SecretServiceStore : ISecretStore, IDisposable
{
    private const string Service = "org.freedesktop.secrets";
    private const string ServicePath = "/org/freedesktop/secrets";
    private const string ServiceIface = "org.freedesktop.Secret.Service";
    private const string CollectionIface = "org.freedesktop.Secret.Collection";
    private const string ItemIface = "org.freedesktop.Secret.Item";
    private const string DefaultAlias = "/org/freedesktop/secrets/aliases/default";
    private static readonly TimeSpan PromptTimeout = TimeSpan.FromSeconds(90);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<SecretAccount, (string? Value, long At)> _cache = new();
    private DBusConnection? _bus;
    private string? _session;
    private bool _disposed;

    private readonly string _serviceId;

    /// <param name="serviceId">The "service" attribute on every item; tests use their own so they never touch real keys.</param>
    public SecretServiceStore(string? serviceId = null)
    {
        _serviceId = string.IsNullOrWhiteSpace(serviceId) ? BensonInfo.ServiceId : serviceId;
    }

    public string? LastError { get; private set; }

    public static string Label(SecretAccount account) => $"Benson API key ({account})";

    public static Dictionary<string, string> Attributes(SecretAccount account, string? serviceId = null) => new(StringComparer.Ordinal)
    {
        ["service"] = serviceId ?? BensonInfo.ServiceId,
        ["account"] = account.ToString()
    };

    /// <summary>True when a Secret Service provider answers on the session bus.</summary>
    public bool IsAvailable()
    {
        return Run(async () =>
        {
            var bus = await EnsureBusAsync().ConfigureAwait(false);
            if (bus is null) return false;
            return await bus.NameHasOwnerAsync(Service).ConfigureAwait(false) || await CanActivateAsync(bus).ConfigureAwait(false);
        }, TimeSpan.FromSeconds(5));
    }

    private static async Task<bool> CanActivateAsync(DBusConnection bus)
    {
        try
        {
            var names = await bus.CallAsync("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "ListActivatableNames", null, null,
                static (Message m, object? _) => m.GetBodyReader().ReadArrayOfString()).ConfigureAwait(false);
            return names.Contains(Service);
        }
        catch
        {
            return false;
        }
    }

    public bool Save(string value, SecretAccount account)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0) return Delete(account);
        bool ok = Run(() => SaveAsync(trimmed, account), PromptTimeout + TimeSpan.FromSeconds(5));
        lock (_cache)
        {
            if (ok) _cache[account] = (trimmed, Environment.TickCount64);
            else _cache.Remove(account);
        }
        return ok;
    }

    public bool Exists(SecretAccount account) => !string.IsNullOrEmpty(Load(account));

    public string? Load(SecretAccount account)
    {
        lock (_cache)
        {
            // A found key stays cached; a missing one is looked up again after 20 s (the keyring may start late).
            if (_cache.TryGetValue(account, out var cached) &&
                (cached.Value is not null || Environment.TickCount64 - cached.At < 20_000))
                return cached.Value;
        }
        string? value = Run(() => LoadAsync(account), PromptTimeout + TimeSpan.FromSeconds(5));
        lock (_cache) _cache[account] = (value, Environment.TickCount64);
        return value;
    }

    public bool Delete(SecretAccount account)
    {
        bool ok = Run(() => DeleteAsync(account), PromptTimeout + TimeSpan.FromSeconds(5));
        lock (_cache) _cache[account] = (null, Environment.TickCount64);
        return ok;
    }

    /// <summary>Forgets cached values so the next read goes back to the keyring.</summary>
    public void InvalidateCache()
    {
        lock (_cache) _cache.Clear();
    }

    private static T? Run<T>(Func<Task<T>> work, TimeSpan timeout)
    {
        try { return Task.Run(work).WaitAsync(timeout).GetAwaiter().GetResult(); }
        catch { return default; }
    }

    private async Task<DBusConnection?> EnsureBusAsync()
    {
        if (_disposed) return null;
        if (_bus is not null) return _bus;
        _bus = await DBusConnection.ConnectSessionAsync().ConfigureAwait(false);
        return _bus;
    }

    private async Task<(DBusConnection Bus, string Session)?> EnsureSessionAsync()
    {
        var bus = await EnsureBusAsync().ConfigureAwait(false);
        if (bus is null)
        {
            LastError = "No session bus";
            return null;
        }
        if (_session is not null) return (bus, _session);
        try
        {
            _session = await bus.CallAsync(Service, ServicePath, ServiceIface, "OpenSession", "sv",
                (ref MessageWriter w) =>
                {
                    w.WriteString("plain");
                    w.WriteVariantString(string.Empty);
                },
                static (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    _ = r.ReadVariantValue();
                    return r.ReadObjectPathAsString();
                }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            return (bus, _session);
        }
        catch (Exception ex)
        {
            LastError = $"Secret Service unavailable: {ex.Message}";
            return null;
        }
    }

    private async Task<List<string>> SearchAsync(DBusConnection bus, SecretAccount account, bool unlockIfNeeded)
    {
        var attrs = Attributes(account, _serviceId);
        var (unlocked, locked) = await bus.CallAsync(Service, ServicePath, ServiceIface, "SearchItems", "a{ss}",
            (ref MessageWriter w) => WriteStringDict(ref w, attrs),
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                var u = r.ReadArrayOfObjectPath().Select(p => p.ToString()).ToList();
                var l = r.ReadArrayOfObjectPath().Select(p => p.ToString()).ToList();
                return (u, l);
            }).ConfigureAwait(false);
        if (locked.Count > 0 && unlockIfNeeded)
        {
            var nowUnlocked = await UnlockAsync(bus, locked).ConfigureAwait(false);
            unlocked.AddRange(nowUnlocked);
        }
        return unlocked;
    }

    private async Task<List<string>> UnlockAsync(DBusConnection bus, List<string> objects)
    {
        var (unlocked, prompt) = await bus.CallAsync(Service, ServicePath, ServiceIface, "Unlock", "ao",
            (ref MessageWriter w) => w.WriteArray(objects.Select(o => new ObjectPath(o)).ToArray()),
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                var u = r.ReadArrayOfObjectPath().Select(p => p.ToString()).ToList();
                return (u, r.ReadObjectPathAsString());
            }).ConfigureAwait(false);
        if (prompt != "/" && await RunPromptAsync(bus, prompt).ConfigureAwait(false))
            return objects;
        return unlocked;
    }

    /// <summary>Shows a keyring prompt (for example "unlock your login keyring") and waits for it.</summary>
    private static async Task<bool> RunPromptAsync(DBusConnection bus, string promptPath)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Interface = "org.freedesktop.Secret.Prompt",
            Member = "Completed",
            Path = promptPath
        };
        using var sub = await bus.WatchSignalAsync(rule, static (Message m, object? _) => m.GetBodyReader().ReadBool(), dismissed => done.TrySetResult(!dismissed)).ConfigureAwait(false);
        await bus.CallVoidAsync(Service, promptPath, "org.freedesktop.Secret.Prompt", "Prompt", "s",
            (ref MessageWriter w) => w.WriteString(string.Empty)).ConfigureAwait(false);
        try
        {
            return await done.Task.WaitAsync(PromptTimeout).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    private async Task<string?> LoadAsync(SecretAccount account)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var s = await EnsureSessionAsync().ConfigureAwait(false);
            if (s is not { } session) return null;
            var items = await SearchAsync(session.Bus, account, unlockIfNeeded: true).ConfigureAwait(false);
            if (items.Count == 0) return null;
            var secrets = await session.Bus.CallAsync(Service, ServicePath, ServiceIface, "GetSecrets", "aoo",
                (ref MessageWriter w) =>
                {
                    w.WriteArray(new[] { new ObjectPath(items[0]) });
                    w.WriteObjectPath(session.Session);
                },
                static (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    var values = new List<byte[]>();
                    ArrayEnd end = r.ReadDictionaryStart();
                    while (r.HasNext(end))
                    {
                        _ = r.ReadObjectPath();
                        r.AlignStruct();
                        _ = r.ReadObjectPath();
                        _ = r.ReadArrayOfByte();
                        values.Add(r.ReadArrayOfByte());
                        _ = r.ReadString();
                    }
                    return values;
                }).ConfigureAwait(false);
            if (secrets.Count == 0) return null;
            string value = System.Text.Encoding.UTF8.GetString(secrets[0]).Trim();
            Array.Clear(secrets[0]);
            return value.Length == 0 ? null : value;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> SaveAsync(string value, SecretAccount account)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var s = await EnsureSessionAsync().ConfigureAwait(false);
            if (s is not { } session) return false;
            string collection = await ResolveCollectionAsync(session.Bus).ConfigureAwait(false);
            if (collection == "/") return false;

            var attrs = Attributes(account, _serviceId);
            byte[] secret = System.Text.Encoding.UTF8.GetBytes(value);
            try
            {
                var (item, prompt) = await session.Bus.CallAsync(Service, collection, CollectionIface, "CreateItem", "a{sv}(oayays)b",
                    (ref MessageWriter w) =>
                    {
                        var props = w.WriteDictionaryStart();
                        w.WriteDictionaryEntryStart();
                        w.WriteString("org.freedesktop.Secret.Item.Label");
                        w.WriteVariantString(Label(account));
                        w.WriteDictionaryEntryStart();
                        w.WriteString("org.freedesktop.Secret.Item.Attributes");
                        var dict = new Dict<string, string>();
                        foreach (var kv in attrs) dict.Add(kv.Key, kv.Value);
                        w.WriteVariant(dict.AsVariant());
                        w.WriteDictionaryEnd(props);

                        w.WriteStructureStart();
                        w.WriteObjectPath(session.Session);
                        w.WriteArray(Array.Empty<byte>());
                        w.WriteArray(secret);
                        w.WriteString("text/plain; charset=utf8");

                        w.WriteBool(true);
                    },
                    static (Message m, object? _) =>
                    {
                        var r = m.GetBodyReader();
                        return (r.ReadObjectPathAsString(), r.ReadObjectPathAsString());
                    }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if (item != "/") return true;
                return prompt != "/" && await RunPromptAsync(session.Bus, prompt).ConfigureAwait(false);
            }
            finally
            {
                Array.Clear(secret);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The default collection; else the first existing one; else a new "Login" collection made the default
    /// (the keyring then asks the user to choose its password, as GNOME does for a first keyring).
    /// </summary>
    private static async Task<string> ResolveCollectionAsync(DBusConnection bus)
    {
        try
        {
            string path = await bus.CallAsync(Service, ServicePath, ServiceIface, "ReadAlias", "s",
                (ref MessageWriter w) => w.WriteString("default"),
                static (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString()).ConfigureAwait(false);
            if (path != "/") return path;
        }
        catch
        {
        }

        try
        {
            var collections = await bus.GetPropertyAsync(Service, ServicePath, ServiceIface, "Collections").ConfigureAwait(false);
            if (collections.Type == VariantValueType.Array)
            {
                for (int i = 0; i < collections.Count; i++)
                {
                    string c = collections.GetItem(i).GetObjectPathAsString();
                    if (c.Length > 1 && !c.EndsWith("/session", StringComparison.Ordinal)) return c;
                }
            }
        }
        catch
        {
        }

        try
        {
            var (created, prompt) = await bus.CallAsync(Service, ServicePath, ServiceIface, "CreateCollection", "a{sv}s",
                (ref MessageWriter w) =>
                {
                    var props = w.WriteDictionaryStart();
                    w.WriteDictionaryEntryStart();
                    w.WriteString("org.freedesktop.Secret.Collection.Label");
                    w.WriteVariantString("Login");
                    w.WriteDictionaryEnd(props);
                    w.WriteString("default");
                },
                static (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    return (r.ReadObjectPathAsString(), r.ReadObjectPathAsString());
                }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (created != "/") return created;
            if (prompt != "/" && await RunPromptAsync(bus, prompt).ConfigureAwait(false))
                return DefaultAlias;
        }
        catch
        {
        }
        return "/";
    }

    private async Task<bool> DeleteAsync(SecretAccount account)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var bus = await EnsureBusAsync().ConfigureAwait(false);
            if (bus is null) return false;
            var items = await SearchAsync(bus, account, unlockIfNeeded: true).ConfigureAwait(false);
            foreach (var item in items)
            {
                string prompt = await bus.CallAsync(Service, item, ItemIface, "Delete", null, null,
                    static (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString()).ConfigureAwait(false);
                if (prompt != "/") await RunPromptAsync(bus, prompt).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void WriteStringDict(ref MessageWriter w, Dictionary<string, string> values)
    {
        var start = w.WriteDictionaryStart();
        foreach (var kv in values)
        {
            w.WriteDictionaryEntryStart();
            w.WriteString(kv.Key);
            w.WriteString(kv.Value);
        }
        w.WriteDictionaryEnd(start);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _bus?.Dispose(); } catch { }
        lock (_cache) _cache.Clear();
    }
}

/// <summary>
/// The keyring, with a read-only fallback to BENSON_API_KEY (and BENSON_PROVIDER) for desktops without a
/// Secret Service. The environment key is never written anywhere.
/// </summary>
internal sealed class LinuxSecretStore : ISecretStore
{
    private readonly SecretServiceStore _keyring;
    private readonly Func<string, string?> _env;

    public LinuxSecretStore(SecretServiceStore keyring, Func<string, string?>? env = null)
    {
        _keyring = keyring;
        _env = env ?? Environment.GetEnvironmentVariable;
    }

    public SecretServiceStore Keyring => _keyring;

    public bool Save(string value, SecretAccount account) => _keyring.Save(value, account);

    public bool Exists(SecretAccount account) => !string.IsNullOrEmpty(Load(account));

    public string? Load(SecretAccount account) => _keyring.Load(account) ?? EnvironmentKey(account, _env);

    public bool Delete(SecretAccount account) => _keyring.Delete(account);

    public static string? EnvironmentKey(SecretAccount account, Func<string, string?> env)
    {
        string key = (env("BENSON_API_KEY") ?? string.Empty).Trim();
        if (key.Length == 0) return null;
        var provider = CoreEnumExtensions.FromWireValue(env("BENSON_PROVIDER")) ?? LLMProviderChoice.Anthropic;
        var forAccount = provider switch
        {
            LLMProviderChoice.OpenAI => SecretAccount.OpenAI,
            LLMProviderChoice.OpenRouter => SecretAccount.OpenRouter,
            LLMProviderChoice.Custom => SecretAccount.Custom,
            _ => SecretAccount.Anthropic
        };
        return forAccount == account ? key : null;
    }
}
