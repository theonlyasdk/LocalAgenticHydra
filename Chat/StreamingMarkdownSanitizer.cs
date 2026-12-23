// Closes incomplete Markdown delimiters during streaming so raw syntax never flashes on screen.
using System.Text;
using System.Text.RegularExpressions;

namespace LocalAgenticHydra.Chat;

public static class StreamingMarkdownSanitizer
{
    private static readonly Regex TrailingPartialLinkRx = new(
        @"\[([^\]\r\n]+)\]\([^\)\r\n]*$",
        RegexOptions.Compiled);

    private static readonly Regex TrailingBracketOnlyRx = new(
        @"\[([^\]\r\n]+)$",
        RegexOptions.Compiled);

    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var sb = new StringBuilder(text.Length + 16);
        var inFence = false;
        var pos = 0;
        var len = text.Length;

        while (pos < len)
        {
            var nl = text.IndexOf('\n', pos);
            var lineEnd = nl < 0 ? len : nl;
            var rawEnd = nl > pos && text[nl - 1] == '\r' ? nl - 1 : lineEnd;
            var line = text[pos..rawEnd];
            var trim = line.TrimStart();

            if (!inFence && nl < 0 && trim.Length is 1 or 2 && trim.All(c => c == '`'))
                break; // Hide partial fence opener "`" / "``" until line completes.

            if (trim.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                sb.Append(line);
                if (nl >= 0) sb.Append('\n');
                pos = nl < 0 ? len : nl + 1;
                continue;
            }

            if (inFence)
            {
                sb.Append(line);
                if (nl >= 0) sb.Append('\n');
            }
            else
            {
                sb.Append(nl < 0 ? CloseInlineTail(line) : line);
                if (nl >= 0) sb.Append('\n');
            }

            pos = nl < 0 ? len : nl + 1;
        }

        return sb.ToString();
    }

    public static string CloseInlineTail(string line)
    {
        if (string.IsNullOrEmpty(line)) return "";

        // Strip trailing incomplete markdown link "[label](https://..." down to readable "label".
        var s = TrailingPartialLinkRx.Replace(line, "$1");
        if (TrailingBracketOnlyRx.IsMatch(s) && !s.EndsWith("]"))
        {
            var trimmed = s.TrimStart();
            if (!trimmed.StartsWith("- [", StringComparison.Ordinal) &&
                !trimmed.StartsWith("* [", StringComparison.Ordinal) &&
                !trimmed.StartsWith("+ [", StringComparison.Ordinal))
            {
                var openIdx = s.LastIndexOf('[');
                var isIndexExpr = openIdx > 0 && (char.IsLetterOrDigit(s[openIdx - 1]) || s[openIdx - 1] is ')' or ']');
                if (!isIndexExpr && openIdx >= 0 && openIdx > s.Length - 40 && !s[(openIdx + 1)..].Contains(']'))
                    s = s[..openIdx] + s[(openIdx + 1)..];
            }
        }

        var inCode = false;
        var boldStar = false;
        var boldUnder = false;
        var strike = false;
        var italStar = false;
        var italUnder = false;

        // Ignore markdown list bullet prefix like "* item" or "- item".
        var start = 0;
        while (start < s.Length && s[start] is ' ' or '\t') start++;
        if (start + 1 < s.Length && s[start] is '*' or '-' or '+' && s[start + 1] == ' ')
            start += 2;

        for (var i = start; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\\' && i + 1 < s.Length) { i++; continue; }

            if (ch == '`')
            {
                inCode = !inCode;
                continue;
            }
            if (inCode) continue;

            if (ch == '*' && i + 1 < s.Length && s[i + 1] == '*')
            {
                boldStar = !boldStar;
                i++;
                continue;
            }
            if (ch == '_' && i + 1 < s.Length && s[i + 1] == '_')
            {
                boldUnder = !boldUnder;
                i++;
                continue;
            }
            if (ch == '~' && i + 1 < s.Length && s[i + 1] == '~')
            {
                strike = !strike;
                i++;
                continue;
            }
            if (ch == '*')
            {
                italStar = !italStar;
                continue;
            }
            if (ch == '_')
            {
                var prevWord = i > start && char.IsLetterOrDigit(s[i - 1]);
                var nextWord = i + 1 < s.Length && char.IsLetterOrDigit(s[i + 1]);
                if (!prevWord || !nextWord) italUnder = !italUnder;
            }
        }

        // Trim dangling opener tokens with no text after them yet (e.g. "Hello **" -> "Hello ").
        if (inCode && s.EndsWith('`')) s = s[..^1];
        else if (inCode) s += "`";

        if (boldStar && s.EndsWith("**", StringComparison.Ordinal)) s = s[..^2];
        if (boldUnder && s.EndsWith("__", StringComparison.Ordinal)) s = s[..^2];
        if (strike && s.EndsWith("~~", StringComparison.Ordinal)) s = s[..^2];
        if (italStar && s.EndsWith('*') && !s.EndsWith("**", StringComparison.Ordinal)) s = s[..^1];
        if (italUnder && s.EndsWith('_') && !s.EndsWith("__", StringComparison.Ordinal)) s = s[..^1];

        // Re-check trailing closures cleanly.
        var suffix = new StringBuilder();
        if (italStar && !s.EndsWith('*') && CountUnescaped(s, "**") % 2 == 0) { }
        if (boldStar && HasUnclosedToken(s, "**")) suffix.Append("**");
        if (boldUnder && HasUnclosedToken(s, "__")) suffix.Append("__");
        if (strike && HasUnclosedToken(s, "~~")) suffix.Append("~~");
        if (italStar && HasUnclosedSingle(s, '*')) suffix.Append('*');
        if (italUnder && HasUnclosedSingle(s, '_')) suffix.Append('_');

        return suffix.Length > 0 ? s + suffix : s;
    }

    private static int CountUnescaped(string s, string tok)
    {
        var count = 0;
        var idx = 0;
        while ((idx = s.IndexOf(tok, idx, StringComparison.Ordinal)) >= 0)
        {
            if (idx == 0 || s[idx - 1] != '\\') count++;
            idx += tok.Length;
        }
        return count;
    }

    private static bool HasUnclosedToken(string s, string tok)
    {
        var inCode = false;
        var open = false;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length) { i++; continue; }
            if (s[i] == '`') { inCode = !inCode; continue; }
            if (inCode) continue;
            if (i + 1 < s.Length && s[i] == tok[0] && s[i + 1] == tok[1])
            {
                open = !open;
                i++;
            }
        }
        return open;
    }

    private static bool HasUnclosedSingle(string s, char ch)
    {
        var inCode = false;
        var open = false;
        var start = SkipListBulletPrefix(s);
        for (var i = start; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length) { i++; continue; }
            if (s[i] == '`') { inCode = !inCode; continue; }
            if (inCode) continue;
            if (i + 1 < s.Length && s[i] == ch && s[i + 1] == ch) { i++; continue; }
            if (s[i] == ch)
            {
                if (ch == '_' && i > start && i + 1 < s.Length && char.IsLetterOrDigit(s[i - 1]) && char.IsLetterOrDigit(s[i + 1]))
                    continue;
                open = !open;
            }
        }
        return open;
    }

    private static int SkipListBulletPrefix(string s)
    {
        var start = 0;
        while (start < s.Length && s[start] is ' ' or '\t') start++;
        if (start + 1 < s.Length && s[start] is '*' or '-' or '+' && s[start + 1] == ' ')
            return start + 2;
        return start;
    }
}
