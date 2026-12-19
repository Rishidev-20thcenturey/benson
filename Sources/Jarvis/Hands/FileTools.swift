import AppKit
import Foundation

/// Read-only file tools for the agent: find files through Spotlight and read a file's text.
/// Nothing here writes, moves or deletes. Credential stores and settings files can never be read.
public enum FileTools {
    public struct FoundFile: Sendable, Equatable {
        public let path: String
        public let name: String
        public let modified: Date?
        public let sizeBytes: Int?

        public init(path: String, name: String, modified: Date? = nil, sizeBytes: Int? = nil) {
            self.path = path
            self.name = name
            self.modified = modified
            self.sizeBytes = sizeBytes
        }
    }

    public struct ReadOutcome: Sendable, Equatable {
        public let ok: Bool
        public let text: String

        public init(ok: Bool, text: String) {
            self.ok = ok
            self.text = text
        }
    }

    public static let defaultResultLimit = 12
    public static let defaultMaxChars = 8000
    /// Plain-text and document files larger than this are refused instead of read into memory.
    public static let maxTextFileBytes = 5 * 1024 * 1024
    /// PDF files larger than this are refused before opening.
    public static let maxPDFBytes = 25 * 1024 * 1024

    // MARK: - Path safety

    /// Path fragments that mark credential stores, keys and Benson's own settings.
    private static let blockedPathFragments: [String] = [
        "/.ssh/", "/.aws/", "/.gnupg/", "/.kube/", "/.docker/", "/.azure/", "/.config/gcloud/",
        "/.config/gh/", "/.zsh_history", "/.bash_history", "/.pypirc", "/.cargo/credentials",
        "/library/keychains/", "/library/cookies/", "/library/application support/google/chrome/",
        "/library/application support/bravesoftware/", "/library/application support/firefox/",
        "/library/application support/arc/", "/library/application support/microsoft edge/",
        "/library/application support/benson/", "/library/application support/jarvis/",
        "/library/group containers/",
        "/library/preferences/com.kenveroworks.benson",
        "/library/preferences/com.jarvis.desktop", "/library/mail/", "/library/messages/",
        "/library/safari/", "/library/containers/com.apple.mail/", "/.password-store/"
    ]

    private static let blockedFileNames: Set<String> = [
        ".env", ".netrc", ".npmrc", ".git-credentials", ".pgpass", "id_rsa", "id_ed25519", "id_ecdsa",
        "credentials", "credentials.json", "login data", "logins.json", "key4.db", "cookies.sqlite",
        "cookies", "web data", "local state", "wallet.dat", "keychain-db"
    ]

    private static let blockedExtensions: Set<String> = [
        "keychain", "keychain-db", "pem", "key", "p12", "pfx", "kdbx", "kdb", "ppk", "asc", "gpg", "jks", "ovpn"
    ]

    /// Canonical absolute path for a model-supplied path (expands `~`, resolves `..` and symlinks).
    public static func normalizedPath(_ raw: String) -> String? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, !trimmed.contains("\0") else { return nil }
        var expanded = (trimmed as NSString).expandingTildeInPath
        if expanded.hasPrefix("file://"), let url = URL(string: expanded), url.isFileURL {
            expanded = url.path
        }
        guard expanded.hasPrefix("/") else { return nil }
        return URL(fileURLWithPath: expanded).standardizedFileURL.resolvingSymlinksInPath().path
    }

    /// Why a path may not be read, or nil when it may. Checked on the resolved path, so a symlink into a
    /// credential store is caught.
    public static func readBlockReason(forResolvedPath path: String) -> String? {
        let low = path.lowercased()
        let name = (low as NSString).lastPathComponent
        let ext = (name as NSString).pathExtension
        if blockedPathFragments.contains(where: { (low + "/").contains($0) }) {
            return "Blocked: that location holds credentials, mail, browser data or app settings."
        }
        if blockedFileNames.contains(name) || blockedExtensions.contains(ext) {
            return "Blocked: that file type holds keys or credentials."
        }
        if name.hasPrefix(".env") {
            return "Blocked: environment files hold secrets."
        }
        return nil
    }

    // MARK: - Reading

    private static let plainTextExtensions: Set<String> = [
        "txt", "md", "markdown", "csv", "tsv", "json", "yaml", "yml", "xml", "log", "ini", "toml", "conf",
        "swift", "py", "js", "ts", "tsx", "jsx", "java", "kt", "c", "h", "cpp", "hpp", "cs", "go", "rs", "rb",
        "php", "sh", "zsh", "sql", "html", "htm", "css", "tex", "srt", "vtt", "plist", "strings"
    ]

    private static let richTextExtensions: Set<String> = ["rtf", "doc", "docx", "odt"]

    private static func richTextDocumentType(forExtension ext: String) -> NSAttributedString.DocumentType? {
        switch ext {
        case "rtf": return .rtf
        case "doc": return .docFormat
        case "docx": return .officeOpenXML
        case "odt": return .openDocument
        default: return nil
        }
    }

    /// Reads a file's text: PDF through PDFKit, rich text and Word documents through AppKit with explicit
    /// non-WebKit document types, everything else as plain text. Returns at most `maxChars` characters.
    public static func readFile(atPath rawPath: String, maxChars: Int = defaultMaxChars) -> ReadOutcome {
        guard let path = normalizedPath(rawPath) else {
            return ReadOutcome(ok: false, text: "Give an absolute path (or one starting with ~).")
        }
        if let reason = readBlockReason(forResolvedPath: path) {
            return ReadOutcome(ok: false, text: reason)
        }
        var isDirectory: ObjCBool = false
        guard FileManager.default.fileExists(atPath: path, isDirectory: &isDirectory) else {
            return ReadOutcome(ok: false, text: "No file at \(path).")
        }
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: path),
              let fileType = attrs[.type] as? FileAttributeType else {
            return ReadOutcome(ok: false, text: "Could not inspect that file (permission may be needed for this folder).")
        }
        if fileType == .typeDirectory || isDirectory.boolValue {
            guard fileType == .typeDirectory else {
                return ReadOutcome(ok: false, text: "Blocked: only regular files and folders can be read.")
            }
            let entries = ((try? FileManager.default.contentsOfDirectory(atPath: path)) ?? [])
                .filter { !$0.hasPrefix(".") }
                .sorted()
            let listed = entries.prefix(60).joined(separator: "\n")
            let more = entries.count > 60 ? "\n(and \(entries.count - 60) more)" : ""
            return ReadOutcome(ok: true, text: "FOLDER \(path) (\(entries.count) items):\n\(listed)\(more)")
        }

        // Refuse FIFOs, character/block devices (such as /dev/zero or /dev/urandom), sockets, and symlinks
        // BEFORE opening or reading the file in any branch.
        guard fileType == .typeRegular else {
            return ReadOutcome(ok: false, text: "Blocked: only regular files can be read (special devices, pipes, and sockets are not allowed).")
        }

        let url = URL(fileURLWithPath: path)
        let ext = url.pathExtension.lowercased()
        if ext == "webarchive" {
            return ReadOutcome(ok: false, text: "Web archive files (.webarchive) are not supported.")
        }

        guard let rawSize = (attrs[.size] as? NSNumber)?.int64Value, rawSize >= 0 else {
            return ReadOutcome(ok: false, text: "Could not determine the size of that file.")
        }
        let maxBytes = Int64(ext == "pdf" ? maxPDFBytes : maxTextFileBytes)
        if rawSize > maxBytes {
            let sizeMB = max(1, rawSize / (1024 * 1024))
            let limitMB = maxBytes / (1024 * 1024)
            return ReadOutcome(ok: false, text: "That file is \(sizeMB) MB, too large to read (limit is \(limitMB) MB).")
        }

        let header: (String, Bool) -> String = { source, truncated in
            "FILE \(path) (\(source)\(truncated ? ", cut off at \(maxChars) characters" : "")):\n"
        }

        if ext == "pdf" {
            guard let pdf = WindowTextReader.readPDFText(at: url, maxChars: maxChars) else {
                return ReadOutcome(ok: false, text: "Could not open that PDF.")
            }
            return ReadOutcome(ok: pdf.ok, text: pdf.ok ? header("pdf", pdf.truncated) + pdf.text : pdf.text)
        }

        if richTextExtensions.contains(ext), let docType = richTextDocumentType(forExtension: ext) {
            guard let data = FileManager.default.contents(atPath: path),
                  let attributed = try? NSAttributedString(
                      data: data,
                      options: [.documentType: docType],
                      documentAttributes: nil
                  ) else {
                return ReadOutcome(ok: false, text: "Could not read that document.")
            }
            let assembled = WindowTextReader.assemble([attributed.string], maxChars: maxChars)
            guard !assembled.text.isEmpty else { return ReadOutcome(ok: false, text: "That document has no text.") }
            return ReadOutcome(ok: true, text: header("document", assembled.truncated) + assembled.text)
        }

        guard let data = FileManager.default.contents(atPath: path) else {
            return ReadOutcome(ok: false, text: "Could not read that file (permission may be needed for this folder).")
        }
        // Refuse binary files rather than returning noise.
        let sample = data.prefix(4096)
        let looksBinary = sample.contains(0) && !plainTextExtensions.contains(ext)
        if looksBinary {
            return ReadOutcome(ok: false, text: "That file is not text (\(ext.isEmpty ? "no extension" : ext)).")
        }
        let decoded = String(data: data, encoding: .utf8) ?? String(decoding: data, as: UTF8.self)
        let truncated = decoded.count > maxChars
        let body = truncated ? String(decoded.prefix(maxChars)) : decoded
        guard !body.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return ReadOutcome(ok: false, text: "That file is empty.")
        }
        return ReadOutcome(ok: true, text: header("text", truncated) + body)
    }

    // MARK: - Finding (Spotlight)

    private static let kindContentTypes: [String: String] = [
        "pdf": "com.adobe.pdf",
        "image": "public.image", "photo": "public.image", "picture": "public.image", "screenshot": "public.image",
        "folder": "public.folder", "directory": "public.folder",
        "audio": "public.audio", "music": "public.audio",
        "video": "public.movie", "movie": "public.movie",
        "presentation": "public.presentation", "slides": "public.presentation",
        "spreadsheet": "public.spreadsheet",
        "text": "public.text",
        "app": "com.apple.application-bundle", "application": "com.apple.application-bundle"
    ]

    /// Spotlight predicate: the words appear in the file name or its text, optionally narrowed to a kind
    /// ("pdf", "image", "folder", ...) or a file extension. Values are bound as arguments, never spliced in.
    public static func spotlightPredicate(query: String, kind: String? = nil) -> NSPredicate? {
        let q = query.trimmingCharacters(in: .whitespacesAndNewlines)
        let k = (kind ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !q.isEmpty || !k.isEmpty else { return nil }
        var parts: [NSPredicate] = []
        if !q.isEmpty {
            parts.append(NSCompoundPredicate(orPredicateWithSubpredicates: [
                NSPredicate(format: "%K LIKE[cd] %@", NSMetadataItemFSNameKey, "*\(q)*"),
                NSPredicate(format: "%K CONTAINS[cd] %@", NSMetadataItemTextContentKey, q)
            ]))
        }
        if !k.isEmpty {
            if let type = kindContentTypes[k] {
                parts.append(NSPredicate(format: "%K == %@", "kMDItemContentTypeTree", type))
            } else {
                let ext = k.hasPrefix(".") ? String(k.dropFirst()) : k
                let safeExt = ext.filter { $0.isLetter || $0.isNumber }
                guard !safeExt.isEmpty else { return nil }
                parts.append(NSPredicate(format: "%K LIKE[c] %@", NSMetadataItemFSNameKey, "*.\(safeExt)"))
            }
        }
        return parts.count == 1 ? parts[0] : NSCompoundPredicate(andPredicateWithSubpredicates: parts)
    }

    /// Drops hidden files, system and library locations, and anything `readBlockReason` would refuse.
    public static func isListable(path: String, homeDirectory: String = NSHomeDirectory()) -> Bool {
        let low = path.lowercased()
        if readBlockReason(forResolvedPath: path) != nil { return false }
        if path.split(separator: "/").contains(where: { $0.hasPrefix(".") }) { return false }
        if low.hasPrefix(homeDirectory.lowercased() + "/library/") { return false }
        return true
    }

    public static func formatResults(_ files: [FoundFile], query: String, homeDirectory: String = NSHomeDirectory()) -> String {
        guard !files.isEmpty else { return "No files found for \"\(query.prefix(60))\"." }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyy-MM-dd"
        let lines = files.map { file -> String in
            let shown = file.path.hasPrefix(homeDirectory + "/")
                ? "~" + file.path.dropFirst(homeDirectory.count)
                : file.path
            var detail: [String] = []
            if let modified = file.modified { detail.append("modified \(formatter.string(from: modified))") }
            if let size = file.sizeBytes {
                detail.append(size >= 1_048_576 ? String(format: "%.1f MB", Double(size) / 1_048_576.0) : "\(max(1, size / 1024)) KB")
            }
            return detail.isEmpty ? shown : "\(shown) (\(detail.joined(separator: ", ")))"
        }
        return "FILES matching \"\(query.prefix(60))\" (newest first; use read_file with a path to read one):\n"
            + lines.joined(separator: "\n")
    }

    /// Runs one Spotlight search over the user's home folder.
    @MainActor
    public static func findFiles(
        query: String,
        kind: String? = nil,
        limit: Int = defaultResultLimit,
        timeoutSeconds: TimeInterval = 2.5
    ) async -> [FoundFile] {
        guard let predicate = spotlightPredicate(query: query, kind: kind) else { return [] }
        let run = SpotlightRun(predicate: predicate, limit: max(1, min(limit, 40)))
        return await run.start(timeoutSeconds: timeoutSeconds)
    }
}

/// One `NSMetadataQuery` run, kept on the main actor where the query delivers its notifications.
@MainActor
private final class SpotlightRun {
    private let query = NSMetadataQuery()
    private let limit: Int
    private var continuation: CheckedContinuation<[FileTools.FoundFile], Never>?
    private var observer: NSObjectProtocol?
    private var timeoutTask: Task<Void, Never>?
    private var isCancelled = false

    init(predicate: NSPredicate, limit: Int) {
        self.limit = limit
        query.predicate = predicate
        query.searchScopes = [NSMetadataQueryUserHomeScope]
        query.sortDescriptors = [NSSortDescriptor(key: NSMetadataItemFSContentChangeDateKey, ascending: false)]
    }

    func start(timeoutSeconds: TimeInterval) async -> [FileTools.FoundFile] {
        if Task.isCancelled { return [] }
        return await withTaskCancellationHandler {
            await withCheckedContinuation { (cont: CheckedContinuation<[FileTools.FoundFile], Never>) in
                if isCancelled || Task.isCancelled {
                    cleanupQuery()
                    cont.resume(returning: [])
                    return
                }
                continuation = cont
                observer = NotificationCenter.default.addObserver(
                    forName: .NSMetadataQueryDidFinishGathering,
                    object: query,
                    queue: .main
                ) { [weak self] _ in
                    Task { @MainActor in self?.finish() }
                }
                if !query.start() {
                    finish()
                    return
                }
                timeoutTask = Task { @MainActor [weak self] in
                    try? await Task.sleep(nanoseconds: UInt64(max(0, timeoutSeconds) * 1_000_000_000))
                    guard !Task.isCancelled else { return }
                    self?.finish()
                }
            }
        } onCancel: {
            Task { @MainActor in
                self.cancel()
            }
        }
    }

    private func cancel() {
        isCancelled = true
        timeoutTask?.cancel()
        timeoutTask = nil
        cleanupQuery()
        if let cont = continuation {
            continuation = nil
            cont.resume(returning: [])
        }
    }

    private func cleanupQuery() {
        query.disableUpdates()
        query.stop()
        if let observer {
            NotificationCenter.default.removeObserver(observer)
            self.observer = nil
        }
    }

    private func finish() {
        guard let cont = continuation else { return }
        continuation = nil
        timeoutTask?.cancel()
        timeoutTask = nil
        query.disableUpdates()
        var found: [FileTools.FoundFile] = []
        let home = NSHomeDirectory()
        for index in 0..<query.resultCount {
            guard found.count < limit,
                  let item = query.result(at: index) as? NSMetadataItem,
                  let path = item.value(forAttribute: NSMetadataItemPathKey) as? String,
                  FileTools.isListable(path: path, homeDirectory: home) else {
                continue
            }
            let name = (item.value(forAttribute: NSMetadataItemFSNameKey) as? String) ?? (path as NSString).lastPathComponent
            let modified = item.value(forAttribute: NSMetadataItemFSContentChangeDateKey) as? Date
            let size = (item.value(forAttribute: NSMetadataItemFSSizeKey) as? NSNumber)?.intValue
            found.append(FileTools.FoundFile(path: path, name: name, modified: modified, sizeBytes: size))
        }
        cleanupQuery()
        cont.resume(returning: found)
    }
}
