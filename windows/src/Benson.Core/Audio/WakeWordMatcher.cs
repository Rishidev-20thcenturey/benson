using System.Text;

namespace Benson.Core.Audio;

/// <summary>
/// Universal phonetic and fuzzy wake-word matcher, hallucination-loop detector,
/// third-person/hypothetical guard, and transcript trimming utilities.
/// </summary>
public static class WakeWordMatcher
{
    public static readonly string[] PhoneticWakeNearMisses =
    [
        "drivers", "office", "travis", "davis", "chavis", "jovis"
    ];

    public static readonly string[] BensonPhoneticNearMisses =
    [
        "penson", "vincent", "bensen", "bensin", "bentsen", "bentson", "bensons", "jensen", "hanson",
        "incent", "enson", "ensen", "inson", "venson", "vinson", "menson", "fenson"
    ];

    private static readonly string[] JarvisVariants =
    [
        "jarvis's", "javis's", "javavis", "jarvish", "jarviss", "jarvice", "charvis",
        "jarvis", "java's", "jarves", "jarvus", "jarvas", "jarvez", "jervis", "garvis",
        "gervis", "jovis", "javis", "javas", "chvis", "jarv"
    ];

    private static readonly string[] BensonVariants =
    [
        "benson's", "benson", "bensen", "bensin", "bentsen", "bentson"
    ];

    private static readonly HashSet<string> JarvisVariantSet = new(JarvisVariants, StringComparer.Ordinal);
    private static readonly HashSet<string> JarvisNearMissSet = new(PhoneticWakeNearMisses, StringComparer.Ordinal);
    private static readonly HashSet<string> BensonVariantSet = new(BensonVariants, StringComparer.Ordinal);
    private static readonly HashSet<string> BensonNearMissSet = new(BensonPhoneticNearMisses, StringComparer.Ordinal);

    private static readonly HashSet<string> FuzzyBlockedCommonWords = new(StringComparer.Ordinal)
    {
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
    };

    private static readonly HashSet<string> NonAddressPrecedingWords = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "my", "our", "this", "that", "about", "of", "for", "from",
        "is", "am", "im", "i'm", "it's", "that's", "name's", "was", "be",
        "to", "with", "by", "as", "like", "called", "named", "signed",
        "say", "saying", "said", "type", "write"
    };

    private static readonly string[] ThirdPersonCues =
    [
        "if i say", "if you say", "when i say", "when you say",
        "when the user says", "if someone says", "if you tell",
        "if i tell", "when i tell", "like if i", "for example",
        "it will stop", "it stops", "it should stop", "it'll stop",
        "talking about", "telling it to", "suppose i say"
    ];

    private static readonly HashSet<string> TrivialOpenNoiseWords = new(StringComparer.Ordinal)
    {
        "um", "umm", "uh", "uhh", "er", "erm", "hm", "hmm", "ah", "oh", "or", "and", "the", "a",
        "ok", "okay", "yeah", "yep", "yes", "no", "nah", "hey", "hi", "yo", "so", "like", "well", "huh"
    };

    private static readonly string[] GreetingPrefixes = ["hey ", "hi ", "ok ", "okay ", "yo "];

    private static readonly string[] PoliteLeads =
    [
        "please ", "can you please ", "can you ", "could you please ", "could you ",
        "would you ", "i want you to ", "go ahead and "
    ];

    public static IReadOnlyList<string> WakeWordVariantsFor(string wakeWord)
    {
        var baseWord = (wakeWord ?? string.Empty).Trim().ToLowerInvariant();
        if (baseWord == "jarvis") return JarvisVariants;
        if (baseWord == "benson") return BensonVariants;
        return baseWord.Length == 0 ? [] : [baseWord];
    }

    public static IReadOnlyList<string> PhoneticWakeNearMissesFor(string wakeWord)
    {
        var baseWord = (wakeWord ?? string.Empty).Trim().ToLowerInvariant();
        if (baseWord == "jarvis") return PhoneticWakeNearMisses;
        if (baseWord == "benson") return BensonPhoneticNearMisses;
        return [];
    }

    internal static string TrimWhitespaceAndPunctuation(string? input, bool includeSymbols = false)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        int start = 0;
        int end = input.Length - 1;
        while (start <= end && IsTrimChar(input[start], includeSymbols)) start++;
        while (end >= start && IsTrimChar(input[end], includeSymbols)) end--;
        return start > end ? string.Empty : input.Substring(start, end - start + 1);
    }

    private static bool IsTrimChar(char c, bool includeSymbols) =>
        char.IsWhiteSpace(c) || char.IsPunctuation(c) || (includeSymbols && char.IsSymbol(c));

    private static string NormalizeWakeLetters(string raw)
    {
        var s = TrimWhitespaceAndPunctuation(raw).ToLowerInvariant();
        if (s.EndsWith("'s", StringComparison.Ordinal) || s.EndsWith("\u2019s", StringComparison.Ordinal))
        {
            s = s[..^2];
        }
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is >= 'a' and <= 'z') sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsVowel(char ch) => ch is 'a' or 'e' or 'i' or 'o' or 'u' or 'y';

    /// <summary>
    /// Metaphone-inspired English phonetic skeleton preserving vowel onset and collapsing silent/double letters and digraphs.
    /// </summary>
    public static string PhoneticCode(string word)
    {
        var clean = NormalizeWakeLetters(word ?? string.Empty);
        int n = clean.Length;
        if (n == 0) return string.Empty;

        var output = new List<char>(n);
        void Emit(char ch)
        {
            if (output.Count == 0 || output[^1] != ch)
                output.Add(ch);
        }

        int i = 0;
        if (IsVowel(clean[0]))
        {
            Emit('a');
            i = 1;
        }
        else if (n >= 2)
        {
            char a = clean[0];
            char b = clean[1];
            if ((a == 'k' && b == 'n') || (a == 'g' && b == 'n'))
            {
                Emit('n');
                i = 2;
            }
            else if (a == 'w' && b == 'r')
            {
                Emit('r');
                i = 2;
            }
            else if (a == 'p' && b == 's')
            {
                Emit('s');
                i = 2;
            }
        }

        while (i < n)
        {
            char c = clean[i];
            char? next = i + 1 < n ? clean[i + 1] : null;
            char? prev = i > 0 ? clean[i - 1] : null;
            if (IsVowel(c))
            {
                i++;
                continue;
            }

            switch (c)
            {
                case 'p':
                    if (next == 'h') { Emit('f'); i += 2; }
                    else { Emit('p'); i++; }
                    break;
                case 'c':
                    if (next == 'h')
                    {
                        char? afterH = i + 2 < n ? clean[i + 2] : null;
                        Emit(afterH is 'l' or 'r' ? 'k' : 'j');
                        i += 2;
                    }
                    else if (next == 'k')
                    {
                        Emit('k');
                        i += 2;
                    }
                    else if (next is 'e' or 'i' or 'y')
                    {
                        Emit('s');
                        i++;
                    }
                    else
                    {
                        Emit('k');
                        i++;
                    }
                    break;
                case 's':
                    if (next == 'h') { Emit('x'); i += 2; }
                    else { Emit('s'); i++; }
                    break;
                case 't':
                    if (next == 'h') { Emit('0'); i += 2; }
                    else { Emit('t'); i++; }
                    break;
                case 'g':
                    if (next == 'h')
                    {
                        i += 2;
                    }
                    else if (next is 'e' or 'i' or 'y')
                    {
                        Emit('j');
                        i++;
                    }
                    else
                    {
                        Emit('g');
                        i++;
                    }
                    break;
                case 'd':
                    if (next == 'g' && i + 2 < n && clean[i + 2] is 'e' or 'i' or 'y')
                    {
                        Emit('j');
                        i += 2;
                    }
                    else
                    {
                        Emit('d');
                        i++;
                    }
                    break;
                case 'w':
                    if (next == 'h')
                    {
                        Emit('w');
                        i += 2;
                    }
                    else if (next is { } nx && IsVowel(nx))
                    {
                        Emit('w');
                        i++;
                    }
                    else
                    {
                        i++;
                    }
                    break;
                case 'h':
                    if (i == 0 || (prev is { } pv && !IsVowel(pv) && next is { } nv && IsVowel(nv)))
                    {
                        Emit('h');
                    }
                    i++;
                    break;
                case 'z':
                    Emit('s');
                    i++;
                    break;
                case 'q':
                    Emit('k');
                    i++;
                    break;
                case 'x':
                    Emit('k');
                    Emit('s');
                    i++;
                    break;
                default:
                    Emit(c);
                    i++;
                    break;
            }
        }

        return new string(output.ToArray());
    }

    private static char? InitialSoundClass(string letters)
    {
        var code = PhoneticCode(letters);
        if (code.Length == 0) return null;
        return code[0] switch
        {
            'b' or 'p' => 'b',
            'f' or 'v' => 'f',
            'j' or 'x' => 'j',
            var first => first
        };
    }

    /// <summary>
    /// Optimal String Alignment (Damerau-Levenshtein) edit distance supporting insertions,
    /// deletions, substitutions, and adjacent transpositions.
    /// </summary>
    public static int DamerauLevenshtein(string a, string b)
    {
        a ??= string.Empty;
        b ??= string.Empty;
        int m = a.Length;
        int n = b.Length;
        if (m == 0) return n;
        if (n == 0) return m;

        var d = new int[m + 1, n + 1];
        for (int i = 0; i <= m; i++) d[i, 0] = i;
        for (int j = 0; j <= n; j++) d[0, j] = j;

        for (int i = 1; i <= m; i++)
        {
            for (int j = 1; j <= n; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int best = Math.Min(d[i - 1, j] + 1, Math.Min(d[i, j - 1] + 1, d[i - 1, j - 1] + cost));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    best = Math.Min(best, d[i - 2, j - 2] + 1);
                }
                d[i, j] = best;
            }
        }

        return d[m, n];
    }

    public static bool MatchesWakeToken(string token, string wakeWord, bool includeNearMisses = false) =>
        MatchesWakeTokenCore(token, wakeWord, includeNearMisses, requireExactPhonetic: false);

    private static bool MatchesWakeTokenCore(string rawCandidate, string wakeWord, bool includeNearMisses, bool requireExactPhonetic)
    {
        var candLow = TrimWhitespaceAndPunctuation(rawCandidate).ToLowerInvariant();
        var wakeLow = TrimWhitespaceAndPunctuation(wakeWord).ToLowerInvariant();
        if (candLow.Length == 0 || wakeLow.Length == 0) return false;

        if (candLow == wakeLow) return true;

        if (wakeLow == "jarvis")
        {
            if (JarvisVariantSet.Contains(candLow)) return true;
            if (JarvisNearMissSet.Contains(candLow)) return includeNearMisses;
        }
        else if (wakeLow == "benson")
        {
            if (BensonVariantSet.Contains(candLow)) return true;
            if (BensonNearMissSet.Contains(candLow)) return includeNearMisses;
        }

        var cand = NormalizeWakeLetters(candLow);
        var target = NormalizeWakeLetters(wakeLow);
        if (cand.Length == 0 || target.Length == 0) return false;
        if (cand == target) return true;

        if (target.Length < 4 || cand.Length < 3) return false;
        if (FuzzyBlockedCommonWords.Contains(cand)) return false;

        int maxLenDiff = Math.Max(2, target.Length / 3);
        if (Math.Abs(cand.Length - target.Length) > maxLenDiff) return false;

        if (InitialSoundClass(cand) != InitialSoundClass(target)) return false;

        var pCand = PhoneticCode(cand);
        var pTarget = PhoneticCode(target);
        int rawDist = DamerauLevenshtein(cand, target);

        if (pCand == pTarget)
        {
            int maxRaw = target.Length >= 5 ? 3 : 1;
            return rawDist <= maxRaw;
        }

        if (requireExactPhonetic) return false;

        if (target.Length >= 5 && pTarget.Length >= 3 && pCand.Length >= 2)
        {
            int pDist = DamerauLevenshtein(pCand, pTarget);
            if (pDist == 1 && rawDist <= 2) return true;
        }

        return false;
    }

    private readonly record struct TokenSpan(string Text, int Start, int End);

    private static List<TokenSpan> TokenizeWithRanges(string text)
    {
        var tokens = new List<TokenSpan>();
        int idx = 0;
        int len = text.Length;
        while (idx < len)
        {
            while (idx < len && !(char.IsLetter(text[idx]) || char.IsDigit(text[idx])))
                idx++;
            if (idx >= len) break;
            int start = idx;
            while (idx < len)
            {
                char ch = text[idx];
                if (char.IsLetter(ch) || char.IsDigit(ch))
                {
                    idx++;
                }
                else if (ch is '\'' or '\u2019' && idx + 1 < len && char.IsLetter(text[idx + 1]))
                {
                    idx++;
                }
                else
                {
                    break;
                }
            }
            tokens.Add(new TokenSpan(text.Substring(start, idx - start), start, idx));
        }
        return tokens;
    }

    private static readonly HashSet<string> WakeVocativeGreetings = new(StringComparer.Ordinal)
    {
        "hey", "hi", "yo", "ok", "okay", "hello"
    };

    private static readonly HashSet<string> WakeCoreActionVerbs = new(StringComparer.Ordinal)
    {
        "open", "scroll", "close", "pause", "play", "search", "stop", "sleep", "type", "click", "go",
        "check", "find", "show", "tell", "write", "send", "make", "create", "navigate", "pull", "bring",
        "switch", "refresh", "reload", "read", "look", "clear", "undo", "redo", "copy", "paste",
        "start", "quit", "mute", "unmute", "save", "zoom", "annotate", "circle", "highlight", "draw",
        "explain", "summarize", "translate", "rewrite", "reply", "message", "please"
    };

    private static readonly HashSet<string> WakePoliteModalStarters = new(StringComparer.Ordinal)
    {
        "can", "could", "would"
    };

    private static List<(int Start, int End)> FindWakeMatchRanges(string transcript, string wakeWord, bool includeNearMisses = false)
    {
        var wakeTokens = (wakeWord ?? string.Empty)
            .ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (wakeTokens.Length == 0 || string.IsNullOrEmpty(transcript)) return [];

        var tokens = TokenizeWithRanges(transcript);
        if (tokens.Count == 0) return [];

        bool IsInlineGap(int start, int end)
        {
            if (start > end) return false;
            for (int g = start; g < end; g++)
            {
                char ch = transcript[g];
                if (ch is '.' or '!' or '?' or '\n' or ';') return false;
            }
            return true;
        }

        bool HasGatedNearMissContext(int startIdx, int endIdx)
        {
            if (startIdx > 0 && IsInlineGap(tokens[startIdx - 1].End, tokens[startIdx].Start))
            {
                if (WakeVocativeGreetings.Contains(NormalizeWakeLetters(tokens[startIdx - 1].Text)))
                    return true;
            }
            if (endIdx + 1 < tokens.Count && IsInlineGap(tokens[endIdx].End, tokens[endIdx + 1].Start))
            {
                var nextNorm = NormalizeWakeLetters(tokens[endIdx + 1].Text);
                if (WakeCoreActionVerbs.Contains(nextNorm))
                    return true;
                if (WakePoliteModalStarters.Contains(nextNorm) &&
                    endIdx + 2 < tokens.Count &&
                    IsInlineGap(tokens[endIdx + 1].End, tokens[endIdx + 2].Start) &&
                    string.Equals(NormalizeWakeLetters(tokens[endIdx + 2].Text), "you", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        var byStart = new Dictionary<int, (int Start, int End)>();
        void Record(int start, int end)
        {
            if (byStart.TryGetValue(start, out var existing))
            {
                if (end > existing.End) byStart[start] = (start, end);
            }
            else
            {
                byStart[start] = (start, end);
            }
        }

        if (wakeTokens.Length == 1)
        {
            var target = wakeTokens[0];
            var targetLetters = NormalizeWakeLetters(target);
            for (int i = 0; i < tokens.Count; i++)
            {
                bool allowNearMiss = includeNearMisses || HasGatedNearMissContext(i, i);
                if (MatchesWakeTokenCore(tokens[i].Text, target, allowNearMiss, requireExactPhonetic: false))
                {
                    Record(tokens[i].Start, tokens[i].End);
                }

                if (i + 1 < tokens.Count && targetLetters.Length >= 6)
                {
                    var leftLetters = NormalizeWakeLetters(tokens[i].Text);
                    var rightLetters = NormalizeWakeLetters(tokens[i + 1].Text);
                    bool gapClean = true;
                    for (int g = tokens[i].End; g < tokens[i + 1].Start; g++)
                    {
                        if (!char.IsWhiteSpace(transcript[g]) && transcript[g] != '-')
                        {
                            gapClean = false;
                            break;
                        }
                    }
                    if (gapClean && leftLetters.Length >= 2 && rightLetters.Length >= 2)
                    {
                        var joined = leftLetters + rightLetters;
                        if (DamerauLevenshtein(joined, targetLetters) <= 2 &&
                            MatchesWakeTokenCore(joined, target, includeNearMisses: false, requireExactPhonetic: true))
                        {
                            Record(tokens[i].Start, tokens[i + 1].End);
                        }
                    }
                }
            }
        }
        else
        {
            int k = wakeTokens.Length;
            for (int i = 0; i <= tokens.Count - k; i++)
            {
                bool allowTailNearMiss = includeNearMisses || HasGatedNearMissContext(i + k - 1, i + k - 1);
                bool allMatch = true;
                for (int j = 0; j < k; j++)
                {
                    bool allowTokNearMiss = (j == k - 1) ? allowTailNearMiss : includeNearMisses;
                    if (!MatchesWakeTokenCore(tokens[i + j].Text, wakeTokens[j], allowTokNearMiss, requireExactPhonetic: false))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (allMatch)
                {
                    Record(tokens[i].Start, tokens[i + k - 1].End);
                }
            }
        }

        var ordered = new List<(int Start, int End)>(byStart.Values);
        ordered.Sort((x, y) => x.Start.CompareTo(y.Start));
        return ordered;
    }

    public static string? StripLeadingWakeWord(string transcript, string wakeWord)
    {
        var trimmed = TrimWhitespaceAndPunctuation(transcript);
        if (trimmed.Length == 0) return null;

        var work = trimmed;
        var low = work.ToLowerInvariant();
        foreach (var greeting in GreetingPrefixes)
        {
            if (low.StartsWith(greeting, StringComparison.Ordinal))
            {
                work = work[greeting.Length..].Trim();
                break;
            }
        }

        var matches = FindWakeMatchRanges(work, wakeWord);
        if (matches.Count > 0 && matches[0].Start == 0)
        {
            return TrimWhitespaceAndPunctuation(work[matches[0].End..]);
        }
        return null;
    }

    public static string? ExtractAfterWakeWord(string text, string wakeWord) =>
        ExtractAfterWakeWord(text, wakeWord, requireDirectAddress: false);

    public static string? ExtractAfterWakeWord(string text, string wakeWord, bool requireDirectAddress)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var ordered = FindWakeMatchRanges(text, wakeWord);
        if (ordered.Count == 0) return null;

        bool IsPrecededDirectlyByNonAddress(int start)
        {
            if (start <= 0) return false;
            if (!char.IsWhiteSpace(text[start - 1])) return false;
            int pos = start - 1;
            while (pos >= 0 && char.IsWhiteSpace(text[pos])) pos--;
            int wordEnd = pos + 1;
            while (pos >= 0 && (char.IsLetter(text[pos]) || text[pos] is '\'' or '\u2019')) pos--;
            int wordStart = pos + 1;
            if (wordEnd <= wordStart) return false;
            var prevWord = text.Substring(wordStart, wordEnd - wordStart).ToLowerInvariant().Replace('\u2019', '\'');
            return NonAddressPrecedingWords.Contains(prevWord);
        }

        (int Start, int End)? lastNonEmptyDirect = null;
        (int Start, int End)? lastDirect = null;
        for (int i = ordered.Count - 1; i >= 0; i--)
        {
            if (!IsPrecededDirectlyByNonAddress(ordered[i].Start))
            {
                lastDirect ??= ordered[i];
                if (TrimWhitespaceAndPunctuation(text[ordered[i].End..]).Length > 0)
                {
                    lastNonEmptyDirect = ordered[i];
                    break;
                }
            }
        }

        var chosen = lastNonEmptyDirect ?? lastDirect;
        if (chosen is null)
        {
            if (requireDirectAddress) return null;
            chosen = ordered[^1];
        }

        return TrimWhitespaceAndPunctuation(text[chosen.Value.End..]);
    }

    public static bool LooksLikeThirdPersonOrHypothetical(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var low = text.ToLowerInvariant();
        foreach (var cue in ThirdPersonCues)
        {
            if (low.Contains(cue, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static bool LooksLikeAsrHallucinationLoop(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var words = new List<string>();
        var low = text.ToLowerInvariant();
        int i = 0;
        while (i < low.Length)
        {
            while (i < low.Length && !(char.IsLetterOrDigit(low[i]) || low[i] == '\'')) i++;
            if (i >= low.Length) break;
            int start = i;
            while (i < low.Length && (char.IsLetterOrDigit(low[i]) || low[i] == '\'')) i++;
            words.Add(low.Substring(start, i - start));
        }

        if (words.Count < 4) return false;

        for (int gramLen = 1; gramLen <= 4; gramLen++)
        {
            int needed = gramLen == 1 ? 4 : 3;
            if (words.Count < gramLen * needed) continue;
            for (int start = 0; start + gramLen * needed <= words.Count; start++)
            {
                int reps = 1;
                int pos = start + gramLen;
                while (pos + gramLen <= words.Count)
                {
                    bool same = true;
                    for (int k = 0; k < gramLen; k++)
                    {
                        if (!string.Equals(words[start + k], words[pos + k], StringComparison.Ordinal))
                        {
                            same = false;
                            break;
                        }
                    }
                    if (!same) break;
                    reps++;
                    pos += gramLen;
                    if (reps >= needed) return true;
                }
            }
        }

        return false;
    }

    public static bool IsTrivialOpenSessionNoise(string text) =>
        IsTrivialOpenSessionNoise(text, "benson");

    public static bool IsTrivialOpenSessionNoise(string text, string wakeWord)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (LooksLikeAsrHallucinationLoop(text)) return true;
        var cleaned = TrimWhitespaceAndPunctuation(text).ToLowerInvariant();
        if (cleaned.Length == 0) return true;
        var words = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return true;
        if (words.Length == 1)
        {
            var w = words[0];
            if (w.Length <= 2) return true;
            if (TrivialOpenNoiseWords.Contains(w)) return true;
            if (MatchesWakeToken(w, wakeWord)) return true;
        }
        foreach (var w in words)
        {
            if (!TrivialOpenNoiseWords.Contains(w)) return false;
        }
        return true;
    }

    public static string StripPoliteLead(string text)
    {
        var work = (text ?? string.Empty).Trim();
        bool changed = true;
        while (changed)
        {
            changed = false;
            var low = work.ToLowerInvariant();
            foreach (var lead in PoliteLeads)
            {
                if (low.StartsWith(lead, StringComparison.Ordinal))
                {
                    work = work[lead.Length..].Trim();
                    changed = true;
                    break;
                }
            }
        }
        return work;
    }

    public static string NormalizeForTimerComparison(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        bool inWs = true;
        foreach (char c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                inWs = false;
            }
            else if (c == ' ' && !inWs)
            {
                sb.Append(' ');
                inWs = true;
            }
        }
        if (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.ToString();
    }

    public static string ExtractActiveCommand(string fullText, string wakeWord, bool capturedViaWakeWord, string baseline)
    {
        fullText ??= string.Empty;
        baseline ??= string.Empty;

        if (capturedViaWakeWord)
        {
            var afterWake = ExtractAfterWakeWord(fullText, wakeWord);
            if (afterWake is not null) return afterWake;
        }

        string delta;
        if (baseline.Length > 0 && fullText.StartsWith(baseline, StringComparison.OrdinalIgnoreCase))
        {
            delta = TrimWhitespaceAndPunctuation(fullText[baseline.Length..]);
        }
        else
        {
            delta = TrimWhitespaceAndPunctuation(fullText);
        }

        if (!capturedViaWakeWord &&
            delta.Length > 0 &&
            !LooksLikeThirdPersonOrHypothetical(delta))
        {
            var afterDirect = ExtractAfterWakeWord(delta, wakeWord, requireDirectAddress: true);
            if (!string.IsNullOrEmpty(afterDirect)) return afterDirect;
        }

        return delta;
    }
}
