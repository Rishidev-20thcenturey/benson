import Foundation
import SwiftUI

/// The models Benson can download to this Mac, where each one lives, and how much space it uses.
enum LocalModelKind: String, CaseIterable, Identifiable, Sendable {
    case parakeetV2
    case parakeetUltra
    case silero
    case smartTurn
    case voiceID
    case echoCancellation

    var id: String { rawValue }

    var name: String {
        switch self {
        case .parakeetV2: return "Voice pack: Parakeet v2"
        case .parakeetUltra: return "Voice pack: Parakeet Ultra"
        case .silero: return "Smart speech detection"
        case .smartTurn: return "Smart turn detection"
        case .voiceID: return "Voice ID"
        case .echoCancellation: return "Echo cancellation"
        }
    }

    var purpose: String {
        switch self {
        case .parakeetV2: return "Accurate English speech recognition."
        case .parakeetUltra: return "Accurate speech recognition in 25 languages."
        case .silero: return "Silero VAD. Tells speech from keyboard clicks and noise."
        case .smartTurn: return "Smart Turn v3.2. Hears when you have finished a thought."
        case .voiceID: return "Recognizes your voice so Benson only acts on you."
        case .echoCancellation: return "LocalVQE. Hears you over media from the speakers."
        }
    }

    /// The approximate download, shown before a model is on disk.
    var approximateDownload: String {
        switch self {
        case .parakeetV2, .parakeetUltra: return "about 630 MB"
        case .silero: return "about 2 MB"
        case .smartTurn: return "about 16 MB"
        case .voiceID: return "about 8 MB"
        case .echoCancellation: return "about 19 MB"
        }
    }

    var symbol: String {
        switch self {
        case .parakeetV2, .parakeetUltra: return "waveform"
        case .silero: return "ear"
        case .smartTurn: return "arrow.turn.down.left"
        case .voiceID: return "person.wave.2"
        case .echoCancellation: return "speaker.wave.2"
        }
    }

    var parakeetChoice: ParakeetModelChoice? {
        switch self {
        case .parakeetV2: return .englishV2
        case .parakeetUltra: return .multilingualUltra
        default: return nil
        }
    }

    var searchEntry: SettingsSearchEntry {
        switch self {
        case .parakeetV2, .parakeetUltra: return SettingsIndex.localVoicePack
        case .silero: return SettingsIndex.localSilero
        case .smartTurn: return SettingsIndex.localSmartTurn
        case .voiceID: return SettingsIndex.localVoiceID
        case .echoCancellation: return SettingsIndex.localEchoCancellation
        }
    }

    /// The file or folder that holds the model, the same one its delete action removes.
    var location: URL? {
        switch self {
        case .parakeetV2: return ParakeetLocalSTT.cacheDirectory(for: .englishV2)
        case .parakeetUltra: return ParakeetLocalSTT.cacheDirectory(for: .multilingualUltra)
        case .silero: return SileroVADController.cachedModelURL()
        case .smartTurn: return SmartTurnController.cachedModelDirectory()?.deletingLastPathComponent()
        case .voiceID: return SpeakerVerifierController.cachedModelURL()
        case .echoCancellation: return SpeechEnhancerController.cachedModelURL()
        }
    }
}

/// Disk-size helpers (pure, so they can be tested with a temporary folder).
enum LocalModelDisk {
    /// Total allocated size of a file or folder in bytes, or 0 when it does not exist.
    static func sizeOnDisk(at url: URL?, fileManager: FileManager = .default) -> Int64 {
        guard let url else { return 0 }
        var isDirectory: ObjCBool = false
        guard fileManager.fileExists(atPath: url.path, isDirectory: &isDirectory) else { return 0 }
        let keys: Set<URLResourceKey> = [.totalFileAllocatedSizeKey, .fileAllocatedSizeKey, .fileSizeKey, .isRegularFileKey]
        func size(of file: URL) -> Int64 {
            guard let values = try? file.resourceValues(forKeys: keys) else { return 0 }
            if values.isRegularFile == false { return 0 }
            return Int64(values.totalFileAllocatedSize ?? values.fileAllocatedSize ?? values.fileSize ?? 0)
        }
        guard isDirectory.boolValue else { return size(of: url) }
        guard let enumerator = fileManager.enumerator(at: url, includingPropertiesForKeys: Array(keys)) else { return 0 }
        var total: Int64 = 0
        for case let file as URL in enumerator {
            total += size(of: file)
        }
        return total
    }

    /// "612 MB", "2.1 MB", "Zero KB".
    static func formatted(_ bytes: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
    }
}

/// Reserved spot on the Local Models page for the experimental local click model
/// (Swooplet-Omni-2B). The branch that adds the model turns `isAvailable` on, fills in the search
/// entries and credit line, and gives `LocalClickModelSection` its toggle, download progress and
/// delete button. Until then the page shows nothing for it.
enum LocalClickModelSlot {
    static let isAvailable = false
    static let searchEntries: [SettingsSearchEntry] = []
    /// Shown under Credits on the About page once the model ships.
    static let creditLine: String? = nil
}

/// The section the local click model drops into, after the speech models on Local Models.
struct LocalClickModelSection: View {
    @ObservedObject var appState: AppState

    var body: some View {
        EmptyView()
    }
}
