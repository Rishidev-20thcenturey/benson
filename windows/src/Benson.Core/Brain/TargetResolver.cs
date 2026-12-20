using System.Text;
using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.Security;

namespace Benson.Core.Brain;

public sealed record TargetMatch(AXNodeSnapshot Node, int Score, int Ties);

public sealed record OcrTargetMatch(OcrTextTarget Target, int Score, int Ties);

public sealed record SnapTargetResult(AXNodeSnapshot Node, PointD Point, double Distance);

/// <summary>
/// Pure target resolution across UIA/AX snapshots and OCR text targets:
/// - Resolves <c>click.id</c> / pointer ops with <c>id</c> into <c>ax_press</c> or model-space coordinates
/// - Resolves <c>press</c> by visible <c>target</c>/<c>label</c>, <c>role</c>, and spatial <c>near</c> anchor
/// - Refuses stale remembered centers when hit-testing shows a different control took the spot
/// - Snaps near-miss clicks within tolerance onto the nearest interactive control
/// </summary>
public static class TargetResolver
{
    /// <summary>Lowest score that counts as a match (a plain substring hit).</summary>
    public const int MinimumScore = 40;

    public const int MaxSoMBadges = 40;

    public static readonly HashSet<string> IdTargetablePointerOps = new(StringComparer.Ordinal)
    {
        "click", "double_click", "right_click", "hover"
    };

    private static readonly HashSet<string> InteractiveRoles = new(StringComparer.Ordinal)
    {
        "button", "link", "hyperlink", "checkbox", "radiobutton", "popupbutton", "menubutton", "menuitem",
        "menubaritem", "splitbutton", "textfield", "textarea", "searchfield", "securetextfield", "edit",
        "combobox", "switch", "slider", "tab", "tabbutton", "tabitem", "disclosuretriangle", "incrementor",
        "spinner", "segment", "cell", "row", "listitem", "treeitem", "dataitem", "toolbarbutton"
    };

    private static readonly Dictionary<string, string[]> RoleSynonyms = new(StringComparer.Ordinal)
    {
        ["button"] = ["button", "popupbutton", "menubutton", "toolbarbutton", "tabbutton", "disclosuretriangle", "splitbutton"],
        ["link"] = ["link", "hyperlink"],
        ["hyperlink"] = ["hyperlink", "link"],
        ["field"] = ["textfield", "textarea", "searchfield", "combobox", "securetextfield", "edit"],
        ["input"] = ["textfield", "textarea", "searchfield", "combobox", "securetextfield", "edit"],
        ["textfield"] = ["textfield", "textarea", "searchfield", "combobox", "edit"],
        ["edit"] = ["edit", "textfield", "textarea", "searchfield", "combobox"],
        ["text"] = ["textfield", "textarea", "statictext", "edit", "text"],
        ["search"] = ["searchfield", "textfield", "edit"],
        ["checkbox"] = ["checkbox", "switch"],
        ["switch"] = ["switch", "checkbox"],
        ["toggle"] = ["switch", "checkbox"],
        ["radio"] = ["radiobutton"],
        ["tab"] = ["tab", "tabbutton", "tabitem", "radiobutton"],
        ["menu"] = ["menuitem", "menubutton", "menubaritem", "popupbutton", "splitbutton"],
        ["menuitem"] = ["menuitem"],
        ["row"] = ["row", "cell", "listitem", "treeitem", "dataitem"],
        ["slider"] = ["slider"]
    };

    public static string NormalizedRole(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
            return string.Empty;

        var sb = new StringBuilder(role.Length);
        foreach (char c in role)
        {
            if (char.IsLetter(c))
                sb.Append(char.ToLowerInvariant(c));
        }

        var low = sb.ToString();
        if (low.StartsWith("ax", StringComparison.Ordinal) && low.Length > 2)
            low = low[2..];
        else if (low.StartsWith("controltype", StringComparison.Ordinal) && low.Length > "controltype".Length)
            low = low["controltype".Length..];
        else if (low.StartsWith("uia", StringComparison.Ordinal) && low.Length > 3)
            low = low[3..];
        if (low.EndsWith("controltype", StringComparison.Ordinal) && low.Length > "controltype".Length)
            low = low[..^"controltype".Length];
        return low;
    }

    public static bool IsInteractive(string? role) =>
        InteractiveRoles.Contains(NormalizedRole(role));

    private static string NormalizedText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var parts = text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", parts).Trim(' ', '.', ':', '\u2026');
    }

    private static bool ContainsWholeWords(string needle, string haystack)
    {
        if (needle.Length == 0 || haystack.Length == 0)
            return false;

        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            int end = idx + needle.Length;
            bool rightOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk)
                return true;
            idx = end;
        }
        return false;
    }

    /// <summary>
    /// Scores how well <paramref name="candidate"/> answers <paramref name="label"/>:
    /// 100 exact, 70 prefix, 55 whole words, 40 substring, 35 candidate-inside-label (when &gt;= 3 chars).
    /// </summary>
    public static int TextScore(string? label, string? candidate)
    {
        var want = NormalizedText(label);
        var have = NormalizedText(candidate);
        if (want.Length == 0 || have.Length == 0)
            return 0;
        if (want == have)
            return 100;
        if (have.StartsWith(want, StringComparison.Ordinal))
            return 70;
        if (ContainsWholeWords(want, have))
            return 55;
        if (have.Contains(want, StringComparison.Ordinal))
            return 40;
        if (have.Length >= 3 && ContainsWholeWords(have, want))
            return 35;
        return 0;
    }

    private static bool RoleMatches(string wanted, AXNodeSnapshot node)
    {
        var want = NormalizedRole(wanted);
        if (want.Length == 0)
            return true;
        var have = NormalizedRole(node.Role);
        if (have == want || have.Contains(want, StringComparison.Ordinal))
            return true;
        return RoleSynonyms.TryGetValue(want, out var synonyms) && synonyms.Contains(have, StringComparer.Ordinal);
    }

    /// <summary>
    /// Best UIA/AX element for <paramref name="label"/>, optionally narrowed by <paramref name="role"/>
    /// and spatially disambiguated closest to whatever matches <paramref name="near"/>.
    /// </summary>
    public static TargetMatch? BestMatch(
        string? label,
        IReadOnlyList<AXNodeSnapshot> elements,
        string? role = null,
        string? near = null)
    {
        if (string.IsNullOrWhiteSpace(label) || elements is null || elements.Count == 0)
            return null;

        var wantedRole = (role ?? string.Empty).Trim();
        var nearText = (near ?? string.Empty).Trim();

        PointD? anchor = null;
        if (nearText.Length > 0)
        {
            int bestAnchorScore = 0;
            foreach (var el in elements)
            {
                int s = Math.Max(TextScore(nearText, el.Title), TextScore(nearText, el.Value));
                if (s > bestAnchorScore)
                {
                    bestAnchorScore = s;
                    anchor = el.Center;
                }
            }
            if (bestAnchorScore < MinimumScore)
                anchor = null;
        }

        var scored = new List<(AXNodeSnapshot Node, int Score)>();
        foreach (var el in elements)
        {
            if (el.W <= 0 || el.H <= 0)
                continue;

            int score = TextScore(label, el.Title);
            if (!string.IsNullOrEmpty(el.Value))
            {
                score = Math.Max(score, TextScore(label, el.Value) - 20);
            }
            if (score < MinimumScore - 5)
                continue;

            if (wantedRole.Length > 0)
                score += RoleMatches(wantedRole, el) ? 15 : -25;
            else if (IsInteractive(el.Role))
                score += 5;

            if (el.IsEnabled == false)
                score -= 30;

            if (anchor is { } anchorPt)
            {
                double d = anchorPt.DistanceTo(el.Center);
                score += Math.Max(0, 30 - (int)(d / 20.0));
            }

            if (score >= MinimumScore)
                scored.Add((el, score));
        }

        if (scored.Count == 0)
            return null;

        scored.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = a.Node.Y.CompareTo(b.Node.Y);
            if (cmp != 0) return cmp;
            return a.Node.X.CompareTo(b.Node.X);
        });

        var best = scored[0];
        int ties = 0;
        for (int i = 1; i < scored.Count; i++)
        {
            if (scored[i].Score == best.Score)
                ties++;
        }
        return new TargetMatch(best.Node, best.Score, ties);
    }

    /// <summary>
    /// Best OCR text target for <paramref name="label"/>, optionally spatially disambiguated closest to
    /// <paramref name="near"/> (searched across OCR targets and optional UIA/AX anchor nodes).
    /// </summary>
    public static OcrTargetMatch? BestOcrMatch(
        string? label,
        IReadOnlyList<OcrTextTarget> ocrTargets,
        string? near = null,
        IReadOnlyList<AXNodeSnapshot>? axAnchors = null)
    {
        if (string.IsNullOrWhiteSpace(label) || ocrTargets is null || ocrTargets.Count == 0)
            return null;

        var nearText = (near ?? string.Empty).Trim();
        PointD? anchor = null;
        if (nearText.Length > 0)
        {
            int bestAnchorScore = 0;
            foreach (var target in ocrTargets)
            {
                int s = TextScore(nearText, target.Text);
                if (s > bestAnchorScore)
                {
                    bestAnchorScore = s;
                    anchor = target.Center;
                }
            }
            if (axAnchors is not null)
            {
                foreach (var el in axAnchors)
                {
                    int s = Math.Max(TextScore(nearText, el.Title), TextScore(nearText, el.Value));
                    if (s > bestAnchorScore)
                    {
                        bestAnchorScore = s;
                        anchor = el.Center;
                    }
                }
            }
            if (bestAnchorScore < MinimumScore)
                anchor = null;
        }

        var scored = new List<(OcrTextTarget Target, int Score)>();
        foreach (var target in ocrTargets)
        {
            if (target.LogicalBounds.IsEmpty)
                continue;

            int score = TextScore(label, target.Text);
            if (score < MinimumScore)
                continue;

            if (anchor is { } anchorPt)
            {
                double d = anchorPt.DistanceTo(target.Center);
                score += Math.Max(0, 30 - (int)(d / 20.0));
            }

            scored.Add((target, score));
        }

        if (scored.Count == 0)
            return null;

        scored.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            if (Math.Abs(a.Target.Center.Y - b.Target.Center.Y) > 1.0)
                return a.Target.Center.Y.CompareTo(b.Target.Center.Y);
            return a.Target.Center.X.CompareTo(b.Target.Center.X);
        });

        var best = scored[0];
        int ties = 0;
        for (int i = 1; i < scored.Count; i++)
        {
            if (scored[i].Score == best.Score)
                ties++;
        }
        return new OcrTargetMatch(best.Target, best.Score, ties);
    }

    /// <summary>
    /// Moves a click landing just outside an interactive element (within <paramref name="tolerance"/> logical px)
    /// onto that element. Returns null if the point is already inside a control or not near any.
    /// </summary>
    public static SnapTargetResult? SnapTarget(
        PointD point,
        IReadOnlyList<AXNodeSnapshot> elements,
        double tolerance = 10.0)
    {
        if (elements is null || elements.Count == 0 || tolerance < 0)
            return null;

        AXNodeSnapshot? bestNode = null;
        double bestDist = double.PositiveInfinity;

        foreach (var el in elements)
        {
            if (el.W <= 0 || el.H <= 0 || !IsInteractive(el.Role))
                continue;

            var rect = el.Frame;
            if (rect.Contains(point))
                return null;

            double dx = Math.Max(Math.Max(rect.Left - point.X, 0.0), point.X - rect.Right);
            double dy = Math.Max(Math.Max(rect.Top - point.Y, 0.0), point.Y - rect.Bottom);
            double d = double.Hypot(dx, dy);
            if (d <= tolerance && d < bestDist)
            {
                bestNode = el;
                bestDist = d;
            }
        }

        if (bestNode is null)
            return null;

        var targetRect = bestNode.Frame;
        double insetX = Math.Min(3.0, targetRect.Width / 4.0);
        double insetY = Math.Min(3.0, targetRect.Height / 4.0);
        var inner = targetRect.InsetBy(insetX, insetY);
        var snapped = new PointD(
            Math.Clamp(point.X, inner.Left, inner.Right),
            Math.Clamp(point.Y, inner.Top, inner.Bottom));

        return new SnapTargetResult(bestNode, snapped, bestDist);
    }

    /// <summary>
    /// Refuses stale remembered centers when live hit-testing shows a different control now occupies the spot.
    /// </summary>
    public static bool CachedCenterStillMatches(
        string? snapshotRole,
        string? snapshotTitle,
        string? hitRole,
        string? hitTitle)
    {
        var wanted = (snapshotTitle ?? string.Empty).Trim().ToLowerInvariant();
        var found = (hitTitle ?? string.Empty).Trim().ToLowerInvariant();
        if (wanted.Length > 0)
        {
            if (found.Length == 0)
                return false;
            return wanted == found
                || wanted.Contains(found, StringComparison.Ordinal)
                || found.Contains(wanted, StringComparison.Ordinal);
        }
        return NormalizedRole(snapshotRole) == NormalizedRole(hitRole);
    }

    /// <summary>
    /// Resolves a pointer step that carries an element <c>id</c> without explicit coordinates:
    /// <c>click</c> becomes <c>ax_press</c>, while <c>double_click</c>/<c>right_click</c>/<c>hover</c> aim at
    /// the element's center projected into the model's coordinate space.
    /// </summary>
    public static ActionStep ResolveIdTargetedPointerAction(
        ActionStep action,
        AXNodeSnapshot? node,
        CapturedFrame? frame,
        ModelCoordinateSpace coordinateSpace = ModelCoordinateSpace.Pixels)
    {
        if (action is null
            || !IdTargetablePointerOps.Contains(action.Op)
            || (action.X.HasValue && action.Y.HasValue)
            || !action.Id.HasValue)
        {
            return action!;
        }

        if (action.Op == "click")
            return action.Retargeted("ax_press", null, null);

        if (node is null)
            return action;

        var center = node.Center;
        if (frame is null)
            return action.Retargeted(action.Op, center.X, center.Y);

        if (!frame.LogicalBounds.Contains(center))
            return action;

        var img = frame.ToImagePoint(center.X, center.Y);
        if (!double.IsFinite(img.X) || !double.IsFinite(img.Y))
            return action;

        var (mx, my) = OrchestratorHelpers.ScaleImageToModel(
            img.X,
            img.Y,
            frame.EncodedSize.Width,
            frame.EncodedSize.Height,
            coordinateSpace);

        return action.Retargeted(action.Op, mx, my);
    }

    public static string MissingPointerTargetDetail(ActionStep action) =>
        action.Id is { } id
            ? $"element #{id} is not in the current accessibility list (ids change every turn). Use a current id, a label, or x/y."
            : "missing x/y (or an element id)";

    public static string RenumberedIdDetail(int id) =>
        $"element #{id} can no longer be trusted: an earlier step in this batch took a fresh look, which renumbers ids. Use `press` with a label, or re-check the screen.";

    public static string TypedDetail(int charCount, string? focusName) =>
        string.IsNullOrEmpty(focusName)
            ? $"typed {charCount} chars"
            : $"typed {charCount} chars into {focusName}";

    /// <summary>
    /// Numbered Set-of-Mark badges for custom (non-Claude) models, restricted to interactive controls &gt;= 8x8.
    /// </summary>
    public static List<SoMBadge> BuildSoMBadges(AccessibilitySnapshot desktop, bool enabled = false)
    {
        if (!enabled || desktop is null || desktop.Nodes.Count == 0)
            return [];

        var badges = new List<SoMBadge>();
        foreach (var node in desktop.Nodes)
        {
            if (badges.Count >= MaxSoMBadges)
                break;
            if (node.W >= 8 && node.H >= 8 && IsInteractive(node.Role))
                badges.Add(new SoMBadge(node.Id, node.Frame));
        }
        return badges;
    }

    /// <summary>
    /// Formats OCR hits as click targets in the screenshot's model coordinate space, sorted in reading order.
    /// </summary>
    public static string? FormatOcrTargets(
        IReadOnlyList<OcrHit> hits,
        CapturedFrame frame,
        ModelCoordinateSpace coordinateSpace = ModelCoordinateSpace.Pixels,
        int maxLines = 40)
    {
        if (hits is null || hits.Count == 0 || frame is null)
            return null;

        var targets = new List<OcrTextTarget>(hits.Count);
        foreach (var hit in hits)
            targets.Add(new OcrTextTarget(hit.Text, hit.Frame, hit.Center, hit.Confidence));
        return FormatOcrTargets(targets, frame, coordinateSpace, maxLines);
    }

    public static string? FormatOcrTargets(
        IReadOnlyList<OcrTextTarget> targets,
        CapturedFrame frame,
        ModelCoordinateSpace coordinateSpace = ModelCoordinateSpace.Pixels,
        int maxLines = 40)
    {
        if (targets is null || targets.Count == 0 || frame is null || maxLines <= 0)
            return null;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<(double Y, double X, string Line)>();

        foreach (var target in targets)
        {
            var flat = string.Join(
                " ",
                (target.Text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
            if (flat.Length < 2 || !frame.LogicalBounds.Contains(target.Center))
                continue;

            var img = frame.ToImagePoint(target.Center.X, target.Center.Y);
            if (!double.IsFinite(img.X) || !double.IsFinite(img.Y))
                continue;

            var (mx, my) = OrchestratorHelpers.ScaleImageToModel(
                img.X,
                img.Y,
                frame.EncodedSize.Width,
                frame.EncodedSize.Height,
                coordinateSpace);
            var coords = OrchestratorHelpers.FormatModelPoint(new PointD(mx, my), coordinateSpace);
            var clipped = flat.Length <= 50 ? flat : flat[..50];
            var line = $"\"{clipped}\" @{coords}";
            if (!seen.Add(line))
                continue;

            entries.Add((target.Center.Y, target.Center.X, line));
        }

        if (entries.Count == 0)
            return null;

        entries.Sort(static (a, b) =>
        {
            if (Math.Abs(a.Y - b.Y) > 4.0)
                return a.Y.CompareTo(b.Y);
            return a.X.CompareTo(b.X);
        });

        int take = Math.Min(maxLines, entries.Count);
        var lines = new string[take];
        for (int i = 0; i < take; i++)
            lines[i] = entries[i].Line;

        return "ON-SCREEN TEXT (read from the screenshot; same coordinates; use these as click targets):\n"
            + string.Join("\n", lines);
    }

    /// <summary>
    /// Short human-readable element label for result lines, for example <c>Button "Send"</c>.
    /// </summary>
    public static string Describe(string? role, string? title, bool redactSecrets = true, int maxTitleLength = 40)
    {
        var cleanRole = (role ?? string.Empty).Trim();
        if (cleanRole.StartsWith("AX", StringComparison.Ordinal) && cleanRole.Length > 2)
            cleanRole = cleanRole[2..];
        else if (cleanRole.StartsWith("ControlType.", StringComparison.OrdinalIgnoreCase) && cleanRole.Length > "ControlType.".Length)
            cleanRole = cleanRole["ControlType.".Length..];

        var safeTitle = redactSecrets ? PrivacyRedactor.RedactText(title) : (title ?? string.Empty);
        var flat = string.Join(" ", safeTitle.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        var shown = flat.Length > maxTitleLength ? flat[..maxTitleLength] + "..." : flat;

        if (cleanRole.Length == 0 && shown.Length == 0) return string.Empty;
        if (shown.Length == 0) return cleanRole;
        if (cleanRole.Length == 0) return $"\"{shown}\"";
        return $"{cleanRole} \"{shown}\"";
    }
}
