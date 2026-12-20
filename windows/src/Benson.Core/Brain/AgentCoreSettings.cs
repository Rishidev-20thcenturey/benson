using Benson.Core.Models;
using Benson.Core.State;

namespace Benson.Core.Brain;

/// <summary>
/// Pure helper accessors over <see cref="AppSettings"/> for Agent Core v0.5.8 feature flags.
/// Keeps policy checks decoupled from UI controls and persistence internals.
/// </summary>
public static class AgentCoreSettings
{
    public static bool AllowShellCommands(AppSettings settings) =>
        settings is not null && settings.AllowShellCommands && settings.EnableShellAndScripts;

    public static bool ConfirmSends(AppSettings settings) =>
        settings?.ConfirmSends ?? true;

    public static bool GuardUnrequestedLinks(AppSettings settings) =>
        settings?.GuardUnrequestedLinks ?? true;

    public static bool ScreenshotEveryTurn(AppSettings settings) =>
        settings?.ScreenshotEveryTurn ?? true;

    public static bool HighResScreenshots(AppSettings settings) =>
        settings?.HighResScreenshots ?? false;

    public static bool UseOpenAITerraForVision(AppSettings settings) =>
        settings?.UseOpenAITerraForVision ?? false;

    public static bool EnableAnthropicWebSearch(AppSettings settings) =>
        settings?.EnableAnthropicWebSearch ?? false;

    public static bool SnapNearMissClicks(AppSettings settings) =>
        settings?.SnapNearMissClicks ?? true;

    public static bool NumberedMarksForCustomModels(AppSettings settings) =>
        settings?.NumberedMarksForCustomModels ?? false;

    public static bool UseDeepEscalation(AppSettings settings) =>
        settings?.UseDeepEscalation ?? false;

    public static bool UseLocalAddresseeFilter(AppSettings settings) =>
        settings?.UseLocalAddresseeFilter ?? true;

    public static bool RequireWakeWordDuringMedia(AppSettings settings) =>
        settings?.RequireWakeWordDuringMedia ?? false;

    public static bool PauseListeningWhenLocked(AppSettings settings) =>
        settings?.PauseListeningWhenLocked ?? true;

    public static bool ListeningEnabled(AppSettings settings) =>
        settings?.ListeningEnabled ?? true;

    public static CompletionCheckSetting GetCompletionCheckSetting(AppSettings settings) =>
        CompletionCheck.ParseSetting(settings?.CompletionCheckMode);

    public static bool VerifyCompletionLocally(AppSettings settings) =>
        GetCompletionCheckSetting(settings) is CompletionCheckSetting.Local or CompletionCheckSetting.Model;

    public static bool ModelCompletionCheck(AppSettings settings) =>
        GetCompletionCheckSetting(settings) == CompletionCheckSetting.Model;

    public static StatusPillPlacement GetStatusPillPlacement(AppSettings settings) =>
        StatusPillPolicy.ParsePlacement(settings?.StatusPillPlacement);
}
