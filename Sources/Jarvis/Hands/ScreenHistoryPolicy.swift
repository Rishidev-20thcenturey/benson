import CoreGraphics
import Foundation

/// Compressed JPEG keyframe stored inside the rolling 10-second screen history ring buffer (~30-60 KB each).
public struct ScreenHistoryKeyframe: Sendable {
    public let capturedAt: Double
    public let dHash: UInt64
    public let jpegData: Data
    public let width: Int
    public let height: Int
    public let excludedAppsKey: String

    public init(
        capturedAt: Double,
        dHash: UInt64,
        jpegData: Data,
        width: Int,
        height: Int,
        excludedAppsKey: String
    ) {
        self.capturedAt = capturedAt
        self.dHash = dHash
        self.jpegData = jpegData
        self.width = width
        self.height = height
        self.excludedAppsKey = excludedAppsKey
    }
}

/// Stitched multi-frame contact-sheet JPEG synthesized on demand from the rolling 10-second ring buffer.
public struct ScreenFilmstrip: Sendable {
    public let jpegData: Data
    public let encodedSize: CGSize
    public let frameCount: Int
    public let spanSeconds: Double
    public let tileLabels: [String]
    public let redactedCount: Int
    public let stitchMs: Int

    public init(
        jpegData: Data,
        encodedSize: CGSize,
        frameCount: Int,
        spanSeconds: Double,
        tileLabels: [String],
        redactedCount: Int,
        stitchMs: Int
    ) {
        self.jpegData = jpegData
        self.encodedSize = encodedSize
        self.frameCount = frameCount
        self.spanSeconds = spanSeconds
        self.tileLabels = tileLabels
        self.redactedCount = redactedCount
        self.stitchMs = stitchMs
    }
}

public struct ScreenFilmstripTileLayout: Sendable, Equatable {
    public let index: Int
    public let rect: CGRect

    public init(index: Int, rect: CGRect) {
        self.index = index
        self.rect = rect
    }
}

public struct ScreenFilmstripGridLayout: Sendable, Equatable {
    public let canvasSize: CGSize
    public let columns: Int
    public let rows: Int
    public let tiles: [ScreenFilmstripTileLayout]

    public init(canvasSize: CGSize, columns: Int, rows: Int, tiles: [ScreenFilmstripTileLayout]) {
        self.canvasSize = canvasSize
        self.columns = columns
        self.rows = rows
        self.tiles = tiles
    }
}

/// Pure policy for the rolling 10-second local screen keyframe ring buffer and on-demand filmstrip grid.
/// Keeps total RAM under ~0.6 MB (max 10 small compressed JPEGs) and adds $0 cost on normal turns.
public enum ScreenHistoryPolicy {
    public static let maxFrames: Int = 10
    public static let maxAgeSeconds: Double = 10.0
    public static let minWindowSeconds: Double = 2.0
    public static let minCaptureIntervalSeconds: Double = 1.0
    public static let maxStaticIntervalSeconds: Double = 3.5
    public static let minChangeHammingBits: Int = 3
    public static let maxFilmstripTiles: Int = 6
    public static let keyframeMaxWidth: Int = 640
    public static let keyframeJPEGQuality: CGFloat = 0.62
    public static let filmstripMaxWidth: Int = 1280
    public static let filmstripJPEGQuality: CGFloat = 0.65

    public static func clampedWindowSeconds(_ requested: Int?) -> Double {
        let raw = Double(requested ?? Int(maxAgeSeconds))
        return min(maxAgeSeconds, max(minWindowSeconds, raw))
    }

    /// Returns `true` when the live capture loop should append a compressed keyframe to the 10-second ring.
    /// Throttled to at most 1/sec when pixels change, or once every 3.5s while static so idle screens do ~0 work.
    public static func shouldRecordKeyframe(
        lastRecordedAt: Double?,
        lastDHash: UInt64?,
        now: Double,
        currentDHash: UInt64
    ) -> Bool {
        guard let lastRecordedAt else { return true }
        let elapsed = now - lastRecordedAt
        if elapsed < minCaptureIntervalSeconds { return false }
        if elapsed >= maxStaticIntervalSeconds { return true }
        guard let lastDHash, lastDHash != 0, currentDHash != 0 else { return true }
        return (lastDHash ^ currentDHash).nonzeroBitCount >= minChangeHammingBits
    }

    /// Evicts keyframes older than `maxAgeSeconds` and caps the ring strictly to the newest `maxFrames`.
    public static func pruneKeyframes(_ frames: [ScreenHistoryKeyframe], now: Double) -> [ScreenHistoryKeyframe] {
        var kept = frames.filter { frame in
            let age = now - frame.capturedAt
            return age >= -1.0 && age <= maxAgeSeconds
        }
        if kept.count > maxFrames {
            kept.removeFirst(kept.count - maxFrames)
        }
        return kept
    }

    /// Selects up to `maxTiles` (2 to 6) keyframes across `windowSeconds`, always keeping oldest & newest
    /// and preferring visually distinct frames inside intermediate buckets.
    public static func selectFilmstripEntries(
        timestamps: [Double],
        dHashes: [UInt64],
        now: Double,
        windowSeconds: Double = maxAgeSeconds,
        maxTiles: Int = maxFilmstripTiles
    ) -> [(index: Int, label: String)] {
        guard timestamps.count == dHashes.count, !timestamps.isEmpty else { return [] }
        let clampedWindow = min(maxAgeSeconds, max(minWindowSeconds, windowSeconds))
        let cap = min(maxFilmstripTiles, max(2, maxTiles))

        var eligible: [Int] = []
        eligible.reserveCapacity(timestamps.count)
        for i in 0..<timestamps.count {
            let age = now - timestamps[i]
            if age >= -0.5 && age <= clampedWindow + 0.5 {
                eligible.append(i)
            }
        }
        guard eligible.count >= 2 else { return [] }

        let chosenIndices: [Int]
        if eligible.count <= cap {
            chosenIndices = eligible
        } else {
            var picks: [Int] = [eligible[0]]
            let interiorCount = cap - 2
            let span = eligible.count - 2
            var prevHash = dHashes[eligible[0]]
            for slot in 0..<interiorCount {
                let startOffset = 1 + (slot * span) / interiorCount
                let endOffset = max(startOffset + 1, 1 + ((slot + 1) * span) / interiorCount)
                let hi = min(eligible.count - 1, endOffset)
                var bestIdx = eligible[startOffset]
                var bestScore = -1
                for pos in startOffset..<hi {
                    let cand = eligible[pos]
                    let score = (prevHash ^ dHashes[cand]).nonzeroBitCount
                    if score > bestScore {
                        bestScore = score
                        bestIdx = cand
                    }
                }
                picks.append(bestIdx)
                prevHash = dHashes[bestIdx]
            }
            picks.append(eligible[eligible.count - 1])
            chosenIndices = picks
        }

        return chosenIndices.enumerated().map { pos, idx in
            let age = max(0.0, now - timestamps[idx])
            let isLast = (pos == chosenIndices.count - 1)
            let label = (isLast && age < 1.2) ? "Now" : "-\(max(1, Int(age.rounded())))s"
            return (idx, label)
        }
    }

    /// Computes a compact `2x1`, `2x2`, or `3x2` grid layout capped to `maxCanvasWidth` (default 1280px).
    public static func computeGridLayout(
        tileCount: Int,
        sourceWidth: Int,
        sourceHeight: Int,
        maxCanvasWidth: Int = filmstripMaxWidth,
        padding: Int = 6
    ) -> ScreenFilmstripGridLayout? {
        guard tileCount >= 2, sourceWidth > 0, sourceHeight > 0 else { return nil }
        let clampedCount = min(maxFilmstripTiles, tileCount)
        let columns: Int
        let rows: Int
        if clampedCount == 2 {
            columns = 2; rows = 1
        } else if clampedCount <= 4 {
            columns = 2; rows = 2
        } else {
            columns = 3; rows = 2
        }

        let maxTileW = max(160, (maxCanvasWidth - padding * (columns + 1)) / columns)
        let tileW = min(max(160, sourceWidth), maxTileW)
        let tileH = max(90, Int((Double(tileW) * Double(sourceHeight) / Double(sourceWidth)).rounded()))

        let canvasW = columns * tileW + padding * (columns + 1)
        let canvasH = rows * tileH + padding * (rows + 1)

        var tiles: [ScreenFilmstripTileLayout] = []
        tiles.reserveCapacity(clampedCount)
        for i in 0..<clampedCount {
            let col = i % columns
            let row = i / columns
            let x = padding + col * (tileW + padding)
            let y = padding + row * (tileH + padding)
            tiles.append(ScreenFilmstripTileLayout(
                index: i,
                rect: CGRect(x: x, y: y, width: tileW, height: tileH)
            ))
        }
        return ScreenFilmstripGridLayout(
            canvasSize: CGSize(width: canvasW, height: canvasH),
            columns: columns,
            rows: rows,
            tiles: tiles
        )
    }

    /// True when a Turn-1 user command asks about recent screen motion, videos, loading, or vanished popups
    /// WITHOUT requesting a direct pixel click/edit/navigation action (so clicking never loses full-res coords).
    public static func shouldAutoAttachFilmstripOnTurn1(command: String) -> Bool {
        let cleaned = command
            .replacingOccurrences(of: "’", with: "'")
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .lowercased()
        guard !cleaned.isEmpty, cleaned.count <= 220 else { return false }
        let padded = " \(cleaned) "

        let directActionExclusions = [
            " click ", " tap ", " press ", " type ", " open ", " close ", " scroll ",
            " drag ", " delete ", " send ", " reply ", " compose ", " go to ", " navigate ",
            " circle ", " highlight ", " underline ", " draw ", " arrow "
        ]
        if directActionExclusions.contains(where: { padded.contains($0) }) {
            return false
        }

        let temporalCues = [
            "what just happened", "what happened just now", "what happened",
            "just happened", "what was that", "what popped up", "what just popped up",
            "what flashed", "what just flashed", "what disappeared", "what just disappeared",
            "what changed", "just changed", "a second ago", "few seconds ago",
            "last few seconds", "last 10 seconds", "last ten seconds", "moment ago",
            "what moved", "what is happening in this video", "what's happening in this video",
            "whats happening in this video", "what is happening on screen",
            "what's happening on screen", "whats happening on screen", "watch this",
            "did that finish", "did it finish", "is it still loading", "is that still loading",
            "has anything changed", "what did it just"
        ]
        return temporalCues.contains { cleaned.contains($0) }
    }

    public static func turnPromptNote(for filmstrip: ScreenFilmstrip) -> String {
        let span = max(1, Int(filmstrip.spanSeconds.rounded()))
        let labels = filmstrip.tileLabels.joined(separator: ", ")
        var line = "RECENT SCREEN FILMSTRIP ATTACHED (\(filmstrip.frameCount) frames across last \(span)s, \(Int(filmstrip.encodedSize.width))x\(Int(filmstrip.encodedSize.height)) px, tiles left-to-right top-to-bottom: \(labels)): This is a time-series contact sheet showing recent screen motion and changes, NOT clickable pixel coordinates. If you need to click by coordinates, use press(label) or set need_screenshot:true for a full-res clickable screenshot."
        if filmstrip.redactedCount > 0 {
            line += " [Privacy Shield locally redacted \(filmstrip.redactedCount) sensitive box(es).]"
        }
        return line
    }
}
