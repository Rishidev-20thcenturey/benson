import Foundation

/// Per-model-family fit for the shared prompt and tool definition.
///
/// Benson's system prompt, `execute_batch` description and plan schema are tuned on Claude Haiku. Another model
/// family can need a nudge (for example a reminder that `open_url` takes only https URLs, or a shorter op
/// description). A profile supplies that nudge without forking the prompt:
///
/// - `systemPromptAddendum` is appended after the shared prompt, separated by a blank line.
/// - `toolDescription` replaces the one-line `execute_batch` description.
/// - `opDescription` replaces the long description of the action `op` field inside the schema.
///
/// The profile is chosen automatically from the model id (first match in `registered` wins; ids are compared
/// lowercased, so "xiaomi/mimo-v2.6-flash" and "MiMo" both match a "mimo" substring). Models without a match,
/// Haiku included, get `standard`, which changes nothing: the request bytes stay identical to the shared prompt
/// and schema, so prompt caches and the tuned Haiku behavior are untouched (tests pin this).
///
/// To add a profile, append to `registered` with the narrowest match that works, keep the addendum short and
/// factual, and only ship one that was tested against the model it targets. The list is empty on purpose:
/// no model other than Haiku has been tuned yet.
public struct ModelPromptProfile: Sendable, Equatable {
    public let id: String
    /// Lowercased prefixes of the model id (with or without a "vendor/" part) that select this profile.
    public let modelPrefixes: [String]
    /// Lowercased substrings of the model id that select this profile.
    public let modelSubstrings: [String]
    public let systemPromptAddendum: String?
    public let toolDescription: String?
    public let opDescription: String?

    public init(
        id: String,
        modelPrefixes: [String] = [],
        modelSubstrings: [String] = [],
        systemPromptAddendum: String? = nil,
        toolDescription: String? = nil,
        opDescription: String? = nil
    ) {
        self.id = id
        self.modelPrefixes = modelPrefixes.map { $0.lowercased() }
        self.modelSubstrings = modelSubstrings.map { $0.lowercased() }
        self.systemPromptAddendum = systemPromptAddendum
        self.toolDescription = toolDescription
        self.opDescription = opDescription
    }

    public func matches(modelID: String) -> Bool {
        let m = modelID.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !m.isEmpty else { return false }
        let bare = m.split(separator: "/").last.map(String.init) ?? m
        if modelPrefixes.contains(where: { m.hasPrefix($0) || bare.hasPrefix($0) }) { return true }
        return modelSubstrings.contains { m.contains($0) }
    }

    /// True when the profile changes nothing about the request.
    public var isNeutral: Bool {
        systemPromptAddendum == nil && toolDescription == nil && opDescription == nil
    }
}

public enum ModelPromptProfiles {
    /// The shared prompt and schema, unchanged.
    public static let standard = ModelPromptProfile(id: "standard")

    /// Shared one-line description of the `execute_batch` tool.
    public static let defaultToolDescription = "Execute batched macOS/web actions, draw on screen, and reply concisely when done."

    /// Ordered profiles, first match wins. Empty until a profile is tested against its model (see the type doc).
    public static let registered: [ModelPromptProfile] = []

    public static func profile(for modelID: String, in profiles: [ModelPromptProfile] = registered) -> ModelPromptProfile {
        profiles.first { $0.matches(modelID: modelID) } ?? standard
    }

    /// The system prompt for this model: `base` itself unless the profile adds to it.
    public static func systemPrompt(_ base: String, for modelID: String, in profiles: [ModelPromptProfile] = registered) -> String {
        let p = profile(for: modelID, in: profiles)
        guard let addendum = p.systemPromptAddendum?.trimmingCharacters(in: .whitespacesAndNewlines),
              !addendum.isEmpty else { return base }
        return base + "\n\n" + addendum
    }

    public static func toolDescription(for modelID: String, in profiles: [ModelPromptProfile] = registered) -> String {
        profile(for: modelID, in: profiles).toolDescription ?? defaultToolDescription
    }

    /// The ordered `execute_batch` schema JSON for this model. The shared constant unless the profile replaces
    /// the op description; variants are built once per profile and cached.
    public static func planSchemaJSON(for modelID: String, in profiles: [ModelPromptProfile] = registered) -> String {
        let p = profile(for: modelID, in: profiles)
        guard let opDescription = p.opDescription else { return JarvisPrompts.executeBatchSchemaOrderedJSON }
        return SchemaVariantCache.shared.json(profileID: p.id, opDescription: opDescription)
    }

    /// The plan schema dictionary with a different `op` description (for clients that send the dictionary).
    public static func planSchema(withOpDescription opDescription: String) -> [String: Any] {
        var schema = JarvisPrompts.executeBatchJSONSchema
        guard var props = schema["properties"] as? [String: Any],
              var actions = props["actions"] as? [String: Any],
              var items = actions["items"] as? [String: Any],
              var itemProps = items["properties"] as? [String: Any],
              var op = itemProps["op"] as? [String: Any] else { return schema }
        op["description"] = opDescription
        itemProps["op"] = op
        items["properties"] = itemProps
        actions["items"] = items
        props["actions"] = actions
        schema["properties"] = props
        return schema
    }

    private final class SchemaVariantCache: @unchecked Sendable {
        static let shared = SchemaVariantCache()
        private let lock = NSLock()
        private var cache: [String: String] = [:]

        func json(profileID: String, opDescription: String) -> String {
            let key = profileID + "|" + opDescription
            if let hit = lock.withLock({ cache[key] }) { return hit }
            let built = JarvisPrompts.orderedPlanSchemaJSON(ModelPromptProfiles.planSchema(withOpDescription: opDescription))
            lock.withLock { cache[key] = built }
            return built
        }
    }
}
