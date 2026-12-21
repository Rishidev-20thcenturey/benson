import Darwin
import Foundation
import os

/// Memory checks before the click model is started (it needs about 1.5 GB while it runs).
public enum LocalClickMemory {
    /// macOS memory pressure: 1 normal, 2 warning, 4 critical (`kern.memorystatus_vm_pressure_level`).
    public static func pressureLevel() -> Int? {
        var level: Int32 = 0
        var size = MemoryLayout<Int32>.size
        guard sysctlbyname("kern.memorystatus_vm_pressure_level", &level, &size, nil, 0) == 0 else { return nil }
        return Int(level)
    }

    /// Share of memory the system counts as available, in percent (`kern.memorystatus_level`).
    public static func availablePercent() -> Int? {
        var level: Int32 = 0
        var size = MemoryLayout<Int32>.size
        guard sysctlbyname("kern.memorystatus_level", &level, &size, nil, 0) == 0 else { return nil }
        return Int(level)
    }

    /// Lowest available share at which the model may start.
    public static let minimumAvailablePercent = 15

    /// Pure gate: start only at normal pressure with enough memory available. Unknown values do not block.
    public static func allowsStart(pressureLevel: Int?, availablePercent: Int?) -> Bool {
        if let level = pressureLevel, level > 1 { return false }
        if let percent = availablePercent, percent < minimumAvailablePercent { return false }
        return true
    }

    public static func allowsStartNow() -> Bool {
        allowsStart(pressureLevel: pressureLevel(), availablePercent: availablePercent())
    }
}

/// Runs llama-server for the local click model: started on first need, bound to 127.0.0.1 on a free
/// port with a per-launch API key, stopped after a few idle minutes, under critical memory pressure and
/// when Benson quits.
public actor LocalClickServer {
    public static let shared = LocalClickServer()

    /// Idle time after which the server is stopped: 10 minutes without a command or a click.
    public static let idleStopSeconds: TimeInterval = 600

    public enum Availability: Sendable, Equatable {
        case ready
        case starting
        case stopped
        case unavailable(String)
    }

    private var process: Process?
    private var endpoint: LlamaServerClient.Endpoint?
    private var startTask: Task<LlamaServerClient.Endpoint?, Never>?
    private var idleTask: Task<Void, Never>?
    private var lastUse = Date()
    private var lastFailure: String?
    private var pressureSource: DispatchSourceMemoryPressure?
    private let runDirectory: URL
    private let logURL: URL
    private let note: @Sendable (String) -> Void

    /// `runDirectory` holds the PID file and the short-lived API key file; `logURL` gets the server's output;
    /// `note` receives one-line status messages (the activity log by default).
    public init(
        runDirectory: URL = LocalClickServer.defaultRunDirectory(),
        logURL: URL = LocalClickServer.logFileURL(),
        note: @escaping @Sendable (String) -> Void = { line in Task { @MainActor in AppState.shared.appendLog(line) } }
    ) {
        self.runDirectory = runDirectory
        self.logURL = logURL
        self.note = note
    }

    /// PID of the running server, readable without the actor so Benson can stop it while quitting.
    private nonisolated static let runningPID = OSAllocatedUnfairLock<pid_t>(initialState: 0)

    // MARK: - Locations

    /// The bundled helper. A built Benson.app only ever uses this one. Builds that run outside an app
    /// bundle (`swift run`, tests) may also use `BENSON_LLAMA_SERVER` or a Homebrew llama-server.
    public nonisolated static func serverBinaryURL(
        bundleURL: URL = Bundle.main.bundleURL,
        environment: [String: String] = ProcessInfo.processInfo.environment,
        isExecutable: (String) -> Bool = { FileManager.default.isExecutableFile(atPath: $0) }
    ) -> URL? {
        let bundled = bundleURL.appendingPathComponent("Contents/Helpers/llama-server")
        if isExecutable(bundled.path) { return bundled }
        guard bundleURL.pathExtension != "app" else { return nil }
        if let override = environment["BENSON_LLAMA_SERVER"], !override.isEmpty, isExecutable(override) {
            return URL(fileURLWithPath: override)
        }
        for dev in ["/opt/homebrew/bin/llama-server", "/usr/local/bin/llama-server"] where isExecutable(dev) {
            return URL(fileURLWithPath: dev)
        }
        return nil
    }

    public nonisolated static func defaultRunDirectory() -> URL {
        LocalClickModelFiles.rootDirectory().appendingPathComponent("run", isDirectory: true)
    }

    private nonisolated static func pidFileURL(in dir: URL = defaultRunDirectory()) -> URL {
        dir.appendingPathComponent("server.pid")
    }

    public nonisolated static func logFileURL() -> URL {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs/Benson/local-click-server.log")
    }

    /// Arguments for llama-server: the settings from the model card, plus local-only hardening.
    public nonisolated static func serverArguments(
        weights: String,
        projector: String,
        port: UInt16,
        apiKeyFile: String
    ) -> [String] {
        [
            "-m", weights,
            "--mmproj", projector,
            "--host", "127.0.0.1",
            "--port", String(port),
            "-c", "4096",
            "-np", "1",
            "-ngl", "99",
            "-b", "1024",
            "-ub", "1024",
            "--cache-ram", "0",
            "--image-max-tokens", "600",
            "--api-key-file", apiKeyFile,
            "--no-webui",
            "--no-slots",
            "--offline",
            // A safety net if Benson ever dies without stopping it: the model is unloaded after 20 idle minutes.
            // (Benson itself stops the server after 10 minutes without a command.)
            "--sleep-idle-seconds", "1200"
        ]
    }

    // MARK: - State

    public func availability() -> Availability {
        if endpoint != nil, process?.isRunning == true { return .ready }
        if startTask != nil { return .starting }
        if let lastFailure { return .unavailable(lastFailure) }
        return .stopped
    }

    /// The endpoint if the server is already up, without starting it.
    public func readyEndpoint() -> LlamaServerClient.Endpoint? {
        guard let endpoint, process?.isRunning == true else { return nil }
        return endpoint
    }

    /// Starts the server in the background when the layer is on and it is not running yet.
    public func prewarm() {
        if readyEndpoint() != nil {
            // The user is active: keep it loaded for another idle period.
            noteUse()
            return
        }
        guard startTask == nil else { return }
        _ = beginStart()
    }

    /// Starts (or keeps) the server when the user starts talking, presses push-to-talk or opens the command
    /// bar, so it is loaded before the first click needs it. Does nothing when the layer is off or the
    /// model is not installed; `beginStart` also refuses under memory pressure.
    public nonisolated static func prewarmIfEnabled() {
        guard LocalClickLayer.isSwitchedOn else { return }
        Task { await LocalClickServer.shared.prewarm() }
    }

    /// Waits for the server (starting it if needed) for at most `timeout` seconds. Nil when it is off,
    /// cannot start, or is not ready in time.
    public func endpoint(waitingUpTo timeout: TimeInterval) async -> LlamaServerClient.Endpoint? {
        if let ready = readyEndpoint() {
            noteUse()
            return ready
        }
        let task = startTask ?? beginStart()
        guard let task else { return nil }
        // Whichever comes first: the start finishing or the timeout. (Awaiting `task.value` does not stop
        // when the waiter is cancelled, so a task group would wait for the slower one.)
        let resumed = OSAllocatedUnfairLock(initialState: false)
        let result: LlamaServerClient.Endpoint? = await withCheckedContinuation { continuation in
            @Sendable func finish(_ value: LlamaServerClient.Endpoint?) {
                let first = resumed.withLock { done -> Bool in
                    defer { done = true }
                    return !done
                }
                if first { continuation.resume(returning: value) }
            }
            Task { finish(await task.value) }
            Task {
                try? await Task.sleep(nanoseconds: UInt64(max(0, timeout) * 1_000_000_000))
                finish(nil)
            }
        }
        if result != nil { noteUse() }
        return result
    }

    public func noteUse() {
        lastUse = Date()
        scheduleIdleStop()
    }

    /// A request failed: if the process is gone, forget it so the next use starts a new one.
    public func noteRequestFailure() {
        if process?.isRunning != true {
            clearProcess()
        }
    }

    public func stop(reason: String) {
        startTask?.cancel()
        startTask = nil
        idleTask?.cancel()
        idleTask = nil
        if let p = process, p.isRunning {
            p.terminate()
            let pid = p.processIdentifier
            DispatchQueue.global().asyncAfter(deadline: .now() + 3) {
                if kill(pid, 0) == 0, Self.isOurServer(pid: pid) {
                    kill(pid, SIGKILL)
                }
            }
            note("Local click model: stopped (\(reason))")
        }
        clearProcess()
    }

    private func clearProcess() {
        process = nil
        endpoint = nil
        if self === LocalClickServer.shared { LocalGroundingReadiness.setServerLoaded(false) }
        pressureSource?.cancel()
        pressureSource = nil
        Self.runningPID.withLock { $0 = 0 }
        try? FileManager.default.removeItem(at: Self.pidFileURL(in: runDirectory))
    }

    private func processExited(pid: pid_t) {
        guard let p = process, p.processIdentifier == pid else { return }
        clearProcess()
        if startTask == nil {
            note("Local click model: llama-server exited")
        }
    }

    private func scheduleIdleStop() {
        idleTask?.cancel()
        idleTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(Self.idleStopSeconds * 1_000_000_000))
            guard !Task.isCancelled else { return }
            await self?.stopIfIdle()
        }
    }

    private func stopIfIdle() {
        if Date().timeIntervalSince(lastUse) >= Self.idleStopSeconds - 1 {
            stop(reason: "idle")
        }
    }

    // MARK: - Start

    private func beginStart() -> Task<LlamaServerClient.Endpoint?, Never>? {
        guard LocalClickLayer.isSwitchedOn else { return nil }
        guard let files = LocalClickModelFiles.installedPaths() else {
            lastFailure = "model not installed"
            return nil
        }
        guard let binary = Self.serverBinaryURL() else {
            lastFailure = "llama-server is not included in this build"
            return nil
        }
        guard LocalClickMemory.allowsStartNow() else {
            if lastFailure != "memory pressure is high" {
                note("Local click model: not started, memory pressure is high (using the usual path)")
            }
            lastFailure = "memory pressure is high"
            return nil
        }
        let task = Task<LlamaServerClient.Endpoint?, Never> { [weak self] in
            guard let self else { return nil }
            let ep = await self.launch(binary: binary, weights: files.weights, projector: files.projector)
            await self.finishStart(ep)
            return ep
        }
        startTask = task
        return task
    }

    private func finishStart(_ ep: LlamaServerClient.Endpoint?) {
        startTask = nil
        if ep != nil {
            lastFailure = nil
            noteUse()
        }
    }

    private nonisolated static func freeLoopbackPort() -> UInt16? {
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return nil }
        defer { close(fd) }
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = 0
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard bound == 0 else { return nil }
        var out = sockaddr_in()
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        let named = withUnsafeMutablePointer(to: &out) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &len) }
        }
        guard named == 0 else { return nil }
        let port = UInt16(bigEndian: out.sin_port)
        return port > 0 ? port : nil
    }

    private nonisolated static func randomKey() -> String {
        var bytes = [UInt8](repeating: 0, count: 24)
        _ = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        return bytes.map { String(format: "%02x", $0) }.joined()
    }

    private func launch(binary: URL, weights: URL, projector: URL) async -> LlamaServerClient.Endpoint? {
        let fm = FileManager.default
        let runDir = runDirectory
        try? fm.createDirectory(at: runDir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        try? fm.createDirectory(at: logURL.deletingLastPathComponent(), withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        fm.createFile(atPath: logURL.path, contents: nil, attributes: [.posixPermissions: 0o600])
        let logHandle = try? FileHandle(forWritingTo: logURL)

        for attempt in 1...2 {
            if Task.isCancelled { return nil }
            guard let port = Self.freeLoopbackPort() else { break }
            let key = Self.randomKey()
            let keyFile = runDir.appendingPathComponent("api-key-\(UUID().uuidString)")
            guard fm.createFile(atPath: keyFile.path, contents: Data((key + "\n").utf8), attributes: [.posixPermissions: 0o600]) else { break }
            defer { try? fm.removeItem(at: keyFile) }

            let p = Process()
            p.executableURL = binary
            p.arguments = Self.serverArguments(weights: weights.path, projector: projector.path, port: port, apiKeyFile: keyFile.path)
            p.environment = [
                "PATH": "/usr/bin:/bin:/usr/sbin:/sbin",
                "HOME": fm.homeDirectoryForCurrentUser.path,
                "TMPDIR": NSTemporaryDirectory()
            ]
            p.standardInput = FileHandle.nullDevice
            p.standardOutput = logHandle ?? FileHandle.nullDevice
            p.standardError = logHandle ?? FileHandle.nullDevice
            p.qualityOfService = .userInitiated
            p.terminationHandler = { [weak self] ended in
                let pid = ended.processIdentifier
                Task { await self?.processExited(pid: pid) }
            }
            let started = Date()
            do {
                try p.run()
            } catch {
                lastFailure = "could not start llama-server"
                return nil
            }
            process = p
            Self.runningPID.withLock { $0 = p.processIdentifier }
            try? "\(p.processIdentifier)\n\(binary.path)\n".write(to: Self.pidFileURL(in: runDir), atomically: true, encoding: .utf8)

            // Wait for the model to load (a few seconds; longer the first time after a restart).
            var healthy = false
            while Date().timeIntervalSince(started) < 60 {
                if Task.isCancelled || !p.isRunning { break }
                if await LlamaServerClient.isHealthy(port: port, timeout: 1) {
                    healthy = true
                    break
                }
                try? await Task.sleep(nanoseconds: 100_000_000)
            }
            guard healthy, p.isRunning else {
                if p.isRunning { p.terminate() }
                clearProcess()
                if attempt == 1 && !Task.isCancelled { continue }
                lastFailure = "llama-server did not start (see \(logURL.path))"
                return nil
            }
            let marker = await LlamaServerClient.fetchMediaMarker(port: port, apiKey: key) ?? "<__media__>"
            let ep = LlamaServerClient.Endpoint(port: port, apiKey: key, mediaMarker: marker)
            endpoint = ep
            if self === LocalClickServer.shared { LocalGroundingReadiness.setServerLoaded(true) }
            watchMemoryPressure()
            let ms = Int(Date().timeIntervalSince(started) * 1000)
            note("Local click model: ready in \(ms) ms")
            return ep
        }
        lastFailure = "could not start llama-server"
        return nil
    }

    private func watchMemoryPressure() {
        pressureSource?.cancel()
        let source = DispatchSource.makeMemoryPressureSource(eventMask: [.critical], queue: .global(qos: .utility))
        source.setEventHandler { [weak self] in
            Task { await self?.stop(reason: "memory pressure is critical") }
        }
        source.resume()
        pressureSource = source
    }

    /// Starts a server with explicit files, without the Settings switch or the model store (tests only).
    func startForTesting(binary: URL, weights: URL, projector: URL) async -> LlamaServerClient.Endpoint? {
        let ep = await launch(binary: binary, weights: weights, projector: projector)
        if ep != nil { lastFailure = nil }
        return ep
    }

    func runningPIDForTesting() -> pid_t? { process?.processIdentifier }

    // MARK: - Process hygiene

    private nonisolated static func executablePath(of pid: pid_t) -> String? {
        var buf = [UInt8](repeating: 0, count: 4 * Int(MAXPATHLEN))
        let n = proc_pidpath(pid, &buf, UInt32(buf.count))
        guard n > 0 else { return nil }
        return String(decoding: buf.prefix(Int(n)), as: UTF8.self)
    }

    /// True when `pid` is a llama-server started by Benson (same executable path as recorded).
    private nonisolated static func isOurServer(pid: pid_t, recordedPath: String? = nil) -> Bool {
        guard pid > 0, let path = executablePath(of: pid) else { return false }
        if let recordedPath { return path == recordedPath }
        return (path as NSString).lastPathComponent == "llama-server"
    }

    /// Physical footprint of the running server (what Activity Monitor shows as Memory), or nil.
    public nonisolated static func serverFootprintBytes() -> UInt64? {
        let pid = runningPID.withLock { $0 }
        guard pid > 0 else { return nil }
        var info = rusage_info_v4()
        let ok = withUnsafeMutablePointer(to: &info) { ptr -> Bool in
            ptr.withMemoryRebound(to: rusage_info_t?.self, capacity: 1) {
                proc_pid_rusage(pid, RUSAGE_INFO_V4, $0) == 0
            }
        }
        return ok ? info.ri_phys_footprint : nil
    }

    /// Stops the server while Benson quits (no waiting, no actor hop).
    public nonisolated static func terminateForAppExit() {
        let pid = runningPID.withLock { $0 }
        guard pid > 0, isOurServer(pid: pid) else { return }
        kill(pid, SIGTERM)
        try? FileManager.default.removeItem(at: pidFileURL())
    }

    /// At launch: stops a server left behind by an earlier Benson that did not quit cleanly.
    public nonisolated static func cleanUpStaleServer() {
        guard let text = try? String(contentsOf: pidFileURL(), encoding: .utf8) else { return }
        let lines = text.split(whereSeparator: \.isNewline).map(String.init)
        defer { try? FileManager.default.removeItem(at: pidFileURL()) }
        guard lines.count >= 2, let pid = pid_t(lines[0]), pid > 0, pid != getpid(),
              isOurServer(pid: pid, recordedPath: lines[1]) else { return }
        kill(pid, SIGTERM)
    }
}
