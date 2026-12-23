// Windows command-line argument quoting rules for spawning external processes.
using System.Text;

namespace LocalAgenticHydra.Core;

public static class ProcessArgs
{
    public static string Quote(string val)
    {
        if (val == null) return "\"\"";
        if (val.Length > 0 && !NeedsQuotes(val)) return val;

        var sb = new StringBuilder(val.Length + 4);
        sb.Append('"');
        var bs = 0;
        foreach (var ch in val)
        {
            if (ch == '\\') { bs++; continue; }
            if (ch == '"')
            {
                sb.Append('\\', bs * 2 + 1).Append('"');
                bs = 0;
                continue;
            }
            if (bs > 0) { sb.Append('\\', bs); bs = 0; }
            sb.Append(ch);
        }
        if (bs > 0) sb.Append('\\', bs * 2);
        sb.Append('"');
        return sb.ToString();
    }

    public static string Join(IEnumerable<string> args) =>
        string.Join(" ", args.Select(Quote));

    private static bool NeedsQuotes(string val)
    {
        foreach (var ch in val)
            if (char.IsWhiteSpace(ch) || ch == '"') return true;
        return false;
    }
}
