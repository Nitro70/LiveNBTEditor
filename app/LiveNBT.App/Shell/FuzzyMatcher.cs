namespace LiveNBT.App.Shell;

/// <summary>A successful fuzzy match: higher <see cref="Score"/> is better; <see cref="Indices"/> are
/// the matched character positions in the text, ascending, for highlighting.</summary>
public sealed record FuzzyResult(int Score, IReadOnlyList<int> Indices);

/// <summary>
/// Subsequence fuzzy matching in the style of VS Code's quick open and Raycast: the query's
/// characters must appear in order, and the score rewards matches at word starts, at the very
/// start of the text, and in consecutive runs, so "ws" finds "World settings" before "Show
/// watches". Case-insensitive. A query with spaces is split into terms that must all match.
/// </summary>
public static class FuzzyMatcher
{
    private const int MatchPoint = 16;
    private const int StartBonus = 24;
    private const int WordStartBonus = 20;
    private const int CamelBonus = 14;
    private const int ConsecutiveBonus = 18;
    private const int GapPenalty = 2;
    private const int NegInf = int.MinValue / 4;

    /// <summary>Matches every whitespace-separated term of <paramref name="query"/> against
    /// <paramref name="text"/>. Empty query matches with score 0. Null when any term misses.</summary>
    public static FuzzyResult? Match(string query, string text)
    {
        string[] terms = Terms(query);
        if (terms.Length == 0) return new FuzzyResult(0, []);
        int total = 0;
        var indices = new SortedSet<int>();
        foreach (string term in terms)
        {
            FuzzyResult? r = MatchTerm(term, text);
            if (r is null) return null;
            total += r.Score;
            foreach (int i in r.Indices) indices.Add(i);
        }
        return new FuzzyResult(total, indices.ToList());
    }

    public static string[] Terms(string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Best alignment of one term (no spaces) as a subsequence of the text.</summary>
    public static FuzzyResult? MatchTerm(string term, string text)
    {
        int m = term.Length, n = text.Length;
        if (m == 0) return new FuzzyResult(0, []);
        if (m > n) return null;

        // quick reject: is it a subsequence at all?
        int qi = 0;
        for (int j = 0; j < n && qi < m; j++)
            if (Eq(term[qi], text[j])) qi++;
        if (qi < m) return null;

        // d[i,j]: best score with term[i] matched exactly at text[j]
        // run[i,j]: whether that best came from term[i-1] at text[j-1] (a consecutive run)
        var d = new int[m, n];
        var from = new int[m, n];   // text index of term[i-1] in the best path, -1 for i == 0
        for (int i = 0; i < m; i++)
        {
            int bestPrev = NegInf, bestPrevAt = -1;   // running max over d[i-1, k] for k < j
            for (int j = 0; j < n; j++)
            {
                d[i, j] = NegInf;
                from[i, j] = -1;
                if (i > 0 && j > 0 && d[i - 1, j - 1] > NegInf)
                {
                    // candidate predecessors end at j-1 at the latest; fold k = j-1 in now
                    int gapScore = d[i - 1, j - 1];
                    if (gapScore > bestPrev) { bestPrev = gapScore; bestPrevAt = j - 1; }
                }
                if (!Eq(term[i], text[j])) continue;
                int bonus = Bonus(text, j);
                if (i == 0)
                {
                    d[i, j] = MatchPoint + bonus - Math.Min(j, 12) * GapPenalty / 2;
                    continue;
                }
                int best = NegInf, bestAt = -1;
                if (j > 0 && d[i - 1, j - 1] > NegInf)
                {
                    best = d[i - 1, j - 1] + MatchPoint + ConsecutiveBonus + bonus;
                    bestAt = j - 1;
                }
                if (bestPrev > NegInf)
                {
                    int gap = j - bestPrevAt - 1;
                    int s = bestPrev + MatchPoint + bonus - Math.Min(gap, 10) * GapPenalty;
                    if (s > best) { best = s; bestAt = bestPrevAt; }
                }
                d[i, j] = best;
                from[i, j] = bestAt;
            }
        }

        int end = -1, score = NegInf;
        for (int j = m - 1; j < n; j++)
            if (d[m - 1, j] > score) { score = d[m - 1, j]; end = j; }
        if (end < 0 || score <= NegInf) return null;

        var idx = new int[m];
        for (int i = m - 1, j = end; i >= 0; i--)
        {
            idx[i] = j;
            j = from[i, j];
        }
        // shorter texts win ties: "Help" beats "Open help in a separate window" for "help"
        score -= (n - m) / 4;
        return new FuzzyResult(score, idx);
    }

    private static bool Eq(char a, char b) => char.ToLowerInvariant(a) == char.ToLowerInvariant(b);

    private static int Bonus(string text, int j)
    {
        if (j == 0) return StartBonus;
        char prev = text[j - 1], c = text[j];
        if (prev is ' ' or '-' or '_' or ':' or '.' or '/' or '(' or '[') return WordStartBonus;
        if (char.IsLower(prev) && char.IsUpper(c)) return CamelBonus;
        if (!char.IsLetterOrDigit(prev) && char.IsLetterOrDigit(c)) return WordStartBonus / 2;
        return 0;
    }

    /// <summary>
    /// Ranks items by title first, then keywords. Every query term must hit the title or one of the
    /// keywords; title hits score double and are the only ones highlighted. Ties keep input order.
    /// An empty query returns every item in input order.
    /// </summary>
    public static List<Ranked<T>> Rank<T>(string query, IEnumerable<T> items, Func<T, string> title,
                                          Func<T, IEnumerable<string>?> keywords)
    {
        string[] terms = Terms(query);
        var ranked = new List<Ranked<T>>();
        int order = 0;
        foreach (T item in items)
        {
            int position = order++;
            string t = title(item);
            if (terms.Length == 0) { ranked.Add(new Ranked<T>(item, 0, [], position)); continue; }
            int total = 0;
            var hl = new SortedSet<int>();
            bool all = true;
            foreach (string term in terms)
            {
                FuzzyResult? onTitle = MatchTerm(term, t);
                int kwBest = NegInf;
                foreach (string kw in keywords(item) ?? [])
                    if (MatchTerm(term, kw) is { } k && k.Score > kwBest) kwBest = k.Score;
                int titleScore = onTitle is null ? NegInf : onTitle.Score * 2;
                if (titleScore == NegInf && kwBest == NegInf) { all = false; break; }
                if (titleScore >= kwBest)
                {
                    total += titleScore;
                    foreach (int i in onTitle!.Indices) hl.Add(i);
                }
                else total += kwBest;
            }
            if (all) ranked.Add(new Ranked<T>(item, total, hl.ToList(), position));
        }
        if (terms.Length > 0)
            ranked.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : a.Position.CompareTo(b.Position));
        return ranked;
    }
}

/// <summary>One ranked item: its score, the title character positions to highlight, and its input position.</summary>
public sealed record Ranked<T>(T Item, int Score, IReadOnlyList<int> Highlight, int Position);
