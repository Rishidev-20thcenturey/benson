using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Benson.Core.Audio;

/// <summary>
/// Shared voice-control data: control words (stop, confirm, deny, sleep, filler, continuation),
/// wake-word matching tables, and endpoint timing constants.
///
/// The source of truth is <c>resources/Shared/voice-lexicon.json</c>, a plain data file loaded
/// by both the macOS and Windows apps. <see cref="BuiltIn"/> holds the identical data compiled in
/// as a safety net when the file is missing or malformed; unit tests assert the two stay identical.
/// </summary>
public sealed record VoiceLexicon
{
    public const string FileName = "voice-lexicon.json";
    public const string SharedDirectoryName = "Shared";
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        WriteIndented = true
    };

    private static readonly object ActiveLock = new();
    private static Resolved? _activeCache;

    // MARK: - Schema

    public sealed record WakeConfig
    {
        [JsonPropertyName("defaultWakeWord")]
        public required string DefaultWakeWord { get; init; }

        [JsonPropertyName("selectablePhrases")]
        public required string[] SelectablePhrases { get; init; }

        [JsonPropertyName("variants")]
        public required Dictionary<string, string[]> Variants { get; init; }

        [JsonPropertyName("nearMisses")]
        public required Dictionary<string, string[]> NearMisses { get; init; }

        [JsonPropertyName("fuzzyBlockedWords")]
        public required string[] FuzzyBlockedWords { get; init; }

        [JsonPropertyName("vocativeGreetings")]
        public required string[] VocativeGreetings { get; init; }

        [JsonPropertyName("leadInWords")]
        public required string[] LeadInWords { get; init; }

        [JsonPropertyName("nonAddressPrecedingWords")]
        public required string[] NonAddressPrecedingWords { get; init; }

        [JsonPropertyName("titleWords")]
        public required string[] TitleWords { get; init; }

        [JsonPropertyName("coreActionVerbs")]
        public required string[] CoreActionVerbs { get; init; }

        [JsonPropertyName("politeModalStarters")]
        public required string[] PoliteModalStarters { get; init; }

        [JsonPropertyName("dormantLogitBias")]
        public required double DormantLogitBias { get; init; }

        [JsonPropertyName("ambiguousBareWakeDelayMs")]
        public required int AmbiguousBareWakeDelayMs { get; init; }

        public bool Equals(WakeConfig? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is null) return false;
            return string.Equals(DefaultWakeWord, other.DefaultWakeWord, StringComparison.Ordinal)
                && SequenceEquals(SelectablePhrases, other.SelectablePhrases)
                && DictionaryOfStringArraysEquals(Variants, other.Variants)
                && DictionaryOfStringArraysEquals(NearMisses, other.NearMisses)
                && SequenceEquals(FuzzyBlockedWords, other.FuzzyBlockedWords)
                && SequenceEquals(VocativeGreetings, other.VocativeGreetings)
                && SequenceEquals(LeadInWords, other.LeadInWords)
                && SequenceEquals(NonAddressPrecedingWords, other.NonAddressPrecedingWords)
                && SequenceEquals(TitleWords, other.TitleWords)
                && SequenceEquals(CoreActionVerbs, other.CoreActionVerbs)
                && SequenceEquals(PoliteModalStarters, other.PoliteModalStarters)
                && DormantLogitBias.Equals(other.DormantLogitBias)
                && AmbiguousBareWakeDelayMs == other.AmbiguousBareWakeDelayMs;
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(DefaultWakeWord, StringComparer.Ordinal);
            AddSequenceHash(ref hash, SelectablePhrases);
            hash.Add(DormantLogitBias);
            hash.Add(AmbiguousBareWakeDelayMs);
            return hash.ToHashCode();
        }
    }

    public sealed record EngineEndpointConfig
    {
        [JsonPropertyName("fourPlusWordsMs")]
        public required int FourPlusWordsMs { get; init; }

        [JsonPropertyName("threeWordsMs")]
        public required int ThreeWordsMs { get; init; }

        [JsonPropertyName("shortMs")]
        public required int ShortMs { get; init; }

        [JsonPropertyName("instantCommandMs")]
        public required int InstantCommandMs { get; init; }

        [JsonPropertyName("liveDictationMs")]
        public required int LiveDictationMs { get; init; }

        [JsonPropertyName("minSinceTextMs")]
        public required int MinSinceTextMs { get; init; }

        [JsonPropertyName("speculativeDraftMs")]
        public required int SpeculativeDraftMs { get; init; }
    }

    public sealed record EndpointConfig
    {
        [JsonPropertyName("earlybird")]
        public required EngineEndpointConfig Earlybird { get; init; }

        [JsonPropertyName("apple")]
        public required EngineEndpointConfig Apple { get; init; }

        [JsonPropertyName("trailingContinuationMs")]
        public required int TrailingContinuationMs { get; init; }

        [JsonPropertyName("pureScrollMs")]
        public required int PureScrollMs { get; init; }

        [JsonPropertyName("steeringTrailingMs")]
        public required int SteeringTrailingMs { get; init; }

        [JsonPropertyName("steeringShortMs")]
        public required int SteeringShortMs { get; init; }

        [JsonPropertyName("steeringMs")]
        public required int SteeringMs { get; init; }

        [JsonPropertyName("perceptionWarmupMs")]
        public required int PerceptionWarmupMs { get; init; }

        [JsonPropertyName("fallbackCompleteMs")]
        public required int FallbackCompleteMs { get; init; }

        [JsonPropertyName("fallbackShortMs")]
        public required int FallbackShortMs { get; init; }

        [JsonPropertyName("fallbackTrailingMs")]
        public required int FallbackTrailingMs { get; init; }

        [JsonPropertyName("emptyWakeListenMs")]
        public required int EmptyWakeListenMs { get; init; }

        [JsonPropertyName("openSessionIdleSeconds")]
        public required int OpenSessionIdleSeconds { get; init; }

        [JsonPropertyName("steeringContinuationGraceMs")]
        public required int SteeringContinuationGraceMs { get; init; }

        [JsonPropertyName("instantCommands")]
        public required string[] InstantCommands { get; init; }

        [JsonPropertyName("instantNavigationPrefixes")]
        public required string[] InstantNavigationPrefixes { get; init; }

        public bool Equals(EndpointConfig? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is null) return false;
            return Equals(Earlybird, other.Earlybird)
                && Equals(Apple, other.Apple)
                && TrailingContinuationMs == other.TrailingContinuationMs
                && PureScrollMs == other.PureScrollMs
                && SteeringTrailingMs == other.SteeringTrailingMs
                && SteeringShortMs == other.SteeringShortMs
                && SteeringMs == other.SteeringMs
                && PerceptionWarmupMs == other.PerceptionWarmupMs
                && FallbackCompleteMs == other.FallbackCompleteMs
                && FallbackShortMs == other.FallbackShortMs
                && FallbackTrailingMs == other.FallbackTrailingMs
                && EmptyWakeListenMs == other.EmptyWakeListenMs
                && OpenSessionIdleSeconds == other.OpenSessionIdleSeconds
                && SteeringContinuationGraceMs == other.SteeringContinuationGraceMs
                && SequenceEquals(InstantCommands, other.InstantCommands)
                && SequenceEquals(InstantNavigationPrefixes, other.InstantNavigationPrefixes);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Earlybird);
            hash.Add(Apple);
            hash.Add(TrailingContinuationMs);
            hash.Add(OpenSessionIdleSeconds);
            hash.Add(SteeringContinuationGraceMs);
            return hash.ToHashCode();
        }
    }

    public sealed record EnglishPack
    {
        [JsonPropertyName("stop")]
        public required string[] Stop { get; init; }

        [JsonPropertyName("confirm")]
        public required string[] Confirm { get; init; }

        [JsonPropertyName("deny")]
        public required string[] Deny { get; init; }

        [JsonPropertyName("sleepPhrases")]
        public required string[] SleepPhrases { get; init; }

        [JsonPropertyName("sleepExact")]
        public required string[] SleepExact { get; init; }

        [JsonPropertyName("filler")]
        public required string[] Filler { get; init; }

        [JsonPropertyName("continuation")]
        public required string[] Continuation { get; init; }

        [JsonPropertyName("shortAnswers")]
        public required string[] ShortAnswers { get; init; }

        public bool Equals(EnglishPack? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is null) return false;
            return SequenceEquals(Stop, other.Stop)
                && SequenceEquals(Confirm, other.Confirm)
                && SequenceEquals(Deny, other.Deny)
                && SequenceEquals(SleepPhrases, other.SleepPhrases)
                && SequenceEquals(SleepExact, other.SleepExact)
                && SequenceEquals(Filler, other.Filler)
                && SequenceEquals(Continuation, other.Continuation)
                && SequenceEquals(ShortAnswers, other.ShortAnswers);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            AddSequenceHash(ref hash, Stop);
            AddSequenceHash(ref hash, Confirm);
            AddSequenceHash(ref hash, Deny);
            return hash.ToHashCode();
        }
    }

    public sealed record LocalePack
    {
        [JsonPropertyName("stop")]
        public required string[] Stop { get; init; }

        [JsonPropertyName("confirm")]
        public required string[] Confirm { get; init; }

        [JsonPropertyName("deny")]
        public required string[] Deny { get; init; }

        public bool Equals(LocalePack? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is null) return false;
            return SequenceEquals(Stop, other.Stop)
                && SequenceEquals(Confirm, other.Confirm)
                && SequenceEquals(Deny, other.Deny);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            AddSequenceHash(ref hash, Stop);
            AddSequenceHash(ref hash, Confirm);
            AddSequenceHash(ref hash, Deny);
            return hash.ToHashCode();
        }
    }

    [JsonPropertyName("schemaVersion")]
    public required int SchemaVersion { get; init; }

    [JsonPropertyName("wake")]
    public required WakeConfig Wake { get; init; }

    [JsonPropertyName("endpoint")]
    public required EndpointConfig Endpoint { get; init; }

    [JsonPropertyName("english")]
    public required EnglishPack English { get; init; }

    [JsonPropertyName("locales")]
    public required Dictionary<string, LocalePack> Locales { get; init; }

    public bool Equals(VoiceLexicon? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return SchemaVersion == other.SchemaVersion
            && Equals(Wake, other.Wake)
            && Equals(Endpoint, other.Endpoint)
            && Equals(English, other.English)
            && DictionaryOfLocalePacksEquals(Locales, other.Locales);
    }

    public override int GetHashCode() => HashCode.Combine(SchemaVersion, Wake, Endpoint, English);

    // MARK: - Resolved lookup tables

    /// <summary>
    /// Set-backed view of a lexicon for hot paths (one lookup per transcript tick).
    /// </summary>
    public sealed class Resolved
    {
        public VoiceLexicon Lexicon { get; }
        public IReadOnlyList<string> ActiveLanguages { get; }
        public IReadOnlySet<string> StopWords { get; }
        public IReadOnlySet<string> ConfirmWords { get; }
        public IReadOnlySet<string> DenyWords { get; }
        public IReadOnlySet<string> FillerWords { get; }
        public IReadOnlySet<string> ContinuationWords { get; }
        public IReadOnlySet<string> ShortAnswerWords { get; }
        public IReadOnlySet<string> SleepExact { get; }
        public IReadOnlySet<string> FuzzyBlockedWords { get; }
        public IReadOnlySet<string> VocativeGreetings { get; }
        public IReadOnlySet<string> LeadInWords { get; }
        public IReadOnlySet<string> NonAddressPrecedingWords { get; }
        public IReadOnlySet<string> TitleWords { get; }
        public IReadOnlySet<string> CoreActionVerbs { get; }
        public IReadOnlySet<string> PoliteModalStarters { get; }
        public IReadOnlySet<string> InstantCommands { get; }

        public IReadOnlyList<string> SleepPhrases => Lexicon.English.SleepPhrases;
        public WakeConfig Wake => Lexicon.Wake;
        public EndpointConfig Endpoint => Lexicon.Endpoint;

        public Resolved(VoiceLexicon lexicon, IEnumerable<string>? preferredLanguages = null)
        {
            Lexicon = lexicon ?? throw new ArgumentNullException(nameof(lexicon));

            var langs = new List<string>();
            if (preferredLanguages is not null)
            {
                foreach (var raw in preferredLanguages)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    var lower = raw.Trim().ToLowerInvariant();
                    var code = lower.Length >= 2 ? lower[..2] : lower;
                    if (code != "en" && lexicon.Locales.ContainsKey(code) && !langs.Contains(code))
                    {
                        langs.Add(code);
                    }
                }
            }
            ActiveLanguages = langs;

            var stop = new HashSet<string>(lexicon.English.Stop, StringComparer.Ordinal);
            var confirm = new HashSet<string>(lexicon.English.Confirm, StringComparer.Ordinal);
            var deny = new HashSet<string>(lexicon.English.Deny, StringComparer.Ordinal);
            foreach (var code in langs)
            {
                if (lexicon.Locales.TryGetValue(code, out var pack))
                {
                    stop.UnionWith(pack.Stop);
                    confirm.UnionWith(pack.Confirm);
                    deny.UnionWith(pack.Deny);
                }
            }

            StopWords = stop;
            ConfirmWords = confirm;
            DenyWords = deny;
            FillerWords = new HashSet<string>(lexicon.English.Filler, StringComparer.Ordinal);
            ContinuationWords = new HashSet<string>(lexicon.English.Continuation, StringComparer.Ordinal);
            ShortAnswerWords = new HashSet<string>(lexicon.English.ShortAnswers, StringComparer.Ordinal);
            SleepExact = new HashSet<string>(lexicon.English.SleepExact, StringComparer.Ordinal);
            FuzzyBlockedWords = new HashSet<string>(lexicon.Wake.FuzzyBlockedWords, StringComparer.Ordinal);
            VocativeGreetings = new HashSet<string>(lexicon.Wake.VocativeGreetings, StringComparer.Ordinal);
            LeadInWords = new HashSet<string>(lexicon.Wake.LeadInWords, StringComparer.Ordinal);
            NonAddressPrecedingWords = new HashSet<string>(lexicon.Wake.NonAddressPrecedingWords, StringComparer.Ordinal);
            TitleWords = new HashSet<string>(lexicon.Wake.TitleWords, StringComparer.Ordinal);
            CoreActionVerbs = new HashSet<string>(lexicon.Wake.CoreActionVerbs, StringComparer.Ordinal);
            PoliteModalStarters = new HashSet<string>(lexicon.Wake.PoliteModalStarters, StringComparer.Ordinal);
            InstantCommands = new HashSet<string>(lexicon.Endpoint.InstantCommands, StringComparer.Ordinal);
        }
    }

    // MARK: - Validation & Loading

    /// <summary>
    /// A lexicon with an empty stop or deny list would silently disable the voice kill switch,
    /// so such a file is treated as malformed and the built-in data is used instead.
    /// </summary>
    [JsonIgnore]
    public bool IsUsable =>
        Wake is not null
        && Endpoint is not null
        && Endpoint.Earlybird is not null
        && Endpoint.Apple is not null
        && English is not null
        && Locales is not null
        && English.Stop is { Length: > 0 }
        && English.Confirm is { Length: > 0 }
        && English.Deny is { Length: > 0 }
        && English.SleepExact is { Length: > 0 }
        && English.SleepPhrases is not null
        && English.Filler is not null
        && English.Continuation is not null
        && English.ShortAnswers is not null
        && !string.IsNullOrWhiteSpace(Wake.DefaultWakeWord)
        && Wake.SelectablePhrases is not null
        && Wake.Variants is not null
        && Wake.NearMisses is not null
        && Wake.FuzzyBlockedWords is not null
        && Wake.VocativeGreetings is not null
        && Wake.LeadInWords is not null
        && Wake.NonAddressPrecedingWords is not null
        && Wake.TitleWords is not null
        && Wake.CoreActionVerbs is not null
        && Wake.PoliteModalStarters is not null
        && Endpoint.InstantCommands is not null
        && Endpoint.InstantNavigationPrefixes is not null
        && Endpoint.Earlybird.FourPlusWordsMs > 0
        && Endpoint.Apple.FourPlusWordsMs > 0
        && Endpoint.OpenSessionIdleSeconds > 0
        && Locales.Values.All(p => p is not null && p.Stop is not null && p.Confirm is not null && p.Deny is not null);

    public static VoiceLexicon? Decode(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            var lexicon = JsonSerializer.Deserialize<VoiceLexicon>(utf8Json, JsonOptions);
            if (lexicon is null || lexicon.SchemaVersion != BuiltIn.SchemaVersion || !lexicon.IsUsable)
                return null;
            return lexicon;
        }
        catch
        {
            return null;
        }
    }

    public static VoiceLexicon? Decode(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var lexicon = JsonSerializer.Deserialize<VoiceLexicon>(json, JsonOptions);
            if (lexicon is null || lexicon.SchemaVersion != BuiltIn.SchemaVersion || !lexicon.IsUsable)
                return null;
            return lexicon;
        }
        catch
        {
            return null;
        }
    }

    public static byte[] EncodeUtf8(VoiceLexicon lexicon) =>
        JsonSerializer.SerializeToUtf8Bytes(lexicon, JsonOptions);

    /// <summary>
    /// Candidate directories holding shared voice data files, most specific first.
    /// Searches <c>AppContext.BaseDirectory</c>, <c>Environment.CurrentDirectory</c>, and
    /// repo-relative parent directories (for unit tests executing out of <c>bin/Debug/net9.0</c>).
    /// </summary>
    public static IReadOnlyList<string> SharedResourceDirectories()
    {
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var candidates = new List<string>(24);

        void Add(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                var full = Path.GetFullPath(dir);
                if (seen.Add(full)) candidates.Add(full);
            }
            catch
            {
                // Ignore malformed paths.
            }
        }

        string baseDir = AppContext.BaseDirectory;
        string cwd = Environment.CurrentDirectory;

        Add(Path.Combine(baseDir, "Resources", SharedDirectoryName));
        Add(Path.Combine(baseDir, "resources", SharedDirectoryName));
        Add(Path.Combine(baseDir, SharedDirectoryName));
        Add(Path.Combine(cwd, "Resources", SharedDirectoryName));
        Add(Path.Combine(cwd, "resources", SharedDirectoryName));

        void AddParentWalk(string startDir)
        {
            if (string.IsNullOrWhiteSpace(startDir)) return;
            try
            {
                var current = new DirectoryInfo(Path.GetFullPath(startDir)).Parent;
                for (int depth = 0; depth < 8 && current is not null; depth++)
                {
                    Add(Path.Combine(current.FullName, "Resources", SharedDirectoryName));
                    Add(Path.Combine(current.FullName, "resources", SharedDirectoryName));
                    current = current.Parent;
                }
            }
            catch
            {
                // Ignore inaccessible ancestors.
            }
        }

        AddParentWalk(baseDir);
        AddParentWalk(cwd);
        return candidates;
    }

    /// <summary>
    /// Resolves a shared data file (such as <c>voice-lexicon.json</c> or <c>voice-golden-vectors.json</c>)
    /// across deployed resource directories and repo-relative fallbacks, or <c>null</c> if absent.
    /// </summary>
    public static string? ResolveSharedFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        foreach (var dir in SharedResourceDirectories())
        {
            var path = Path.Combine(dir, fileName);
            try
            {
                if (File.Exists(path)) return path;
            }
            catch
            {
                // Ignore I/O probe failures.
            }
        }
        return null;
    }

    public static VoiceLexicon? LoadFromDisk()
    {
        foreach (var dir in SharedResourceDirectories())
        {
            var path = Path.Combine(dir, FileName);
            try
            {
                if (!File.Exists(path)) continue;
                var bytes = File.ReadAllBytes(path);
                var decoded = Decode(bytes);
                if (decoded is not null) return decoded;
            }
            catch
            {
                // Try next candidate directory.
            }
        }
        return null;
    }

    /// <summary>
    /// The active lexicon: loaded from disk when present and valid, otherwise <see cref="BuiltIn"/>,
    /// with locale packs enabled for the user's current UI/culture languages.
    /// </summary>
    public static Resolved Active
    {
        get
        {
            lock (ActiveLock)
            {
                if (_activeCache is not null) return _activeCache;
                var preferred = DefaultPreferredLanguages();
                _activeCache = new Resolved(LoadFromDisk() ?? BuiltIn, preferred);
                return _activeCache;
            }
        }
    }

    /// <summary>
    /// Replaces the cached active lexicon (for unit tests). Pass <c>null</c> to reset to default loading.
    /// </summary>
    public static void OverrideActiveForTesting(Resolved? resolved)
    {
        lock (ActiveLock)
        {
            _activeCache = resolved;
        }
    }

    private static IReadOnlyList<string> DefaultPreferredLanguages()
    {
        var list = new List<string>(2);
        var ui = CultureInfo.CurrentUICulture.Name;
        if (!string.IsNullOrWhiteSpace(ui)) list.Add(ui);
        var cur = CultureInfo.CurrentCulture.Name;
        if (!string.IsNullOrWhiteSpace(cur) && !list.Contains(cur, StringComparer.OrdinalIgnoreCase))
            list.Add(cur);
        if (list.Count == 0) list.Add("en-US");
        return list;
    }

    // MARK: - Equality helpers

    private static bool SequenceEquals(string[]? a, string[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool DictionaryOfStringArraysEquals(Dictionary<string, string[]>? a, Dictionary<string, string[]>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        foreach (var (key, valA) in a)
        {
            if (!b.TryGetValue(key, out var valB) || !SequenceEquals(valA, valB))
                return false;
        }
        return true;
    }

    private static bool DictionaryOfLocalePacksEquals(Dictionary<string, LocalePack>? a, Dictionary<string, LocalePack>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        foreach (var (key, valA) in a)
        {
            if (!b.TryGetValue(key, out var valB) || !Equals(valA, valB))
                return false;
        }
        return true;
    }

    private static void AddSequenceHash(ref HashCode hash, string[]? items)
    {
        if (items is null) return;
        hash.Add(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            hash.Add(items[i], StringComparer.Ordinal);
        }
    }

    // MARK: - Built-in data (must equal resources/Shared/voice-lexicon.json)

    public static VoiceLexicon BuiltIn { get; } = new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Wake = new WakeConfig
        {
            DefaultWakeWord = "benson",
            SelectablePhrases = ["benson", "hey benson"],
            Variants = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["jarvis"] =
                [
                    "jarvis's", "javis's", "javavis", "jarvish", "jarviss", "jarvice", "charvis",
                    "jarvis", "java's", "jarves", "jarvus", "jarvas", "jarvez", "jervis", "garvis",
                    "gervis", "jovis", "javis", "javas", "chvis", "jarv"
                ],
                ["benson"] = ["benson's", "benson", "bensen", "bensin", "bentsen", "bentson"],
                ["hey"] = ["hey", "hay", "hei", "heya"]
            },
            NearMisses = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["jarvis"] = ["drivers", "office", "travis", "davis", "chavis", "jovis"],
                ["benson"] =
                [
                    "penson", "vincent", "bensen", "bensin", "bentsen", "bentson", "bensons", "jensen", "hanson",
                    "incent", "enson", "ensen", "inson", "venson", "vinson", "menson", "fenson"
                ]
            },
            FuzzyBlockedWords =
            [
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
            VocativeGreetings = ["hey", "hi", "yo", "ok", "okay", "hello"],
            LeadInWords =
            [
                "hey", "hi", "yo", "ok", "okay", "hello", "um", "uh", "so", "and", "well", "alright",
                "please", "oh", "yeah", "yes", "no", "now", "then", "but", "thanks", "right"
            ],
            NonAddressPrecedingWords =
            [
                "the", "a", "an", "my", "our", "this", "that", "about", "of", "for", "from",
                "is", "am", "im", "i'm", "it's", "that's", "name's", "was", "be",
                "to", "with", "by", "as", "like", "called", "named", "signed",
                "say", "saying", "said", "type", "write"
            ],
            TitleWords =
            [
                "mr", "mrs", "ms", "miss", "mister", "dr", "doctor", "detective", "officer", "captain",
                "sergeant", "sargent", "sarge", "lieutenant", "agent", "professor", "president", "senator",
                "judge", "coach", "uncle", "aunt", "sir", "lord", "lady", "chief", "inspector",
                "commander", "colonel", "general", "major", "mayor", "governor", "madam", "cousin"
            ],
            CoreActionVerbs =
            [
                "open", "scroll", "close", "pause", "play", "search", "stop", "sleep", "type", "click", "go",
                "check", "find", "show", "tell", "write", "send", "make", "create", "navigate", "pull", "bring",
                "switch", "refresh", "reload", "read", "look", "clear", "undo", "redo", "copy", "paste",
                "start", "quit", "mute", "unmute", "save", "zoom", "annotate", "circle", "highlight", "draw",
                "explain", "summarize", "translate", "rewrite", "reply", "message", "please"
            ],
            PoliteModalStarters = ["can", "could", "would"],
            DormantLogitBias = 1.65,
            AmbiguousBareWakeDelayMs = 450
        },
        Endpoint = new EndpointConfig
        {
            Earlybird = new EngineEndpointConfig
            {
                FourPlusWordsMs = 460,
                ThreeWordsMs = 540,
                ShortMs = 700,
                InstantCommandMs = 300,
                LiveDictationMs = 600,
                MinSinceTextMs = 120,
                SpeculativeDraftMs = 240
            },
            Apple = new EngineEndpointConfig
            {
                FourPlusWordsMs = 480,
                ThreeWordsMs = 680,
                ShortMs = 820,
                InstantCommandMs = 340,
                LiveDictationMs = 720,
                MinSinceTextMs = 160,
                SpeculativeDraftMs = 260
            },
            TrailingContinuationMs = 2200,
            PureScrollMs = 240,
            SteeringTrailingMs = 1800,
            SteeringShortMs = 620,
            SteeringMs = 440,
            PerceptionWarmupMs = 220,
            FallbackCompleteMs = 850,
            FallbackShortMs = 1100,
            FallbackTrailingMs = 2500,
            EmptyWakeListenMs = 3800,
            OpenSessionIdleSeconds = 60,
            SteeringContinuationGraceMs = 6000,
            InstantCommands =
            [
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
            InstantNavigationPrefixes =
            [
                "open up ", "open ", "go onto ", "go on ", "go to ", "head to ", "navigate to ",
                "take me to ", "switch to ", "pull up ", "bring up ", "launch ", "visit "
            ]
        },
        English = new EnglishPack
        {
            Stop = ["stop", "abort", "halt", "freeze"],
            Confirm = ["confirm", "confirm action", "approve", "approved", "go ahead"],
            Deny = ["cancel", "no", "stop", "abort", "never mind", "deny"],
            SleepPhrases =
            [
                "stop listening", "pause listening", "quit listening", "turn off listening",
                "don't listen", "do not listen", "no more listening",
                "go to sleep", "go sleep", "sleep now", "sleep mode",
                "go dormant", "go on standby", "go standby", "mute yourself"
            ],
            SleepExact =
            [
                "stop listening", "pause listening", "quit listening", "turn off listening",
                "don't listen", "do not listen", "no more listening",
                "sleep", "go to sleep", "go sleep", "sleep mode",
                "dormant", "go dormant", "standby", "go standby", "go on standby",
                "mute yourself", "be quiet"
            ],
            Filler =
            [
                "um", "umm", "uh", "uhh", "er", "erm", "hm", "hmm", "ah", "oh", "or", "and", "the", "a",
                "ok", "okay", "yeah", "yep", "yes", "no", "nah", "hey", "hi", "yo", "so", "like", "well", "huh"
            ],
            Continuation =
            [
                "about", "and", "or", "to", "for", "with", "the", "a", "an",
                "in", "on", "of", "which", "saying", "where", "from", "into", "like", "my",
                "your", "our", "his", "her", "their", "then", "but", "so", "if", "at", "by",
                "best", "top", "latest", "newest", "new", "first", "second", "last", "next", "most",
                "some", "any", "good", "great", "cheapest", "fastest", "nearest",
                "uh", "um", "umm", "er", "erm", "hmm"
            ],
            ShortAnswers =
            [
                "yes", "no", "yeah", "yep", "yup", "nope", "nah", "ok", "okay", "sure", "correct", "right",
                "wrong", "first", "second", "third", "last", "both", "neither", "either", "none", "all",
                "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"
            ]
        },
        Locales = new Dictionary<string, LocalePack>(StringComparer.Ordinal)
        {
            ["es"] = new LocalePack
            {
                Stop = ["alto", "detente", "para", "basta"],
                Confirm = ["confirmar", "confirmo", "confirma", "adelante", "aprobar"],
                Deny = ["cancelar", "cancela", "no", "alto", "olv\u00eddalo"]
            },
            ["fr"] = new LocalePack
            {
                Stop = ["arr\u00eate", "arr\u00eater", "stoppe", "stop"],
                Confirm = ["confirmer", "confirme", "valider", "vas-y", "approuver"],
                Deny = ["annuler", "annule", "non", "arr\u00eate", "laisse tomber"]
            },
            ["de"] = new LocalePack
            {
                Stop = ["stopp", "halt", "anhalten", "abbrechen"],
                Confirm = ["best\u00e4tigen", "best\u00e4tige", "best\u00e4tigt", "mach weiter", "genehmigen"],
                Deny = ["abbrechen", "nein", "stopp", "vergiss es"]
            },
            ["it"] = new LocalePack
            {
                Stop = ["ferma", "fermati", "basta", "stop"],
                Confirm = ["conferma", "confermo", "confermare", "procedi", "approva"],
                Deny = ["annulla", "annullare", "no", "ferma", "lascia stare"]
            },
            ["pt"] = new LocalePack
            {
                Stop = ["pare", "para", "parar", "chega"],
                Confirm = ["confirmar", "confirmo", "confirma", "pode ir", "aprovar"],
                Deny = ["cancelar", "cancela", "n\u00e3o", "pare", "esquece"]
            },
            ["nl"] = new LocalePack
            {
                Stop = ["stop", "halt", "ophouden"],
                Confirm = ["bevestig", "bevestigen", "ga door", "goedkeuren"],
                Deny = ["annuleer", "annuleren", "nee", "stop", "laat maar"]
            }
        }
    };
}
