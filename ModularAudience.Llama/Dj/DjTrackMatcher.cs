using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace ModularAudience.Llama.Dj;

/// <summary>
/// Tolerant, dependency-free track reference resolver. Models return short ids, queue indices,
/// display names with bracket tags, paths with spaces or invented handles like <c>t1</c>.
/// This maps all of them back to one queue entry so tool calls stop failing with "not found".
/// </summary>
public static class DjTrackMatcher
{
    public sealed record Candidate(string Id = "", string Name = "", string Path = "");

    private static readonly Regex RefRegex = new(
        @"^(?:(?:t|trk|track|idx|index|no|nr|num|#|@)\s*[:=-]?\s*)?(?<n>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BracketTags = new(@"[\[\(\{][^\]\)\}]*[\]\)\}]", RegexOptions.Compiled);

    /// <summary>Stable short handle shown by list_playlist_tracks (1-based).</summary>
    public static string Ref(int index) => "t" + (index + 1).ToString(CultureInfo.InvariantCulture);

    public static int? FindIndex(IReadOnlyList<Candidate> candidates, string? needle)
    {
        if (candidates == null || candidates.Count == 0) return null;
        string raw = Normalize(needle);
        if (raw.StartsWith("p ", StringComparison.OrdinalIgnoreCase)) raw = Normalize(raw[2..]);
        else if (raw.StartsWith("play ", StringComparison.OrdinalIgnoreCase)) raw = Normalize(raw[5..]);
        if (raw.Length == 0) return null;

        // 1. Exact references first: full id/path/name, short handle, short id, guid prefix.
        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            if (EqualsNormalized(c.Id, raw) || EqualsNormalized(c.Path, raw) ||
                EqualsNormalized(c.Name, raw) || EqualsNormalized(NormalizeName(c.Name), NormalizeName(raw))) return i;
            if (EqualsNormalized(Ref(i), raw)) return i;
            if (ShortId(c.Id) is string shortId && EqualsNormalized(shortId, raw)) return i;
            if (GuidPrefix(c.Id) is string guid && EqualsNormalized(guid, raw)) return i;
        }

        // 2. Queue index / explicit short ref. Bare "1" and "index 1" are 0-based;
        //    t1, track 1, #3 and @2 are 1-based short handles.
        Match refMatch = RefRegex.Match(raw);
        if (refMatch.Success && int.TryParse(refMatch.Groups["n"].Value, out int number))
        {
            string prefix = raw[..^refMatch.Groups["n"].Value.Length].Trim().ToLowerInvariant();
            bool zeroBased = prefix.Length == 0 || prefix is "idx" or "index" or "no" or "nr" or "num";
            if (zeroBased)
            {
                if (number >= 0 && number < candidates.Count) return number;
            }
            else if (number >= 1 && number <= candidates.Count) return number - 1;
            else if (number == 0) return 0;
        }

        // 3. Fuzzy name/path matching. Highest score wins; a full path beats a short name.
        string needleName = NormalizeName(raw);
        string[] needleWords = Words(needleName);
        int bestIndex = -1;
        int bestScore = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            int score = Math.Max(
                Score(c.Id, raw, needleWords),
                Math.Max(Score(c.Path, raw, needleWords), Score(c.Name, raw, needleWords)));
            score = Math.Max(score, FuzzyScore(c.Name, needleName, needleWords));
            score = Math.Max(score, FuzzyScore(c.Path.GetFileNameLike(), needleName, needleWords));
            if (score > bestScore) { bestScore = score; bestIndex = i; }
        }
        return bestIndex >= 0 && bestScore >= 30 ? bestIndex : null;
    }

    private static int Score(string? value, string needle, string[] needleWords)
    {
        string v = Normalize(value);
        if (v.Length == 0) return 0;

        if (v.Equals(needle, StringComparison.OrdinalIgnoreCase)) return 200;
        if (v.Contains(needle, StringComparison.OrdinalIgnoreCase) && needle.Length >= 4) return 140 + v.Length;
        if (needle.Contains(v, StringComparison.OrdinalIgnoreCase) && v.Length >= 4) return 120 + v.Length;

        string[] words = Words(v);
        int overlap = needleWords.Count(w => w.Length >= 2 && words.Any(x => x.Equals(w, StringComparison.OrdinalIgnoreCase)));
        if (overlap > 0) return 40 + overlap * 10 + Math.Min(20, v.Length / 8);

        // Preserve bracket tags here: "PM).mp3" should find a path containing "[128 BPM].mp3".
        string[] rawWords = Regex.Matches(v, @"[a-z0-9]{2,}", RegexOptions.IgnoreCase)
            .Select(m => m.Value.ToLowerInvariant()).ToArray();
        if (needleWords.Length == 1 && needleWords[0].Length >= 2 &&
            rawWords.Any(w => w.EndsWith(needleWords[0], StringComparison.OrdinalIgnoreCase))) return 80;
        return 0;
    }

    private static int FuzzyScore(string? value, string needleName, string[] needleWords)
    {
        string v = NormalizeName(value);
        if (v.Length == 0 || needleName.Length == 0) return 0;
        if (v.Equals(needleName, StringComparison.OrdinalIgnoreCase)) return 200;
        if (v.Contains(needleName, StringComparison.OrdinalIgnoreCase) && needleName.Length >= 3) return 150 + v.Length;
        if (needleName.Contains(v, StringComparison.OrdinalIgnoreCase) && v.Length >= 3) return 130 + v.Length;

        string[] words = Words(v);
        if (words.Length == 0) return 0;

        int matched = 0;
        int wi = 0;
        foreach (string word in words)
        {
            if (wi < needleWords.Length && word.Equals(needleWords[wi], StringComparison.OrdinalIgnoreCase)) wi++;
        }
        if (wi == needleWords.Length) matched = 100 + needleWords.Length * 5;

        int overlap = needleWords.Count(w => w.Length >= 2 && words.Any(x => x.StartsWith(w, StringComparison.OrdinalIgnoreCase) ||
                                                                            w.StartsWith(x, StringComparison.OrdinalIgnoreCase)));
        matched = Math.Max(matched, overlap > 0 ? 50 + overlap * 10 : 0);

        // Short trailing fragments like "PM).mp3" -> "pm" must still find "...BPM].mp3".
        if (needleWords.Length == 1 && needleWords[0].Length >= 2)
        {
            string shortNeedle = needleWords[0];
            int suffix = words.Any(w => w.EndsWith(shortNeedle, StringComparison.OrdinalIgnoreCase)) ? 80 : 0;
            matched = Math.Max(matched, suffix);
        }

        if (needleWords.Length == 1 && words.Length == 1)
        {
            int distance = Levenshtein(needleWords[0], words[0]);
            if (distance <= 2 && Math.Min(needleWords[0].Length, words[0].Length) >= 4)
                matched = Math.Max(matched, 90 - distance * 10);
        }
        return matched;
    }

    /// <summary>Strips bracket tags, punctuation, umlauts and file extension for fuzzy matching.</summary>
    public static string NormalizeName(string? value)
    {
        string s = Normalize(value);
        if (s.Length == 0) return "";
        s = BracketTags.Replace(s, " ");
        s = Regex.Replace(s, @"\.[a-z0-9]{1,5}$", "", RegexOptions.IgnoreCase);
        s = s.Replace("ä", "ae", StringComparison.OrdinalIgnoreCase)
             .Replace("ö", "oe", StringComparison.OrdinalIgnoreCase)
             .Replace("ü", "ue", StringComparison.OrdinalIgnoreCase)
             .Replace("ß", "ss", StringComparison.OrdinalIgnoreCase);
        s = Regex.Replace(s, @"[^\p{L}\p{N}]+", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.ToLowerInvariant();
    }

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string s = value.Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\''))) s = s[1..^1];
        s = s.Trim().TrimStart('-', '*', '>', '`').Trim();
        if (s.Length >= 2 && (s[0] == '(' && s[^1] == ')' || s[0] == '[' && s[^1] == ']' || s[0] == '{' && s[^1] == '}'))
            s = s[1..^1].Trim();
        s = s.Replace('\\', '/');
        s = Regex.Replace(s, @"\s+", " ");
        return s.Trim(' ', '/');
    }

    private static bool EqualsNormalized(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && Normalize(a).Equals(Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string? ShortId(string? id)
    {
        string s = Normalize(id);
        if (s.Length == 0) return null;
        return s.Length <= 8 ? s : s[^8..];
    }

    private static string? GuidPrefix(string? id)
    {
        string s = Normalize(id);
        if (s.StartsWith("ram:/", StringComparison.OrdinalIgnoreCase)) s = s[5..];
        return Guid.TryParse(s, out Guid guid) ? guid.ToString("N")[..8] : null;
    }

    private static string[] Words(string value) => Regex.Matches(NormalizeName(value), @"[a-z0-9]{2,}", RegexOptions.IgnoreCase)
        .Select(m => m.Value.ToLowerInvariant()).ToArray();

    private static int Levenshtein(string a, string b)
    {
        int n = a.Length, m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;
        int[] previous = Enumerable.Range(0, m + 1).ToArray();
        int[] current = new int[m + 1];
        for (int i = 1; i <= n; i++)
        {
            current[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[m];
    }
}

internal static class PathExtensions
{
    internal static string? GetFileNameLike(this string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string s = path.Replace('\\', '/');
        int slash = s.LastIndexOf('/');
        return slash >= 0 ? s[(slash + 1)..] : s;
    }
}
