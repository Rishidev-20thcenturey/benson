import Foundation
import os

/// Shared voice-control data: control words (stop, confirm, deny, sleep, filler, continuation),
/// wake-word matching tables and endpoint timing constants.
///
/// The source of truth is `Resources/Shared/voice-lexicon.json`, a plain data file that the macOS
/// and Windows apps both load, so the two codebases stop drifting by hand. `builtIn` is the same
/// data compiled in as a safety net for when the file is missing or malformed; a test asserts the
/// two are identical so neither can change without the other.
public struct VoiceLexicon: Codable, Equatable, Sendable {

    // MARK: - Schema

    public struct Wake: Codable, Equatable, Sendable {
        /// Wake word used on a fresh install.
        public var defaultWakeWord: String
        /// Phrases offered in the wake-phrase picker (a custom name is always allowed too).
        public var selectablePhrases: [String]
        /// Exact spellings accepted for a given wake token (keyed by lowercase token).
        public var variants: [String: [String]]
        /// Phonetic near-misses accepted only with vocative or command context around them.
        public var nearMisses: [String: [String]]
        /// Everyday words that must never fuzzy-match a wake word.
        public var fuzzyBlockedWords: [String]
        /// Greetings that directly precede a wake word ("hey Benson").
        public var vocativeGreetings: [String]
        /// Words that may precede the wake word at the start of an utterance without making it
        /// a mention ("okay so Benson, ...").
        public var leadInWords: [String]
        /// Words that, directly before the wake word, mark it as a mention rather than an address
        /// ("the Benson team", "this is Benson").
        public var nonAddressPrecedingWords: [String]
        /// Titles that mark the wake word as someone's name ("Detective Benson").
        public var titleWords: [String]
        /// Verbs that, directly after the wake word, mark the utterance as a command.
        public var coreActionVerbs: [String]
        /// Modals that start a request when followed by "you" ("Benson, can you ...").
        public var politeModalStarters: [String]
        /// Logit bias toward the wake word's tokens while dormant.
        public var dormantLogitBias: Double
        /// How long an ambiguous bare wake ("a benson" with nothing after it) waits for more words
        /// before it counts as a wake.
        public var ambiguousBareWakeDelayMs: Int
    }

    public struct EngineEndpoint: Codable, Equatable, Sendable {
        /// Silence after a complete command of four or more words.
        public var fourPlusWordsMs: Int
        /// Silence after a three-word command.
        public var threeWordsMs: Int
        /// Silence after a one or two word fragment that is not a known instant command.
        public var shortMs: Int
        /// Silence after a complete, safe instant command ("open YouTube", "next tab").
        public var instantCommandMs: Int
        /// Silence held while live dictation is streaming.
        public var liveDictationMs: Int
        /// Minimum time since the transcript last changed before committing.
        public var minSinceTextMs: Int
        /// Pause length that starts the speculative first-turn draft.
        public var speculativeDraftMs: Int
    }

    public struct Endpoint: Codable, Equatable, Sendable {
        public var earlybird: EngineEndpoint
        public var apple: EngineEndpoint
        /// Silence after a sentence that ends in a continuation word ("and", "of", "um").
        public var trailingContinuationMs: Int
        /// Silence after a pure live-scroll utterance.
        public var pureScrollMs: Int
        public var steeringTrailingMs: Int
        public var steeringShortMs: Int
        public var steeringMs: Int
        /// Pause length that starts turn-1 perception warmup.
        public var perceptionWarmupMs: Int
        /// Fallback timers used when room noise keeps the VAD open.
        public var fallbackCompleteMs: Int
        public var fallbackShortMs: Int
        public var fallbackTrailingMs: Int
        /// How long a bare wake waits for the command to start.
        public var emptyWakeListenMs: Int
        /// Open-session idle time before the mic goes back to wake-word only.
        public var openSessionIdleSeconds: Int
        /// Speech that arrives this soon after the user's own command is the rest of a sentence
        /// that was cut at a pause, so it may steer the running task without reading as a command.
        public var steeringContinuationGraceMs: Int
        /// Complete, safe commands that commit after `instantCommandMs` instead of the short-fragment wait.
        /// Nothing destructive belongs here, and nothing that is the start of a longer common command.
        public var instantCommands: [String]
        /// Navigation leads that, followed by a known app or site, also commit fast ("open YouTube").
        public var instantNavigationPrefixes: [String]
    }

    /// English control words. English is always active.
    public struct EnglishPack: Codable, Equatable, Sendable {
        public var stop: [String]
        public var confirm: [String]
        public var deny: [String]
        /// Multi-word phrases that put Benson dormant even mid-sentence.
        public var sleepPhrases: [String]
        /// Whole utterances that put Benson dormant.
        public var sleepExact: [String]
        /// One-word open-mic noise that never becomes a command on its own.
        public var filler: [String]
        /// Sentence-final words that mean the speaker is still mid-thought.
        public var continuation: [String]
        /// One-word replies accepted while Benson's own question is on screen.
        public var shortAnswers: [String]
    }

    /// Localized stop, confirm and deny words for one language.
    public struct LocalePack: Codable, Equatable, Sendable {
        public var stop: [String]
        public var confirm: [String]
        public var deny: [String]
    }

    public var schemaVersion: Int
    public var wake: Wake
    public var endpoint: Endpoint
    public var english: EnglishPack
    /// Keyed by two-letter language code ("es", "fr", ...).
    public var locales: [String: LocalePack]

    // MARK: - Resolved lookup tables

    /// Set-backed view of a lexicon for the hot paths (one lookup per transcript tick).
    public struct Resolved: Sendable {
        public let lexicon: VoiceLexicon
        public let activeLanguages: [String]
        public let stopWords: Set<String>
        public let confirmWords: Set<String>
        public let denyWords: Set<String>
        public let fillerWords: Set<String>
        public let continuationWords: Set<String>
        public let shortAnswerWords: Set<String>
        public let sleepExact: Set<String>
        public let fuzzyBlockedWords: Set<String>
        public let vocativeGreetings: Set<String>
        public let leadInWords: Set<String>
        public let nonAddressPrecedingWords: Set<String>
        public let titleWords: Set<String>
        public let coreActionVerbs: Set<String>
        public let politeModalStarters: Set<String>
        public let instantCommands: Set<String>

        public init(_ lexicon: VoiceLexicon, preferredLanguages: [String]) {
            self.lexicon = lexicon
            var langs: [String] = []
            for raw in preferredLanguages {
                let code = String(raw.lowercased().prefix(2))
                if code != "en", lexicon.locales[code] != nil, !langs.contains(code) {
                    langs.append(code)
                }
            }
            self.activeLanguages = langs
            var stop = Set(lexicon.english.stop)
            var confirm = Set(lexicon.english.confirm)
            var deny = Set(lexicon.english.deny)
            for code in langs {
                if let pack = lexicon.locales[code] {
                    stop.formUnion(pack.stop)
                    confirm.formUnion(pack.confirm)
                    deny.formUnion(pack.deny)
                }
            }
            self.stopWords = stop
            self.confirmWords = confirm
            self.denyWords = deny
            self.fillerWords = Set(lexicon.english.filler)
            self.continuationWords = Set(lexicon.english.continuation)
            self.shortAnswerWords = Set(lexicon.english.shortAnswers)
            self.sleepExact = Set(lexicon.english.sleepExact)
            self.fuzzyBlockedWords = Set(lexicon.wake.fuzzyBlockedWords)
            self.vocativeGreetings = Set(lexicon.wake.vocativeGreetings)
            self.leadInWords = Set(lexicon.wake.leadInWords)
            self.nonAddressPrecedingWords = Set(lexicon.wake.nonAddressPrecedingWords)
            self.titleWords = Set(lexicon.wake.titleWords)
            self.coreActionVerbs = Set(lexicon.wake.coreActionVerbs)
            self.politeModalStarters = Set(lexicon.wake.politeModalStarters)
            self.instantCommands = Set(lexicon.endpoint.instantCommands)
        }

        public var sleepPhrases: [String] { lexicon.english.sleepPhrases }
        public var wake: Wake { lexicon.wake }
        public var endpoint: Endpoint { lexicon.endpoint }
    }

    // MARK: - Loading

    public static let fileName = "voice-lexicon.json"
    public static let sharedDirectoryName = "Shared"

    /// Decodes a lexicon from JSON, rejecting files with a newer schema or missing fields.
    public static func decode(_ data: Data) -> VoiceLexicon? {
        guard let lexicon = try? JSONDecoder().decode(VoiceLexicon.self, from: data),
              lexicon.schemaVersion == builtIn.schemaVersion,
              lexicon.isUsable else {
            return nil
        }
        return lexicon
    }

    /// A lexicon with an empty stop or deny list would silently disable the voice kill switch,
    /// so such a file is treated as malformed and the built-in data is used instead.
    public var isUsable: Bool {
        !english.stop.isEmpty
            && !english.confirm.isEmpty
            && !english.deny.isEmpty
            && !english.sleepExact.isEmpty
            && !wake.defaultWakeWord.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            && endpoint.earlybird.fourPlusWordsMs > 0
            && endpoint.apple.fourPlusWordsMs > 0
            && endpoint.openSessionIdleSeconds > 0
    }

    /// Candidate directories holding the shared data files, most specific first.
    public static func sharedResourceDirectories() -> [URL] {
        var candidates: [URL] = []
        if let resURL = Bundle.main.resourceURL {
            candidates.append(resURL.appendingPathComponent(sharedDirectoryName, isDirectory: true))
        }
        candidates.append(
            Bundle.main.bundleURL
                .appendingPathComponent("Contents", isDirectory: true)
                .appendingPathComponent("Resources", isDirectory: true)
                .appendingPathComponent(sharedDirectoryName, isDirectory: true)
        )
        #if DEBUG
        candidates.append(repoSharedDirectory)
        #endif
        return candidates
    }

    #if DEBUG
    /// Repo `Resources/Shared` derived from this source file's path (`swift test` and debug runs only).
    public static var repoSharedDirectory: URL {
        URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent() // Audio
            .deletingLastPathComponent() // Jarvis
            .deletingLastPathComponent() // Sources
            .deletingLastPathComponent() // repo root
            .appendingPathComponent("Resources", isDirectory: true)
            .appendingPathComponent(sharedDirectoryName, isDirectory: true)
    }
    #endif

    public static func loadFromDisk() -> VoiceLexicon? {
        for dir in sharedResourceDirectories() {
            let url = dir.appendingPathComponent(fileName)
            if let data = try? Data(contentsOf: url), let lexicon = decode(data) {
                return lexicon
            }
        }
        return nil
    }

    private static let activeLock = OSAllocatedUnfairLock<Resolved?>(initialState: nil)

    /// The lexicon in use: the data file when present and valid, otherwise the built-in copy,
    /// with the locale packs for the user's preferred languages switched on.
    public static var active: Resolved {
        activeLock.withLock { cached in
            if let cached { return cached }
            let resolved = Resolved(loadFromDisk() ?? builtIn, preferredLanguages: Locale.preferredLanguages)
            cached = resolved
            return resolved
        }
    }

    /// Replaces the active lexicon (tests only).
    static func overrideActiveForTesting(_ resolved: Resolved?) {
        activeLock.withLock { $0 = resolved }
    }

    // MARK: - Built-in data (must equal Resources/Shared/voice-lexicon.json)

    public static let builtIn = VoiceLexicon(
        schemaVersion: 1,
        wake: Wake(
            defaultWakeWord: "benson",
            selectablePhrases: ["benson", "hey benson"],
            variants: [
                "jarvis": [
                    "jarvis's", "javis's", "javavis", "jarvish", "jarviss", "jarvice", "charvis",
                    "jarvis", "java's", "jarves", "jarvus", "jarvas", "jarvez", "jervis", "garvis",
                    "gervis", "jovis", "javis", "javas", "chvis", "jarv"
                ],
                "benson": ["benson's", "benson", "bensen", "bensin", "bentsen", "bentson"],
                "hey": ["hey", "hay", "hei", "heya"]
            ],
            nearMisses: [
                "jarvis": ["drivers", "office", "travis", "davis", "chavis", "jovis"],
                "benson": [
                    "penson", "vincent", "bensen", "bensin", "bentsen", "bentson", "bensons", "jensen", "hanson",
                    "incent", "enson", "ensen", "inson", "venson", "vinson", "menson", "fenson"
                ]
            ],
            fuzzyBlockedWords: [
                "the", "and", "for", "that", "this", "with", "from", "your", "have", "will",
                "what", "when", "where", "there", "their", "about", "never", "every", "other",
                "another", "either", "neither", "over", "under", "after", "before", "know", "just",
                "make", "more", "some", "into", "only", "also", "very", "even", "then", "than",
                "them", "they", "here", "were", "been", "done", "does", "could", "would", "should",
                "area", "error", "earlier", "service", "nervous", "harvest", "office", "drivers",
                "travis", "davis", "open", "close", "click", "scroll", "stop", "sleep", "pause",
                "play", "search", "please", "hello", "okay", "alright", "element", "elevator",
                "dinner", "owner", "cleaner", "folder", "window", "screen", "button", "message", "pension",
                "email", "video", "channel", "google", "youtube", "safari", "chrome", "brave", "finder"
            ],
            vocativeGreetings: ["hey", "hi", "yo", "ok", "okay", "hello"],
            leadInWords: [
                "hey", "hi", "yo", "ok", "okay", "hello", "um", "uh", "so", "and", "well", "alright",
                "please", "oh", "yeah", "yes", "no", "now", "then", "but", "thanks", "right"
            ],
            nonAddressPrecedingWords: [
                "the", "a", "an", "my", "our", "this", "that", "about", "of", "for", "from",
                "is", "am", "im", "i'm", "it's", "that's", "name's", "was", "be",
                "to", "with", "by", "as", "like", "called", "named", "signed",
                "say", "saying", "said", "type", "write"
            ],
            titleWords: [
                "mr", "mrs", "ms", "miss", "mister", "dr", "doctor", "detective", "officer", "captain",
                "sergeant", "sargent", "sarge", "lieutenant", "agent", "professor", "president", "senator",
                "judge", "coach", "uncle", "aunt", "sir", "lord", "lady", "chief", "inspector",
                "commander", "colonel", "general", "major", "mayor", "governor", "madam", "cousin"
            ],
            coreActionVerbs: [
                "open", "scroll", "close", "pause", "play", "search", "stop", "sleep", "type", "click", "go",
                "check", "find", "show", "tell", "write", "send", "make", "create", "navigate", "pull", "bring",
                "switch", "refresh", "reload", "read", "look", "clear", "undo", "redo", "copy", "paste",
                "start", "quit", "mute", "unmute", "save", "zoom", "annotate", "circle", "highlight", "draw",
                "explain", "summarize", "translate", "rewrite", "reply", "message", "please"
            ],
            politeModalStarters: ["can", "could", "would"],
            dormantLogitBias: 1.65,
            ambiguousBareWakeDelayMs: 450
        ),
        endpoint: Endpoint(
            earlybird: EngineEndpoint(
                fourPlusWordsMs: 460,
                threeWordsMs: 540,
                shortMs: 700,
                instantCommandMs: 300,
                liveDictationMs: 600,
                minSinceTextMs: 120,
                speculativeDraftMs: 240
            ),
            apple: EngineEndpoint(
                fourPlusWordsMs: 480,
                threeWordsMs: 680,
                shortMs: 820,
                instantCommandMs: 340,
                liveDictationMs: 720,
                minSinceTextMs: 160,
                speculativeDraftMs: 260
            ),
            trailingContinuationMs: 2200,
            pureScrollMs: 240,
            steeringTrailingMs: 1800,
            steeringShortMs: 620,
            steeringMs: 440,
            perceptionWarmupMs: 220,
            fallbackCompleteMs: 850,
            fallbackShortMs: 1100,
            fallbackTrailingMs: 2500,
            emptyWakeListenMs: 3800,
            openSessionIdleSeconds: 60,
            steeringContinuationGraceMs: 6000,
            instantCommands: [
                "new tab", "open new tab", "open a new tab", "next tab", "previous tab",
                "reopen tab", "reopen closed tab", "refresh", "reload", "reload page", "go forward",
                "zoom in", "zoom out", "reset zoom", "tile left", "tile right", "snap left", "snap right",
                "maximize window", "new window", "open new window", "open a new window",
                "pause video", "resume video", "play video", "pause music", "resume music",
                "next track", "previous track", "full screen", "fullscreen", "go full screen",
                "exit full screen", "captions on", "captions off", "toggle captions",
                "page down", "page up", "volume up", "volume down", "unmute",
                "brightness up", "brightness down", "toggle dark mode", "dark mode on", "dark mode off",
                "light mode", "what time is it", "show last reply", "repeat that", "select all",
                "copy link", "copy url"
            ],
            instantNavigationPrefixes: [
                "open up ", "open ", "go onto ", "go on ", "go to ", "head to ", "navigate to ",
                "take me to ", "switch to ", "pull up ", "bring up ", "launch ", "visit "
            ]
        ),
        english: EnglishPack(
            stop: ["stop", "abort", "halt", "freeze"],
            confirm: ["confirm", "confirm action", "approve", "approved", "go ahead"],
            deny: ["cancel", "no", "stop", "abort", "never mind", "deny"],
            sleepPhrases: [
                "stop listening", "pause listening", "quit listening", "turn off listening",
                "don't listen", "do not listen", "no more listening",
                "go to sleep", "go sleep", "sleep now", "sleep mode",
                "go dormant", "go on standby", "go standby", "mute yourself"
            ],
            sleepExact: [
                "stop listening", "pause listening", "quit listening", "turn off listening",
                "don't listen", "do not listen", "no more listening",
                "sleep", "go to sleep", "go sleep", "sleep mode",
                "dormant", "go dormant", "standby", "go standby", "go on standby",
                "mute yourself", "be quiet"
            ],
            filler: [
                "um", "umm", "uh", "uhh", "er", "erm", "hm", "hmm", "ah", "oh", "or", "and", "the", "a",
                "ok", "okay", "yeah", "yep", "yes", "no", "nah", "hey", "hi", "yo", "so", "like", "well", "huh"
            ],
            continuation: [
                "about", "and", "or", "to", "for", "with", "the", "a", "an",
                "in", "on", "of", "which", "saying", "where", "from", "into", "like", "my",
                "your", "our", "his", "her", "their", "then", "but", "so", "if", "at", "by",
                "best", "top", "latest", "newest", "new", "first", "second", "last", "next", "most",
                "some", "any", "good", "great", "cheapest", "fastest", "nearest",
                "uh", "um", "umm", "er", "erm", "hmm"
            ],
            shortAnswers: [
                "yes", "no", "yeah", "yep", "yup", "nope", "nah", "ok", "okay", "sure", "correct", "right",
                "wrong", "first", "second", "third", "last", "both", "neither", "either", "none", "all",
                "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"
            ]
        ),
        locales: [
            "es": LocalePack(
                stop: ["alto", "detente", "para", "basta"],
                confirm: ["confirmar", "confirmo", "confirma", "adelante", "aprobar"],
                deny: ["cancelar", "cancela", "no", "alto", "olvídalo"]
            ),
            "fr": LocalePack(
                stop: ["arrête", "arrêter", "stoppe", "stop"],
                confirm: ["confirmer", "confirme", "valider", "vas-y", "approuver"],
                deny: ["annuler", "annule", "non", "arrête", "laisse tomber"]
            ),
            "de": LocalePack(
                stop: ["stopp", "halt", "anhalten", "abbrechen"],
                confirm: ["bestätigen", "bestätige", "bestätigt", "mach weiter", "genehmigen"],
                deny: ["abbrechen", "nein", "stopp", "vergiss es"]
            ),
            "it": LocalePack(
                stop: ["ferma", "fermati", "basta", "stop"],
                confirm: ["conferma", "confermo", "confermare", "procedi", "approva"],
                deny: ["annulla", "annullare", "no", "ferma", "lascia stare"]
            ),
            "pt": LocalePack(
                stop: ["pare", "para", "parar", "chega"],
                confirm: ["confirmar", "confirmo", "confirma", "pode ir", "aprovar"],
                deny: ["cancelar", "cancela", "não", "pare", "esquece"]
            ),
            "nl": LocalePack(
                stop: ["stop", "halt", "ophouden"],
                confirm: ["bevestig", "bevestigen", "ga door", "goedkeuren"],
                deny: ["annuleer", "annuleren", "nee", "stop", "laat maar"]
            )
        ]
    )
}
