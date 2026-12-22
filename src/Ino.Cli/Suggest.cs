namespace Ino.Cli;

/// <summary>F25: "did you mean" for a mistyped operation name (the engine has the same rule for its remote MCP and `ino console run`).</summary>
public static class Names
{
    /// <summary>
    /// F25 (field test 2026-12-22): the operations a mistyped name most likely meant: same area and the word after the dot in the title or body
    /// (campaigns.approve → campaigns.decide, whose body says "approve"), or a name a few letters away. At most three.
    /// </summary>
    public static IReadOnlyList<string> Suggest(string? wanted, IEnumerable<(string Name, string Text)> all)
    {
        if (string.IsNullOrWhiteSpace(wanted) || wanted.Length > 80) return [];
        var w = wanted.Trim().ToLowerInvariant();
        var dot = w.IndexOf('.');
        var (area, verb) = dot > 0 ? (w[..dot], w[(dot + 1)..]) : ("", w);
        static int Distance(string a, string b)
        {
            var d = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) d[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                var prev = d[0]; d[0] = i;
                for (var j = 1; j <= b.Length; j++) { var t = d[j]; d[j] = Math.Min(Math.Min(d[j] + 1, d[j - 1] + 1), prev + (a[i - 1] == b[j - 1] ? 0 : 1)); prev = t; }
            }
            return d[b.Length];
        }
        return all.Select(o =>
            {
                var n = o.Name.ToLowerInvariant();
                var nDot = n.IndexOf('.');
                var sameArea = area.Length > 0 && nDot > 0 && (n[..nDot] == area || Distance(n[..nDot], area) <= 1);
                var said = verb.Length < 3 ? 0 : Math.Min(3, System.Text.RegularExpressions.Regex.Matches(o.Text, $@"\b{System.Text.RegularExpressions.Regex.Escape(verb)}", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count);
                var dist = Distance(n, w);
                var score = (sameArea && said > 0 ? 8 + 2 * said : 0) + (dist <= Math.Max(2, w.Length / 5) ? 8 - Math.Min(dist, 7) : 0) + (sameArea && nDot > 0 && n[(nDot + 1)..].StartsWith(verb.Length >= 3 ? verb[..3] : "\0", StringComparison.Ordinal) ? 3 : 0);
                return (o.Name, Score: score, Dist: dist);
            })
            .Where(x => x.Score > 0 && !x.Name.Equals(wanted, StringComparison.Ordinal))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Dist).ThenBy(x => x.Name, StringComparer.Ordinal)
            .Take(3).Select(x => x.Name).ToList();
    }

    public static string DidYouMean(string? wanted, IEnumerable<(string Name, string Text)> all) =>
        Suggest(wanted, all) is { Count: > 0 } s ? $" Did you mean {string.Join(" or ", s)}?" : "";
}
