using System.Diagnostics;

namespace Benson.Core.Security;

/// <summary>
/// Shared Privacy Shield app-matching policy used across UI Automation, ScreenVision, OCR, and SafetyGate.
/// Covers Windows security/credential dialogs, own process, and password managers / private messengers.
/// </summary>
public static class PrivacyAppPolicy
{
    public static readonly string[] SystemSecurityProcessNames =
    [
        "consent",
        "credentialuibroker",
        "lockapp",
        "logonui",
        "winlogon",
        "sechealthui",
        "securityhealthsystray",
        "securityhealthservice",
        "smartscreen",
        "pickerhost",
        "windows security",
        "useraccountcontrolsettings",
        "bioenrollmenthost",
        "lsass",
        "lsaiso",
        "regedit",
        "taskmgr",
        "mmc",
        // Linux authentication and keyring prompts
        "gcr-prompter",
        "gcr4-ssh-askpass",
        "polkit-gnome-authentication-agent-1",
        "polkit-kde-authentication-agent-1",
        "polkit-mate-authentication-agent-1",
        "lxpolkit",
        "xfce-polkit",
        "pinentry",
        "pinentry-gnome3",
        "pinentry-gtk-2",
        "pinentry-qt",
        "ksshaskpass",
        "ssh-askpass"
    ];

    public static readonly string[] SensitiveProcessOrBundlePrefixes =
    [
        // Windows system security
        "consent",
        "credentialuibroker",
        "lockapp",
        "logonui",
        "winlogon",
        "sechealthui",
        "smartscreen",
        "securityhealthsystray",
        // Password managers & private apps
        "1password",
        "1password7",
        "1password8",
        "onepassword",
        "bitwarden",
        "keepass",
        "keepass2",
        "keepassxc",
        "dashlane",
        "lastpass",
        "protonpass",
        "proton pass",
        "protonmail",
        "proton mail",
        "tutanota",
        "tuta",
        "enpass",
        "roboform",
        "nordpass",
        "keeper",
        "keeperpasswordmanager",
        "icloudpasswords",
        "authy",
        "ente_auth",
        "ente auth",
        "yubico authenticator",
        "pwsafe",
        "passwordsafe",
        "signal",
        // Linux keyring managers and Flatpak IDs
        "seahorse",
        "org.gnome.seahorse",
        "kwalletmanager",
        "kwalletmanager5",
        "org.kde.kwalletmanager",
        "org.keepassxc",
        "com.bitwarden.desktop",
        // Cross-check macOS bundle IDs for shared test/policy consistency
        "com.apple.securityagent",
        "com.apple.localauthentication.uiagent",
        "com.apple.coreservicesuiagent",
        "com.apple.passwords",
        "com.apple.keychainaccess",
        "com.1password",
        "com.agilebits.onepassword",
        "com.bitwarden",
        "org.whispersystems.signal-desktop"
    ];

    private static readonly int SelfPid = Environment.ProcessId;
    private static readonly string SelfProcessName = ResolveSelfProcessName();

    private static string ResolveSelfProcessName()
    {
        try
        {
            return Process.GetCurrentProcess().ProcessName.Trim().ToLowerInvariant();
        }
        catch
        {
            return "benson";
        }
    }

    public static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var s = name.Trim();
        int lastSep = s.LastIndexOfAny(['/', '\\']);
        if (lastSep >= 0) s = s[(lastSep + 1)..];
        s = Path.GetFileName(s).Trim().ToLowerInvariant();
        if (s.EndsWith(".exe", StringComparison.Ordinal)) s = s[..^4];
        return s;
    }

    public static bool IsSystemSecurityOrSelf(string? processOrBundleId, int? pid = null)
    {
        if (pid is > 0 && pid.Value == SelfPid) return true;
        var low = NormalizeProcessName(processOrBundleId);
        if (string.IsNullOrEmpty(low)) return false;
        if (low == "benson" || low == "benson.windows" || low == SelfProcessName && SelfProcessName.Contains("benson", StringComparison.Ordinal) ||
            low == "com.kenveroworks.benson" || low == "com.jarvis.desktop")
            return true;
        if (low is "com.apple.securityagent" or "com.apple.localauthentication.uiagent" or "com.apple.coreservicesuiagent" or "com.apple.keychainaccess")
            return true;
        return SystemSecurityProcessNames.Contains(low, StringComparer.Ordinal);
    }

    private static bool MatchesPolicyToken(string candidate, string prefix) =>
        candidate == prefix ||
        candidate.StartsWith(prefix + ".", StringComparison.Ordinal) ||
        candidate.StartsWith(prefix + "-", StringComparison.Ordinal) ||
        candidate.StartsWith(prefix + " ", StringComparison.Ordinal);

    public static bool IsPrivacyBlocked(string? appName, string? processOrBundleId, IReadOnlySet<string> userExcludedApps)
    {
        var nameLow = NormalizeProcessName(appName);
        var bidLow = NormalizeProcessName(processOrBundleId);
        bool hasName = !string.IsNullOrEmpty(nameLow);
        bool hasBid = !string.IsNullOrEmpty(bidLow);
        if (!hasName && !hasBid) return false;

        if (userExcludedApps is { Count: > 0 })
        {
            foreach (var rawBlocked in userExcludedApps)
            {
                var blocked = NormalizeProcessName(rawBlocked);
                if (string.IsNullOrEmpty(blocked)) continue;
                if ((hasName && MatchesPolicyToken(nameLow, blocked)) ||
                    (hasBid && MatchesPolicyToken(bidLow, blocked)))
                    return true;
            }
        }

        foreach (var prefix in SensitiveProcessOrBundlePrefixes)
        {
            if ((hasName && MatchesPolicyToken(nameLow, prefix)) ||
                (hasBid && MatchesPolicyToken(bidLow, prefix)))
                return true;
        }

        return false;
    }

    public static HashSet<string> ParseExcludedAppNames(string? csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv)) return set;
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(trimmed)) set.Add(trimmed);
        }
        return set;
    }
}
