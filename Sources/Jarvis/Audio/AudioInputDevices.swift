import CoreAudio
import Foundation
import os

/// One audio input device, reduced to what the input picker needs.
public struct AudioInputDeviceInfo: Equatable, Identifiable, Sendable {
    public let deviceID: UInt32
    /// Stable Core Audio UID (survives reboots and reconnects).
    public let uid: String
    public let name: String
    public let isBuiltIn: Bool
    public let isBluetooth: Bool

    public var id: String { uid }

    public init(deviceID: UInt32, uid: String, name: String, isBuiltIn: Bool, isBluetooth: Bool) {
        self.deviceID = deviceID
        self.uid = uid
        self.name = name
        self.isBuiltIn = isBuiltIn
        self.isBluetooth = isBluetooth
    }
}

/// Input-device discovery and the "which mic should Benson listen on" decision.
///
/// By default Benson follows the macOS default input. Two opt-in overrides exist: a specific
/// device picked in Settings, and "prefer the built-in mic while Bluetooth headphones are the
/// output". The second one matters because an always-open mic on AirPods forces them into the
/// hands-free (call-quality) profile for as long as Benson listens.
public enum AudioInputDevices {

    /// What the capture engine should do about its input device.
    public enum Resolution: Equatable, Sendable {
        /// Leave the engine on the macOS default input (existing behavior, no Core Audio calls).
        case followSystemDefault
        /// Pin the engine to this device.
        case use(AudioInputDeviceInfo)
    }

    /// Pure decision over a device list, so it can be tested without hardware.
    public static func resolve(
        devices: [AudioInputDeviceInfo],
        preferredUID: String,
        preferBuiltInWithBluetooth: Bool,
        outputIsBluetooth: Bool,
        defaultInputUID: String?
    ) -> Resolution {
        let wanted = preferredUID.trimmingCharacters(in: .whitespacesAndNewlines)
        if !wanted.isEmpty, let match = devices.first(where: { $0.uid == wanted }) {
            return .use(match)
        }
        // A picked device that is unplugged falls through to the rules below rather than failing.
        if preferBuiltInWithBluetooth {
            let defaultInput = devices.first(where: { $0.uid == defaultInputUID })
            let inputIsBluetooth = defaultInput?.isBluetooth ?? false
            if (outputIsBluetooth || inputIsBluetooth),
               let builtIn = devices.first(where: { $0.isBuiltIn }) {
                return .use(builtIn)
            }
        }
        return .followSystemDefault
    }

    // MARK: - Active override (read by Voice ID so profiles stay per-microphone)

    private static let overrideUID = OSAllocatedUnfairLock<String?>(initialState: nil)

    /// UID of the device the capture engine is pinned to, or nil when it follows the system default.
    public static var activeOverrideUID: String? {
        get { overrideUID.withLock { $0 } }
        set { overrideUID.withLock { $0 = newValue } }
    }

    // MARK: - Core Audio queries (no permission prompt)

    private static func stringProperty(_ deviceID: AudioObjectID, selector: AudioObjectPropertySelector) -> String? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectHasProperty(deviceID, &address) else { return nil }
        var ref: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        let status = withUnsafeMutablePointer(to: &ref) { ptr in
            AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, ptr)
        }
        guard status == noErr, let value = ref?.takeRetainedValue() else { return nil }
        return value as String
    }

    private static func transportType(_ deviceID: AudioObjectID) -> UInt32 {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyTransportType,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var transport: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectHasProperty(deviceID, &address),
              AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &transport) == noErr else {
            return 0
        }
        return transport
    }

    private static func hasInputChannels(_ deviceID: AudioObjectID) -> Bool {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyStreamConfiguration,
            mScope: kAudioDevicePropertyScopeInput,
            mElement: kAudioObjectPropertyElementMain
        )
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(deviceID, &address, 0, nil, &size) == noErr, size > 0 else {
            return false
        }
        let raw = UnsafeMutableRawPointer.allocate(
            byteCount: Int(size),
            alignment: MemoryLayout<AudioBufferList>.alignment
        )
        defer { raw.deallocate() }
        guard AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, raw) == noErr else { return false }
        let list = UnsafeMutableAudioBufferListPointer(raw.assumingMemoryBound(to: AudioBufferList.self))
        var channels: UInt32 = 0
        for buffer in list {
            channels += buffer.mNumberChannels
        }
        return channels > 0
    }

    private static func defaultDevice(_ selector: AudioObjectPropertySelector) -> AudioObjectID? {
        var deviceID = AudioObjectID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioObjectID>.size)
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, &deviceID) == noErr,
              deviceID != AudioObjectID(kAudioObjectUnknown) else {
            return nil
        }
        return deviceID
    }

    /// Every device that can capture audio, built-in first, then by name.
    public static func availableInputs() -> [AudioInputDeviceInfo] {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var size: UInt32 = 0
        let system = AudioObjectID(kAudioObjectSystemObject)
        guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr, size > 0 else { return [] }
        let count = Int(size) / MemoryLayout<AudioObjectID>.size
        var ids = [AudioObjectID](repeating: 0, count: count)
        guard AudioObjectGetPropertyData(system, &address, 0, nil, &size, &ids) == noErr else { return [] }

        var out: [AudioInputDeviceInfo] = []
        for id in ids where hasInputChannels(id) {
            guard let uid = stringProperty(id, selector: kAudioDevicePropertyDeviceUID), !uid.isEmpty else { continue }
            let name = stringProperty(id, selector: kAudioObjectPropertyName) ?? "Microphone"
            let transport = transportType(id)
            // Aggregate and virtual devices (including Benson's own echo-cancellation tap) are not microphones.
            if transport == kAudioDeviceTransportTypeAggregate || transport == kAudioDeviceTransportTypeVirtual {
                continue
            }
            out.append(AudioInputDeviceInfo(
                deviceID: id,
                uid: uid,
                name: name,
                isBuiltIn: transport == kAudioDeviceTransportTypeBuiltIn,
                isBluetooth: transport == kAudioDeviceTransportTypeBluetooth || transport == kAudioDeviceTransportTypeBluetoothLE
            ))
        }
        return out.sorted { lhs, rhs in
            if lhs.isBuiltIn != rhs.isBuiltIn { return lhs.isBuiltIn }
            return lhs.name.localizedCaseInsensitiveCompare(rhs.name) == .orderedAscending
        }
    }

    public static func defaultInputUID() -> String? {
        guard let id = defaultDevice(kAudioHardwarePropertyDefaultInputDevice) else { return nil }
        return stringProperty(id, selector: kAudioDevicePropertyDeviceUID)
    }

    public static func defaultInputDeviceID() -> UInt32? {
        defaultDevice(kAudioHardwarePropertyDefaultInputDevice)
    }

    public static func isDefaultOutputBluetooth() -> Bool {
        guard let id = defaultDevice(kAudioHardwarePropertyDefaultOutputDevice) else { return false }
        let transport = transportType(id)
        return transport == kAudioDeviceTransportTypeBluetooth || transport == kAudioDeviceTransportTypeBluetoothLE
    }

    /// Resolves against the live hardware.
    public static func resolveLive(preferredUID: String, preferBuiltInWithBluetooth: Bool) -> Resolution {
        // The common case (no override configured) makes no Core Audio calls at all.
        if preferredUID.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && !preferBuiltInWithBluetooth {
            return .followSystemDefault
        }
        return resolve(
            devices: availableInputs(),
            preferredUID: preferredUID,
            preferBuiltInWithBluetooth: preferBuiltInWithBluetooth,
            outputIsBluetooth: isDefaultOutputBluetooth(),
            defaultInputUID: defaultInputUID()
        )
    }
}

/// Whether some app is playing audio through the Mac's speakers right now, answered without any
/// permission prompt. It reports "audio is playing", not how loud it is: measuring loudness needs
/// the system-audio tap, which asks for audio-capture permission. It backs the opt-in
/// "require the wake word while media plays" setting.
public enum SystemMediaActivity {

    private static let cache = OSAllocatedUnfairLock<(at: CFAbsoluteTime, value: Bool)>(initialState: (0, false))
    /// 'vmvc': the output device's main volume as shown by the system volume slider.
    private static let virtualMainVolumeSelector: AudioObjectPropertySelector = 0x766D_7663

    /// Pure decision: media can leak into the mic only when something is playing, through
    /// speakers (not headphones), with the volume up.
    public static func isAudibleThroughSpeakers(
        outputRunning: Bool,
        outputIsHeadphones: Bool,
        outputVolume: Float?,
        outputMuted: Bool
    ) -> Bool {
        guard outputRunning, !outputIsHeadphones, !outputMuted else { return false }
        if let outputVolume, outputVolume < 0.06 { return false }
        return true
    }

    private static func uint32Property(
        _ deviceID: AudioObjectID,
        selector: AudioObjectPropertySelector,
        scope: AudioObjectPropertyScope
    ) -> UInt32? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: scope,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectHasProperty(deviceID, &address) else { return nil }
        var value: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &value) == noErr else { return nil }
        return value
    }

    private static func float32Property(
        _ deviceID: AudioObjectID,
        selector: AudioObjectPropertySelector,
        scope: AudioObjectPropertyScope
    ) -> Float? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: scope,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectHasProperty(deviceID, &address) else { return nil }
        var value: Float32 = 0
        var size = UInt32(MemoryLayout<Float32>.size)
        guard AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &value) == noErr else { return nil }
        return value
    }

    /// Live answer, cached for one second so the transcript handler can ask on every tick.
    public static func isLikelyPlayingThroughSpeakers(now: CFAbsoluteTime = CFAbsoluteTimeGetCurrent()) -> Bool {
        let cached = cache.withLock { $0 }
        if now - cached.at < 1.0 { return cached.value }

        var deviceID = AudioObjectID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioObjectID>.size)
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var value = false
        if AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, &deviceID) == noErr,
           deviceID != AudioObjectID(kAudioObjectUnknown) {
            let running = (uint32Property(
                deviceID,
                selector: kAudioDevicePropertyDeviceIsRunningSomewhere,
                scope: kAudioObjectPropertyScopeGlobal
            ) ?? 0) != 0
            let muted = (uint32Property(
                deviceID,
                selector: kAudioDevicePropertyMute,
                scope: kAudioDevicePropertyScopeOutput
            ) ?? 0) != 0
            let volume = float32Property(
                deviceID,
                selector: virtualMainVolumeSelector,
                scope: kAudioDevicePropertyScopeOutput
            )
            value = isAudibleThroughSpeakers(
                outputRunning: running,
                outputIsHeadphones: WakeAndSTTManager.isOutputHeadphonesOrBluetooth(),
                outputVolume: volume,
                outputMuted: muted
            )
        }
        let resolved = value
        cache.withLock { $0 = (now, resolved) }
        return resolved
    }
}
