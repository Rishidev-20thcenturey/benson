import AppKit
import ApplicationServices
import Foundation
import PDFKit

/// Read-only text extraction for `read_text`: the words in the focused window (not just the part that fits in
/// one screenshot), or the text of the PDF it shows. Nothing here clicks, types or changes anything.
/// Callers redact the result and hand it to the model as untrusted data.
public enum WindowTextReader {
    public struct ReadResult: Sendable, Equatable {
        public let ok: Bool
        public let text: String
        /// Where the text came from: "accessibility", "pdf" or "page".
        public let source: String
        public let truncated: Bool

        public init(ok: Bool, text: String, source: String, truncated: Bool = false) {
            self.ok = ok
            self.text = text
            self.source = source
            self.truncated = truncated
        }
    }

    public static let defaultMaxChars = 8000
    static let maxVisitedElements = 4000
    static let walkDeadlineSeconds: CFAbsoluteTime = 0.7
    static let maxDepth = 60

    /// Fixed script for the CDP path. The model never writes this, so there is nothing to confirm.
    public static func pageTextScript(maxChars: Int = defaultMaxChars) -> String {
        "(function(){var b=document.body;if(!b){return '';}var t=(b.innerText||'');return t.length>\(maxChars)?t.slice(0,\(maxChars)):t;})()"
    }

    // MARK: - Pure assembly (testable)

    /// Joins text fragments in reading order: trims each, drops empties and immediate repeats (a link and the
    /// static text inside it report the same words), and caps the total length.
    public static func assemble(_ fragments: [String], maxChars: Int = defaultMaxChars) -> (text: String, truncated: Bool) {
        var out: [String] = []
        var total = 0
        var truncated = false
        var previous = ""
        for raw in fragments {
            let piece = raw
                .split(whereSeparator: { $0.isNewline })
                .map { $0.trimmingCharacters(in: .whitespaces) }
                .filter { !$0.isEmpty }
                .joined(separator: "\n")
            guard !piece.isEmpty, piece != previous else { continue }
            previous = piece
            let remaining = maxChars - total
            if remaining <= 0 {
                truncated = true
                break
            }
            if piece.count > remaining {
                out.append(String(piece.prefix(remaining)))
                total = maxChars
                truncated = true
                break
            }
            out.append(piece)
            total += piece.count + 1
        }
        return (out.joined(separator: "\n"), truncated)
    }

    /// Header line plus body, as it is returned to the model.
    public static func formatted(_ result: ReadResult, app: String, windowTitle: String) -> String {
        let title = windowTitle.trimmingCharacters(in: .whitespacesAndNewlines)
        let place = title.isEmpty ? app : "\(app): \(title.prefix(80))"
        let note = result.truncated ? ", cut off at \(result.text.count) characters" : ""
        return "TEXT OF \(place) (from \(result.source)\(note)):\n\(result.text)"
    }

    // MARK: - Accessibility

    private static func attribute(_ el: AXUIElement, _ name: String) -> Any? {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(el, name as CFString, &value) == .success else { return nil }
        return value
    }

    private static func string(_ el: AXUIElement, _ name: String) -> String? {
        guard let s = attribute(el, name) as? String, !s.isEmpty else { return nil }
        return s
    }

    private static func focusedWindowElement(of app: NSRunningApplication) -> AXUIElement? {
        let appEl = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(appEl, 0.25)
        guard let raw = attribute(appEl, kAXFocusedWindowAttribute as String),
              CFGetTypeID(raw as CFTypeRef) == AXUIElementGetTypeID() else {
            return nil
        }
        let win = raw as! AXUIElement
        AXUIElementSetMessagingTimeout(win, 0.25)
        return win
    }

    private static func isProtected(_ app: NSRunningApplication, excludedAppNames: Set<String>, privacyShieldEnabled: Bool) -> Bool {
        let name = app.localizedName ?? ""
        let bundle = app.bundleIdentifier ?? ""
        if app.processIdentifier == getpid() { return true }
        if PrivacyAppPolicy.isSystemSecurityOrSelf(bundleID: bundle) { return true }
        return privacyShieldEnabled
            && PrivacyAppPolicy.isPrivacyBlocked(appName: name, bundleID: bundle, userExcludedApps: excludedAppNames)
    }

    /// File URL of the document shown in the frontmost app's focused window, when the app reports one.
    public static func focusedDocumentURL(excludedAppNames: Set<String> = [], privacyShieldEnabled: Bool = true) -> URL? {
        guard AXIsProcessTrusted(),
              let front = NSWorkspace.shared.frontmostApplication,
              !isProtected(front, excludedAppNames: excludedAppNames, privacyShieldEnabled: privacyShieldEnabled),
              let win = focusedWindowElement(of: front),
              let raw = string(win, kAXDocumentAttribute as String) else {
            return nil
        }
        if let url = URL(string: raw), url.isFileURL { return url }
        if raw.hasPrefix("/") { return URL(fileURLWithPath: raw) }
        return nil
    }

    /// Text of the frontmost app's focused window in reading order: static text, headings, links and the
    /// contents of text fields and text areas. Password fields are never read.
    public static func readFocusedWindowText(
        maxChars: Int = defaultMaxChars,
        excludedAppNames: Set<String> = [],
        privacyShieldEnabled: Bool = true
    ) -> ReadResult {
        guard AXIsProcessTrusted() else {
            return ReadResult(ok: false, text: "Accessibility permission is needed to read window text.", source: "accessibility")
        }
        guard let front = NSWorkspace.shared.frontmostApplication else {
            return ReadResult(ok: false, text: "No frontmost app.", source: "accessibility")
        }
        if isProtected(front, excludedAppNames: excludedAppNames, privacyShieldEnabled: privacyShieldEnabled) {
            return ReadResult(ok: false, text: "Blocked: this app is protected by Privacy Shield.", source: "accessibility")
        }
        guard let root = focusedWindowElement(of: front) else {
            return ReadResult(ok: false, text: "No focused window to read.", source: "accessibility")
        }

        var fragments: [String] = []
        var collected = 0
        var visited = 0
        let deadline = CFAbsoluteTimeGetCurrent() + walkDeadlineSeconds
        let textRoles: Set<String> = ["AXStaticText", "AXHeading", "AXTextArea", "AXTextField", "AXSearchField", "AXComboBox"]
        let skipRoles: Set<String> = ["AXMenuBar", "AXMenu", "AXToolbar", "AXScrollBar", "AXSecureTextField"]

        func walk(_ el: AXUIElement, depth: Int) {
            guard depth <= maxDepth, visited < maxVisitedElements, collected < maxChars + 400 else { return }
            if (visited & 15) == 0 && CFAbsoluteTimeGetCurrent() >= deadline { return }
            visited += 1

            let role = string(el, kAXRoleAttribute as String) ?? ""
            let subrole = string(el, kAXSubroleAttribute as String) ?? ""
            if skipRoles.contains(role) || subrole == "AXSecureTextField" { return }

            if textRoles.contains(role) {
                let value = (attribute(el, kAXValueAttribute as String) as? String) ?? ""
                let text = value.isEmpty ? (string(el, kAXTitleAttribute as String) ?? "") : value
                if !text.isEmpty {
                    fragments.append(text)
                    collected += text.count
                }
                // A text element's children repeat its own words.
                if role != "AXHeading" { return }
            } else if role == "AXImage", let alt = string(el, kAXDescriptionAttribute as String) {
                fragments.append("[image: \(alt.prefix(120))]")
                collected += alt.count
            }

            guard let children = attribute(el, kAXChildrenAttribute as String) as? [AXUIElement] else { return }
            for child in children {
                if visited >= maxVisitedElements || collected >= maxChars + 400 { break }
                walk(child, depth: depth + 1)
            }
        }

        walk(root, depth: 0)
        let assembled = assemble(fragments, maxChars: maxChars)
        guard !assembled.text.isEmpty else {
            return ReadResult(ok: false, text: "This window exposes no readable text. Use the screenshot instead.", source: "accessibility")
        }
        return ReadResult(ok: true, text: assembled.text, source: "accessibility", truncated: assembled.truncated)
    }

    // MARK: - PDF

    /// Text of a PDF from its first page until `maxChars`, with a marker before each page.
    public static func readPDFText(at url: URL, maxChars: Int = defaultMaxChars) -> ReadResult? {
        guard url.pathExtension.lowercased() == "pdf", let doc = PDFDocument(url: url) else { return nil }
        if doc.isLocked {
            return ReadResult(ok: false, text: "This PDF is password protected.", source: "pdf")
        }
        var fragments: [String] = []
        var collected = 0
        var pagesRead = 0
        for index in 0..<doc.pageCount {
            guard collected < maxChars, let page = doc.page(at: index) else { break }
            let pageText = (page.string ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            pagesRead += 1
            guard !pageText.isEmpty else { continue }
            fragments.append("[page \(index + 1) of \(doc.pageCount)]")
            fragments.append(pageText)
            collected += pageText.count
        }
        let assembled = assemble(fragments, maxChars: maxChars)
        guard !assembled.text.isEmpty else {
            return ReadResult(ok: false, text: "This PDF has no text layer (it may be a scan). Use the screenshot instead.", source: "pdf")
        }
        let cutShort = assembled.truncated || pagesRead < doc.pageCount
        return ReadResult(ok: true, text: assembled.text, source: "pdf", truncated: cutShort)
    }
}
