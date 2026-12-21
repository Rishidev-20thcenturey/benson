using Benson.Core.Security;

namespace Benson.Core.Abstractions;

/// <summary>
/// Chat apps send a message on Enter, so typed newlines become Shift+Enter there. Mail and plain
/// editors keep raw Enter. Shared by the Windows and Linux input injectors.
/// </summary>
public static class ChatNewlinePolicy
{
    private static readonly HashSet<string> NativeChatApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "slack", "discord", "whatsapp", "whatsapp.root", "telegram", "telegram desktop",
        "microsoft teams", "teams", "ms-teams", "msteams",
        "chatgpt", "messages", "signal", "messenger", "wechat", "line", "beeper", "element", "google chat",
        "telegram-desktop", "telegramdesktop", "teams-for-linux", "signal-desktop", "whatsapp-for-linux"
    };

    private static readonly string[] BrowserChatTitleCues =
    [
        "chatgpt", "claude"
    ];

    public static bool ShouldRemapNewlineToShiftEnter(
        string? appName,
        string? processName,
        string? windowTitle,
        string? browserUrl = "")
    {
        string normApp = (appName ?? string.Empty).Trim();
        string normProc = PrivacyAppPolicy.NormalizeProcessName(processName);

        if (NativeChatApps.Contains(normApp) || NativeChatApps.Contains(normProc))
        {
            return true;
        }

        if (SafetyGate.IsBrowserApp(normApp) || SafetyGate.IsBrowserApp(normProc))
        {
            if (SafetyGate.IsMessagingContext(normApp, windowTitle ?? string.Empty, browserUrl ?? string.Empty) ||
                SafetyGate.IsMessagingContext(normProc, windowTitle ?? string.Empty, browserUrl ?? string.Empty))
            {
                return true;
            }

            string lowTitle = (windowTitle ?? string.Empty).ToLowerInvariant();
            foreach (string cue in BrowserChatTitleCues)
            {
                if (lowTitle.Contains(cue, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
