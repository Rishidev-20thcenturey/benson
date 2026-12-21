import Foundation

/// Minimal client for the local llama-server that runs the click model. It only talks to 127.0.0.1,
/// sends the raw prompt to `/completion` (so the text is exactly the documented format) and reads the
/// per-token probabilities that the confidence gates need.
public struct LlamaServerClient: Sendable {
    public struct Endpoint: Sendable, Equatable {
        public let port: UInt16
        public let apiKey: String
        /// Placeholder for an image in the prompt. llama-server picks a new random one at each start.
        public let mediaMarker: String

        public init(port: UInt16, apiKey: String, mediaMarker: String) {
            self.port = port
            self.apiKey = apiKey
            self.mediaMarker = mediaMarker
        }

        public var baseURL: URL { URL(string: "http://127.0.0.1:\(port)")! }
    }

    public struct Completion: Sendable, Equatable {
        public let text: String
        public let tokens: [LocalClickToken]
        public let promptTokens: Int?
        public let elapsedMs: Int
    }

    public enum ClientError: Error, Equatable {
        case http(Int)
        case badResponse
        case timedOut
    }

    public let endpoint: Endpoint
    private let session: URLSession

    public init(endpoint: Endpoint, configuration: URLSessionConfiguration? = nil) {
        self.endpoint = endpoint
        let cfg = configuration ?? URLSessionConfiguration.ephemeral
        cfg.connectionProxyDictionary = [:]
        cfg.requestCachePolicy = .reloadIgnoringLocalCacheData
        cfg.urlCache = nil
        cfg.httpCookieStorage = nil
        cfg.timeoutIntervalForRequest = 30
        cfg.timeoutIntervalForResource = 60
        self.session = URLSession(configuration: cfg)
    }

    /// Request body for `/completion`: greedy decoding, a short answer and `nProbs` alternatives per token.
    public static func completionBody(prompt: String, images: [Data], nPredict: Int, nProbs: Int) -> [String: Any] {
        let promptField: Any = images.isEmpty
            ? prompt
            : ["prompt_string": prompt, "multimodal_data": images.map { $0.base64EncodedString() }] as [String: Any]
        return [
            "prompt": promptField,
            "n_predict": nPredict,
            "temperature": 0,
            "top_k": 1,
            "n_probs": nProbs,
            "cache_prompt": true,
            "stream": false
        ]
    }

    /// Reads `content` and the token probabilities from a `/completion` response. Handles the current
    /// format (`completion_probabilities[].logprob` and `top_logprobs`) and the older one (`probs`).
    public static func parseCompletion(_ data: Data, elapsedMs: Int) -> Completion? {
        guard let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let content = obj["content"] as? String else {
            return nil
        }
        var tokens: [LocalClickToken] = []
        for entry in (obj["completion_probabilities"] as? [[String: Any]]) ?? [] {
            if let logprob = (entry["logprob"] as? NSNumber)?.doubleValue {
                let text = entry["token"] as? String ?? ""
                let alts = ((entry["top_logprobs"] as? [[String: Any]]) ?? []).compactMap { alt -> LocalClickToken.Alternative? in
                    guard let lp = (alt["logprob"] as? NSNumber)?.doubleValue else { return nil }
                    return LocalClickToken.Alternative(text: alt["token"] as? String ?? "", prob: exp(lp))
                }
                tokens.append(LocalClickToken(text: text, prob: exp(logprob), alternatives: alts))
            } else if let probs = entry["probs"] as? [[String: Any]] {
                let text = entry["content"] as? String ?? ""
                let alts = probs.compactMap { alt -> LocalClickToken.Alternative? in
                    guard let p = (alt["prob"] as? NSNumber)?.doubleValue else { return nil }
                    return LocalClickToken.Alternative(text: alt["tok_str"] as? String ?? "", prob: p)
                }
                let own = alts.first(where: { $0.text == text })?.prob ?? alts.first?.prob ?? 0
                tokens.append(LocalClickToken(text: text, prob: own, alternatives: alts))
            }
        }
        let promptTokens = ((obj["timings"] as? [String: Any])?["prompt_n"] as? NSNumber)?.intValue
            ?? (obj["tokens_evaluated"] as? NSNumber)?.intValue
        return Completion(text: content, tokens: tokens, promptTokens: promptTokens, elapsedMs: elapsedMs)
    }

    public func complete(
        prompt: String,
        images: [Data] = [],
        nPredict: Int = 16,
        nProbs: Int = LocalClickPolicy.tokenAlternatives,
        timeout: TimeInterval
    ) async throws -> Completion {
        var req = URLRequest(url: endpoint.baseURL.appendingPathComponent("completion"))
        req.httpMethod = "POST"
        req.timeoutInterval = timeout
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.setValue("Bearer \(endpoint.apiKey)", forHTTPHeaderField: "Authorization")
        req.httpBody = try JSONSerialization.data(
            withJSONObject: Self.completionBody(prompt: prompt, images: images, nPredict: nPredict, nProbs: nProbs)
        )
        let start = Date()
        let (data, resp): (Data, URLResponse)
        do {
            (data, resp) = try await session.data(for: req)
        } catch let err as URLError where err.code == .timedOut {
            throw ClientError.timedOut
        }
        let ms = Int(Date().timeIntervalSince(start) * 1000)
        guard let http = resp as? HTTPURLResponse else { throw ClientError.badResponse }
        guard http.statusCode == 200 else { throw ClientError.http(http.statusCode) }
        guard let parsed = Self.parseCompletion(data, elapsedMs: ms) else { throw ClientError.badResponse }
        return parsed
    }

    /// `true` once the model is loaded (`/health` answers 503 while loading).
    public static func isHealthy(port: UInt16, timeout: TimeInterval = 1) async -> Bool {
        var req = URLRequest(url: URL(string: "http://127.0.0.1:\(port)/health")!)
        req.timeoutInterval = timeout
        let cfg = URLSessionConfiguration.ephemeral
        cfg.connectionProxyDictionary = [:]
        let session = URLSession(configuration: cfg)
        defer { session.finishTasksAndInvalidate() }
        guard let (data, resp) = try? await session.data(for: req),
              (resp as? HTTPURLResponse)?.statusCode == 200,
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            return false
        }
        return (obj["status"] as? String) == "ok"
    }

    /// The media marker from `/props` (`media_marker`), or nil.
    public static func fetchMediaMarker(port: UInt16, apiKey: String, timeout: TimeInterval = 2) async -> String? {
        var req = URLRequest(url: URL(string: "http://127.0.0.1:\(port)/props")!)
        req.timeoutInterval = timeout
        req.setValue("Bearer \(apiKey)", forHTTPHeaderField: "Authorization")
        let cfg = URLSessionConfiguration.ephemeral
        cfg.connectionProxyDictionary = [:]
        let session = URLSession(configuration: cfg)
        defer { session.finishTasksAndInvalidate() }
        guard let (data, resp) = try? await session.data(for: req),
              (resp as? HTTPURLResponse)?.statusCode == 200 else {
            return nil
        }
        return parseMediaMarker(data)
    }

    public static func parseMediaMarker(_ data: Data) -> String? {
        guard let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        if let marker = obj["media_marker"] as? String, marker.count >= 5 { return marker }
        return nil
    }
}
