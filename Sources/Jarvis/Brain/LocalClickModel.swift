import CoreGraphics
import Foundation

// Pure pieces of the optional local click model (Swooplet-Omni-2B, run by a bundled llama-server):
// prompt building, answer parsing, confidence from token probabilities, grid mapping, snapping and
// the gates that decide when its answer is used. Nothing here touches the screen, the network or a
// process, so all of it is unit-tested.
//
// The prompt format and the answer grammar come from the model card on Hugging Face
// (https://huggingface.co/kareemgameel/Swooplet-Omni-2B). This client is written from that card only.

/// Which files make up the model, where they come from and who made it.
public enum LocalClickModelInfo {
    public static let repoID = "kareemgameel/Swooplet-Omni-2B"
    /// Pinned Hugging Face revision, so the files never change under Benson.
    public static let revision = "0f8d064e60c59f5667f71f74227ac145b0d3e4b9"
    public static let displayName = "Swooplet-Omni-2B"

    public struct File: Sendable, Equatable {
        public let name: String
        /// SHA-256 from the Hugging Face API (`lfs.oid`) at `revision`. The API is asked again before a
        /// download; these values are the fallback when it cannot be reached (reusing a local copy offline).
        public let sha256: String
        public let size: Int64
    }

    public static let weights = File(
        name: "Swooplet-Omni-2B.Q4_K_M.gguf",
        sha256: "87e863020ea6678a1ad8ff6458591e38930f008ce353d1fdbed2e1b8b9c2e05b",
        size: 1_099_635_040
    )
    public static let projector = File(
        name: "Swooplet-Omni-2B.mmproj-Q4_K_M.gguf",
        sha256: "2fcbe4b22db0732dbf5dd7216a1c952835a5d5f13aab9ee3b4bcddc83310c6df",
        size: 291_594_400
    )
    public static var files: [File] { [weights, projector] }
    public static var totalBytes: Int64 { files.reduce(0) { $0 + $1.size } }

    /// Small licence files kept next to the model, as its NOTICE asks. Not LFS: checked by git blob hash.
    public static let noticeFiles: [(name: String, gitBlobSHA1: String)] = [
        ("LICENSE", "25e731c697c4fe4c52ee654cedf7106a827748d2"),
        ("NOTICE.txt", "2decd7e5cd952f93a24dbecd265f69bb971a5943")
    ]

    public static let credit = "Local click model: Swooplet-Omni-2B by Kareem Gameel, built on Liquid AI's LFM3-Omni-2B (LFM Open License)"

    public static func downloadURL(for fileName: String) -> URL {
        URL(string: "https://huggingface.co/\(repoID)/resolve/\(revision)/\(fileName)")!
    }

    public static var treeAPIURL: URL {
        URL(string: "https://huggingface.co/api/models/\(repoID)/tree/\(revision)")!
    }

    /// Reads `lfs.oid` (SHA-256) and size per file from the Hugging Face tree API response.
    public static func parseTreeAPI(_ data: Data) -> [String: (sha256: String, size: Int64)] {
        guard let entries = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]] else { return [:] }
        var out: [String: (sha256: String, size: Int64)] = [:]
        for entry in entries {
            guard let path = entry["path"] as? String,
                  let lfs = entry["lfs"] as? [String: Any],
                  let oid = lfs["oid"] as? String else { continue }
            let size = (lfs["size"] as? NSNumber)?.int64Value ?? -1
            let hex = oid.lowercased()
            guard hex.count == 64, hex.allSatisfy({ $0.isHexDigit }) else { continue }
            out[path] = (hex, size)
        }
        return out
    }
}

// MARK: - Prompts

public enum LocalClickPrompt {
    public static let systemText = "You control the computer. Answer only with actions."

    private static func wrap(_ userContent: String) -> String {
        "<|im_start|>system\n\(systemText)<|im_end|>\n<|im_start|>user\n\(userContent)<|im_end|>\n<|im_start|>assistant\n<think></think>"
    }

    /// List mode: numbered elements, then what the person said. The answer names a number ("click 004").
    public static func list(lines: [String], said: String) -> String {
        wrap("On screen:\n\(lines.joined(separator: "\n"))\n\nThe person said: \(clean(said))")
    }

    /// Screenshot mode: the picture takes the place of the list. The answer is a point on a 0-999 grid.
    public static func screenshot(mediaMarker: String, said: String) -> String {
        wrap("\(mediaMarker)\n\nThe person said: \(clean(said))")
    }

    /// Text that goes into a prompt (screen labels, the command) is one plain line: no control characters,
    /// no chat-template tokens and no media markers, so on-screen text cannot end the turn or inject an image.
    public static func clean(_ text: String, maxLength: Int = 160) -> String {
        var s = String(text.unicodeScalars.map { scalar -> Character in
            CharacterSet.controlCharacters.contains(scalar) || CharacterSet.newlines.contains(scalar)
                ? " " : Character(scalar)
        })
        for token in ["<|", "|>", "<__", "__>"] {
            s = s.replacingOccurrences(of: token, with: " ")
        }
        s = s.split(whereSeparator: { $0 == " " || $0 == "\t" }).joined(separator: " ")
        if s.count > maxLength { s = String(s.prefix(maxLength)) }
        return s.trimmingCharacters(in: .whitespaces)
    }

    /// The command for a planner `press` step, phrased the way people talk to the model.
    public static func spokenCommand(label: String, role: String?, near: String?) -> String {
        var words = "click "
        let cleanLabel = clean(label, maxLength: 80)
        let roleWord = role.map { LocalClickList.roleWord(for: $0, fallback: "") } ?? ""
        if !roleWord.isEmpty, !cleanLabel.lowercased().contains(roleWord) {
            words += "the \(cleanLabel) \(roleWord)"
        } else {
            words += cleanLabel
        }
        if let near, !clean(near).isEmpty {
            words += " next to \(clean(near, maxLength: 60))"
        }
        return words
    }
}

// MARK: - The on-screen list

public struct LocalClickListItem: Sendable, Equatable {
    /// The number shown to the model (1-based, printed as three digits).
    public let number: Int
    public let nodeID: Int
    public let line: String
}

public enum LocalClickList {
    public static let maxItems = 60
    private static let maxTitleLength = 60

    /// Plain role words for the list. "button", "field" and "app" are the words the model card shows.
    public static func roleWord(for axRole: String, fallback: String = "item") -> String {
        switch TargetResolver.normalizedRole(axRole) {
        case "button", "menubutton", "toolbarbutton", "disclosuretriangle", "incrementor": return "button"
        case "popupbutton": return "popup button"
        case "textfield", "textarea", "searchfield", "securetextfield", "combobox", "field", "input": return "field"
        case "checkbox": return "checkbox"
        case "switch", "toggle": return "switch"
        case "radiobutton", "radio": return "radio button"
        case "tab", "tabbutton": return "tab"
        case "menuitem", "menubaritem": return "menu item"
        case "link": return "link"
        case "slider": return "slider"
        case "row", "outlinerow": return "row"
        case "cell": return "cell"
        case "statictext", "text": return "text"
        case "image": return "image"
        case "dockitem", "applicationdockitem": return "app"
        default: return fallback
        }
    }

    private static func label(for node: AXNodeSnapshot) -> String {
        let title = LocalClickPrompt.clean(node.title, maxLength: maxTitleLength)
        if !title.isEmpty { return title }
        return LocalClickPrompt.clean(node.value ?? "", maxLength: maxTitleLength)
    }

    /// Builds the numbered list from an accessibility snapshot in reading order (top to bottom, then left
    /// to right). Elements without a size, or without a label and an interactive role, are left out.
    /// Every id in `mustInclude` stays in the list even when it is longer than `maxItems`.
    public static func build(
        from elements: [AXNodeSnapshot],
        mustInclude: Set<Int> = [],
        maxItems: Int = LocalClickList.maxItems
    ) -> [LocalClickListItem] {
        let usable = elements.filter { el in
            el.w > 0 && el.h > 0 && (!label(for: el).isEmpty || TargetResolver.isInteractive(role: el.role))
        }
        let ordered = usable.sorted { a, b in
            let rowA = a.y / 8, rowB = b.y / 8
            if rowA != rowB { return rowA < rowB }
            if a.x != b.x { return a.x < b.x }
            return a.id < b.id
        }
        var picked: [AXNodeSnapshot] = []
        let limit = max(1, min(maxItems, 999))
        let required = ordered.filter { mustInclude.contains($0.id) }
        var budget = max(0, limit - required.count)
        for el in ordered {
            if mustInclude.contains(el.id) {
                picked.append(el)
            } else if budget > 0 {
                picked.append(el)
                budget -= 1
            }
        }
        return picked.prefix(999).enumerated().map { index, el in
            let number = index + 1
            let role = roleWord(for: el.role)
            let text = label(for: el)
            let prefix = String(format: "%03d", number) + " " + role
            let line = text.isEmpty ? prefix : prefix + " " + text
            return LocalClickListItem(number: number, nodeID: el.id, line: line)
        }
    }
}

// MARK: - Answers

public enum LocalClickVerb: String, Sendable, Equatable {
    case click, double, right
}

public enum LocalClickAnswer: Sendable, Equatable {
    /// `click 002`: the element with that number in the list.
    case item(LocalClickVerb, number: Int)
    /// `click 412 087`: a point on the screenshot, 0 to 999 across and down.
    case point(LocalClickVerb, x: Int, y: Int)
    /// The target is not in the list: ask again with a screenshot.
    case look
    /// Not a command, or the sentence is not finished.
    case wait
    /// A well-formed action that is not a click (`key save`, `type ...`, `scroll down 5`).
    case other(String)
}

public struct LocalClickParsed: Sendable, Equatable {
    public let answer: LocalClickAnswer
    /// The model wrote more than one line (usually `next ...`): the command was more than one step.
    public let hasMoreSteps: Bool
}

public enum LocalClickParser {
    private static let otherVerbs: Set<String> = [
        "type", "key", "scroll", "show", "drag", "set", "cell", "window", "write", "tell", "next", "move", "hover"
    ]

    private static func threeDigits(_ s: Substring) -> Int? {
        guard s.count == 3, s.allSatisfy({ $0.isASCII && $0.isNumber }) else { return nil }
        return Int(s)
    }

    /// Parses the model's answer. Returns nil for empty or malformed output.
    public static func parse(_ raw: String) -> LocalClickParsed? {
        let lines = raw
            .split(whereSeparator: \.isNewline)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
        guard let first = lines.first, first.count <= 200 else { return nil }
        let more = lines.count > 1
        let parts = first.split(separator: " ", omittingEmptySubsequences: true)
        guard let head = parts.first?.lowercased() else { return nil }

        if let verb = LocalClickVerb(rawValue: head) {
            if parts.count == 2, let n = threeDigits(parts[1]), n >= 1 {
                return LocalClickParsed(answer: .item(verb, number: n), hasMoreSteps: more)
            }
            if parts.count == 3, let x = threeDigits(parts[1]), let y = threeDigits(parts[2]) {
                return LocalClickParsed(answer: .point(verb, x: x, y: y), hasMoreSteps: more)
            }
            return nil
        }
        if parts.count == 1 && head == "look" { return LocalClickParsed(answer: .look, hasMoreSteps: more) }
        if parts.count == 1 && head == "wait" { return LocalClickParsed(answer: .wait, hasMoreSteps: more) }
        if otherVerbs.contains(head) { return LocalClickParsed(answer: .other(first), hasMoreSteps: more) }
        return nil
    }
}

// MARK: - Confidence from token probabilities

/// One generated token with its probability and the top alternatives llama-server reported (`n_probs`).
public struct LocalClickToken: Sendable, Equatable {
    public struct Alternative: Sendable, Equatable {
        public let text: String
        public let prob: Double
        public init(text: String, prob: Double) {
            self.text = text
            self.prob = prob
        }
    }

    public let text: String
    public let prob: Double
    public let alternatives: [Alternative]

    public init(text: String, prob: Double, alternatives: [Alternative] = []) {
        self.text = text
        self.prob = prob
        self.alternatives = alternatives
    }
}

public enum LocalClickConfidence {
    /// Probability of the whole answer: the product of its token probabilities.
    public static func answerProbability(_ tokens: [LocalClickToken]) -> Double {
        guard !tokens.isEmpty else { return 0 }
        return tokens.reduce(1.0) { $0 * min(1, max(0, $1.prob)) }
    }

    /// How widely the probability of a coordinate token is spread over nearby values: the
    /// probability-weighted standard deviation of the numeric alternatives, in grid units.
    /// A sharp answer has a spread of about 5; a guess at something that is not there, 15 or more.
    public static func coordinateSpread(_ token: LocalClickToken) -> Double? {
        var seen = Set<String>()
        var values: [(v: Double, w: Double)] = []
        let all = [LocalClickToken.Alternative(text: token.text, prob: token.prob)] + token.alternatives
        for alt in all {
            let t = alt.text.trimmingCharacters(in: .whitespaces)
            guard !t.isEmpty, t.allSatisfy({ $0.isASCII && $0.isNumber }), let v = Double(t), !seen.contains(t) else { continue }
            seen.insert(t)
            values.append((v, max(0, alt.prob)))
        }
        let total = values.reduce(0) { $0 + $1.w }
        guard total > 0 else { return nil }
        let mean = values.reduce(0) { $0 + $1.v * $1.w } / total
        let variance = values.reduce(0) { $0 + $1.w * ($1.v - mean) * ($1.v - mean) } / total
        return variance.squareRoot()
    }

    /// Maps a spread to 0...1: 1 when sharp, 0.5 at `scale`, falling quickly after it.
    public static func spreadConfidence(_ spread: Double, scale: Double) -> Double {
        guard spread.isFinite, scale > 0 else { return 0 }
        let r = spread / scale
        return 1.0 / (1.0 + r * r)
    }

    /// Confidence of a screenshot answer (`click X Y`): the lowest of the action word's probability and
    /// the sharpness of each coordinate. Falls back to the answer probability when the coordinates are
    /// not single tokens.
    public static func pointConfidence(_ tokens: [LocalClickToken], spreadScale: Double) -> Double {
        guard let verb = tokens.first(where: { !$0.text.trimmingCharacters(in: .whitespaces).isEmpty }) else { return 0 }
        let numeric = tokens.filter { tok in
            let t = tok.text.trimmingCharacters(in: .whitespaces)
            return !t.isEmpty && t.allSatisfy { $0.isASCII && $0.isNumber }
        }
        guard numeric.count == 2,
              numeric.allSatisfy({ $0.text.trimmingCharacters(in: .whitespaces).count == 3 }) else {
            return answerProbability(tokens)
        }
        var conf = verb.prob
        for tok in numeric {
            guard let spread = coordinateSpread(tok) else { return 0 }
            conf = min(conf, spreadConfidence(spread, scale: spreadScale))
        }
        return conf
    }
}

// MARK: - Grid mapping

public enum LocalClickGrid {
    /// Global screen point (logical, top-left origin) for a 0-999 grid answer on an image that shows
    /// exactly `rect`. The pixel density of the image does not matter: the grid is relative to the image.
    public static func point(x: Int, y: Int, in rect: CGRect) -> CGPoint {
        let gx = CGFloat(min(max(x, 0), 999))
        let gy = CGFloat(min(max(y, 0), 999))
        return CGPoint(
            x: rect.minX + (gx + 0.5) / 1000.0 * rect.width,
            y: rect.minY + (gy + 0.5) / 1000.0 * rect.height
        )
    }

    /// The close-up region: `fraction` of the display in each direction, centred on `center` and moved
    /// inside the display when it would stick out.
    public static func closeUpRect(around center: CGPoint, display: CGRect, fraction: CGFloat) -> CGRect {
        let f = min(max(fraction, 0.05), 1)
        let w = (display.width * f).rounded()
        let h = (display.height * f).rounded()
        let x = min(max(display.minX, center.x - w / 2), display.maxX - w)
        let y = min(max(display.minY, center.y - h / 2), display.maxY - h)
        return CGRect(x: x, y: y, width: w, height: h)
    }

    /// Pixel rectangle inside a capture of `display` (top-left origin) that shows `logical`.
    /// `imagePixelSize` is the size of the captured image, so Retina (2x) and scaled modes both work.
    public static func pixelRect(forLogical logical: CGRect, display: CGRect, imagePixelSize: CGSize) -> CGRect {
        guard display.width > 0, display.height > 0 else { return .zero }
        let sx = imagePixelSize.width / display.width
        let sy = imagePixelSize.height / display.height
        let r = CGRect(
            x: ((logical.minX - display.minX) * sx).rounded(),
            y: ((logical.minY - display.minY) * sy).rounded(),
            width: (logical.width * sx).rounded(),
            height: (logical.height * sy).rounded()
        )
        return r.intersection(CGRect(origin: .zero, size: imagePixelSize))
    }

    /// Size to send to the model: the image scaled down (never up) to at most `maxPixels` pixels.
    public static func fittedSize(_ size: CGSize, maxPixels: Double) -> CGSize {
        guard size.width > 0, size.height > 0, maxPixels > 0 else { return .zero }
        let area = Double(size.width * size.height)
        guard area > maxPixels else { return size }
        let s = (maxPixels / area).squareRoot()
        return CGSize(width: max(1, (Double(size.width) * s).rounded(.down)), height: max(1, (Double(size.height) * s).rounded(.down)))
    }
}

// MARK: - Snapping a model point onto an element

public enum LocalClickSnap {
    /// Roles whose centre is a safe place to click. Sliders and steppers are left out (their centre sets a
    /// value), and so are rows, cells and text areas (large, and the point inside them matters).
    private static let centreSafeRoles: Set<String> = [
        "button", "menubutton", "popupbutton", "toolbarbutton", "link", "checkbox", "switch", "radiobutton",
        "tab", "tabbutton", "textfield", "searchfield", "securetextfield", "combobox", "disclosuretriangle",
        "menuitem", "menubaritem", "segment", "dockitem", "applicationdockitem"
    ]

    public static func isCentreSafe(role: String) -> Bool {
        centreSafeRoles.contains(TargetResolver.normalizedRole(role))
    }

    public struct Result: Sendable, Equatable {
        public let point: CGPoint
        /// Frame of the element the point was snapped to, if any.
        public let rect: CGRect?
        public let note: String
    }

    /// Moves `point` to the centre of the element that contains it: first the live hit-test result, then
    /// the smallest matching element in the accessibility snapshot. A point that lands just outside a
    /// control is moved onto it (the same rule as cloud clicks). Otherwise the point is kept.
    public static func snap(
        point: CGPoint,
        liveRole: String?,
        liveFrame: CGRect?,
        elements: [AXNodeSnapshot],
        maxArea: CGFloat = 400 * 200
    ) -> Result {
        if let role = liveRole, let frame = liveFrame, frame.width > 0, frame.height > 0,
           frame.insetBy(dx: -1, dy: -1).contains(point), isCentreSafe(role: role), frame.width * frame.height <= maxArea {
            return Result(point: CGPoint(x: frame.midX, y: frame.midY), rect: frame, note: "centred on \(TargetResolver.normalizedRole(role))")
        }
        let containing = elements
            .filter { el in
                el.w > 0 && el.h > 0 && isCentreSafe(role: el.role) && CGFloat(el.w * el.h) <= maxArea
                    && CGRect(x: el.x, y: el.y, width: el.w, height: el.h).contains(point)
            }
            .min { $0.w * $0.h < $1.w * $1.h }
        if let el = containing {
            let rect = CGRect(x: el.x, y: el.y, width: el.w, height: el.h)
            return Result(point: el.center, rect: rect, note: "centred on \(TargetResolver.normalizedRole(el.role))")
        }
        if let near = TargetResolver.snapTarget(for: point, in: elements) {
            let rect = CGRect(x: near.node.x, y: near.node.y, width: near.node.w, height: near.node.h)
            return Result(point: near.point, rect: rect, note: "moved \(Int(near.distance.rounded(.up))) pt onto a control")
        }
        if let frame = liveFrame, frame.width > 0, frame.height > 0, frame.contains(point) {
            return Result(point: point, rect: frame, note: "kept")
        }
        return Result(point: point, rect: nil, note: "kept")
    }
}

// MARK: - When the answer is used

public enum LocalClickPolicy {
    /// Tier 0 (before the cloud planner): the list answer must be this sure.
    public static let fastPathMinConfidence = 0.85
    /// Several elements share the planner's label: the list answer picks one of them.
    public static let tieBreakMinConfidence = 0.6
    /// No element text-matches the planner's label: the list answer picks by meaning.
    public static let listPickMinConfidence = 0.8
    /// Screenshot answer: the close-up must be at least this sharp, and the first look too unless the
    /// element under the point carries the asked-for name. On 16 real screenshots the close-up scored
    /// 0.78 or more every time; the first look scored under 0.3 for most targets that were not there,
    /// and also for 2 of the 16 right answers (the close-up then corrected the point).
    public static let screenshotMinConfidence = 0.45
    public static let closeUpMinConfidence = 0.5
    /// Coordinate spread (grid units) that halves the confidence: first look, then close-up.
    public static let firstLookSpreadScale = 10.0
    public static let closeUpSpreadScale = 20.0
    /// Close-up: a third of the display each way, sent at up to 0.2 megapixels. First look: 0.6 megapixels.
    public static let closeUpFraction: CGFloat = 1.0 / 3.0
    /// 0.6 MP, the size the model was trained with (600 image tokens). Smaller first looks were faster
    /// (0.5 s at 0.42 MP) but missed 2 to 4 of the 16 test screenshots, so the size stays.
    public static let firstLookMaxPixels = 600_000.0
    public static let closeUpMaxPixels = 200_000.0
    /// Number of alternatives asked for per token (the confidence measures depend on it).
    public static let tokenAlternatives = 20

    public enum ListDecision: Sendable, Equatable {
        case accept(nodeID: Int)
        /// The model said the target is not in the list.
        case look
        case reject(String)
    }

    /// Whether a list-mode answer can be acted on: exactly one plain `click` on a listed element (in
    /// `allowedNodeIDs` when given) with at least `minConfidence`.
    public static func decideList(
        parsed: LocalClickParsed?,
        confidence: Double,
        items: [LocalClickListItem],
        allowedNodeIDs: Set<Int>?,
        minConfidence: Double
    ) -> ListDecision {
        guard let parsed else { return .reject("malformed answer") }
        switch parsed.answer {
        case .look:
            return .look
        case .wait:
            return .reject("model answered wait")
        case .other(let text):
            return .reject("not a click (\(text.prefix(24)))")
        case .point:
            return .reject("point answer in list mode")
        case .item(let verb, let number):
            guard verb == .click else { return .reject("\(verb.rawValue) click") }
            guard !parsed.hasMoreSteps else { return .reject("more than one step") }
            guard let item = items.first(where: { $0.number == number }) else { return .reject("number \(number) not in the list") }
            if let allowed = allowedNodeIDs, !allowed.contains(item.nodeID) {
                return .reject("picked an element outside the candidates")
            }
            guard confidence >= minConfidence else {
                return .reject(String(format: "low confidence %.2f", confidence))
            }
            return .accept(nodeID: item.nodeID)
        }
    }

    // MARK: Screenshot answers

    private static let fillerWords: Set<String> = [
        "the", "a", "an", "on", "in", "at", "to", "of", "for", "from", "by", "with", "and", "or", "next", "near",
        "click", "press", "tap", "select", "choose", "open", "button", "icon", "field", "tab", "link", "menu",
        "item", "this", "that", "my", "your", "its", "it", "here", "there", "please"
    ]

    /// Lowercase words of a label, without filler ("the", "button", "click", ...).
    public static func contentWords(_ text: String) -> Set<String> {
        let low = text.lowercased()
        var out = Set(low
            .split(whereSeparator: { !($0.isLetter || $0.isNumber) })
            .map(String.init)
            .filter { !$0.isEmpty && !fillerWords.contains($0) })
        // "lo-fi" also counts as "lofi", "Wi-Fi" as "wifi".
        for chunk in low.split(whereSeparator: { $0.isWhitespace }) where chunk.contains("-") {
            let joined = chunk.filter { $0.isLetter || $0.isNumber }
            if joined.count >= 3 && !fillerWords.contains(joined) { out.insert(joined) }
        }
        return out
    }

    public enum LabelAgreement: Sendable, Equatable {
        case agrees
        case contradicts
        case unknown
    }

    /// Roles whose name says what they are. Text inputs (their value is the user's text) and containers
    /// (their name is the window's) say nothing about the target.
    private static let namedRoles: Set<String> = [
        "button", "menubutton", "popupbutton", "toolbarbutton", "link", "checkbox", "switch", "radiobutton",
        "tab", "tabbutton", "menuitem", "menubaritem", "statictext", "text", "image", "cell", "row", "outlinerow",
        "dockitem", "applicationdockitem", "disclosuretriangle", "segment", "heading"
    ]

    /// Does the element under the point carry the name that was asked for?
    public static func labelAgreement(target: String, hitTitle: String?, hitRole: String?) -> LabelAgreement {
        guard let hitTitle, let hitRole, namedRoles.contains(TargetResolver.normalizedRole(hitRole)) else { return .unknown }
        let want = contentWords(target)
        let have = contentWords(hitTitle)
        guard !want.isEmpty, !have.isEmpty else { return .unknown }
        for w in want {
            for h in have {
                if w == h { return .agrees }
                if min(w.count, h.count) >= 4 && (w.hasPrefix(h) || h.hasPrefix(w)) { return .agrees }
            }
        }
        return .contradicts
    }

    /// Whether to click a screenshot answer. The close-up must be sharp. An element under the point with a
    /// different name means the model clicked something else; one with the asked-for name is enough; with
    /// no name to check, the first look must have been sharp too.
    public static func decideScreenshot(
        firstConfidence: Double,
        closeUpConfidence: Double,
        target: String,
        hitTitle: String?,
        hitRole: String?
    ) -> (accept: Bool, reason: String) {
        guard closeUpConfidence >= closeUpMinConfidence else {
            return (false, String(format: "close-up unsure %.2f", closeUpConfidence))
        }
        switch labelAgreement(target: target, hitTitle: hitTitle, hitRole: hitRole) {
        case .contradicts:
            return (false, "landed on \"\(LocalClickPrompt.clean(hitTitle ?? "", maxLength: 30))\", not the target")
        case .agrees:
            return (true, "element name matches")
        case .unknown:
            if firstConfidence >= screenshotMinConfidence { return (true, "sharp answer") }
            return (false, String(format: "first look unsure %.2f and no name to check", firstConfidence))
        }
    }

    // MARK: Is the list worth asking?

    /// What icons are usually called, for matching a described target against list labels.
    private static let synonyms: [String: [String]] = [
        "gear": ["settings", "preferences", "options"], "cog": ["settings", "preferences", "options"],
        "trash": ["delete", "remove", "bin"], "bin": ["delete", "remove", "trash"], "garbage": ["delete", "trash"],
        "plus": ["add", "new", "create"], "cross": ["close", "dismiss"], "x": ["close", "dismiss"],
        "magnifier": ["search", "find"], "magnifying": ["search", "find"], "lens": ["search", "find"],
        "info": ["information", "details", "about", "get"], "i": ["info", "information", "details"],
        "heart": ["like", "favorite", "favourite", "love"], "star": ["favorite", "favourite", "starred"],
        "bell": ["notifications", "alerts"], "pencil": ["edit", "compose", "rename"],
        "dots": ["more", "options", "menu"], "ellipsis": ["more", "options", "menu"], "hamburger": ["menu"],
        "avatar": ["account", "profile"], "profile": ["account", "avatar"], "arrow": ["back", "forward", "next"],
        "close": ["x", "dismiss"], "play": ["pause"], "pause": ["play"], "mute": ["unmute", "volume", "sound"],
        "volume": ["mute", "sound"], "fullscreen": ["full"], "settings": ["preferences", "gear"]
    ]

    /// Whether any listed element could be the target: its name shares a word with the target (or with
    /// what such an icon is usually called). With nothing related in the list, list mode is skipped and the
    /// screenshot is asked directly. A target with no words to compare is always worth asking.
    public static func listMightContain(target: String, labels: [String]) -> Bool {
        let want = contentWords(target)
        guard !want.isEmpty else { return true }
        let expanded = want.union(want.flatMap { synonyms[$0] ?? [] })
        for label in labels {
            for h in contentWords(label) {
                for w in expanded {
                    if w == h || (min(w.count, h.count) >= 4 && (w.hasPrefix(h) || h.hasPrefix(w))) { return true }
                }
            }
        }
        return false
    }

    // MARK: Experiment: do the normal path and the local model pick the same target?

    /// Agreement for the "all clicks" experiment: the same element id, or one side's point inside the other
    /// side's element (with a few points of slack), or the two points within `slack` of each other.
    /// nil when either side has nothing.
    public static func agree(
        normalID: Int? = nil, normalRect: CGRect? = nil, normalPoint: CGPoint?,
        localID: Int? = nil, localRect: CGRect? = nil, localPoint: CGPoint?,
        slack: CGFloat = 8
    ) -> Bool? {
        guard let normalPoint, let localPoint else { return nil }
        if let normalID, let localID, normalID == localID { return true }
        if let r = normalRect, r.width > 0, r.insetBy(dx: -4, dy: -4).contains(localPoint) { return true }
        if let r = localRect, r.width > 0, r.insetBy(dx: -4, dy: -4).contains(normalPoint) { return true }
        return hypot(normalPoint.x - localPoint.x, normalPoint.y - localPoint.y) <= slack
    }

    private static let fastPathVerbs = [
        "click on ", "click ", "tap on ", "tap ", "press ", "hit ", "select ", "choose ", "pick ",
        "open ", "check ", "uncheck ", "toggle ", "enable ", "disable ", "expand ", "collapse ",
        "turn on ", "turn off ", "switch on ", "switch off "
    ]
    private static let questionLeads = [
        "what", "how", "why", "when", "where", "who", "which", "can ", "could ", "would ", "should ",
        "is ", "are ", "do ", "does ", "did ", "will "
    ]
    private static let joiners: Set<String> = ["and", "then", "after", "before", "also", "while", "until", "if"]
    private static let vagueTargets: Set<String> = ["this", "that", "it", "here", "there", "them", "these", "those"]

    /// A short command for one click ("click Save", "open the Downloads folder"), safe to try with the
    /// list before the cloud planner. Questions, several steps and vague targets ("click this") are not.
    public static func isSimpleSingleAction(_ command: String) -> Bool {
        let low = command
            .lowercased()
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: ".!")))
        guard !low.isEmpty, !low.contains("?"), !low.contains(","), !low.contains(";") else { return false }
        if questionLeads.contains(where: { low.hasPrefix($0) }) { return false }
        guard let verb = fastPathVerbs.first(where: { low.hasPrefix($0) }) else { return false }
        let words = low.split(separator: " ")
        guard words.count >= 2, words.count <= 8 else { return false }
        if words.contains(where: { joiners.contains(String($0)) }) { return false }
        let rest = low.dropFirst(verb.count)
            .split(separator: " ")
            .filter { !["the", "a", "an", "my", "on"].contains($0) }
        guard let firstTarget = rest.first, !(rest.count == 1 && vagueTargets.contains(String(firstTarget))) else { return false }
        return true
    }
}
