using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Benson.Core;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Windows.Native;

namespace Benson.Windows.Security;

/// <summary>
/// Thread-safe Windows Credential Manager store for BYOK API keys using <c>advapi32.dll</c>
/// (<c>CredWriteW</c>/<c>CredReadW</c>/<c>CredDeleteW</c>/<c>CredFree</c>) with a read-through
/// cache covering both hits and misses and legacy target-name fallback on read/delete.
/// </summary>
public sealed class WindowsCredentialStore : ISecretStore
{
    private const string PrimaryPrefix = BensonInfo.ServiceId + "/";
    private const string LegacyPrefix = BensonInfo.LegacyServiceId + "/";

    private readonly object _lock = new();
    private readonly Dictionary<SecretAccount, (bool Cached, string? Value)> _cache = [];
    private readonly Dictionary<SecretAccount, long> _generations = [];

    public WindowsCredentialStore()
    {
    }

    public bool Save(string value, SecretAccount account)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return Delete(account);
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(trimmed);
        IntPtr blobPtr = IntPtr.Zero;
        try
        {
            blobPtr = Marshal.AllocHGlobal(utf8.Length);
            Marshal.Copy(utf8, 0, blobPtr, utf8.Length);

            var cred = new Win32.CREDENTIAL
            {
                Flags = 0,
                Type = Win32.CRED_TYPE_GENERIC,
                TargetName = PrimaryPrefix + account.KeyName(),
                Comment = "Benson BYOK API credential",
                CredentialBlobSize = (uint)utf8.Length,
                CredentialBlob = blobPtr,
                Persist = Win32.CRED_PERSIST_LOCAL_MACHINE,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = null,
                UserName = account.KeyName()
            };

            bool ok = Win32.CredWriteW(ref cred, 0);
            lock (_lock)
            {
                BumpGenerationLocked(account);
                if (ok)
                {
                    _cache[account] = (true, trimmed);
                }
            }
            return ok;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
            if (blobPtr != IntPtr.Zero)
            {
                unsafe
                {
                    CryptographicOperations.ZeroMemory(new Span<byte>((void*)blobPtr, utf8.Length));
                }
                Marshal.FreeHGlobal(blobPtr);
            }
        }
    }

    public bool Exists(SecretAccount account)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(account, out var entry) && entry.Cached)
            {
                return !string.IsNullOrEmpty(entry.Value);
            }
        }

        string key = account.KeyName();
        return TryTargetExists(PrimaryPrefix + key) || TryTargetExists(LegacyPrefix + key);
    }

    public string? Load(SecretAccount account)
    {
        long generation;
        lock (_lock)
        {
            if (_cache.TryGetValue(account, out var entry) && entry.Cached)
            {
                return entry.Value;
            }
            generation = GetGenerationLocked(account);
        }

        string key = account.KeyName();
        string? loaded = TryReadTarget(PrimaryPrefix + key) ?? TryReadTarget(LegacyPrefix + key);

        lock (_lock)
        {
            if (GetGenerationLocked(account) == generation)
            {
                _cache[account] = (true, loaded);
            }
        }
        return loaded;
    }

    public bool Delete(SecretAccount account)
    {
        string key = account.KeyName();
        bool primaryOk = TryDeleteTarget(PrimaryPrefix + key);
        bool legacyOk = TryDeleteTarget(LegacyPrefix + key);
        bool allOk = primaryOk && legacyOk;

        lock (_lock)
        {
            BumpGenerationLocked(account);
            if (allOk)
            {
                _cache[account] = (true, null);
            }
            else
            {
                _cache.Remove(account);
            }
        }
        return allOk;
    }

    private long GetGenerationLocked(SecretAccount account) =>
        _generations.TryGetValue(account, out long gen) ? gen : 0;

    private void BumpGenerationLocked(SecretAccount account) =>
        _generations[account] = GetGenerationLocked(account) + 1;

    private static bool TryTargetExists(string targetName)
    {
        if (!Win32.CredReadW(targetName, Win32.CRED_TYPE_GENERIC, 0, out IntPtr credPtr) || credPtr == IntPtr.Zero)
        {
            return false;
        }

        IntPtr nativeBlob = IntPtr.Zero;
        uint nativeBlobSize = 0;
        try
        {
            var cred = Marshal.PtrToStructure<Win32.CREDENTIAL>(credPtr);
            nativeBlob = cred.CredentialBlob;
            nativeBlobSize = cred.CredentialBlobSize;
            return nativeBlob != IntPtr.Zero && nativeBlobSize > 0 && nativeBlobSize <= 65_536;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { ZeroNativeBlob(nativeBlob, nativeBlobSize); } catch { }
            Win32.CredFree(credPtr);
        }
    }

    private static string? TryReadTarget(string targetName)
    {
        if (!Win32.CredReadW(targetName, Win32.CRED_TYPE_GENERIC, 0, out IntPtr credPtr) || credPtr == IntPtr.Zero)
        {
            return null;
        }

        IntPtr nativeBlob = IntPtr.Zero;
        uint nativeBlobSize = 0;
        try
        {
            var cred = Marshal.PtrToStructure<Win32.CREDENTIAL>(credPtr);
            nativeBlob = cred.CredentialBlob;
            nativeBlobSize = cred.CredentialBlobSize;
            if (nativeBlob == IntPtr.Zero || nativeBlobSize == 0 || nativeBlobSize > 65_536)
            {
                return null;
            }

            byte[] bytes = new byte[nativeBlobSize];
            try
            {
                Marshal.Copy(nativeBlob, bytes, 0, bytes.Length);
                string decoded = Encoding.UTF8.GetString(bytes).Trim();
                return decoded.Length > 0 ? decoded : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            try { ZeroNativeBlob(nativeBlob, nativeBlobSize); } catch { }
            Win32.CredFree(credPtr);
        }
    }

    private static void ZeroNativeBlob(IntPtr ptr, uint size)
    {
        if (ptr == IntPtr.Zero || size == 0 || size > int.MaxValue)
        {
            return;
        }

        unsafe
        {
            CryptographicOperations.ZeroMemory(new Span<byte>((void*)ptr, (int)size));
        }
    }

    private static bool TryDeleteTarget(string targetName)
    {
        if (Win32.CredDeleteW(targetName, Win32.CRED_TYPE_GENERIC, 0))
        {
            return true;
        }
        return Marshal.GetLastWin32Error() == Win32.ERROR_NOT_FOUND;
    }
}
