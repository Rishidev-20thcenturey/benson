import CryptoKit
import Darwin
import os
import Foundation
import SwiftUI

/// Files of the optional local click model on disk, in
/// `~/Library/Application Support/Benson/Models/Swooplet-Omni-2B/<revision>/`.
///
/// Each file is checked against its SHA-256 before it is used for the first time. A small marker
/// (`verified.json`) remembers size and modification date, so later launches do not hash 1.4 GB again.
public enum LocalClickModelFiles {
    public static func directory(fileManager fm: FileManager = .default) -> URL {
        let appSupport = fm.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? fm.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support", isDirectory: true)
        return appSupport
            .appendingPathComponent("Benson", isDirectory: true)
            .appendingPathComponent("Models", isDirectory: true)
            .appendingPathComponent(LocalClickModelInfo.displayName, isDirectory: true)
            .appendingPathComponent(LocalClickModelInfo.revision, isDirectory: true)
    }

    /// Parent of all revisions (deleted as a whole by "Delete model").
    public static func rootDirectory() -> URL { directory().deletingLastPathComponent() }

    public static func url(for file: LocalClickModelInfo.File, in dir: URL = directory()) -> URL {
        dir.appendingPathComponent(file.name, isDirectory: false)
    }

    private static let markerName = "verified.json"

    private struct MarkerEntry: Codable, Equatable {
        let sha256: String
        let size: Int64
        let modified: Double
    }

    private static func fingerprint(_ url: URL) -> (size: Int64, modified: Double)? {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
              let size = (attrs[.size] as? NSNumber)?.int64Value,
              let date = attrs[.modificationDate] as? Date else {
            return nil
        }
        return (size, date.timeIntervalSince1970)
    }

    private static func readMarker(in dir: URL) -> [String: MarkerEntry] {
        guard let data = try? Data(contentsOf: dir.appendingPathComponent(markerName)),
              let map = try? JSONDecoder().decode([String: MarkerEntry].self, from: data) else {
            return [:]
        }
        return map
    }

    static func recordVerified(_ file: LocalClickModelInfo.File, in dir: URL = directory()) {
        guard let fp = fingerprint(url(for: file, in: dir)) else { return }
        var map = readMarker(in: dir)
        map[file.name] = MarkerEntry(sha256: file.sha256, size: fp.size, modified: fp.modified)
        if let data = try? JSONEncoder().encode(map) {
            try? data.write(to: dir.appendingPathComponent(markerName), options: [.atomic])
        }
    }

    /// True when the file is present and was verified, and has not changed since.
    public static func isVerified(_ file: LocalClickModelInfo.File, in dir: URL = directory()) -> Bool {
        guard let fp = fingerprint(url(for: file, in: dir)), fp.size == file.size,
              let entry = readMarker(in: dir)[file.name] else {
            return false
        }
        return entry.sha256 == file.sha256 && entry.size == fp.size && entry.modified == fp.modified
    }

    /// Paths for llama-server when both files are installed and verified.
    public static func installedPaths(in dir: URL = directory()) -> (weights: URL, projector: URL)? {
        guard isVerified(LocalClickModelInfo.weights, in: dir), isVerified(LocalClickModelInfo.projector, in: dir) else {
            return nil
        }
        return (url(for: LocalClickModelInfo.weights, in: dir), url(for: LocalClickModelInfo.projector, in: dir))
    }

    /// A copy of the file already downloaded by the Hugging Face tools, if there is one. Their cache keeps
    /// large files as `blobs/<sha256>`, so the name alone says which file it is (the content is still hashed).
    public static func huggingFaceCacheBlob(for file: LocalClickModelInfo.File, home: URL = FileManager.default.homeDirectoryForCurrentUser) -> URL? {
        let repoDir = "models--" + LocalClickModelInfo.repoID.replacingOccurrences(of: "/", with: "--")
        let blob = home
            .appendingPathComponent(".cache/huggingface/hub", isDirectory: true)
            .appendingPathComponent(repoDir, isDirectory: true)
            .appendingPathComponent("blobs", isDirectory: true)
            .appendingPathComponent(file.sha256, isDirectory: false)
        guard let fp = fingerprint(blob), fp.size == file.size else { return nil }
        return blob
    }

    /// Streaming SHA-256 of a file (4 MB reads).
    public static func sha256Hex(of url: URL) throws -> String {
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        var hasher = SHA256()
        while true {
            let chunk: Data? = try autoreleasepool { try handle.read(upToCount: 4 * 1024 * 1024) }
            guard let chunk, !chunk.isEmpty else { break }
            hasher.update(data: chunk)
        }
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }

    /// Git blob id of `data` (how Hugging Face names small, non-LFS files).
    public static func gitBlobSHA1(of data: Data) -> String {
        var hasher = Insecure.SHA1()
        hasher.update(data: Data("blob \(data.count)\u{0}".utf8))
        hasher.update(data: data)
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }

    public static func removeAll() throws {
        let root = rootDirectory()
        if FileManager.default.fileExists(atPath: root.path) {
            try FileManager.default.removeItem(at: root)
        }
    }
}

/// Downloads, checks and deletes the local click model, and tells Settings how it is going.
@MainActor
public final class LocalClickModelStore: ObservableObject {
    public static let shared = LocalClickModelStore()

    public enum Phase: Equatable {
        case notInstalled
        case working(String, fraction: Double?)
        case installed
        case failed(String)
    }

    @Published public private(set) var phase: Phase = .notInstalled
    private var task: Task<Void, Never>?

    private init() {
        phase = LocalClickModelFiles.installedPaths() != nil ? .installed : .notInstalled
    }

    public var isInstalled: Bool { phase == .installed }
    public var isWorking: Bool {
        if case .working = phase { return true }
        return false
    }

    public func refresh() {
        guard !isWorking else { return }
        phase = LocalClickModelFiles.installedPaths() != nil ? .installed : .notInstalled
    }

    /// Gets both files: reuses a verified copy from the Hugging Face cache when there is one, otherwise
    /// downloads from Hugging Face. Safe to call again; finished files are skipped.
    public func install() {
        guard task == nil else { return }
        if LocalClickModelFiles.installedPaths() != nil {
            phase = .installed
            return
        }
        phase = .working("Preparing…", fraction: nil)
        task = Task { [weak self] in
            let report: @Sendable (String, Double?) -> Void = { message, fraction in
                Task { @MainActor in
                    guard let self, self.task != nil else { return }
                    self.phase = .working(message, fraction: fraction)
                }
            }
            let result = await Task.detached(priority: .utility) {
                await LocalClickModelInstaller.install(report: report)
            }.value
            guard let self else { return }
            self.task = nil
            switch result {
            case .success:
                self.phase = .installed
                AppState.shared.appendLog("Local click model: installed and verified")
            case .failure(let error):
                if Task.isCancelled || (error as? CancellationError) != nil {
                    self.phase = .notInstalled
                } else {
                    self.phase = .failed(LocalClickModelInstaller.describe(error))
                    AppState.shared.appendLog("Local click model: \(LocalClickModelInstaller.describe(error))")
                }
            }
        }
    }

    public func cancel() {
        task?.cancel()
        task = nil
        LocalClickModelInstaller.cancelActiveDownload()
        phase = LocalClickModelFiles.installedPaths() != nil ? .installed : .notInstalled
    }

    /// Stops the server and removes the files. Files reused from the Hugging Face cache stay there.
    public func delete() {
        cancel()
        Task {
            await LocalClickServer.shared.stop(reason: "model deleted")
            do {
                try LocalClickModelFiles.removeAll()
                self.phase = .notInstalled
            } catch {
                self.phase = .failed("Could not delete the model: \(error.localizedDescription)")
            }
        }
    }
}

/// The work behind `LocalClickModelStore.install()`, off the main thread.
enum LocalClickModelInstaller {
    struct InstallError: LocalizedError {
        let message: String
        var errorDescription: String? { message }
    }

    static func describe(_ error: Error) -> String {
        if let e = error as? InstallError { return e.message }
        if let e = error as? URLError {
            switch e.code {
            case .notConnectedToInternet, .networkConnectionLost: return "Download failed: no internet connection."
            case .timedOut: return "Download timed out. Try again."
            default: return "Download failed (\(e.code.rawValue)). Try again."
            }
        }
        return "Install failed: \(error.localizedDescription)"
    }

    private static let activeDownload = OSAllocatedUnfairLock<URLSessionDownloadTask?>(uncheckedState: nil)

    static func cancelActiveDownload() {
        let task = activeDownload.withLock { current -> URLSessionDownloadTask? in
            defer { current = nil }
            return current
        }
        task?.cancel()
    }

    /// Expected hashes: from the Hugging Face API at the pinned revision, cross-checked against the values
    /// built into Benson. If the API cannot be reached, the built-in values are used.
    static func expectedFiles() async throws -> [LocalClickModelInfo.File] {
        var req = URLRequest(url: LocalClickModelInfo.treeAPIURL)
        req.timeoutInterval = 15
        let fromAPI: [String: (sha256: String, size: Int64)]
        if let (data, resp) = try? await URLSession.shared.data(for: req),
           (resp as? HTTPURLResponse)?.statusCode == 200 {
            fromAPI = LocalClickModelInfo.parseTreeAPI(data)
        } else {
            fromAPI = [:]
        }
        return try LocalClickModelInfo.files.map { file in
            guard let api = fromAPI[file.name] else { return file }
            guard api.sha256 == file.sha256, api.size == file.size else {
                throw InstallError(message: "Hugging Face reports a different file for \(file.name). Not installed.")
            }
            return LocalClickModelInfo.File(name: file.name, sha256: api.sha256, size: api.size)
        }
    }

    static func install(report: @escaping @Sendable (String, Double?) -> Void) async -> Result<Void, Error> {
        do {
            let fm = FileManager.default
            let dir = LocalClickModelFiles.directory()
            try fm.createDirectory(at: dir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            let files = try await expectedFiles()
            let missing = files.filter { !LocalClickModelFiles.isVerified($0, in: dir) }
            let missingBytes = missing.reduce(Int64(0)) { $0 + $1.size }
            if let free = try? dir.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey])
                .volumeAvailableCapacityForImportantUsage,
               free < missingBytes + 300 * 1024 * 1024 {
                throw InstallError(message: "Not enough disk space: about 1.4 GB is needed.")
            }

            var doneBytes: Int64 = files.filter { !missing.contains($0) }.reduce(0) { $0 + $1.size }
            let total = Double(LocalClickModelInfo.totalBytes)
            for file in missing {
                try Task.checkCancellation()
                let dest = LocalClickModelFiles.url(for: file, in: dir)
                let partial = dir.appendingPathComponent(file.name + ".partial")
                try? fm.removeItem(at: partial)

                if let cached = LocalClickModelFiles.huggingFaceCacheBlob(for: file) {
                    report("Copying from the Hugging Face cache…", Double(doneBytes) / total)
                    // A clone on the same APFS volume takes no extra disk space; elsewhere this is a plain copy.
                    if copyfile(cached.path, partial.path, nil, copyfile_flags_t(COPYFILE_CLONE | COPYFILE_DATA)) != 0 {
                        try? fm.removeItem(at: partial)
                        try fm.copyItem(at: cached, to: partial)
                    }
                } else {
                    let base = doneBytes
                    try await download(LocalClickModelInfo.downloadURL(for: file.name), to: partial) { written in
                        report("Downloading…", (Double(base) + Double(written)) / total)
                    }
                }
                try Task.checkCancellation()
                report("Checking the file…", Double(doneBytes + file.size) / total)
                let actual = try LocalClickModelFiles.sha256Hex(of: partial)
                guard actual == file.sha256 else {
                    try? fm.removeItem(at: partial)
                    throw InstallError(message: "\(file.name) did not match its SHA-256. Removed it; try again.")
                }
                try? fm.removeItem(at: dest)
                try fm.moveItem(at: partial, to: dest)
                LocalClickModelFiles.recordVerified(file, in: dir)
                doneBytes += file.size
            }
            await fetchNotices(into: dir)
            guard LocalClickModelFiles.installedPaths(in: dir) != nil else {
                throw InstallError(message: "The model files could not be checked.")
            }
            return .success(())
        } catch {
            return .failure(error)
        }
    }

    /// LICENSE and NOTICE.txt are kept next to the model, as its notice asks. Best effort: Benson also
    /// ships both texts in its own licence folder.
    private static func fetchNotices(into dir: URL) async {
        for notice in LocalClickModelInfo.noticeFiles {
            let dest = dir.appendingPathComponent(notice.name)
            if FileManager.default.fileExists(atPath: dest.path) { continue }
            var req = URLRequest(url: LocalClickModelInfo.downloadURL(for: notice.name))
            req.timeoutInterval = 15
            guard let (data, resp) = try? await URLSession.shared.data(for: req),
                  (resp as? HTTPURLResponse)?.statusCode == 200,
                  data.count < 200_000,
                  LocalClickModelFiles.gitBlobSHA1(of: data) == notice.gitBlobSHA1 else {
                continue
            }
            try? data.write(to: dest, options: [.atomic])
        }
    }

    private final class DownloadDelegate: NSObject, URLSessionDownloadDelegate, @unchecked Sendable {
        let destination: URL
        let progress: @Sendable (Int64) -> Void
        private let lock = NSLock()
        private var continuation: CheckedContinuation<Void, Error>?
        private var moveError: Error?
        private var lastReport = Date.distantPast

        init(destination: URL, progress: @escaping @Sendable (Int64) -> Void) {
            self.destination = destination
            self.progress = progress
        }

        func setContinuation(_ c: CheckedContinuation<Void, Error>) {
            lock.lock(); continuation = c; lock.unlock()
        }

        private func finish(_ error: Error?) {
            lock.lock()
            let c = continuation
            continuation = nil
            lock.unlock()
            if let error { c?.resume(throwing: error) } else { c?.resume() }
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
            completionHandler(SmartTurnController.isTrustedDownloadURL(request.url) ? request : nil)
        }

        func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64,
                        totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64) {
            let now = Date()
            if now.timeIntervalSince(lastReport) > 0.25 {
                lastReport = now
                progress(totalBytesWritten)
            }
        }

        func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
            let status = (downloadTask.response as? HTTPURLResponse)?.statusCode ?? 0
            guard (200..<300).contains(status) else {
                moveError = InstallError(message: "Download failed (HTTP \(status)).")
                return
            }
            do {
                try? FileManager.default.removeItem(at: destination)
                try FileManager.default.moveItem(at: location, to: destination)
            } catch {
                moveError = error
            }
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
            finish(error ?? moveError)
        }
    }

    private static func download(_ url: URL, to destination: URL, progress: @escaping @Sendable (Int64) -> Void) async throws {
        guard SmartTurnController.isTrustedDownloadURL(url) else {
            throw InstallError(message: "Refused an untrusted download address.")
        }
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 60
        cfg.timeoutIntervalForResource = 3 * 60 * 60
        let delegate = DownloadDelegate(destination: destination, progress: progress)
        let session = URLSession(configuration: cfg, delegate: delegate, delegateQueue: nil)
        defer { session.finishTasksAndInvalidate() }
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (c: CheckedContinuation<Void, Error>) in
                delegate.setContinuation(c)
                let task = session.downloadTask(with: url)
                activeDownload.withLockUnchecked { $0 = task }
                task.resume()
            }
        } onCancel: {
            cancelActiveDownload()
        }
        activeDownload.withLockUnchecked { $0 = nil }
    }
}
