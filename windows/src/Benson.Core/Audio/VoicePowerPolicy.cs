using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Benson.Core.Audio;

/// <summary>
/// How hard the always-on voice loop is allowed to work right now. In Windows Energy Saver /
/// low-battery mode or under thermal pressure Benson eases off: the refining speech model is
/// released as soon as the session sleeps, speculative drafts are skipped, wake retry intervals
/// back off, and the open mic closes sooner.
/// </summary>
public sealed record VoicePowerPolicy(bool LowPowerMode, bool ThermalPressure)
{
    /// <summary>
    /// Seconds the refining speech model stays in memory after the session goes dormant, so the
    /// first command after a short pause does not wait for a reload.
    /// </summary>
    public const double DefaultParakeetLingerSeconds = 300.0;

    private const double CacheWindowSeconds = 5.0;
    private static readonly object CacheLock = new();
    private static VoicePowerPolicy? _overrideForTesting;
    private static double _cachedAtSeconds = double.NegativeInfinity;
    private static VoicePowerPolicy _cachedPolicy = new(false, false);

    public static VoicePowerPolicy Normal => new(false, false);

    public bool IsConstrained => LowPowerMode || ThermalPressure;

    public double ParakeetLingerSeconds => IsConstrained ? 0.0 : DefaultParakeetLingerSeconds;

    /// <summary>
    /// Open-session idle time before the mic returns to wake-word only.
    /// </summary>
    public int OpenSessionIdleSeconds(int baseSeconds) =>
        IsConstrained ? Math.Max(20, baseSeconds / 2) : baseSeconds;

    /// <summary>
    /// Poll or wake-retry interval in milliseconds, scaled up when power-constrained.
    /// </summary>
    public int WakeIntervalMs(int baseMs) =>
        IsConstrained ? Math.Max(baseMs, baseMs * 2) : baseMs;

    /// <summary>
    /// One-line description for the activity log and diagnostics.
    /// </summary>
    public string Summary => (LowPowerMode, ThermalPressure) switch
    {
        (false, false) => "normal",
        (true, false) => "easing off (Low Power Mode)",
        (false, true) => "easing off (thermal pressure)",
        (true, true) => "easing off (Low Power Mode, thermal pressure)"
    };

    /// <summary>
    /// Reads the live system power state (cached briefly so it is cheap to call per utterance).
    /// </summary>
    public static VoicePowerPolicy Current
    {
        get
        {
            double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            lock (CacheLock)
            {
                if (_overrideForTesting is { } forced)
                    return forced;
                if (now - _cachedAtSeconds < CacheWindowSeconds)
                    return _cachedPolicy;
            }

            var sampled = SampleSystemPowerPolicy();
            lock (CacheLock)
            {
                if (_overrideForTesting is { } forced)
                    return forced;
                _cachedPolicy = sampled;
                _cachedAtSeconds = now;
                return sampled;
            }
        }
    }

    /// <summary>
    /// Overrides <see cref="Current"/> deterministically in unit tests. Pass <c>null</c> to restore live sampling.
    /// </summary>
    public static void OverrideCurrentForTesting(VoicePowerPolicy? policy)
    {
        lock (CacheLock)
        {
            _overrideForTesting = policy;
            _cachedAtSeconds = double.NegativeInfinity;
        }
    }

    /// <summary>
    /// Pure classification from Windows <c>SYSTEM_POWER_STATUS</c> fields so battery/saver rules are unit-testable.
    /// </summary>
    public static VoicePowerPolicy FromPowerStatus(byte acLineStatus, byte batteryFlag, byte batteryLifePercent, byte systemStatusFlag)
    {
        bool energySaverOn = systemStatusFlag == 1;
        bool onBattery = acLineStatus == 0;
        bool noBattery = (batteryFlag & 128) != 0;
        bool lowOrCriticalFlag = (batteryFlag & 6) != 0;
        bool lowPercent = batteryLifePercent <= 20 && batteryLifePercent != 255;
        bool lowPower = energySaverOn || (onBattery && !noBattery && (lowOrCriticalFlag || lowPercent));
        return new VoicePowerPolicy(lowPower, ThermalPressure: false);
    }

    private static VoicePowerPolicy SampleSystemPowerPolicy()
    {
        if (!OperatingSystem.IsWindows())
            return Normal;

        try
        {
            if (GetSystemPowerStatus(out var status))
            {
                return FromPowerStatus(
                    status.ACLineStatus,
                    status.BatteryFlag,
                    status.BatteryLifePercent,
                    status.SystemStatusFlag);
            }
        }
        catch
        {
            // Fall back to normal if power status cannot be queried.
        }

        return Normal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);
}
