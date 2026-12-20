namespace Benson.Core.Brain;

/// <summary>
/// Bounds for <c>wait</c>/<c>wait_ms</c>, <c>wait_for</c>, and optional <c>expect</c> checks on any step.
/// </summary>
public static class WaitPolicy
{
    /// <summary>Single-turn <c>wait</c>/<c>wait_ms</c> cap (2000 ms) so models do not burn turn time sleeping.</summary>
    public const int MinWaitMs = 50;
    public const int DefaultWaitMs = 500;
    public const int MaxWaitMs = 2000;

    /// <summary>Bounds for local condition polling (<c>wait_for</c> and per-step <c>expect</c>).</summary>
    public const int DefaultWaitForTimeoutMs = 3000;
    public const int DefaultExpectTimeoutMs = 2500;
    public const int MinTimeoutMs = 200;
    public const int MaxTimeoutMs = 15000;
    public const int PollIntervalMs = 200;

    public static int ClampedWaitMs(int? requestedMs) =>
        Math.Clamp(requestedMs ?? DefaultWaitMs, MinWaitMs, MaxWaitMs);

    public static int ClampedTimeout(int? requestedMs, int defaultMs) =>
        Math.Clamp(requestedMs ?? defaultMs, MinTimeoutMs, MaxTimeoutMs);
}
