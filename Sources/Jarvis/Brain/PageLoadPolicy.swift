import Foundation

/// When a page that was just opened counts as loaded, and how to go straight to a site's search results.
/// Pure, so it is unit-tested; the waiting itself is in the orchestrator.
public enum PageLoadPolicy {
    /// Longest wait for a page after a navigation before the planner looks at it anyway.
    public static let maxWaitMs = 4000

    /// Load state from the browser's accessibility web area (`AXLoaded`, `AXLoadingProgress`).
    /// nil when the browser does not say.
    public static func isLoaded(loaded: Bool?, progress: Double?) -> Bool? {
        if loaded == true { return true }
        if let progress, progress >= 0.999 { return true }
        if loaded == false { return false }
        if progress != nil { return false }
        return nil
    }

    /// A nearly blank screenshot: a page that has not painted yet compresses to very little. A real page at
    /// 1024 px wide is 60 KB or more; the blank YouTube page in the owner's test was 21 KB (0.03 bytes per pixel).
    public static let blankBytesPerPixel = 0.045

    public static func looksBlank(jpegBytes: Int, width: Int, height: Int) -> Bool {
        guard width > 0, height > 0, jpegBytes > 0 else { return false }
        return Double(jpegBytes) / Double(width * height) < blankBytesPerPixel
    }

    // MARK: Search on a known site inside a longer command

    public struct SiteSearch: Sendable, Equatable {
        public let site: String
        public let query: String
        public let url: URL
    }

    private static let sites: [(name: String, label: String, base: String)] = [
        ("youtube", "YouTube", "https://www.youtube.com/results?search_query="),
        ("google", "Google", "https://www.google.com/search?q="),
        ("github", "GitHub", "https://github.com/search?q="),
        ("reddit", "Reddit", "https://www.reddit.com/search/?q="),
        ("amazon", "Amazon", "https://www.amazon.com/s?k=")
    ]

    /// Where the query ends and the next step begins ("... and press play").
    private static let stepBreaks = [" and then ", " and ", " then ", ", ", ". ", "; "]

    /// Finds "open YouTube and search for X", "go to YouTube and look up X", "search YouTube for X and play
    /// it" or "search for X on YouTube", and returns that site's search results URL for X. The rest of the
    /// command (playing a result, say) stays with the planner.
    public static func siteSearch(in command: String) -> SiteSearch? {
        let trim = CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: ".!?,;:"))
        let text = command.replacingOccurrences(of: "\u{2019}", with: "'").trimmingCharacters(in: trim)
        guard !text.isEmpty, text.count <= 300 else { return nil }
        func find(_ s: String, in range: Range<String.Index>? = nil) -> Range<String.Index>? {
            text.range(of: s, options: .caseInsensitive, range: range)
        }

        for site in sites {
            let name = site.name
            var query: Substring?
            let leads = [
                "search \(name) for ", "search on \(name) for ", "on \(name) search for ", "on \(name), search for ",
                "in \(name) search for ", "look up on \(name) ", "search \(name) "
            ]
            let opens = ["open \(name)", "go to \(name)", "open up \(name)", "pull up \(name)", "launch \(name)", "head to \(name)"]
            if let r = leads.lazy.compactMap({ find($0) }).first {
                query = text[r.upperBound...]
            } else if opens.contains(where: { o in
                text.lowercased().hasPrefix(o) || find(" \(o)") != nil
            }) {
                for verb in ["search for ", "look up ", "find ", "search "] {
                    if let r = [" and \(verb)", " then \(verb)", ", \(verb)"].lazy.compactMap({ find($0) }).first {
                        query = text[r.upperBound...]
                        break
                    }
                }
            } else if let r = find("search for "), let on = find(" on \(name)", in: r.upperBound..<text.endIndex) {
                query = text[r.upperBound..<on.lowerBound]
            }
            guard var q = query.map(String.init) else { continue }
            if let cut = stepBreaks.compactMap({ q.range(of: $0, options: .caseInsensitive)?.lowerBound }).min() {
                q = String(q[..<cut])
            }
            for suffix in [" on \(name)", " in \(name)"] where q.lowercased().hasSuffix(suffix) {
                q = String(q.dropLast(suffix.count))
            }
            q = q.trimmingCharacters(in: trim)
            for article in ["the ", "a ", "some "] where q.lowercased().hasPrefix(article) && q.count > article.count + 2 {
                q = String(q.dropFirst(article.count))
            }
            guard !q.isEmpty, q.count <= 120, q.split(separator: " ").count <= 12 else { return nil }
            var allowed = CharacterSet.urlQueryAllowed
            allowed.remove(charactersIn: "&=+#?")
            guard let encoded = q.addingPercentEncoding(withAllowedCharacters: allowed),
                  let url = URL(string: site.base + encoded),
                  WebSearchEngine.isSafePublicHTTPURL(url) else { return nil }
            return SiteSearch(site: site.label, query: q, url: url)
        }
        return nil
    }
}

/// A play, pause, on, off, mute or unmute request, and whether a control already shows that state.
/// So that "press play" on a video that is already playing does not pause it, in any app.
public enum ToggleStatePolicy {
    public enum Desired: String, Sendable, Equatable {
        case playing, paused, on, off, muted, unmuted
    }

    public struct Intent: Sendable, Equatable {
        public let desired: Desired
        /// What the request is about ("bluetooth"); empty when it names nothing ("switch it off").
        public let subject: Set<String>

        public init(desired: Desired, subject: Set<String>) {
            self.desired = desired
            self.subject = subject
        }
    }

    /// Longest phrases first, so "press play" wins over "play" and "unmute" over "mute".
    private static let phrases: [(String, Desired)] = [
        ("start playing", .playing), ("press play", .playing), ("hit play", .playing), ("click play", .playing),
        ("unpause", .playing), ("resume", .playing), ("play", .playing),
        ("stop playing", .paused), ("stop the video", .paused), ("stop the music", .paused), ("pause", .paused),
        ("unmute", .unmuted), ("mute", .muted),
        ("turn on", .on), ("switch on", .on), ("enable", .on), ("activate", .on),
        ("turn off", .off), ("switch off", .off), ("disable", .off), ("deactivate", .off)
    ]

    private static let notSubject: Set<String> = [
        "the", "a", "an", "it", "this", "that", "them", "my", "please", "and", "then", "now", "again", "back",
        "press", "hit", "click", "tap", "turn", "switch", "on", "off", "button", "toggle", "video", "music", "song",
        "play", "playing", "pause", "resume", "unpause", "mute", "unmute", "enable", "disable", "activate",
        "deactivate", "stop", "start", "can", "you", "benson"
    ]

    private static func words(_ text: String) -> [String] {
        text.lowercased().split(whereSeparator: { !($0.isLetter || $0.isNumber) }).map(String.init)
    }

    /// The toggle requests in one instruction. "Play" inside other words ("playlist", "display") is not one.
    public static func intents(in line: String) -> [Intent] {
        let ws = words(line)
        let padded = " " + ws.joined(separator: " ") + " "
        var found: [(desired: Desired, range: Range<String.Index>?)] = []
        for (phrase, desired) in phrases {
            var from = padded.startIndex
            while let r = padded.range(of: " \(phrase) ", range: from..<padded.endIndex) {
                if !found.contains(where: { $0.range.map { $0.overlaps(r) } ?? false }) {
                    found.append((desired, r))
                }
                from = padded.index(before: r.upperBound)
            }
        }
        // "turn Bluetooth on", "switch it off": the state word comes after the subject.
        for (verb, word, desired) in [("turn", "on", Desired.on), ("switch", "on", .on), ("turn", "off", .off), ("switch", "off", .off)] {
            if let v = ws.firstIndex(of: verb), let w = ws[(v + 1)...].firstIndex(of: word), w - v <= 4,
               !found.contains(where: { $0.desired == desired }) {
                found.append((desired, nil))
            }
        }
        let subject = Set(ws.filter { !notSubject.contains($0) })
        return found.map { Intent(desired: $0.desired, subject: subject) }
    }

    private static let opposite: [Desired: Desired] = [
        .playing: .paused, .paused: .playing, .on: .off, .off: .on, .muted: .unmuted, .unmuted: .muted
    ]

    /// The request that applies now: the latest line (command or steering) with a toggle request. A vague
    /// latest line ("switch it off") keeps the subject of an earlier one. Nil when there is none, or when
    /// that line asks for opposite states ("pause it, then play the next one").
    public static func currentIntent(from conversation: String) -> Intent? {
        let lines = conversation
            .split(whereSeparator: \.isNewline)
            .map(String.init)
            .filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
        for (i, line) in lines.enumerated().reversed() {
            let found = intents(in: line)
            guard let first = found.first else { continue }
            if found.contains(where: { $0.desired == opposite[first.desired] }) { return nil }
            if first.subject.isEmpty {
                for earlier in lines[..<i].reversed() {
                    if let named = intents(in: earlier).first(where: { !$0.subject.isEmpty }) {
                        return Intent(desired: first.desired, subject: named.subject)
                    }
                }
            }
            return first
        }
        return nil
    }

    private static func related(_ subject: Set<String>, _ label: [String]) -> Bool {
        subject.contains { s in
            label.contains { h in h == s || (min(h.count, s.count) >= 4 && (h.hasPrefix(s) || s.hasPrefix(h))) }
        }
    }

    /// Why pressing the control is not needed, or nil to press it as normal. Only when the request and the
    /// control clearly match: a play, pause or mute button by the first word of its label, a switch or
    /// checkbox by its value (and by its name when the request names something).
    public static func alreadyDone(intent: Intent?, title: String, value: String?, role: String) -> String? {
        guard let intent else { return nil }
        let label = words(title)
        let first = label.first ?? ""
        switch intent.desired {
        case .playing:
            return first == "pause" ? "already playing (the button says Pause)" : nil
        case .paused:
            return first == "play" || first == "resume" ? "already paused (the button says \(first.capitalized))" : nil
        case .muted:
            return first == "unmute" ? "already muted (the button says Unmute)" : nil
        case .unmuted:
            return first == "mute" ? "sound is already on (the button says Mute)" : nil
        case .on, .off:
            guard ["switch", "checkbox", "toggle"].contains(TargetResolver.normalizedRole(role)),
                  let v = value?.lowercased(), v == "on" || v == "off" else { return nil }
            if !intent.subject.isEmpty && !related(intent.subject, label) { return nil }
            let name = title.isEmpty ? "it" : "\"\(title.prefix(40))\""
            if intent.desired == .on && v == "on" { return "\(name) is already on" }
            if intent.desired == .off && v == "off" { return "\(name) is already off" }
            return nil
        }
    }
}
