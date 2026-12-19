import Foundation

public enum OpenRouterCatalog {
    public static let baseURL = "https://openrouter.ai/api/v1"
    public static let defaultModel = "anthropic/claude-haiku-5.5"
    public static let defaultDeepAnthropicModel = "anthropic/claude-sonnet-5.5"
    public static let appTitle = "Benson"
    public static let appReferer = "https://github.com/kenveroworks/benson"

    public static func usesAnthropicMessagesAPI(modelID: String) -> Bool {
        modelID.trimmingCharacters(in: .whitespacesAndNewlines).lowercased().hasPrefix("anthropic/")
    }

    /// Deep-escalation target for OpenRouter models (mirrors direct Anthropic Haiku -> Sonnet escalation).
    public static func deepModelID(for modelID: String, useDeepEscalation: Bool) -> String {
        let trimmed = modelID.trimmingCharacters(in: .whitespacesAndNewlines)
        guard useDeepEscalation else { return trimmed }
        if trimmed.lowercased() == defaultModel {
            return defaultDeepAnthropicModel
        }
        return trimmed
    }

    public struct Pricing: Equatable, Sendable {
        public let promptPerToken: Double?
        public let completionPerToken: Double?
        public let imagePrice: Double?
        public let requestPrice: Double?

        public init(
            promptPerToken: Double? = nil,
            completionPerToken: Double? = nil,
            imagePrice: Double? = nil,
            requestPrice: Double? = nil
        ) {
            self.promptPerToken = promptPerToken
            self.completionPerToken = completionPerToken
            self.imagePrice = imagePrice
            self.requestPrice = requestPrice
        }

        /// Compact chat price tag for selector rows (e.g. "$0.10/$0.50 /M" or "Free").
        /// Returns nil for dynamic routers (-1) or missing/invalid pricing.
        public var chatPriceLabel: String? {
            guard let p = promptPerToken, let c = completionPerToken, p >= 0, c >= 0 else {
                return nil
            }
            if p == 0 && c == 0 {
                return "Free"
            }
            let inM = Self.formatUSD(p * 1_000_000.0)
            let outM = Self.formatUSD(c * 1_000_000.0)
            return "\(inM)/\(outM) /M"
        }

        /// Compact image generation price tag for selector rows (e.g. "$0.04/img", "$30/M out", or "Free").
        /// Returns nil when OpenRouter does not publish a fixed non-negative price.
        public var imagePriceLabel: String? {
            if let img = imagePrice, img > 0 {
                return "\(Self.formatUSD(img))/img"
            }
            if let req = requestPrice, req > 0 {
                return "\(Self.formatUSD(req))/img"
            }
            if let comp = completionPerToken, comp > 0 {
                return "\(Self.formatUSD(comp * 1_000_000.0))/M out"
            }
            let pZero = (promptPerToken ?? 0) == 0
            let cZero = (completionPerToken ?? 0) == 0
            let imgZero = (imagePrice ?? 0) == 0
            let reqZero = (requestPrice ?? 0) == 0
            let hasAnyZero = (promptPerToken == 0) || (completionPerToken == 0) || (imagePrice == 0) || (requestPrice == 0)
            if hasAnyZero && pZero && cZero && imgZero && reqZero {
                return "Free"
            }
            return nil
        }

        public var chatPriceDetail: String? {
            guard let p = promptPerToken, let c = completionPerToken, p >= 0, c >= 0 else {
                return nil
            }
            if p == 0 && c == 0 { return "Free" }
            return "\(Self.formatUSD(p * 1_000_000.0)) input / \(Self.formatUSD(c * 1_000_000.0)) output per 1M tokens"
        }

        public var imagePriceDetail: String? {
            if let img = imagePrice, img > 0 {
                return "\(Self.formatUSD(img)) per generated image"
            }
            if let req = requestPrice, req > 0 {
                return "\(Self.formatUSD(req)) per image request"
            }
            if let comp = completionPerToken, comp > 0 {
                return "\(Self.formatUSD(comp * 1_000_000.0)) per 1M output tokens (token-priced image model)"
            }
            return imagePriceLabel == "Free" ? "Free" : nil
        }

        public static func formatUSD(_ value: Double) -> String {
            guard value.isFinite, value >= 0 else { return "$0" }
            if value == 0 { return "$0" }
            if value < 0.001 {
                return String(format: "$%.4f", value)
            }
            if value < 0.01 {
                return String(format: "$%.3f", value)
            }
            if value < 10.0 {
                let rounded = (value * 100.0).rounded() / 100.0
                if abs(rounded - rounded.rounded()) < 0.0001 {
                    return String(format: "$%.0f", rounded)
                }
                return String(format: "$%.2f", rounded)
            }
            let rounded = (value * 10.0).rounded() / 10.0
            if abs(rounded - rounded.rounded()) < 0.0001 {
                return String(format: "$%.0f", rounded)
            }
            return String(format: "$%.1f", rounded)
        }
    }

    public struct Model: Identifiable, Equatable, Sendable {
        public let id: String
        public let name: String
        public let pricing: Pricing?
        public let supportsTextOutput: Bool

        public init(
            id: String,
            name: String,
            pricing: Pricing? = nil,
            supportsTextOutput: Bool = true
        ) {
            self.id = id
            self.name = name
            self.pricing = pricing
            self.supportsTextOutput = supportsTextOutput
        }

        public var chatPriceLabel: String? { pricing?.chatPriceLabel }
        public var imagePriceLabel: String? { pricing?.imagePriceLabel }

        public func matches(_ query: String) -> Bool {
            query.isEmpty || name.localizedCaseInsensitiveContains(query) || id.localizedCaseInsensitiveContains(query)
        }
    }

    public struct Catalog: Equatable, Sendable {
        public let chatModels: [Model]
        public let imageModels: [Model]

        public init(chatModels: [Model], imageModels: [Model]) {
            self.chatModels = chatModels
            self.imageModels = imageModels
        }
    }

    private struct Response: Decodable {
        struct Entry: Decodable {
            struct Architecture: Decodable {
                let inputModalities: [String]?
                let outputModalities: [String]?
            }

            struct RawPricing: Decodable {
                let prompt: String?
                let completion: String?
                let image: String?
                let request: String?
            }

            let id: String
            let name: String?
            let architecture: Architecture?
            let supportedParameters: [String]?
            let pricing: RawPricing?
        }

        let data: [Entry]
    }

    private static func parseDouble(_ raw: String?) -> Double? {
        guard let trimmed = raw?.trimmingCharacters(in: .whitespacesAndNewlines),
              !trimmed.isEmpty,
              let val = Double(trimmed),
              val.isFinite else {
            return nil
        }
        return val
    }

    private static func parsePricing(_ raw: Response.Entry.RawPricing?) -> Pricing? {
        guard let raw else { return nil }
        let p = parseDouble(raw.prompt)
        let c = parseDouble(raw.completion)
        let img = parseDouble(raw.image)
        let req = parseDouble(raw.request)
        if p == nil && c == nil && img == nil && req == nil {
            return nil
        }
        return Pricing(promptPerToken: p, completionPerToken: c, imagePrice: img, requestPrice: req)
    }

    public static func catalog(from data: Data) throws -> Catalog {
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        let entries = try decoder.decode(Response.self, from: data).data

        var seenChat = Set<String>()
        var seenImage = Set<String>()
        var chat: [Model] = []
        var image: [Model] = []

        for entry in entries {
            guard !entry.id.isEmpty, !entry.id.hasSuffix(":batch") else { continue }
            let inMods = entry.architecture?.inputModalities ?? []
            let outMods = entry.architecture?.outputModalities ?? []
            let params = entry.supportedParameters ?? []
            let pricing = parsePricing(entry.pricing)
            let displayName = (entry.name?.isEmpty == false ? entry.name! : entry.id)

            if inMods.contains("image"),
               outMods.contains("text"),
               params.contains("tools"),
               seenChat.insert(entry.id).inserted {
                chat.append(Model(
                    id: entry.id,
                    name: displayName,
                    pricing: pricing,
                    supportsTextOutput: true
                ))
            }

            if outMods.contains("image"),
               seenImage.insert(entry.id).inserted {
                image.append(Model(
                    id: entry.id,
                    name: displayName,
                    pricing: pricing,
                    supportsTextOutput: outMods.contains("text")
                ))
            }
        }

        chat.sort { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
        image.sort { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
        return Catalog(chatModels: chat, imageModels: image)
    }

    public static func models(from data: Data) throws -> [Model] {
        try catalog(from: data).chatModels
    }

    public static func imageModels(from data: Data) throws -> [Model] {
        try catalog(from: data).imageModels
    }

    public static func fetchCatalog() async throws -> Catalog {
        guard let url = URL(string: baseURL + "/models") else { throw URLError(.badURL) }
        var req = URLRequest(url: url)
        req.setValue(appTitle, forHTTPHeaderField: "X-Title")
        req.setValue(appReferer, forHTTPHeaderField: "HTTP-Referer")
        let session = LLMNetworking.makeHardenedSession(requestTimeout: 12, resourceTimeout: 20)
        defer { session.finishTasksAndInvalidate() }
        let (data, response) = try await session.data(for: req)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw URLError(.badServerResponse) }
        let parsed = try catalog(from: data)
        guard !parsed.chatModels.isEmpty else { throw URLError(.cannotParseResponse) }
        return parsed
    }

    public static func fetch() async throws -> [Model] {
        try await fetchCatalog().chatModels
    }
}
