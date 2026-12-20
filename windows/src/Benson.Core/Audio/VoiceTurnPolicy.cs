using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using Benson.Core.Abstractions;

namespace Benson.Core.Audio;

// Pure, testable turn-taking decisions for the voice loop: who is being addressed, when an
// utterance has ended, and whether a short reply answers Benson's own question. Nothing in this
// file touches audio hardware, UI threads, or the network, so the regression harness can replay
// transcripts faster than real time.

// MARK: - Dormant wake: direct address only

public enum DormantWakeKind
{
    /// <summary>No wake word, or only mentions of it ("the Benson team", "I told Benson").</summary>
    None,
    /// <summary>The speaker addressed Benson directly; <see cref="DormantWakeDecision.Command"/> is what followed.</summary>
    Direct,
    /// <summary>The wake word ended the transcript with one unexplained word before it ("a benson").</summary>
    AmbiguousBare
}

public readonly record struct DormantWakeDecision(DormantWakeKind Kind, string Command = "")
{
    public static DormantWakeDecision None => new(DormantWakeKind.None, string.Empty);
    public static DormantWakeDecision AmbiguousBare => new(DormantWakeKind.AmbiguousBare, string.Empty);
    public static DormantWakeDecision Direct(string command = "") => new(DormantWakeKind.Direct, command ?? string.Empty);

    public bool IsNone => Kind == DormantWakeKind.None;
    public bool IsDirect => Kind == DormantWakeKind.Direct;
    public bool IsAmbiguousBare => Kind == DormantWakeKind.AmbiguousBare;
}

/// <summary>
/// Lexicon-driven dormant wake classification, wake-phrase extraction, control-word matching,
/// and open-mic drop decisions shared by <see cref="WakeAndSttController"/> and <see cref="VoiceRegressionHarness"/>.
/// </summary>
public static class VoiceTurnPolicy
{
    private readonly record struct TokenSpan(string Text, int Start, int End);

    private static readonly HashSet<string> BlockedStopPredecessors = new(StringComparer.Ordinal)
    {
        "don't", "dont", "not", "never", "without",
        "the", "a", "that", "this", "click", "press", "hit", "tap", "push"
    };

    private static readonly string[] GreetingPrefixes = ["hey ", "hi ", "ok ", "okay ", "yo "];

    /// <summary>
    /// Decides whether a dormant transcript addresses Benson directly.
    /// A wake word counts as an address when it opens the utterance (after optional lead-ins such as
    /// "hey" or "okay so"), follows a sentence boundary, or is followed by a command cue
    /// ("Benson open ...", "Benson, can you ..."). A wake word sitting mid-sentence with no command
    /// after it, or right after a determiner, copula, or title ("the Benson team", "this is Benson",
    /// "Detective Benson"), is a mention and never wakes.
    /// </summary>
    public static DormantWakeDecision ClassifyDormantWake(
        string transcript,
        string wakeWord,
        VoiceLexicon.Resolved? lexicon = null)
    {
        if (string.IsNullOrEmpty(transcript)) return DormantWakeDecision.None;
        var lex = lexicon ?? VoiceLexicon.Active;
        var matches = FindWakeMatchRanges(transcript, wakeWord, includeNearMisses: false, lexicon: lex);
        if (matches.Count == 0) return DormantWakeDecision.None;
        var tokens = TokenizeWithRanges(transcript);
        if (tokens.Count == 0) return DormantWakeDecision.None;

        static string Norm(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char rawCh in raw.ToLowerInvariant())
            {
                char ch = rawCh == '\u2019' ? '\'' : rawCh;
                if ((ch >= 'a' && ch <= 'z') || ch == '\'')
                    sb.Append(ch);
            }
            return sb.ToString();
        }

        bool HasSentenceBoundary(int start, int end)
        {
            if (start >= end) return false;
            for (int i = start; i < end; i++)
            {
                char ch = transcript[i];
                if (ch is '.' or '!' or '?' or ';' or '\n') return true;
            }
            return false;
        }

        DormantWakeKind Classify((int Start, int End) range)
        {
            int startIdx = -1;
            int endIdx = -1;
            for (int i = 0; i < tokens.Count; i++)
            {
                if (startIdx < 0 && tokens[i].Start == range.Start) startIdx = i;
                if (tokens[i].End == range.End) endIdx = i;
            }
            if (startIdx < 0 || endIdx < 0) return DormantWakeKind.None;

            string? nextNorm = null;
            if (endIdx + 1 < tokens.Count && !HasSentenceBoundary(tokens[endIdx].End, tokens[endIdx + 1].Start))
            {
                nextNorm = Norm(tokens[endIdx + 1].Text);
            }

            string? next2Norm = null;
            if (nextNorm is not null && endIdx + 2 < tokens.Count && !HasSentenceBoundary(tokens[endIdx + 1].End, tokens[endIdx + 2].Start))
            {
                next2Norm = Norm(tokens[endIdx + 2].Text);
            }

            bool hasFollowingWord = endIdx + 1 < tokens.Count;
            bool commandCue = nextNorm is not null &&
                (lex.CoreActionVerbs.Contains(nextNorm) ||
                 (lex.PoliteModalStarters.Contains(nextNorm) && string.Equals(next2Norm, "you", StringComparison.Ordinal)));

            // Opens the utterance (only lead-ins such as "hey" or "okay so" before it).
            if (startIdx == 0) return DormantWakeKind.Direct;

            var preceding = new string[startIdx];
            bool allLeadIns = true;
            for (int i = 0; i < startIdx; i++)
            {
                var p = Norm(tokens[i].Text);
                preceding[i] = p;
                if (!lex.LeadInWords.Contains(p)) allLeadIns = false;
            }
            if (allLeadIns) return DormantWakeKind.Direct;

            // Opens a new sentence.
            if (HasSentenceBoundary(tokens[startIdx - 1].End, range.Start)) return DormantWakeKind.Direct;

            string prev = preceding[^1];
            bool prevIsMentionMarker = lex.NonAddressPrecedingWords.Contains(prev) || lex.TitleWords.Contains(prev);
            if (prevIsMentionMarker)
            {
                // "a benson open youtube": a small recognizer can hear "hey" as "a". Only that one
                // leading slot is forgiven, and only with a command or a bare wake after it.
                if (startIdx != 1 || prev != "a") return DormantWakeKind.None;
                if (commandCue) return DormantWakeKind.Direct;
                return hasFollowingWord ? DormantWakeKind.None : DormantWakeKind.AmbiguousBare;
            }

            // Some other word precedes the wake word mid-sentence ("see you at five benson ...").
            if (commandCue) return DormantWakeKind.Direct;
            if (!hasFollowingWord && startIdx == 1) return DormantWakeKind.AmbiguousBare;
            return DormantWakeKind.None;
        }

        string Remainder((int Start, int End) range) =>
            TrimWhitespaceAndPunctuation(transcript[range.End..]);

        var classified = new List<((int Start, int End) Range, DormantWakeKind Kind)>(matches.Count);
        for (int i = 0; i < matches.Count; i++)
        {
            classified.Add((matches[i], Classify(matches[i])));
        }

        (int Start, int End)? lastDirectWithCommand = null;
        (int Start, int End)? lastDirect = null;
        for (int i = classified.Count - 1; i >= 0; i--)
        {
            if (classified[i].Kind == DormantWakeKind.Direct)
            {
                lastDirect ??= classified[i].Range;
                if (Remainder(classified[i].Range).Length > 0)
                {
                    lastDirectWithCommand = classified[i].Range;
                    break;
                }
            }
        }

        if (lastDirectWithCommand is { } withCmd)
            return DormantWakeDecision.Direct(Remainder(withCmd));
        if (lastDirect is { } bareDirect)
            return DormantWakeDecision.Direct(Remainder(bareDirect));
        if (classified.Count > 0 && classified[^1].Kind == DormantWakeKind.AmbiguousBare)
            return DormantWakeDecision.AmbiguousBare;
        return DormantWakeDecision.None;
    }

    /// <summary>
    /// The part of a wake phrase worth biasing the recognizer toward while dormant: the name,
    /// without a leading greeting ("hey benson" biases "benson" only, so "hey" is not over-heard).
    /// </summary>
    public static string WakeBiasPhrase(string wakeWord, VoiceLexicon.Resolved? lexicon = null)
    {
        wakeWord ??= string.Empty;
        var lex = lexicon ?? VoiceLexicon.Active;
        var words = wakeWord.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return wakeWord;

        int skip = 0;
        while (skip < words.Length && lex.VocativeGreetings.Contains(words[skip]))
        {
            skip++;
        }

        if (skip == 0 || skip >= words.Length) return wakeWord;
        return string.Join(' ', words[skip..]);
    }

    public static bool MatchesWakeToken(
        string rawCandidate,
        string wakeWord,
        bool includeNearMisses = false,
        bool requireExactPhonetic = false,
        VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        var candLow = TrimWhitespaceAndPunctuation(rawCandidate).ToLowerInvariant();
        var wakeLow = TrimWhitespaceAndPunctuation(wakeWord).ToLowerInvariant();
        if (candLow.Length == 0 || wakeLow.Length == 0) return false;

        if (string.Equals(candLow, wakeLow, StringComparison.Ordinal)) return true;

        if (lex.Wake.Variants.TryGetValue(wakeLow, out var variants))
        {
            for (int i = 0; i < variants.Length; i++)
            {
                if (string.Equals(variants[i], candLow, StringComparison.Ordinal))
                    return true;
            }
        }
        if (lex.Wake.NearMisses.TryGetValue(wakeLow, out var nearMisses))
        {
            for (int i = 0; i < nearMisses.Length; i++)
            {
                if (string.Equals(nearMisses[i], candLow, StringComparison.Ordinal))
                    return includeNearMisses;
            }
        }

        var cand = NormalizeWakeLetters(candLow);
        var target = NormalizeWakeLetters(wakeLow);
        if (cand.Length == 0 || target.Length == 0) return false;
        if (string.Equals(cand, target, StringComparison.Ordinal)) return true;

        if (target.Length < 4 || cand.Length < 3) return false;
        if (lex.FuzzyBlockedWords.Contains(cand)) return false;

        int maxLenDiff = Math.Max(2, target.Length / 3);
        if (Math.Abs(cand.Length - target.Length) > maxLenDiff) return false;

        if (InitialSoundClass(cand) != InitialSoundClass(target)) return false;

        var pCand = WakeWordMatcher.PhoneticCode(cand);
        var pTarget = WakeWordMatcher.PhoneticCode(target);
        int rawDist = WakeWordMatcher.DamerauLevenshtein(cand, target);

        if (string.Equals(pCand, pTarget, StringComparison.Ordinal))
        {
            int maxRaw = target.Length >= 5 ? 3 : 1;
            return rawDist <= maxRaw;
        }

        if (requireExactPhonetic) return false;

        if (target.Length >= 5 && pTarget.Length >= 3 && pCand.Length >= 2)
        {
            int pDist = WakeWordMatcher.DamerauLevenshtein(pCand, pTarget);
            if (pDist == 1 && rawDist <= 2) return true;
        }

        return false;
    }

    public static IReadOnlyList<(int Start, int End)> FindWakeMatchRanges(
        string transcript,
        string wakeWord,
        bool includeNearMisses = false,
        VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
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
                if (lex.VocativeGreetings.Contains(NormalizeWakeLetters(tokens[startIdx - 1].Text)))
                    return true;
            }
            if (endIdx + 1 < tokens.Count && IsInlineGap(tokens[endIdx].End, tokens[endIdx + 1].Start))
            {
                var nextNorm = NormalizeWakeLetters(tokens[endIdx + 1].Text);
                if (lex.CoreActionVerbs.Contains(nextNorm))
                    return true;
                if (lex.PoliteModalStarters.Contains(nextNorm) &&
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
                if (MatchesWakeToken(tokens[i].Text, target, allowNearMiss, requireExactPhonetic: false, lexicon: lex))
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
                        if (WakeWordMatcher.DamerauLevenshtein(joined, targetLetters) <= 2 &&
                            MatchesWakeToken(joined, target, includeNearMisses: false, requireExactPhonetic: true, lexicon: lex))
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
                    if (!MatchesWakeToken(tokens[i + j].Text, wakeTokens[j], allowTokNearMiss, requireExactPhonetic: false, lexicon: lex))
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

    public static string? StripLeadingWakeWord(
        string transcript,
        string wakeWord,
        VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        var trimmed = TrimWhitespaceAndPunctuation(transcript);
        if (trimmed.Length == 0) return null;

        // A wake phrase that itself starts with a greeting ("hey benson") must be matched whole first.
        var directMatches = FindWakeMatchRanges(trimmed, wakeWord, includeNearMisses: false, lexicon: lex);
        if (directMatches.Count > 0 && directMatches[0].Start == 0)
        {
            return TrimWhitespaceAndPunctuation(trimmed[directMatches[0].End..]);
        }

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

        var matches = FindWakeMatchRanges(work, wakeWord, includeNearMisses: false, lexicon: lex);
        if (matches.Count > 0 && matches[0].Start == 0)
        {
            return TrimWhitespaceAndPunctuation(work[matches[0].End..]);
        }
        return null;
    }

    public static string? ExtractAfterWakeWord(
        string transcript,
        string wakeWord,
        bool requireDirectAddress = false,
        VoiceLexicon.Resolved? lexicon = null)
    {
        if (string.IsNullOrEmpty(transcript)) return null;
        var lex = lexicon ?? VoiceLexicon.Active;
        var ordered = FindWakeMatchRanges(transcript, wakeWord, includeNearMisses: false, lexicon: lex);
        if (ordered.Count == 0) return null;

        bool IsPrecededDirectlyByNonAddress(int start)
        {
            if (start <= 0) return false;
            if (!char.IsWhiteSpace(transcript[start - 1])) return false;
            int pos = start - 1;
            while (pos >= 0 && char.IsWhiteSpace(transcript[pos])) pos--;
            int wordEnd = pos + 1;
            while (pos >= 0 && (char.IsLetter(transcript[pos]) || transcript[pos] is '\'' or '\u2019')) pos--;
            int wordStart = pos + 1;
            if (wordEnd <= wordStart) return false;
            var prevWord = transcript.Substring(wordStart, wordEnd - wordStart).ToLowerInvariant().Replace('\u2019', '\'');
            return lex.NonAddressPrecedingWords.Contains(prevWord);
        }

        (int Start, int End)? lastNonEmptyDirect = null;
        (int Start, int End)? lastDirect = null;
        for (int i = ordered.Count - 1; i >= 0; i--)
        {
            if (!IsPrecededDirectlyByNonAddress(ordered[i].Start))
            {
                lastDirect ??= ordered[i];
                if (TrimWhitespaceAndPunctuation(transcript[ordered[i].End..]).Length > 0)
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

        return TrimWhitespaceAndPunctuation(transcript[chosen.Value.End..]);
    }

    public static string ExtractActiveCommand(
        string fullText,
        string wakeWord,
        bool capturedViaWakeWord,
        string baseline,
        VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        fullText ??= string.Empty;
        baseline ??= string.Empty;

        if (capturedViaWakeWord)
        {
            var afterWake = ExtractAfterWakeWord(fullText, wakeWord, requireDirectAddress: false, lexicon: lex);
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
            !WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(delta))
        {
            var afterDirect = ExtractAfterWakeWord(delta, wakeWord, requireDirectAddress: true, lexicon: lex);
            if (!string.IsNullOrEmpty(afterDirect)) return afterDirect;
        }

        return delta;
    }

    public static bool MatchesAnyPhrase(string? raw, IReadOnlySet<string> phrases)
    {
        if (string.IsNullOrWhiteSpace(raw) || phrases.Count == 0) return false;
        var text = raw.ToLowerInvariant().Replace('\u2019', '\'');
        var words = new HashSet<string>(StringComparer.Ordinal);
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && !char.IsLetter(text[i])) i++;
            if (i >= text.Length) break;
            int start = i;
            while (i < text.Length && char.IsLetter(text[i])) i++;
            words.Add(text.Substring(start, i - start));
        }

        foreach (var phrase in phrases)
        {
            bool hasNonLetter = false;
            for (int k = 0; k < phrase.Length; k++)
            {
                if (!char.IsLetter(phrase[k]))
                {
                    hasNonLetter = true;
                    break;
                }
            }
            if (hasNonLetter)
            {
                if (text.Contains(phrase, StringComparison.Ordinal)) return true;
            }
            else if (words.Contains(phrase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsExplicitStopIntent(string raw, string wakeWord = "benson", VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        var trimmed = TrimWhitespaceAndPunctuation(raw);
        if (trimmed.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(trimmed)) return false;

        var stripped = StripLeadingWakeWord(trimmed, wakeWord, lex) ?? trimmed;
        var low = stripped.ToLowerInvariant().Replace('\u2019', '\'');
        var core = new List<string>();
        int i = 0;
        while (i < low.Length)
        {
            while (i < low.Length && !(char.IsLetter(low[i]) || low[i] == '\'')) i++;
            if (i >= low.Length) break;
            int start = i;
            while (i < low.Length && (char.IsLetter(low[i]) || low[i] == '\'')) i++;
            core.Add(low.Substring(start, i - start));
        }
        if (core.Count == 0) return false;

        var wakeLow = (wakeWord ?? string.Empty).Trim().ToLowerInvariant();
        while (core.Count > 1)
        {
            var last = core[^1];
            bool isFiller = last is "now" or "please" or "immediately" or "right" or "it" or "jarvis" or "benson" ||
                            (wakeLow.Length > 0 && string.Equals(last, wakeLow, StringComparison.Ordinal)) ||
                            MatchesWakeToken(last, wakeWord ?? string.Empty, lexicon: lex);
            if (!isFiller) break;
            core.RemoveAt(core.Count - 1);
        }

        if (!lex.StopWords.Contains(core[^1])) return false;

        if (core.Count >= 2)
        {
            var prev = core[^2];
            if (BlockedStopPredecessors.Contains(prev)) return false;
            if (core.Count >= 3 && core[^3] == "do" && prev == "not") return false;
        }
        return true;
    }

    public static bool MatchesUnambiguousSleepPhrase(string? text, VoiceLexicon.Resolved? lexicon = null)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var lex = lexicon ?? VoiceLexicon.Active;
        var low = text.ToLowerInvariant().Replace('\u2019', '\'');
        if (WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low)) return false;
        for (int i = 0; i < lex.SleepPhrases.Count; i++)
        {
            if (low.Contains(lex.SleepPhrases[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool IsDirectSleepCommand(string raw, string wakeWord = "benson", VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        var cleaned = TrimWhitespaceAndPunctuation(raw);
        if (cleaned.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(cleaned)) return false;

        var strippedLead = StripLeadingWakeWord(cleaned, wakeWord, lex) ?? cleaned;
        var low = TrimWhitespaceAndPunctuation(strippedLead).ToLowerInvariant().Replace('\u2019', '\'');
        if (low.Length == 0) return false;

        foreach (var prefix in new[] { "okay ", "ok ", "alright ", "all right ", "hey ", "please " })
        {
            if (low.StartsWith(prefix, StringComparison.Ordinal))
            {
                low = TrimWhitespaceAndPunctuation(low[prefix.Length..]);
            }
        }

        var wakeLower = (wakeWord ?? string.Empty).Trim().ToLowerInvariant();
        string[] suffixes = wakeLower.Length > 0
            ? [" please", " now", " for now", $" {wakeLower}", " jarvis", " benson"]
            : [" please", " now", " for now", " jarvis", " benson"];
        foreach (var suffix in suffixes)
        {
            if (low.EndsWith(suffix, StringComparison.Ordinal))
            {
                low = TrimWhitespaceAndPunctuation(low[..^suffix.Length]);
            }
        }

        int lastSpace = low.LastIndexOf(' ');
        if (lastSpace > 0)
        {
            var tailWord = low[(lastSpace + 1)..];
            if (MatchesWakeToken(tailWord, wakeWord ?? string.Empty, lexicon: lex))
            {
                low = TrimWhitespaceAndPunctuation(low[..lastSpace]);
            }
        }

        if (lex.SleepExact.Contains(low)) return true;

        var words = low.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length <= 6 && MatchesUnambiguousSleepPhrase(low, lex);
    }

    public static bool IsTrivialOpenSessionNoise(
        string? raw,
        string wakeWord = "benson",
        bool? allowShortAnswers = null,
        VoiceLexicon.Resolved? lexicon = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (WakeWordMatcher.LooksLikeAsrHallucinationLoop(raw)) return true;
        var lex = lexicon ?? VoiceLexicon.Active;
        bool allowShort = allowShortAnswers ?? ShortAnswerWindow.IsOpenNow;
        if (allowShort && ShortAnswerWindow.IsShortAnswer(raw, lex)) return false;

        var cleaned = TrimWhitespaceAndPunctuation(raw).ToLowerInvariant();
        if (cleaned.Length == 0) return true;
        var words = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return true;
        if (words.Length == 1)
        {
            var w = words[0];
            if (w.Length <= 2) return true;
            if (lex.FillerWords.Contains(w)) return true;
            if (MatchesWakeToken(w, wakeWord, lexicon: lex)) return true;
        }
        for (int i = 0; i < words.Length; i++)
        {
            if (!lex.FillerWords.Contains(words[i])) return false;
        }
        return true;
    }

    /// <summary>
    /// Pure decision for the open-mic command filter (answers to Benson's own question always pass).
    /// </summary>
    public static bool ShouldDropOpenMicCommand(
        string text,
        bool filterEnabled,
        bool? answerWindowOpen = null,
        VoiceLexicon.Resolved? lexicon = null)
    {
        if (!filterEnabled) return false;
        var lex = lexicon ?? VoiceLexicon.Active;
        bool answerOpen = answerWindowOpen ?? ShortAnswerWindow.IsOpenNow;
        if (answerOpen && ShortAnswerWindow.IsShortAnswer(text, lex)) return false;
        return OpenMicAddressee.Assess(text, lex) == OpenMicAddressee.Verdict.SideChatter;
    }

    public static bool ShouldSkipCloudRefine(string localCmd, VoiceLexicon.Resolved? lexicon = null)
    {
        if (string.IsNullOrWhiteSpace(localCmd)) return true;
        var lex = lexicon ?? VoiceLexicon.Active;
        if (IsDirectSleepCommand(localCmd, lexicon: lex)) return true;
        if (VoiceEndpointPolicy.IsCompleteInstantCommand(localCmd, lex)) return true;
        return VoiceCommandParsers.ShouldSkipCloudRefine(localCmd);
    }

    internal static string TrimWhitespaceAndPunctuation(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        int start = 0;
        int end = input.Length - 1;
        while (start <= end && (char.IsWhiteSpace(input[start]) || char.IsPunctuation(input[start]))) start++;
        while (end >= start && (char.IsWhiteSpace(input[end]) || char.IsPunctuation(input[end]))) end--;
        return start > end ? string.Empty : input.Substring(start, end - start + 1);
    }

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

    private static char? InitialSoundClass(string letters)
    {
        var code = WakeWordMatcher.PhoneticCode(letters);
        if (code.Length == 0) return null;
        return code[0] switch
        {
            'b' or 'p' => 'b',
            'f' or 'v' => 'f',
            'j' or 'x' => 'j',
            var first => first
        };
    }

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
}

// MARK: - Endpointing

/// <summary>
/// How long Benson waits in silence before treating an utterance as finished.
/// </summary>
public static class VoiceEndpointPolicy
{
    public readonly record struct Context(
        bool UsingEarlybird,
        bool IsSteering = false,
        bool IsLiveDictating = false,
        bool IsPureLiveScroll = false);

    private static readonly char[] EdgeTrimChars = [' ', '\t', '\r', '\n', '.', '!', '?', ',', ';', ':'];

    public static bool HasTrailingContinuationWord(string? partial, VoiceLexicon.Resolved? lexicon = null)
    {
        if (string.IsNullOrWhiteSpace(partial)) return false;
        var lex = lexicon ?? VoiceLexicon.Active;
        var low = partial.ToLowerInvariant();
        int end = low.Length - 1;
        while (end >= 0 && !char.IsLetter(low[end])) end--;
        if (end < 0) return false;
        int start = end;
        while (start >= 0 && char.IsLetter(low[start])) start--;
        var lastWord = low.Substring(start + 1, end - start);
        return lex.ContinuationWords.Contains(lastWord);
    }

    /// <summary>
    /// True when <paramref name="partial"/> is a complete command safe to commit early: a listed
    /// instant command, or a navigation lead followed by a known app or site ("open YouTube").
    /// Destructive commands (close, quit, delete) are never on this path.
    /// </summary>
    public static bool IsCompleteInstantCommand(string? partial, VoiceLexicon.Resolved? lexicon = null)
    {
        if (string.IsNullOrWhiteSpace(partial)) return false;
        var lex = lexicon ?? VoiceLexicon.Active;
        var low = partial.ToLowerInvariant().Trim(EdgeTrimChars);
        if (low.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low)) return false;

        foreach (var polite in new[] { "please ", "can you ", "could you " })
        {
            if (low.StartsWith(polite, StringComparison.Ordinal))
            {
                low = low[polite.Length..].Trim(EdgeTrimChars);
                break;
            }
        }
        if (low.EndsWith(" please", StringComparison.Ordinal))
        {
            low = low[..^" please".Length].Trim(EdgeTrimChars);
        }

        if (lex.InstantCommands.Contains(low)) return true;

        foreach (var prefix in lex.Endpoint.InstantNavigationPrefixes)
        {
            if (!low.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var target = low[prefix.Length..].Trim(EdgeTrimChars);
            foreach (var article in new[] { "the ", "my " })
            {
                if (target.StartsWith(article, StringComparison.Ordinal))
                {
                    target = target[article.Length..].Trim(EdgeTrimChars);
                    break;
                }
            }
            foreach (var suffix in new[] { " app", " website", " site" })
            {
                if (target.EndsWith(suffix, StringComparison.Ordinal))
                {
                    target = target[..^suffix.Length].Trim(EdgeTrimChars);
                    break;
                }
            }
            if (target.Length > 0 &&
                target.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2 &&
                VoiceCommandParsers.ResolveSiteOrAppTarget(target) is not null)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Silence (in milliseconds after the last word) that ends the utterance.
    /// </summary>
    public static int TargetSilenceMs(string partial, Context context, VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        var endpoint = lex.Endpoint;
        var engine = context.UsingEarlybird ? endpoint.Earlybird : endpoint.Apple;
        bool isTrailing = HasTrailingContinuationWord(partial, lex);
        int wordCount = (partial ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

        if (context.IsPureLiveScroll) return endpoint.PureScrollMs;
        if (context.IsSteering)
        {
            if (isTrailing) return endpoint.SteeringTrailingMs;
            return wordCount <= 2 ? endpoint.SteeringShortMs : endpoint.SteeringMs;
        }
        if (context.IsLiveDictating) return engine.LiveDictationMs;
        if (isTrailing) return endpoint.TrailingContinuationMs;
        if (IsCompleteInstantCommand(partial, lex)) return engine.InstantCommandMs;
        if (wordCount <= 2) return engine.ShortMs;
        if (wordCount == 3) return engine.ThreeWordsMs;
        return engine.FourPlusWordsMs;
    }

    /// <summary>
    /// Fallback commit timer for when room noise keeps the VAD open and no silence is reported.
    /// </summary>
    public static int FallbackSilenceMs(string partial, VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        var endpoint = lex.Endpoint;
        if (HasTrailingContinuationWord(partial, lex)) return endpoint.FallbackTrailingMs;
        int wordCount = (partial ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return wordCount <= 3 ? endpoint.FallbackShortMs : endpoint.FallbackCompleteMs;
    }
}

// MARK: - Short answers to Benson's own questions

/// <summary>
/// While a clarifying question from Benson is on screen, one-word replies ("yes", "no", "okay",
/// "the second one") are answers, not open-mic noise. The window is opened when such a reply is
/// shown and closes when it is dismissed, answered, or times out.
/// </summary>
public static class ShortAnswerWindow
{
    private static readonly object LockObj = new();
    private static double _deadlineSeconds;

    private static readonly HashSet<string> PoliteOrArticleWords = new(StringComparer.Ordinal)
    {
        "please", "the", "one", "that", "this", "it", "do", "thanks"
    };

    private static double NowSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>
    /// True when a reply reads as a question the user is expected to answer.
    /// Ignores <c>?</c> inside <c>http://</c> or <c>https://</c> URL query strings while preserving
    /// any trailing sentence question mark after a URL.
    /// </summary>
    public static bool ReplyInvitesAnswer(string? reply)
    {
        if (string.IsNullOrEmpty(reply) || !reply.Contains('?'))
            return false;
        string stripped = StripUrlsPreservingTrailingQuestionMark(reply);
        return stripped.Contains('?');
    }

    private static string StripUrlsPreservingTrailingQuestionMark(string text)
    {
        if (text.IndexOf("http://", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("https://", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        int cursor = 0;
        while (cursor < text.Length)
        {
            int httpIdx = text.IndexOf("http://", cursor, StringComparison.OrdinalIgnoreCase);
            int httpsIdx = text.IndexOf("https://", cursor, StringComparison.OrdinalIgnoreCase);

            int urlStart;
            int schemeLen;
            if (httpIdx >= 0 && (httpsIdx < 0 || httpIdx <= httpsIdx))
            {
                urlStart = httpIdx;
                schemeLen = 7;
            }
            else if (httpsIdx >= 0)
            {
                urlStart = httpsIdx;
                schemeLen = 8;
            }
            else
            {
                sb.Append(text, cursor, text.Length - cursor);
                break;
            }

            sb.Append(text, cursor, urlStart - cursor);
            int urlEnd = urlStart + schemeLen;
            while (urlEnd < text.Length)
            {
                char ch = text[urlEnd];
                if (char.IsWhiteSpace(ch) || ch is ')' or ']' or '>' or '"' or '\'')
                    break;
                urlEnd++;
            }

            // Preserve sentence-ending '?' immediately after a URL ("Should I open https://example.com?").
            while (urlEnd > urlStart + schemeLen && text[urlEnd - 1] == '?')
            {
                urlEnd--;
            }

            cursor = urlEnd;
        }

        return sb.ToString();
    }

    public static void Open(double seconds, double? nowSeconds = null)
    {
        double clamped = Math.Clamp(seconds, 1.0, 60.0);
        double now = nowSeconds ?? NowSeconds();
        lock (LockObj)
        {
            _deadlineSeconds = now + clamped;
        }
    }

    public static void Close()
    {
        lock (LockObj)
        {
            _deadlineSeconds = 0.0;
        }
    }

    public static bool IsOpen(double? nowSeconds = null)
    {
        double now = nowSeconds ?? NowSeconds();
        lock (LockObj)
        {
            return _deadlineSeconds > now;
        }
    }

    public static bool IsOpenNow => IsOpen();

    /// <summary>
    /// True when every word of <paramref name="text"/> is a recognised short answer (at most three words).
    /// </summary>
    public static bool IsShortAnswer(string? text, VoiceLexicon.Resolved? lexicon = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var lex = lexicon ?? VoiceLexicon.Active;
        var trimmed = VoiceTurnPolicy.TrimWhitespaceAndPunctuation(text).ToLowerInvariant().Replace('\u2019', '\'');
        if (trimmed.Length == 0) return false;

        var words = new List<string>(4);
        int i = 0;
        while (i < trimmed.Length)
        {
            while (i < trimmed.Length && !(char.IsLetter(trimmed[i]) || trimmed[i] == '\'')) i++;
            if (i >= trimmed.Length) break;
            int start = i;
            while (i < trimmed.Length && (char.IsLetter(trimmed[i]) || trimmed[i] == '\'')) i++;
            words.Add(trimmed.Substring(start, i - start));
        }

        if (words.Count == 0 || words.Count > 3) return false;

        bool hasAnswerWord = false;
        for (int k = 0; k < words.Count; k++)
        {
            var w = words[k];
            if (lex.ShortAnswerWords.Contains(w))
            {
                hasAnswerWord = true;
            }
            else if (!PoliteOrArticleWords.Contains(w))
            {
                return false;
            }
        }
        return hasAnswerWord;
    }
}

// MARK: - "Was that meant for me?" (local, no cloud key)

/// <summary>
/// Conservative local check for open-mic speech that never used the wake word. Runs on the
/// transcript alone, deliberately biased toward <see cref="Verdict.Unclear"/> so only speech
/// with clear conversational shape and no request is dropped as side chatter.
/// </summary>
public static class OpenMicAddressee
{
    public enum Verdict
    {
        Addressed,
        Unclear,
        SideChatter
    }

    private static readonly HashSet<string> CommandVerbs = new(StringComparer.Ordinal)
    {
        "open", "close", "click", "double", "right", "type", "scroll", "go", "search", "find", "show",
        "play", "pause", "resume", "switch", "copy", "paste", "cut", "undo", "redo", "send", "reply",
        "write", "read", "summarize", "summarise", "explain", "translate", "rewrite", "delete", "move",
        "drag", "select", "press", "hit", "tap", "zoom", "mute", "unmute", "save", "download",
        "refresh", "reload", "minimize", "maximize", "quit", "launch", "start", "stop", "take", "turn",
        "set", "add", "remove", "create", "make", "draw", "circle", "highlight", "annotate", "record",
        "remember", "forget", "help", "tile", "snap", "hide", "pull", "bring", "navigate", "visit",
        "check", "look", "tell", "watch", "cancel", "clear", "new", "next", "previous", "volume",
        "brightness", "page", "full", "dark", "light", "voice", "background", "sleep", "wake",
        "enter", "submit", "focus", "fill", "log", "sign", "share", "rename", "duplicate", "print",
        "skip", "rewind", "reopen", "toggle", "increase", "decrease", "lower", "raise", "answer",
        "message", "email", "call", "text", "dictate", "compose", "draft", "book", "schedule", "order",
        "buy", "compare", "list", "count", "sort", "filter", "export", "import", "attach", "upload"
    };

    private static readonly string[] RequestLeads =
    [
        "can you", "could you", "would you", "will you", "please", "i want you to", "i need you to",
        "i'd like you to", "i would like you to", "let's", "lets", "help me", "show me", "tell me",
        "take me", "give me", "find me", "get me", "read me"
    ];

    private static readonly string[] ChatterOpeners =
    [
        "i think", "i thought", "i know", "i knew", "i don't", "i dont", "i didn't", "i didnt",
        "i was", "i am", "i'm", "im ", "i've", "i had", "i have", "i guess", "i mean ", "i told",
        "i said", "i just", "i can't", "i cant", "i could", "i would", "i'll", "i feel", "i love",
        "i hate", "i saw", "i heard", "i went", "i got", "i never", "i always", "i really",
        "we ", "we're", "we've", "we'll", "he ", "he's", "she ", "she's", "they ", "they're",
        "it's", "it was", "that's", "that was", "there's", "there was", "there are",
        "you know", "you're", "you were",
        "do you", "did you", "are you", "were you", "have you", "how are you", "how was your",
        "what do you think", "what did you", "what are you", "see you", "love you", "thank you",
        "thanks", "wow", "haha", "lol", "exactly", "honestly",
        "seriously", "anyway", "basically", "literally", "his ", "her ", "their ",
        "so i", "so we", "so he", "so she", "so they", "and i", "and then i", "but i", "because",
        "good morning", "good night", "goodbye", "bye", "hello", "hi "
    ];

    private static readonly HashSet<string> CorrectionCues = new(StringComparer.Ordinal)
    {
        "no", "not", "wait", "actually", "instead", "wrong", "other", "don't", "dont", "cancel",
        "back", "again", "retry", "skip", "also", "first", "second", "third", "last",
        "one", "yes", "correct", "right", "left", "top", "bottom",
        "use", "try", "pick", "choose"
    };

    private static readonly HashSet<string> QuestionStarters = new(StringComparer.Ordinal)
    {
        "what", "what's", "whats", "where", "where's", "which", "who", "who's", "how", "why", "when"
    };

    private static readonly HashSet<string> DeicticWords = new(StringComparer.Ordinal)
    {
        "this", "that", "these", "those", "here", "screen", "page", "window", "tab", "it"
    };

    private static readonly HashSet<string> IntentVerbs = new(StringComparer.Ordinal)
    {
        "want", "need", "wanna", "gotta", "should", "let's", "lets"
    };

    private static List<string> Words(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;
        var low = text.ToLowerInvariant().Replace('\u2019', '\'');
        int i = 0;
        while (i < low.Length)
        {
            while (i < low.Length && !(char.IsLetter(low[i]) || char.IsDigit(low[i]) || low[i] == '\'')) i++;
            if (i >= low.Length) break;
            int start = i;
            while (i < low.Length && (char.IsLetter(low[i]) || char.IsDigit(low[i]) || low[i] == '\'')) i++;
            result.Add(low.Substring(start, i - start));
        }
        return result;
    }

    public static Verdict Assess(string raw, VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        var tokens = Words(raw);
        if (tokens.Count == 0) return Verdict.Unclear;
        var joined = string.Join(' ', tokens);
        var padded = joined + " ";

        if (VoiceEndpointPolicy.IsCompleteInstantCommand(raw, lex)) return Verdict.Addressed;
        if (VoiceTurnPolicy.ShouldSkipCloudRefine(raw, lex)) return Verdict.Addressed;

        // Skip conversational lead-ins before judging the first real word ("okay so open mail").
        int idx = 0;
        while (idx < tokens.Count - 1 && lex.LeadInWords.Contains(tokens[idx]))
        {
            idx++;
        }
        var rest = string.Join(' ', tokens.Skip(idx)) + " ";
        var first = tokens[idx];

        foreach (var lead in RequestLeads)
        {
            if (rest.StartsWith(lead + " ", StringComparison.Ordinal)) return Verdict.Addressed;
        }
        if (CommandVerbs.Contains(first)) return Verdict.Addressed;

        // Correction lead-ins right before a command ("actually no, click on that video", "wait open that").
        int corrIdx = idx;
        while (corrIdx < tokens.Count - 1 && (IsCorrectionLeadIn(tokens[corrIdx]) || lex.LeadInWords.Contains(tokens[corrIdx])))
        {
            corrIdx++;
        }
        if (corrIdx > idx)
        {
            var afterCorr = string.Join(' ', tokens.Skip(corrIdx)) + " ";
            if (IsSteeringActionStarter(tokens[corrIdx])
                || RequestLeads.Any(lead => afterCorr.StartsWith(lead + " ", StringComparison.Ordinal))
                || afterCorr.StartsWith("i meant ", StringComparison.Ordinal)
                || afterCorr.StartsWith("i mean ", StringComparison.Ordinal))
            {
                return Verdict.Addressed;
            }
        }
        if (rest.StartsWith("i meant ", StringComparison.Ordinal)) return Verdict.Addressed;

        foreach (var lead in RequestLeads)
        {
            if (padded.Contains(" " + lead + " ", StringComparison.Ordinal)) return Verdict.Addressed;
        }

        // Questions about what is on screen read as addressed to the assistant.
        if (QuestionStarters.Contains(first))
        {
            bool hasDeictic = tokens.Any(DeicticWords.Contains);
            bool startsWithChatter = ChatterOpeners.Any(o => rest.StartsWith(o, StringComparison.Ordinal));
            if (hasDeictic && !startsWithChatter)
                return Verdict.Addressed;
        }

        // Natural follow-up questions to the assistant ("do you know what game this is?", "did you click it?", "are you listening?").
        if (rest.StartsWith("do you know ", StringComparison.Ordinal)
            || rest.StartsWith("do you see ", StringComparison.Ordinal)
            || rest.StartsWith("do you recognize ", StringComparison.Ordinal)
            || rest.StartsWith("do you recognise ", StringComparison.Ordinal)
            || rest.StartsWith("what do you think of ", StringComparison.Ordinal))
        {
            if (tokens.Any(t => DeicticWords.Contains(t) || QuestionStarters.Contains(t)))
                return Verdict.Addressed;
        }
        if (rest.StartsWith("what are you doing", StringComparison.Ordinal)
            || rest.StartsWith("are you listening", StringComparison.Ordinal)
            || rest.StartsWith("are you still there", StringComparison.Ordinal)
            || rest.StartsWith("are you done", StringComparison.Ordinal)
            || rest.StartsWith("have you finished", StringComparison.Ordinal))
        {
            return Verdict.Addressed;
        }
        if (rest.StartsWith("did you ", StringComparison.Ordinal)
            && idx + 2 < tokens.Count
            && CommandVerbs.Contains(tokens[idx + 2]))
        {
            return Verdict.Addressed;
        }
        if ((rest.StartsWith("that's ", StringComparison.Ordinal)
             || rest.StartsWith("thats ", StringComparison.Ordinal)
             || rest.StartsWith("it's ", StringComparison.Ordinal)
             || rest.StartsWith("its ", StringComparison.Ordinal))
            && tokens.Count <= 8
            && tokens.Any(t => t is "wrong" or "right" or "not" or "working" or "loading" or "broken"
                or "left" or "top" or "bottom" or "button" or "link" or "tab" or "one" or "here" or "there"))
        {
            return Verdict.Addressed;
        }

        bool isChatterOpener = ChatterOpeners.Any(o =>
            rest.StartsWith(o, StringComparison.Ordinal) || padded.StartsWith(o, StringComparison.Ordinal));
        if (isChatterOpener)
        {
            // "I want to open Safari" and "we need to close this tab" still carry a command.
            bool wantsAction = false;
            for (int offset = 1; offset < tokens.Count; offset++)
            {
                if (!CommandVerbs.Contains(tokens[offset])) continue;
                var prev = tokens[offset - 1];
                if (prev is "to" or "and" or "please" or "just")
                {
                    wantsAction = true;
                    break;
                }
            }
            if (wantsAction && tokens.Any(IntentVerbs.Contains))
                return Verdict.Unclear;
            return Verdict.SideChatter;
        }

        return Verdict.Unclear;
    }

    /// <summary>
    /// True when a live open-mic partial clearly reads as addressed to Benson so the status pill
    /// can expand from the small mic icon into the glowing Listening orb right away, without
    /// falsely flashing on side conversation or video audio.
    /// </summary>
    public static bool ShouldShowListeningOrb(
        string raw,
        bool? shortAnswerWindowOpen = null,
        VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        if (WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(raw)) return false;
        bool answerOpen = shortAnswerWindowOpen ?? ShortAnswerWindow.IsOpenNow;
        if (answerOpen && ShortAnswerWindow.IsShortAnswer(raw, lex)) return true;
        if (VoiceEndpointPolicy.IsCompleteInstantCommand(raw, lex)) return true;

        var tokens = Words(raw);
        if (tokens.Count < 2) return false;

        int idx = 0;
        while (idx < tokens.Count - 1 && lex.LeadInWords.Contains(tokens[idx]))
        {
            idx++;
        }
        var first = tokens[idx];
        var next = idx + 1 < tokens.Count ? tokens[idx + 1] : null;
        if ((first is "right" or "double") && next != "click") return false;
        if (first == "full" && next != "screen") return false;
        if ((first is "dark" or "light") && next != "mode") return false;
        if (first == "page" && next is not ("up" or "down")) return false;
        if (first is "new" or "next" or "previous")
        {
            if (next is not ("tab" or "window" or "track" or "page" or "chat" or "note" or "email" or "message" or "song" or "video"))
                return false;
        }
        return Assess(raw, lex) == Verdict.Addressed;
    }

    /// <summary>
    /// Mid-task steering derails a running job, so it requires either a command or a short correction.
    /// </summary>
    public static bool AllowsSteering(string raw, VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        return Assess(raw, lex) switch
        {
            Verdict.Addressed => true,
            Verdict.SideChatter => false,
            _ => AllowsUnclearSteering(raw)
        };
    }

    /// <summary>
    /// Steering check that also knows how long ago the user's own command was handed off.
    /// Within <c>steeringContinuationGraceMs</c>, anything that is not plainly side conversation
    /// is accepted as the rest of a cut sentence.
    /// </summary>
    public static bool AllowsSteering(string raw, double? secondsSinceOwnCommand, VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        if (secondsSinceOwnCommand is { } elapsed &&
            elapsed >= 0.0 &&
            elapsed * 1000.0 <= lex.Endpoint.SteeringContinuationGraceMs &&
            Assess(raw, lex) != Verdict.SideChatter)
        {
            return true;
        }
        return AllowsSteering(raw, lex);
    }

    private static bool IsCorrectionLeadIn(string token) =>
        token is "actually" or "no" or "nope" or "nah" or "wait" or "sorry" or "instead";

    private static bool IsSteeringActionStarter(string token) =>
        CommandVerbs.Contains(token) || token is "use" or "try" or "pick" or "choose";

    private static bool AllowsUnclearSteering(string raw)
    {
        var tokens = Words(raw);
        if (tokens.Count == 0) return false;
        if (tokens.Count <= 8)
        {
            for (int i = 0; i < tokens.Count; i++)
            {
                if (CorrectionCues.Contains(tokens[i])) return true;
            }
        }
        // Longer steering corrections that include a title/target ("about actually click on that ... video").
        int scanLimit = Math.Min(4, tokens.Count);
        for (int i = 0; i < scanLimit; i++)
        {
            if (!IsCorrectionLeadIn(tokens[i])) continue;
            int lookEnd = Math.Min(tokens.Count, i + 4);
            for (int j = i + 1; j < lookEnd; j++)
            {
                if (IsSteeringActionStarter(tokens[j])) return true;
            }
        }
        return false;
    }
}

// MARK: - Transcript to intent (golden vectors)

/// <summary>
/// The voice loop's first decision about a transcript, as one pure function mirroring the priority
/// order in <see cref="WakeAndSttController"/>. Used by both macOS and Windows golden vector suites.
/// </summary>
public static class VoiceIntentClassifier
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum Context
    {
        Dormant,
        Awake,
        AwaitingAnswer,
        Working,
        Confirming
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum Intent
    {
        None,
        Wake,
        WakeBare,
        WakePending,
        Stop,
        Sleep,
        Confirm,
        Deny,
        Command,
        Steer,
        Noise,
        SideChatter
    }

    public readonly record struct Result(Intent Intent, string Command = "");

    public static Result Classify(
        string transcript,
        Context context,
        string wakeWord,
        VoiceLexicon.Resolved? lexicon = null)
    {
        var lex = lexicon ?? VoiceLexicon.Active;
        var text = (transcript ?? string.Empty).Trim();
        var low = text.ToLowerInvariant();
        if (VoiceTurnPolicy.TrimWhitespaceAndPunctuation(text).Length == 0)
            return new Result(Intent.None);

        bool hypothetical = WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(text);

        switch (context)
        {
            case Context.Confirming:
                if (VoiceTurnPolicy.MatchesAnyPhrase(low, lex.DenyWords)) return new Result(Intent.Deny);
                if (VoiceTurnPolicy.MatchesAnyPhrase(low, lex.ConfirmWords)) return new Result(Intent.Confirm);
                return new Result(Intent.None);

            case Context.Dormant:
            {
                if (hypothetical) return new Result(Intent.None);
                var decision = VoiceTurnPolicy.ClassifyDormantWake(text, wakeWord, lex);
                return decision.Kind switch
                {
                    DormantWakeKind.None => new Result(Intent.None),
                    DormantWakeKind.AmbiguousBare => new Result(Intent.WakePending),
                    DormantWakeKind.Direct => decision.Command.Length == 0
                        ? new Result(Intent.WakeBare)
                        : VoiceTurnPolicy.IsDirectSleepCommand(decision.Command, wakeWord, lex)
                            ? new Result(Intent.Sleep)
                            : new Result(Intent.Wake, decision.Command),
                    _ => new Result(Intent.None)
                };
            }

            case Context.Awake:
            case Context.AwaitingAnswer:
            case Context.Working:
            {
                if (!hypothetical && VoiceTurnPolicy.MatchesUnambiguousSleepPhrase(low, lex))
                    return new Result(Intent.Sleep);
                if (context == Context.Working && VoiceTurnPolicy.IsExplicitStopIntent(text, wakeWord, lex))
                    return new Result(Intent.Stop);

                string body = text;
                bool addressedByName = false;
                if (!hypothetical)
                {
                    var afterWake = VoiceTurnPolicy.ExtractAfterWakeWord(text, wakeWord, requireDirectAddress: true, lexicon: lex);
                    if (afterWake is not null)
                    {
                        addressedByName = true;
                        body = afterWake;
                        if (afterWake.Length == 0) return new Result(Intent.WakeBare);
                    }
                }

                if (VoiceTurnPolicy.IsDirectSleepCommand(body, wakeWord, lex))
                    return new Result(Intent.Sleep);

                if (context == Context.Working)
                {
                    if (VoiceTurnPolicy.IsExplicitStopIntent(body, wakeWord, lex))
                        return new Result(Intent.Stop);
                    if (addressedByName)
                        return new Result(Intent.Steer, body);
                    if (VoiceTurnPolicy.IsTrivialOpenSessionNoise(body, wakeWord, allowShortAnswers: false, lexicon: lex))
                        return new Result(Intent.Noise);
                    return OpenMicAddressee.AllowsSteering(body, lex)
                        ? new Result(Intent.Steer, body)
                        : new Result(Intent.SideChatter);
                }

                if (addressedByName) return new Result(Intent.Wake, body);
                bool answering = context == Context.AwaitingAnswer;
                if (VoiceTurnPolicy.IsTrivialOpenSessionNoise(body, wakeWord, allowShortAnswers: answering, lexicon: lex))
                    return new Result(Intent.Noise);
                if (answering && ShortAnswerWindow.IsShortAnswer(body, lex))
                    return new Result(Intent.Command, body);
                if (OpenMicAddressee.Assess(body, lex) == OpenMicAddressee.Verdict.SideChatter)
                    return new Result(Intent.SideChatter);
                return new Result(Intent.Command, body);
            }

            default:
                return new Result(Intent.None);
        }
    }
}

// MARK: - Pure audio input device resolution

/// <summary>
/// Pure input-device selection rule shared by the Windows WASAPI backend and unit tests.
/// Returns <c>null</c> to follow the system default input, or a specific <see cref="AudioInputDeviceInfo"/>
/// to pin capture to that microphone.
/// </summary>
public static class AudioInputDeviceResolver
{
    public static AudioInputDeviceInfo? Resolve(
        IReadOnlyList<AudioInputDeviceInfo> devices,
        string? preferredDeviceId,
        bool preferBuiltInOverBluetooth,
        bool outputIsBluetooth,
        string? defaultInputDeviceId = null)
    {
        if (devices is null || devices.Count == 0) return null;

        var wanted = (preferredDeviceId ?? string.Empty).Trim();
        if (wanted.Length > 0)
        {
            var match = devices.FirstOrDefault(d => string.Equals(d.Id, wanted, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }

        // An unplugged picked device falls through to the rules below rather than failing.
        if (preferBuiltInOverBluetooth)
        {
            var defaultInput = !string.IsNullOrWhiteSpace(defaultInputDeviceId)
                ? devices.FirstOrDefault(d => string.Equals(d.Id, defaultInputDeviceId, StringComparison.OrdinalIgnoreCase))
                : devices.FirstOrDefault(d => d.IsDefault);
            bool inputIsBluetooth = defaultInput?.IsBluetooth ?? false;
            if (outputIsBluetooth || inputIsBluetooth)
            {
                var builtIn = devices.FirstOrDefault(d => d.IsBuiltIn);
                if (builtIn is not null) return builtIn;
            }
        }

        return null;
    }
}

// MARK: - Streaming sentence chunker for spoken replies

/// <summary>
/// Splits a reply that is still streaming in into speakable sentences so speech can start on
/// the first complete sentence instead of waiting for the entire reply.
/// </summary>
public sealed class StreamingSentenceChunker
{
    public const int MinimumSentenceLength = 8;
    public const int MaxSpokenCharsPerReply = 600;

    public string EmittedPrefix { get; private set; } = string.Empty;

    public void Reset() => EmittedPrefix = string.Empty;

    /// <summary>
    /// Returns sentences newly completed in <paramref name="fullText"/>. A sentence is complete once
    /// its terminator is followed by whitespace, so "3." waiting for "5" is never split in half.
    /// </summary>
    public IReadOnlyList<string> Feed(string? fullText)
    {
        fullText ??= string.Empty;
        if (!fullText.StartsWith(EmittedPrefix, StringComparison.Ordinal))
            return [];

        int offset = EmittedPrefix.Length;
        int sentenceStart = offset;
        int consumedEnd = offset;
        var sentences = new List<string>();

        for (int idx = offset; idx < fullText.Length; idx++)
        {
            char ch = fullText[idx];
            int next = idx + 1;
            bool isBoundary = false;
            if (ch == '\n')
            {
                isBoundary = true;
            }
            else if (ch is '.' or '!' or '?')
            {
                if (next < fullText.Length && char.IsWhiteSpace(fullText[next]))
                {
                    isBoundary = true;
                }
            }

            if (isBoundary)
            {
                var candidate = fullText.Substring(sentenceStart, next - sentenceStart).Trim();
                if (candidate.Length >= MinimumSentenceLength)
                {
                    sentences.Add(candidate);
                    sentenceStart = next;
                    consumedEnd = next;
                }
            }
        }

        if (consumedEnd > offset)
        {
            EmittedPrefix += fullText.Substring(offset, consumedEnd - offset);
        }
        return sentences;
    }

    /// <summary>
    /// Returns what remains to say once the reply is final. If the final text no longer starts
    /// with what was already emitted, returns empty instead of repeating the reply.
    /// </summary>
    public IReadOnlyList<string> Finish(string? finalText)
    {
        var prefix = EmittedPrefix;
        EmittedPrefix = string.Empty;
        finalText ??= string.Empty;

        if (prefix.Length == 0)
        {
            var whole = finalText.Trim();
            return whole.Length == 0 ? [] : [whole];
        }

        if (!finalText.StartsWith(prefix, StringComparison.Ordinal))
            return [];

        var rest = finalText[prefix.Length..].Trim();
        return rest.Length == 0 ? [] : [rest];
    }

    public static IReadOnlyList<string> SplitSentences(string? text)
    {
        var chunker = new StreamingSentenceChunker();
        var list = new List<string>(chunker.Feed(text));
        list.AddRange(chunker.Finish(text));
        return list;
    }

    /// <summary>
    /// Splits a reply into sanitized sentences bounded by <see cref="MaxSpokenCharsPerReply"/> at
    /// sentence boundaries so replies are never cut mid-sentence.
    /// </summary>
    public static IReadOnlyList<string> SpeakableSentences(string? text, int alreadySpokenChars = 0)
    {
        var output = new List<string>();
        int spoken = Math.Max(0, alreadySpokenChars);
        foreach (var raw in SplitSentences(text))
        {
            if (spoken >= MaxSpokenCharsPerReply) break;
            var cleaned = DarianTextSanitizer.SanitizeForSpeech(raw);
            if (cleaned.Length == 0) continue;
            output.Add(cleaned);
            spoken += cleaned.Length;
        }
        return output;
    }
}
