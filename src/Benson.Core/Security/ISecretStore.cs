using Benson.Core.Models;

namespace Benson.Core.Security;

public interface ISecretStore
{
    bool Save(string value, SecretAccount account);
    bool Exists(SecretAccount account);
    string? Load(SecretAccount account);
    bool Delete(SecretAccount account);
}

public sealed class InMemorySecretStore : ISecretStore
{
    private readonly object _lock = new();
    private readonly Dictionary<SecretAccount, string> _store = [];

    public bool Save(string value, SecretAccount account)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return Delete(account);
        lock (_lock) _store[account] = trimmed;
        return true;
    }

    public bool Exists(SecretAccount account)
    {
        lock (_lock) return _store.ContainsKey(account);
    }

    public string? Load(SecretAccount account)
    {
        lock (_lock) return _store.TryGetValue(account, out var v) ? v : null;
    }

    public bool Delete(SecretAccount account)
    {
        lock (_lock)
        {
            _store.Remove(account);
            return true;
        }
    }
}
