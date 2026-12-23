// Compact unified diff generator for edit_file tool card previews.
using System.Text;

namespace LocalAgenticHydra.Tools;

public static class DiffBuilder
{
    public const int MaxDiffLines = 120;

    public static string BuildUnifiedDiff(string oldText, string newText, int contextLines = 2)
    {
        var a = SplitLines(oldText ?? "");
        var b = SplitLines(newText ?? "");
        if (a.SequenceEqual(b)) return "";

        // Trim common prefix and suffix to keep the LCS table small and fast.
        var prefix = 0;
        var minLen = Math.Min(a.Length, b.Length);
        while (prefix < minLen && string.Equals(a[prefix], b[prefix], StringComparison.Ordinal)) prefix++;

        var suffix = 0;
        while (suffix < minLen - prefix &&
               string.Equals(a[a.Length - 1 - suffix], b[b.Length - 1 - suffix], StringComparison.Ordinal))
            suffix++;

        var aStart = Math.Max(0, prefix - contextLines);
        var bStart = Math.Max(0, prefix - contextLines);
        var aMidEnd = a.Length - suffix;
        var bMidEnd = b.Length - suffix;
        var aEnd = Math.Min(a.Length, aMidEnd + contextLines);
        var bEnd = Math.Min(b.Length, bMidEnd + contextLines);

        var midA = a[prefix..aMidEnd];
        var midB = b[prefix..bMidEnd];

        var sb = new StringBuilder();
        var emitted = 0;
        void Emit(string line)
        {
            if (emitted < MaxDiffLines) sb.AppendLine(line);
            emitted++;
        }

        Emit($"@@ -{aStart + 1},{aEnd - aStart} +{bStart + 1},{bEnd - bStart} @@");
        for (var i = aStart; i < prefix; i++) Emit($" {i + 1,4}  {a[i]}");

        if (midA.Length * (long)midB.Length <= 40000)
        {
            var ops = ComputeLcsDiff(midA, midB);
            int ai = prefix, bi = prefix;
            foreach (var (kind, line) in ops)
            {
                if (kind == ' ') { Emit($" {ai + 1,4}  {line}"); ai++; bi++; }
                else if (kind == '-') { Emit($"-{ai + 1,4}  {line}"); ai++; }
                else { Emit($"+{bi + 1,4}  {line}"); bi++; }
            }
        }
        else
        {
            for (var i = 0; i < midA.Length; i++) Emit($"-{prefix + i + 1,4}  {midA[i]}");
            for (var i = 0; i < midB.Length; i++) Emit($"+{prefix + i + 1,4}  {midB[i]}");
        }

        for (var i = 0; i < aEnd - aMidEnd; i++) Emit($" {aMidEnd + i + 1,4}  {a[aMidEnd + i]}");
        if (emitted > MaxDiffLines) sb.AppendLine($"... (+{emitted - MaxDiffLines} more diff lines)");
        return sb.ToString().TrimEnd();
    }

    private static List<(char Kind, string Line)> ComputeLcsDiff(string[] a, string[] b)
    {
        var n = a.Length;
        var m = b.Length;
        var dp = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
                dp[i, j] = string.Equals(a[i], b[j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        }

        var ops = new List<(char, string)>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (string.Equals(a[x], b[y], StringComparison.Ordinal)) { ops.Add((' ', a[x])); x++; y++; }
            else if (dp[x + 1, y] >= dp[x, y + 1]) { ops.Add(('-', a[x])); x++; }
            else { ops.Add(('+', b[y])); y++; }
        }
        while (x < n) ops.Add(('-', a[x++]));
        while (y < m) ops.Add(('+', b[y++]));
        return ops;
    }

    private static string[] SplitLines(string s) =>
        s.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
}
