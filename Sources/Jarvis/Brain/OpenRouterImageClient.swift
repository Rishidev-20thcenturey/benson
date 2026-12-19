import Foundation

/// Generated image payload ready for floating on-screen preview, clipboard copy, or saving.
public struct GeneratedImageArtifact: Equatable, Sendable {
    public let id: UUID
    public let imageData: Data
    public let mimeType: String
    public let prompt: String
    public let modelID: String
    public let caption: String?
    public let estimatedCostUSD: Double?
    public let latencyMs: Int

    public init(
        id: UUID = UUID(),
        imageData: Data,
        mimeType: String,
        prompt: String,
        modelID: String,
        caption: String? = nil,
        estimatedCostUSD: Double? = nil,
        latencyMs: Int = 0
    ) {
        self.id = id
        self.imageData = imageData
        self.mimeType = mimeType
        self.prompt = prompt
        self.modelID = modelID
        self.caption = caption
        self.estimatedCostUSD = estimatedCostUSD
        self.latencyMs = latencyMs
    }

    public var fileExtension: String {
        switch mimeType.lowercased() {
        case "image/jpeg", "image/jpg": return "jpg"
        case "image/webp": return "webp"
        case "image/gif": return "gif"
        default: return "png"
        }
    }
}

/// Hardened OpenRouter image-generation client (`POST https://openrouter.ai/api/v1/chat/completions` with `modalities`).
/// Reuses the user's existing OpenRouter API key, strips credentials on CDN fetches, validates image magic bytes,
/// and caps decoded payload sizes cleanly.
public final class OpenRouterImageClient: @unchecked Sendable {
    public static let shared = OpenRouterImageClient()

    public static let maxDecodedImageBytes = 20 * 1024 * 1024
    public static let allowedAspectRatios: Set<String> = [
        "1:1", "16:9", "9:16", "4:3", "3:4", "3:2", "2:3", "4:5", "5:4", "21:9"
    ]

    public enum ImageError: LocalizedError, Sendable {
        case missingAPIKey
        case missingModel
        case emptyPrompt
        case httpError(Int, String)
        case invalidResponse(String)
        case imageTooLarge

        public var errorDescription: String? {
            switch self {
            case .missingAPIKey:
                return "Missing OpenRouter API key."
            case .missingModel:
                return "No OpenRouter image model selected."
            case .emptyPrompt:
                return "Missing image prompt."
            case .httpError(let status, let detail):
                return "OpenRouter image error (HTTP \(status)): \(detail)"
            case .invalidResponse(let detail):
                return detail
            case .imageTooLarge:
                return "Generated image exceeded the 20 MB safety limit."
            }
        }
    }

    public struct ParsedImageSource: Equatable, Sendable {
        public let dataURL: String?
        public let remoteURL: URL?
        public let rawBase64: String?
        public let caption: String?
        public let costUSD: Double?
    }

    private let session: URLSession = LLMNetworking.makeHardenedSession(requestTimeout: 60, resourceTimeout: 90)

    private init() {}

    public static func sanitizedAspectRatio(_ raw: String?) -> String? {
        guard let trimmed = raw?.trimmingCharacters(in: .whitespacesAndNewlines),
              allowedAspectRatios.contains(trimmed) else {
            return nil
        }
        return trimmed
    }

    public static func buildRequestBody(
        prompt: String,
        modelID: String,
        aspectRatio: String? = nil,
        imageOnlyModality: Bool = false
    ) -> [String: Any] {
        var body: [String: Any] = [
            "model": modelID.trimmingCharacters(in: .whitespacesAndNewlines),
            "modalities": imageOnlyModality ? ["image"] : ["image", "text"],
            "messages": [
                [
                    "role": "user",
                    "content": prompt.trimmingCharacters(in: .whitespacesAndNewlines)
                ]
            ]
        ]
        if let ratio = sanitizedAspectRatio(aspectRatio) {
            body["image_config"] = ["aspect_ratio": ratio]
        }
        return body
    }

    public static func makeRequest(body: [String: Any], apiKey: String) throws -> URLRequest {
        guard let url = URL(string: OpenRouterCatalog.baseURL + "/chat/completions") else {
            throw ImageError.invalidResponse("Invalid OpenRouter endpoint URL.")
        }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.assumesHTTP3Capable = true
        req.setValue("Bearer \(apiKey)", forHTTPHeaderField: "Authorization")
        req.setValue(OpenRouterCatalog.appTitle, forHTTPHeaderField: "X-Title")
        req.setValue(OpenRouterCatalog.appReferer, forHTTPHeaderField: "HTTP-Referer")
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.httpBody = try JSONSerialization.data(withJSONObject: body, options: [.withoutEscapingSlashes])
        return req
    }

    public static func shouldRetryWithImageOnlyModality(statusCode: Int, errorBody: String) -> Bool {
        guard statusCode == 400 || statusCode == 404 || statusCode == 422 else { return false }
        let low = errorBody.lowercased()
        return low.contains("modalit") || low.contains("text output") || low.contains("image-only") || low.contains("no endpoints found")
    }

    /// Extracts the generated image reference (data URL, remote HTTPS URL, or raw base64) from OpenRouter's response JSON.
    public static func parseImageSource(from data: Data) throws -> ParsedImageSource {
        guard let root = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw ImageError.invalidResponse("OpenRouter returned unreadable image response JSON.")
        }
        let costUSD: Double? = {
            if let usage = root["usage"] as? [String: Any] {
                if let c = usage["cost"] as? NSNumber { return c.doubleValue }
                if let c = usage["total_cost"] as? NSNumber { return c.doubleValue }
            }
            return nil
        }()

        // 1. Standard OpenRouter Chat Completions format: choices[0].message.images
        if let choices = root["choices"] as? [[String: Any]], let first = choices.first,
           let message = first["message"] as? [String: Any] {
            let captionText: String? = {
                if let text = message["content"] as? String {
                    let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
                    return t.isEmpty ? nil : t
                }
                if let parts = message["content"] as? [[String: Any]] {
                    let joined = parts.compactMap { part -> String? in
                        guard (part["type"] as? String) == "text", let t = part["text"] as? String else { return nil }
                        return t
                    }.joined(separator: " ").trimmingCharacters(in: .whitespacesAndNewlines)
                    return joined.isEmpty ? nil : joined
                }
                return nil
            }()

            if let images = message["images"] as? [[String: Any]] {
                for item in images {
                    if let source = extractURLString(from: item) {
                        return buildParsedSource(source, caption: captionText, costUSD: costUSD)
                    }
                }
            }
            if let images = message["images"] as? [String], let firstImg = images.first, !firstImg.isEmpty {
                return buildParsedSource(firstImg, caption: captionText, costUSD: costUSD)
            }

            // 2. Fallback: multimodal content array parts containing image_url
            if let parts = message["content"] as? [[String: Any]] {
                for part in parts {
                    if let source = extractURLString(from: part) {
                        return buildParsedSource(source, caption: captionText, costUSD: costUSD)
                    }
                }
            }

            // 3. Fallback: inline base64 data URI inside content string
            if let text = message["content"] as? String,
               let range = text.range(of: "data:image/", options: .caseInsensitive) {
                let tail = String(text[range.lowerBound...])
                let token = tail.prefix { !$0.isWhitespace && $0 != ")" && $0 != "\"" && $0 != "'" }
                if !token.isEmpty {
                    return buildParsedSource(String(token), caption: nil, costUSD: costUSD)
                }
            }

            if let captionText, !captionText.isEmpty {
                throw ImageError.invalidResponse("Model replied without an image: \(String(captionText.prefix(160)))")
            }
        }

        // 4. OpenAI-style /images response fallback: data[0].b64_json or data[0].url
        if let items = root["data"] as? [[String: Any]], let first = items.first {
            if let b64 = first["b64_json"] as? String, !b64.isEmpty {
                return ParsedImageSource(dataURL: nil, remoteURL: nil, rawBase64: b64, caption: nil, costUSD: costUSD)
            }
            if let urlStr = first["url"] as? String, !urlStr.isEmpty {
                return buildParsedSource(urlStr, caption: nil, costUSD: costUSD)
            }
        }

        throw ImageError.invalidResponse("OpenRouter response did not include a generated image.")
    }

    private static func extractURLString(from dict: [String: Any]) -> String? {
        if let imageURLObj = dict["image_url"] as? [String: Any],
           let u = imageURLObj["url"] as? String, !u.isEmpty {
            return u
        }
        if let u = dict["image_url"] as? String, !u.isEmpty {
            return u
        }
        if let u = dict["url"] as? String, !u.isEmpty {
            return u
        }
        if let b64 = dict["b64_json"] as? String, !b64.isEmpty {
            return "data:image/png;base64,\(b64)"
        }
        return nil
    }

    private static func buildParsedSource(_ raw: String, caption: String?, costUSD: Double?) -> ParsedImageSource {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.lowercased().hasPrefix("data:image/") {
            return ParsedImageSource(dataURL: trimmed, remoteURL: nil, rawBase64: nil, caption: caption, costUSD: costUSD)
        }
        if let url = URL(string: trimmed), url.scheme?.lowercased() == "https" {
            return ParsedImageSource(dataURL: nil, remoteURL: url, rawBase64: nil, caption: caption, costUSD: costUSD)
        }
        return ParsedImageSource(dataURL: nil, remoteURL: nil, rawBase64: trimmed, caption: caption, costUSD: costUSD)
    }

    /// Decodes a `data:image/<type>;base64,<payload>` string and validates image magic bytes.
    public static func decodeDataURL(_ dataURL: String) throws -> (data: Data, mimeType: String) {
        guard let comma = dataURL.firstIndex(of: ",") else {
            throw ImageError.invalidResponse("Malformed image data URL.")
        }
        let header = dataURL[..<comma].lowercased()
        guard header.hasPrefix("data:image/"), header.contains(";base64") else {
            throw ImageError.invalidResponse("Unsupported image data URL format.")
        }
        let b64 = String(dataURL[dataURL.index(after: comma)...])
        return try decodeBase64Image(b64)
    }

    public static func decodeBase64Image(_ rawBase64: String) throws -> (data: Data, mimeType: String) {
        // Estimate decoded byte size before allocating to enforce hard cap.
        let estimated = (rawBase64.count * 3) / 4
        if estimated > maxDecodedImageBytes + 4096 {
            throw ImageError.imageTooLarge
        }
        guard let decoded = Data(base64Encoded: rawBase64, options: .ignoreUnknownCharacters), !decoded.isEmpty else {
            throw ImageError.invalidResponse("Could not decode generated image bytes.")
        }
        if decoded.count > maxDecodedImageBytes {
            throw ImageError.imageTooLarge
        }
        guard let mime = detectImageMimeType(decoded) else {
            throw ImageError.invalidResponse("Generated payload was not a valid PNG, JPEG, WebP, or GIF image.")
        }
        return (decoded, mime)
    }

    /// Validates image magic bytes so non-image payloads cannot be treated as images.
    public static func detectImageMimeType(_ data: Data) -> String? {
        guard data.count >= 12 else { return nil }
        let b = [UInt8](data.prefix(12))
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47
            && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A {
            return "image/png"
        }
        // JPEG: FF D8 FF
        if b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF {
            return "image/jpeg"
        }
        // WebP: RIFF .... WEBP
        if b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46
            && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50 {
            return "image/webp"
        }
        // GIF: GIF87a / GIF89a
        if b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x38
            && (b[4] == 0x37 || b[4] == 0x39) && b[5] == 0x61 {
            return "image/gif"
        }
        return nil
    }

    public func generate(
        prompt: String,
        modelID: String,
        apiKey: String,
        aspectRatio: String? = nil,
        imageOnlyPreferred: Bool = false
    ) async throws -> GeneratedImageArtifact {
        let trimmedKey = apiKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedKey.isEmpty else { throw ImageError.missingAPIKey }
        let trimmedModel = modelID.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedModel.isEmpty else { throw ImageError.missingModel }
        let trimmedPrompt = prompt.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedPrompt.isEmpty else { throw ImageError.emptyPrompt }

        let clock = ContinuousClock()
        let start = clock.now

        var useImageOnly = imageOnlyPreferred
        var retried = false
        var responseData = Data()

        while true {
            let body = Self.buildRequestBody(
                prompt: trimmedPrompt,
                modelID: trimmedModel,
                aspectRatio: aspectRatio,
                imageOnlyModality: useImageOnly
            )
            let req = try Self.makeRequest(body: body, apiKey: trimmedKey)
            let (data, resp) = try await session.data(for: req)
            guard let http = resp as? HTTPURLResponse else {
                throw ImageError.invalidResponse("Unexpected response from OpenRouter.")
            }
            if (200..<300).contains(http.statusCode) {
                responseData = data
                break
            }
            let errBody = LLMNetworking.scrubErrorBody(String(decoding: data, as: UTF8.self), secretKey: trimmedKey)
            if !retried && Self.shouldRetryWithImageOnlyModality(statusCode: http.statusCode, errorBody: errBody) {
                retried = true
                useImageOnly.toggle()
                continue
            }
            throw ImageError.httpError(http.statusCode, String(errBody.prefix(240)))
        }

        let source = try Self.parseImageSource(from: responseData)
        let imageData: Data
        let mimeType: String

        if let dataURL = source.dataURL {
            (imageData, mimeType) = try Self.decodeDataURL(dataURL)
        } else if let rawB64 = source.rawBase64 {
            (imageData, mimeType) = try Self.decodeBase64Image(rawB64)
        } else if let remoteURL = source.remoteURL {
            guard remoteURL.scheme?.lowercased() == "https",
                  WebSearchEngine.isSafePublicHTTPURL(remoteURL) else {
                throw ImageError.invalidResponse("Blocked unsafe image download URL.")
            }
            // Never attach Authorization headers when downloading from an external CDN URL.
            var imgReq = URLRequest(url: remoteURL)
            imgReq.httpMethod = "GET"
            let (rawBytes, imgResp) = try await session.data(for: imgReq)
            guard let http = imgResp as? HTTPURLResponse, (200..<300).contains(http.statusCode) else {
                throw ImageError.invalidResponse("Failed to download generated image from provider URL.")
            }
            if rawBytes.count > Self.maxDecodedImageBytes {
                throw ImageError.imageTooLarge
            }
            guard let detected = Self.detectImageMimeType(rawBytes) else {
                throw ImageError.invalidResponse("Downloaded file was not a valid image.")
            }
            imageData = rawBytes
            mimeType = detected
        } else {
            throw ImageError.invalidResponse("No image payload found in OpenRouter response.")
        }

        let elapsed = start.duration(to: clock.now)
        let ms = Int(Double(elapsed.components.seconds) * 1000.0 + Double(elapsed.components.attoseconds) / 1e15)

        return GeneratedImageArtifact(
            imageData: imageData,
            mimeType: mimeType,
            prompt: trimmedPrompt,
            modelID: trimmedModel,
            caption: source.caption,
            estimatedCostUSD: source.costUSD,
            latencyMs: ms
        )
    }
}
