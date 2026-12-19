using System.Runtime.InteropServices;
using Benson.Core.Abstractions;
using Benson.Core.Audio;
using NAudio.CoreAudioApi;

namespace Benson.Windows.Audio;

/// <summary>
/// Windows Core Audio (<see cref="MMDeviceEnumerator"/>) microphone discovery and output-route detection.
/// Implements <see cref="IAudioInputDeviceProvider"/> and wraps all COM queries defensively so missing
/// audio hardware or stopped audio services never crash Benson.
/// </summary>
public sealed class WindowsAudioInputDevices : IAudioInputDeviceProvider
{
    // DEVPKEY_Device_EnumeratorName ({a45c254e-df1c-4efd-8020-67d146a850e0}, 24)
    private static readonly PropertyKey DeviceEnumeratorNameKey = new(
        new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0), 24);

    // DEVPKEY_Device_InstanceId ({78c34fc8-104a-4aca-9ea4-524d52996e57}, 256)
    private static readonly PropertyKey DeviceInstanceIdKey = new(
        new Guid(0x78c34fc8, 0x104a, 0x4aca, 0x9e, 0xa4, 0x52, 0x4d, 0x52, 0x99, 0x6e, 0x57), 256);

    // PKEY_AudioEndpoint_FormFactor ({1da5d803-d492-4edd-8c23-e0c0ffee7f0e}, 0)
    private static readonly PropertyKey AudioEndpointFormFactorKey = new(
        new Guid(0x1da5d803, 0xd492, 0x4edd, 0x8c, 0x23, 0xe0, 0xc0, 0xff, 0xee, 0x7f, 0x0e), 0);

    private const uint EndpointFormFactorHeadphones = 3;
    private const uint EndpointFormFactorHeadset = 5;

    private static readonly string[] BluetoothEnumeratorCues =
    [
        "BTHENUM", "BTHHFENUM", "BTHLE", "BTH\\", "BTHAUDIO"
    ];

    private static readonly string[] BluetoothNameCues =
    [
        "bluetooth", "hands-free", "handsfree", "airpods", "galaxy buds", "pixel buds",
        "earbuds", "wireless headset", "bth ", "beats", "wh-1000", "wf-1000", "bose qc", "jabra"
    ];

    private static readonly string[] HeadphoneNameCues =
    [
        "headphone", "headset", "earpod", "earbud", "airpods", "bluetooth", "hands-free", "handsfree", "beats"
    ];

    private static readonly string[] BuiltInEnumeratorCues =
    [
        "INTELAUDIO", "HDAUDIO", "ACPI", "SOUNDWIRE", "ACP\\", "SWD\\MMDEVAPI"
    ];

    private static readonly string[] BuiltInNameCues =
    [
        "microphone array", "internal microphone", "built-in", "integrated", "realtek",
        "intel smart sound", "amd audio", "conexant", "synaptics", "cirrus", "surface"
    ];

    private static readonly string[] NonBuiltInCues =
    [
        "usb", "virtual", "vb-audio", "voicemeeter", "obs ", "cable output", "cable input",
        "steam", "nvidia broadcast", "krisp", "sonar", "wave link", "elgato", "rode",
        "blue yeti", "yeti", "shure", "hyperx", "webcam", "logitech", "brio", "c920",
        "headset", "stereo mix", "line in", "line-in", "aux", "hdmi", "displayport"
    ];

    public IReadOnlyList<AudioInputDeviceInfo> GetInputDevices()
    {
        var results = new List<AudioInputDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = TryGetDefaultEndpointId(enumerator, DataFlow.Capture);
            var collection = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);

            for (int i = 0; i < collection.Count; i++)
            {
                using var device = collection[i];
                var info = TryBuildDeviceInfo(device, defaultId);
                if (info is not null)
                {
                    results.Add(info);
                }
            }
        }
        catch (COMException)
        {
            return [];
        }
        catch
        {
            return [];
        }

        results.Sort((lhs, rhs) =>
        {
            if (lhs.IsBuiltIn != rhs.IsBuiltIn) return lhs.IsBuiltIn ? -1 : 1;
            if (lhs.IsDefault != rhs.IsDefault) return lhs.IsDefault ? -1 : 1;
            return StringComparer.CurrentCultureIgnoreCase.Compare(lhs.Name, rhs.Name);
        });
        return results;
    }

    public AudioInputDeviceInfo? GetDefaultInputDevice()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
                return null;
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            return TryBuildDeviceInfo(device, device.ID);
        }
        catch
        {
            return GetInputDevices().FirstOrDefault(d => d.IsDefault);
        }
    }

    public bool IsDefaultOutputBluetooth()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Console))
                return false;
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            string friendly = SafeFriendlyName(device);
            string deviceFriendly = SafeDeviceFriendlyName(device);
            string? enumeratorName = TryReadStringProperty(device, DeviceEnumeratorNameKey);
            string? instanceId = TryReadStringProperty(device, DeviceInstanceIdKey);
            return IsBluetoothEndpoint(friendly, deviceFriendly, enumeratorName, instanceId);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when the active Windows default render endpoint is Bluetooth or headphones/headset.
    /// </summary>
    public bool IsDefaultOutputHeadphonesOrBluetooth()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Console))
                return false;
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            string friendly = SafeFriendlyName(device);
            string deviceFriendly = SafeDeviceFriendlyName(device);
            string? enumeratorName = TryReadStringProperty(device, DeviceEnumeratorNameKey);
            string? instanceId = TryReadStringProperty(device, DeviceInstanceIdKey);
            if (IsBluetoothEndpoint(friendly, deviceFriendly, enumeratorName, instanceId))
                return true;

            uint? formFactor = TryReadUIntProperty(device, AudioEndpointFormFactorKey);
            if (formFactor is EndpointFormFactorHeadphones or EndpointFormFactorHeadset)
                return true;

            string combined = $"{friendly} {deviceFriendly}".ToLowerInvariant();
            for (int i = 0; i < HeadphoneNameCues.Length; i++)
            {
                if (combined.Contains(HeadphoneNameCues[i], StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Best-effort check for whether audible media is currently playing through speakers (not headphones,
    /// not muted, volume above floor). Returns <c>false</c> when hardware cannot be queried.
    /// </summary>
    public bool IsLikelyPlayingThroughSpeakers()
    {
        try
        {
            if (IsDefaultOutputHeadphonesOrBluetooth()) return false;
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Console))
                return false;
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            if (device.AudioEndpointVolume.Mute) return false;
            if (device.AudioEndpointVolume.MasterVolumeLevelScalar < 0.06f) return false;
            return device.AudioMeterInformation.MasterPeakValue > 0.005f;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves the live <see cref="MMDevice"/> to capture from according to user preferences.
    /// Returns <c>null</c> when capture should follow the Windows system default device.
    /// Caller owns and must dispose a non-null returned <see cref="MMDevice"/>.
    /// </summary>
    public MMDevice? ResolveCaptureDevice(
        string? selectedDeviceId,
        bool preferBuiltInMicOverBluetooth,
        out AudioInputDeviceInfo? resolvedInfo)
    {
        resolvedInfo = null;
        string? wanted = string.IsNullOrWhiteSpace(selectedDeviceId) ? null : selectedDeviceId.Trim();
        if (wanted is null && !preferBuiltInMicOverBluetooth)
        {
            return null;
        }

        try
        {
            var devices = GetInputDevices();
            if (devices.Count == 0) return null;

            bool outputBt = preferBuiltInMicOverBluetooth && IsDefaultOutputBluetooth();
            var defaultInput = devices.FirstOrDefault(d => d.IsDefault);
            var target = AudioInputDeviceResolver.Resolve(
                devices,
                wanted,
                preferBuiltInMicOverBluetooth,
                outputBt,
                defaultInput?.Id);

            if (target is null) return null;

            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDevice(target.Id);
            if (device.State != DeviceState.Active)
            {
                device.Dispose();
                return null;
            }

            resolvedInfo = target;
            return device;
        }
        catch
        {
            resolvedInfo = null;
            return null;
        }
    }

    internal static bool IsBluetoothEndpoint(
        string friendlyName,
        string? deviceFriendlyName,
        string? enumeratorName,
        string? instanceId)
    {
        string hw = $"{enumeratorName} {instanceId}";
        for (int i = 0; i < BluetoothEnumeratorCues.Length; i++)
        {
            if (hw.Contains(BluetoothEnumeratorCues[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        string names = $"{friendlyName} {deviceFriendlyName}".ToLowerInvariant();
        for (int i = 0; i < BluetoothNameCues.Length; i++)
        {
            if (names.Contains(BluetoothNameCues[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static bool IsBuiltInMicrophone(
        string friendlyName,
        string? deviceFriendlyName,
        string? enumeratorName,
        string? instanceId,
        bool isBluetooth)
    {
        if (isBluetooth) return false;

        string hw = $"{enumeratorName} {instanceId}";
        if (hw.Contains("USB", StringComparison.OrdinalIgnoreCase))
            return false;

        string names = $"{friendlyName} {deviceFriendlyName}".ToLowerInvariant();
        for (int i = 0; i < NonBuiltInCues.Length; i++)
        {
            if (names.Contains(NonBuiltInCues[i], StringComparison.Ordinal))
                return false;
        }

        for (int i = 0; i < BuiltInNameCues.Length; i++)
        {
            if (names.Contains(BuiltInNameCues[i], StringComparison.Ordinal))
                return true;
        }

        for (int i = 0; i < BuiltInEnumeratorCues.Length; i++)
        {
            if (hw.Contains(BuiltInEnumeratorCues[i], StringComparison.OrdinalIgnoreCase))
            {
                // Avoid claiming generic SWD endpoints as built-in unless name looks like a microphone.
                if (BuiltInEnumeratorCues[i].StartsWith("SWD\\", StringComparison.OrdinalIgnoreCase))
                {
                    return names.Contains("microphone", StringComparison.Ordinal);
                }
                return true;
            }
        }

        return false;
    }

    private static AudioInputDeviceInfo? TryBuildDeviceInfo(MMDevice device, string? defaultId)
    {
        try
        {
            string id = device.ID;
            if (string.IsNullOrWhiteSpace(id)) return null;

            string friendly = SafeFriendlyName(device);
            string deviceFriendly = SafeDeviceFriendlyName(device);
            string? enumeratorName = TryReadStringProperty(device, DeviceEnumeratorNameKey);
            string? instanceId = TryReadStringProperty(device, DeviceInstanceIdKey);

            bool isDefault = !string.IsNullOrEmpty(defaultId) &&
                             string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
            bool isBluetooth = IsBluetoothEndpoint(friendly, deviceFriendly, enumeratorName, instanceId);
            bool isBuiltIn = IsBuiltInMicrophone(friendly, deviceFriendly, enumeratorName, instanceId, isBluetooth);

            return new AudioInputDeviceInfo(
                Id: id,
                Name: string.IsNullOrWhiteSpace(friendly) ? "Microphone" : friendly.Trim(),
                IsDefault: isDefault,
                IsBluetooth: isBluetooth,
                IsBuiltIn: isBuiltIn);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetDefaultEndpointId(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        try
        {
            if (!enumerator.HasDefaultAudioEndpoint(flow, Role.Console)) return null;
            using var def = enumerator.GetDefaultAudioEndpoint(flow, Role.Console);
            return def.ID;
        }
        catch
        {
            return null;
        }
    }

    private static string SafeFriendlyName(MMDevice device)
    {
        try { return device.FriendlyName ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string SafeDeviceFriendlyName(MMDevice device)
    {
        try { return device.DeviceFriendlyName ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string? TryReadStringProperty(MMDevice device, PropertyKey key)
    {
        try
        {
            var props = device.Properties;
            if (props is null || !props.Contains(key)) return null;
            return props[key].Value as string;
        }
        catch
        {
            return null;
        }
    }

    private static uint? TryReadUIntProperty(MMDevice device, PropertyKey key)
    {
        try
        {
            var props = device.Properties;
            if (props is null || !props.Contains(key)) return null;
            object? value = props[key].Value;
            return value switch
            {
                uint u => u,
                int i when i >= 0 => (uint)i,
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }
}
