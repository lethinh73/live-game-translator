namespace PersonaLiveTranslator.Services;

/// <summary>
/// Compares translated text to recent history to catch near-duplicates that
/// slip past the client-side image diff (screen-share re-encoding noise and
/// Gemini's non-zero temperature mean the same dialogue box can occasionally
/// get re-sent and come back worded slightly differently each time).
/// </summary>
public static class TextSimilarity
{
    /// <summary>
    /// Jaccard overlap (0-1) between the two strings' normalized word sets.
    /// </summary>
    public static double WordOverlapRatio(string a, string b)
    {
        var wordsA = NormalizeToWordSet(a);
        var wordsB = NormalizeToWordSet(b);
        if (wordsA.Count == 0 || wordsB.Count == 0)
        {
            return 0;
        }

        var intersection = wordsA.Intersect(wordsB).Count();
        var union = wordsA.Union(wordsB).Count();
        return union == 0 ? 0 : (double)intersection / union;
    }

    private static HashSet<string> NormalizeToWordSet(string text)
    {
        var normalized = new string(text
            .ToLowerInvariant()
            .Where(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c))
            .ToArray());
        return normalized
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet();
    }
}
