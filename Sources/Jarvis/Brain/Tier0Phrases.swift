import Foundation

/// Phrase parsing for the local instant-open path ("open YouTube", "go to X", "pull up Twitter please").
public enum Tier0Phrases {
    /// Lead verbs of the instant-open path, longest first so "open up" wins over "open".
    public static let openPrefixes: [String] = [
        "open up ", "open ", "go onto ", "go on ", "go to ", "head to ",
        "navigate to ", "take me to ", "switch to ", "pull up ", "bring up ",
        "launch ", "start ", "visit ", "show me ", "get on "
    ]

    /// Courtesy words after the target that are not part of its name ("open X please", "open X for me").
    static let trailingCourtesy: [String] = [
        " for me please", " please", " for me", " right now", " now", " real quick", " quickly", " thanks", " thank you"
    ]

    private static let edgeTrim = CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: ".!?,;:"))

    /// The site or app named by an instant-open command, with articles, a trailing "app" / "tab" / "website" /
    /// "site" and trailing courtesy words removed, or nil when the command does not start with an open verb.
    /// `command` should already have leading fillers and polite leads removed. Matching the result against known
    /// sites and apps happens in `WakeAndSTTManager.resolveSiteOrAppTarget`, so "open X" resolves to x.com while
    /// "open Xcode" stays an app and "open x and post" (several steps) is left to the model by the caller.
    public static func openTarget(fromCommand command: String) -> String? {
        let cleaned = command.trimmingCharacters(in: edgeTrim)
        let low = cleaned.lowercased()
        guard let prefix = openPrefixes.first(where: { low.hasPrefix($0) }) else { return nil }
        var target = String(cleaned.dropFirst(prefix.count)).trimmingCharacters(in: edgeTrim)
        for article in ["the ", "my "] where target.lowercased().hasPrefix(article) {
            target = String(target.dropFirst(article.count)).trimmingCharacters(in: edgeTrim)
        }
        var strippedCourtesy = true
        while strippedCourtesy {
            strippedCourtesy = false
            for tail in trailingCourtesy where target.lowercased().hasSuffix(tail) && target.count > tail.count {
                target = String(target.dropLast(tail.count)).trimmingCharacters(in: edgeTrim)
                strippedCourtesy = true
                break
            }
        }
        for suffix in [" app", " tab", " website", " site"] where target.lowercased().hasSuffix(suffix) {
            target = String(target.dropLast(suffix.count)).trimmingCharacters(in: edgeTrim)
        }
        return target
    }
}
