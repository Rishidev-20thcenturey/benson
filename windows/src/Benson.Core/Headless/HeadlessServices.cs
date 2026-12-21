using Benson.Core.Abstractions;
using Benson.Core.Models;

namespace Benson.Core.Headless;

/// <summary>Silent stand-ins for the voice and UI services when Benson runs without a UI.</summary>
public sealed class SilentTtsPlayer : ITtsPlayer
{
    public bool IsSpeaking => false;
    public bool IsDarianBinaryAvailable(DarianVoiceChoice voice) => false;
    public void Speak(string text, DarianVoiceChoice voice, bool allowBargeIn = false, Action<bool>? setMicMuted = null, Func<bool, bool>? setBargeIn = null) { }
    public void Stop() { }
    public void Dispose() { }
}

public sealed class SilentSoundCuePlayer : ISoundCuePlayer
{
    public void Play(SoundCue cue) { }
    public void Dispose() { }
}

/// <summary>Parakeet is not used by a headless run (no microphone); every call is a no-op.</summary>
public sealed class UnavailableParakeetStt : IParakeetStt
{
    public bool IsModelDownloaded => false;
    public bool IsLoadedInRam => false;
    public Task<bool> WarmLoadIfInstalledAsync(CancellationToken ct = default) => Task.FromResult(false);
    public Task<bool> DownloadModelAsync(IProgress<string>? status = null, CancellationToken ct = default) => Task.FromResult(false);
    public Task UnloadFromMemoryAsync() => Task.CompletedTask;
    public void RemoveDownloadedModel() { }
    public Task<string> TranscribePcm16Async(short[] pcm16k, string wakeWord = "benson", CancellationToken ct = default) => Task.FromResult(string.Empty);
    public void Dispose() { }
}

public sealed class UnavailableScreenRecorder : IScreenRecorderEngine
{
    public bool IsRecording => false;
    public int? CountdownSeconds => null;
    public Task<string?> StartRecordingAsync(int countdownSeconds = 0, IReadOnlySet<string>? excludedAppNames = null, Action<int?>? onCountdownTick = null, Action<bool>? onRecordingChanged = null, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);
    public Task<string?> StopRecordingAsync() => Task.FromResult<string?>(null);
}

/// <summary>Overlay host with no windows: UI work runs inline and nothing is shown.</summary>
public sealed class HeadlessOverlayHost : IOverlayHost
{
    public void CloseSettingsPopover() { }
    public void RecordCommandHistory(string command) { }
    public Task<T> WithStatusPillDodgeAsync<T>(PointD globalPoint, Func<Task<T>> action) => action();
    public void SyncStatusPillNow() { }
    public void RunOnUiThread(Action action)
    {
        try { action(); } catch { }
    }
    public void ShowSettingsWindow() { }
    public void ToggleCommandBar() { }
    public void RequestQuit() { }
}
