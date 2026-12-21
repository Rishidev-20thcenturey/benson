import CoreGraphics
import Foundation

/// Pure target resolution over an accessibility snapshot (testable without a screen).
///
/// The model names what it wants ("Send", a button near "Billing address") and the target is found at execution
/// time, so a step still lands after the UI changed earlier in the same batch and no pixel has to be transcribed.
public enum TargetResolver {
    public struct Match: Sendable, Equatable {
        public let node: AXNodeSnapshot
        public let score: Int
        /// How many other elements scored the same. More than zero means the label was ambiguous.
        public let ties: Int

        public static func == (lhs: Match, rhs: Match) -> Bool {
            lhs.node.id == rhs.node.id && lhs.score == rhs.score && lhs.ties == rhs.ties
        }
    }

    /// Lowest score that counts as a match (a plain substring hit).
    public static let minimumScore = 40

    private static let interactiveRoles: Set<String> = [
        "button", "link", "checkbox", "radiobutton", "popupbutton", "menubutton", "menuitem", "menubaritem",
        "textfield", "textarea", "searchfield", "securetextfield", "combobox", "switch", "slider",
        "tab", "tabbutton", "disclosuretriangle", "incrementor", "segment", "cell", "row", "toolbarbutton"
    ]

    private static let roleSynonyms: [String: [String]] = [
        "button": ["button", "popupbutton", "menubutton", "toolbarbutton", "tabbutton", "disclosuretriangle"],
        "link": ["link"],
        "field": ["textfield", "textarea", "searchfield", "combobox", "securetextfield"],
        "input": ["textfield", "textarea", "searchfield", "combobox", "securetextfield"],
        "textfield": ["textfield", "textarea", "searchfield", "combobox"],
        "text": ["textfield", "textarea", "statictext"],
        "search": ["searchfield", "textfield"],
        "checkbox": ["checkbox", "switch"],
        "switch": ["switch", "checkbox"],
        "toggle": ["switch", "checkbox"],
        "radio": ["radiobutton"],
        "tab": ["tab", "tabbutton", "radiobutton"],
        "menu": ["menuitem", "menubutton", "menubaritem", "popupbutton"],
        "menuitem": ["menuitem"],
        "row": ["row", "cell"],
        "slider": ["slider"]
    ]

    public static func normalizedRole(_ role: String) -> String {
        let low = role.lowercased().filter { $0.isLetter }
        return low.hasPrefix("ax") ? String(low.dropFirst(2)) : low
    }

    public static func isInteractive(role: String) -> Bool {
        interactiveRoles.contains(normalizedRole(role))
    }

    private static func normalizedText(_ text: String) -> String {
        text.lowercased()
            .split(whereSeparator: { $0.isWhitespace })
            .joined(separator: " ")
            .trimmingCharacters(in: CharacterSet(charactersIn: " .:…"))
    }

    private static func containsWholeWords(_ needle: String, in haystack: String) -> Bool {
        guard !needle.isEmpty, let range = haystack.range(of: needle) else { return false }
        let leftOK = range.lowerBound == haystack.startIndex
            || !(haystack[haystack.index(before: range.lowerBound)].isLetter || haystack[haystack.index(before: range.lowerBound)].isNumber)
        let rightOK = range.upperBound == haystack.endIndex
            || !(haystack[range.upperBound].isLetter || haystack[range.upperBound].isNumber)
        return leftOK && rightOK
    }

    /// How well `candidate` (a title or a value) answers `label`: 100 exact, 70 prefix, 55 whole words, 40 substring.
    public static func textScore(label: String, candidate: String) -> Int {
        let want = normalizedText(label)
        let have = normalizedText(candidate)
        guard !want.isEmpty, !have.isEmpty else { return 0 }
        if want == have { return 100 }
        if have.hasPrefix(want) { return 70 }
        if containsWholeWords(want, in: have) { return 55 }
        if have.contains(want) { return 40 }
        // The label spells out more than the control shows ("Send message" for a button titled "Send").
        if have.count >= 3 && containsWholeWords(have, in: want) { return 35 }
        return 0
    }

    private static func roleMatches(_ wanted: String, node: AXNodeSnapshot) -> Bool {
        let want = normalizedRole(wanted)
        guard !want.isEmpty else { return true }
        let have = normalizedRole(node.role)
        if have == want || have.contains(want) { return true }
        return (roleSynonyms[want] ?? []).contains(have)
    }

    private static func distance(from point: CGPoint, to node: AXNodeSnapshot) -> CGFloat {
        let c = node.center
        return hypot(c.x - point.x, c.y - point.y)
    }

    /// Best element for `label`, optionally of a given `role` and closest to whatever matches `near`.
    /// Returns nil when nothing scores at least `minimumScore`.
    public static func bestMatch(
        label: String,
        role: String? = nil,
        near: String? = nil,
        in elements: [AXNodeSnapshot]
    ) -> Match? {
        let scored = rankedMatches(label: label, role: role, near: near, in: elements)
        guard let best = scored.first else { return nil }
        let ties = scored.dropFirst().filter { $0.score == best.score }.count
        return Match(node: best.node, score: best.score, ties: ties)
    }

    /// Ids of every element that shares the best score for `label` (the best match and its ties).
    public static func tiedCandidateIDs(
        label: String,
        role: String? = nil,
        near: String? = nil,
        in elements: [AXNodeSnapshot]
    ) -> Set<Int> {
        let scored = rankedMatches(label: label, role: role, near: near, in: elements)
        guard let best = scored.first else { return [] }
        return Set(scored.filter { $0.score == best.score }.map { $0.node.id })
    }

    /// Every element scoring at least `minimumScore` for `label`, best first (ties in reading order).
    public static func rankedMatches(
        label: String,
        role: String? = nil,
        near: String? = nil,
        in elements: [AXNodeSnapshot]
    ) -> [(node: AXNodeSnapshot, score: Int)] {
        let wantedRole = (role ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let nearText = (near ?? "").trimmingCharacters(in: .whitespacesAndNewlines)

        // Anchor for `near`: the best-matching other element.
        var anchor: CGPoint? = nil
        if !nearText.isEmpty {
            var bestAnchorScore = 0
            for el in elements {
                let s = max(textScore(label: nearText, candidate: el.title), textScore(label: nearText, candidate: el.value ?? ""))
                if s > bestAnchorScore {
                    bestAnchorScore = s
                    anchor = el.center
                }
            }
            if bestAnchorScore < minimumScore { anchor = nil }
        }

        var scored: [(node: AXNodeSnapshot, score: Int)] = []
        for el in elements where el.w > 0 && el.h > 0 {
            var score = textScore(label: label, candidate: el.title)
            if let value = el.value {
                // A field is often known by its placeholder or current value, but a title match is stronger.
                score = max(score, textScore(label: label, candidate: value) - 20)
            }
            guard score >= minimumScore - 5 else { continue }
            if !wantedRole.isEmpty {
                score += roleMatches(wantedRole, node: el) ? 15 : -25
            } else if isInteractive(role: el.role) {
                score += 5
            }
            if el.isEnabled == false { score -= 30 }
            if let anchor {
                let d = distance(from: anchor, to: el)
                score += max(0, 30 - Int(d / 20))
            }
            if score >= minimumScore {
                scored.append((el, score))
            }
        }
        // Highest score first, then reading order (top to bottom, left to right) so the choice is stable.
        scored.sort { a, b in
            if a.score != b.score { return a.score > b.score }
            if a.node.y != b.node.y { return a.node.y < b.node.y }
            return a.node.x < b.node.x
        }
        return scored
    }

    /// A click that lands just outside an interactive element (within `tolerance` points) is moved onto it.
    /// A click already inside one, or not near any, is left alone (nil).
    public static func snapTarget(
        for point: CGPoint,
        in elements: [AXNodeSnapshot],
        tolerance: CGFloat = 10
    ) -> (node: AXNodeSnapshot, point: CGPoint, distance: CGFloat)? {
        var best: (node: AXNodeSnapshot, distance: CGFloat)? = nil
        for el in elements where el.w > 0 && el.h > 0 && isInteractive(role: el.role) {
            let rect = CGRect(x: el.x, y: el.y, width: el.w, height: el.h)
            if rect.contains(point) { return nil }
            let dx = max(rect.minX - point.x, 0, point.x - rect.maxX)
            let dy = max(rect.minY - point.y, 0, point.y - rect.maxY)
            let d = hypot(dx, dy)
            if d <= tolerance, d < (best?.distance ?? .greatestFiniteMagnitude) {
                best = (el, d)
            }
        }
        guard let best else { return nil }
        let rect = CGRect(x: best.node.x, y: best.node.y, width: best.node.w, height: best.node.h)
        let insetX = min(3, rect.width / 4)
        let insetY = min(3, rect.height / 4)
        let inner = rect.insetBy(dx: insetX, dy: insetY)
        let snapped = CGPoint(
            x: min(max(point.x, inner.minX), inner.maxX),
            y: min(max(point.y, inner.minY), inner.maxY)
        )
        return (best.node, snapped, best.distance)
    }

    /// Short human-readable name for a result line, for example `Button "Send"`.
    public static func describe(role: String, title: String, redactSecrets: Bool = true, maxTitleLength: Int = 40) -> String {
        let cleanRole: String = {
            let trimmed = role.trimmingCharacters(in: .whitespacesAndNewlines)
            return trimmed.hasPrefix("AX") ? String(trimmed.dropFirst(2)) : trimmed
        }()
        let safeTitle = redactSecrets ? PrivacyRedactor.redactText(title) : title
        let flat = safeTitle
            .split(whereSeparator: { $0.isNewline })
            .joined(separator: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let shown = flat.count > maxTitleLength ? String(flat.prefix(maxTitleLength)) + "..." : flat
        if cleanRole.isEmpty && shown.isEmpty { return "" }
        if shown.isEmpty { return cleanRole }
        if cleanRole.isEmpty { return "\"\(shown)\"" }
        return "\(cleanRole) \"\(shown)\""
    }
}
