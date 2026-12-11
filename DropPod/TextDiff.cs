namespace SteamCmdHelper.DropPod;

/// <summary>A plain line-by-line comparison of two texts, for showing how two copies of a settings file differ.</summary>
public static class TextDiff
{
    /// <summary>
    /// The lines of <paramref name="a"/> and <paramref name="b"/> as "  same", "- only in a" and "+ only in b", in order
    /// (longest common subsequence). Very long files are compared as sets of lines instead, which keeps it quick.
    /// </summary>
    public static List<string> Lines(string a, string b)
    {
        var x = Split(a);
        var y = Split(b);
        if ((long)x.Length * y.Length > 4_000_000)
        {
            var (sx, sy) = (x.ToHashSet(StringComparer.Ordinal), y.ToHashSet(StringComparer.Ordinal));
            return x.Where(l => !sy.Contains(l)).Select(l => "- " + l).Concat(y.Where(l => !sx.Contains(l)).Select(l => "+ " + l)).ToList();
        }
        var lcs = new int[x.Length + 1, y.Length + 1];
        for (var i = x.Length - 1; i >= 0; i--)
            for (var j = y.Length - 1; j >= 0; j--)
                lcs[i, j] = x[i] == y[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var result = new List<string>();
        int p = 0, q = 0;
        while (p < x.Length && q < y.Length)
        {
            if (x[p] == y[q]) { result.Add("  " + x[p]); p++; q++; }
            else if (lcs[p + 1, q] >= lcs[p, q + 1]) result.Add("- " + x[p++]);
            else result.Add("+ " + y[q++]);
        }
        while (p < x.Length) result.Add("- " + x[p++]);
        while (q < y.Length) result.Add("+ " + y[q++]);
        return result;
    }

    /// <summary>True when the texts have the same lines (ignoring line ends and trailing spaces).</summary>
    public static bool Same(string a, string b) => Split(a).SequenceEqual(Split(b));

    static string[] Split(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n').Split('\n').Select(l => l.TrimEnd()).ToArray();
}
