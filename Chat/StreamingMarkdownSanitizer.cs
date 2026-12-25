// Closes or holds back incomplete Markdown delimiters during streaming so raw syntax never flashes.
using System.Text;
using System.Text.RegularExpressions;

namespace LocalAgenticHydra.Chat;

public static class StreamingMarkdownSanitizer
{
    private const int MaxLinkHoldChars = 240;
    private const int MaxInlineHoldChars = 160;

    private static readonly Regex TrailingPartialLinkRx = new(
        @"\[([^\]\r\n]+)\]\([^\)\r\n]*$",
        RegexOptions.Compiled);

    private static readonly Regex TrailingBracketOnlyRx = new(
        @"\[([^\]\r\n]+)$",
        RegexOptions.Compiled);

    public static int ComputeSafeStreamingAdvance(string shown, string fullRem, int desiredCount)
    {
        if (string.IsNullOrEmpty(fullRem)) return 0;
        var target = Math.Clamp(desiredCount, 0, fullRem.Length);
        shown ??= "";

        // Determine fence state and start of the current unfinished line in shown.
        var inFence = false;
        var curLineStart = 0;
        for (var pos = 0; pos < shown.Length;)
        {
            var nl = shown.IndexOf('\n', pos);
            if (nl < 0) { curLineStart = pos; break; }
            var lineEnd = nl > pos && shown[nl - 1] == '\r' ? nl - 1 : nl;
            if (IsFenceLine(shown, pos, lineEnd)) inFence = !inFence;
            pos = nl + 1;
            curLineStart = pos;
        }

        var prefix = curLineStart < shown.Length ? shown[curLineStart..] : "";
        var work = prefix + fullRem;
        var offset = prefix.Length;
        var desiredPos = offset + target;

        var scanPos = 0;
        while (scanPos < work.Length)
        {
            var nl = work.IndexOf('\n', scanPos);
            var hasNl = nl >= 0;
            var lineEnd = hasNl ? (nl > scanPos && work[nl - 1] == '\r' ? nl - 1 : nl) : work.Length;

            if (IsFenceLine(work, scanPos, lineEnd))
            {
                inFence = !inFence;
                if (!hasNl) break;
                scanPos = nl + 1;
                continue;
            }

            if (inFence)
            {
                if (!hasNl) break;
                scanPos = nl + 1;
                continue;
            }

            if (!hasNl)
            {
                var trim = scanPos;
                while (trim < lineEnd && work[trim] is ' ' or '\t') trim++;
                var remLen = lineEnd - trim;
                if (remLen is 1 or 2 && AllBackticks(work, trim, lineEnd))
                {
                    if (desiredPos > trim) desiredPos = trim;
                    break;
                }
            }

            if (desiredPos <= lineEnd || !hasNl)
            {
                desiredPos = AdjustPosForInlineSpans(work, scanPos, lineEnd, hasNl, desiredPos);
                break;
            }

            scanPos = nl + 1;
        }

        var outCount = Math.Clamp(desiredPos - offset, 0, fullRem.Length);
        if (outCount > 0 && outCount < fullRem.Length && char.IsHighSurrogate(fullRem[outCount - 1]))
            outCount++;
        return outCount;
    }

    private static int AdjustPosForInlineSpans(string s, int lineStart, int lineEnd, bool hasNl, int desiredPos)
    {
        var i = SkipLinePrefix(s, lineStart, lineEnd);
        while (i < lineEnd)
        {
            var ch = s[i];
            if (ch == '\\' && i + 1 < lineEnd) { i += 2; continue; }

            if (ch == '`')
            {
                var close = FindClosingChar(s, i + 1, lineEnd, '`');
                if (close >= 0)
                {
                    var spanEnd = close + 1;
                    if (desiredPos > i && desiredPos < spanEnd) desiredPos = spanEnd;
                    i = spanEnd;
                    continue;
                }
                if (!hasNl && lineEnd - i <= MaxInlineHoldChars && desiredPos > i)
                    return i;
                break;
            }

            if (ch == '[' || (ch == '!' && i + 1 < lineEnd && s[i + 1] == '['))
            {
                var bracketStart = ch == '!' ? i + 1 : i;
                if (ShouldIgnoreBracket(s, lineStart, bracketStart, lineEnd)) { i++; continue; }

                var rb = FindClosingBracket(s, bracketStart + 1, lineEnd);
                if (rb < 0)
                {
                    if (!hasNl && lineEnd - i <= MaxLinkHoldChars && desiredPos > i)
                        return i;
                    i++;
                    continue;
                }

                if (rb + 1 == lineEnd)
                {
                    // Trailing "[label]" could still become "[label](url)" on the next token.
                    if (!hasNl && lineEnd - i <= MaxLinkHoldChars && desiredPos > i)
                        return i;
                    i = rb + 1;
                    continue;
                }

                if (s[rb + 1] == '(')
                {
                    var rp = FindClosingParen(s, rb + 2, lineEnd);
                    if (rp >= 0)
                    {
                        var spanEnd = rp + 1;
                        if (desiredPos > i && desiredPos < spanEnd) desiredPos = spanEnd;
                        i = spanEnd;
                        continue;
                    }
                    if (!hasNl && lineEnd - i <= MaxLinkHoldChars && desiredPos > i)
                        return i;
                    break;
                }

                i++;
                continue;
            }

            var delimLen = MatchDelimLen(s, i, lineEnd);
            if (delimLen > 0)
            {
                var delimChar = s[i];
                var isWordUnderscore = delimChar == '_' && delimLen == 1 &&
                    i > lineStart && i + 1 < lineEnd &&
                    char.IsLetterOrDigit(s[i - 1]) && char.IsLetterOrDigit(s[i + 1]);
                var followedByWs = i + delimLen < lineEnd && char.IsWhiteSpace(s[i + delimLen]);
                if (!isWordUnderscore && !followedByWs)
                {
                    var close = FindClosingDelim(s, i + delimLen, lineEnd, delimChar, delimLen);
                    if (close >= 0)
                    {
                        var spanEnd = close + delimLen;
                        if (desiredPos > i && desiredPos < spanEnd) desiredPos = spanEnd;
                        i = spanEnd;
                        continue;
                    }
                    if (!hasNl && lineEnd - i <= MaxInlineHoldChars && desiredPos > i)
                        return i;
                    i += delimLen;
                    continue;
                }
                i += delimLen;
                continue;
            }

            i++;
        }
        return desiredPos;
    }

    private static bool IsFenceLine(string s, int start, int end)
    {
        var i = start;
        while (i < end && s[i] is ' ' or '\t') i++;
        return end - i >= 3 && s[i] == '`' && s[i + 1] == '`' && s[i + 2] == '`';
    }

    private static bool AllBackticks(string s, int start, int end)
    {
        for (var i = start; i < end; i++)
            if (s[i] != '`') return false;
        return end > start;
    }

    private static int SkipLinePrefix(string s, int start, int end)
    {
        var i = start;
        while (i < end && s[i] is ' ' or '\t') i++;
        if (i < end && s[i] == '>')
        {
            i++;
            while (i < end && s[i] == ' ') i++;
        }
        if (i + 1 < end && s[i] is '*' or '-' or '+' && s[i + 1] == ' ')
        {
            i += 2;
            if (i + 2 < end && s[i] == '[' && s[i + 1] is ' ' or 'x' or 'X' && s[i + 2] == ']')
                i += 3;
        }
        return i;
    }

    private static bool ShouldIgnoreBracket(string s, int lineStart, int bracketStart, int lineEnd)
    {
        // Ignore GFM callouts like "[!NOTE]" and array/dict index expressions like "arr[0]".
        if (bracketStart + 1 < lineEnd && s[bracketStart + 1] == '!') return true;
        if (bracketStart > lineStart && (char.IsLetterOrDigit(s[bracketStart - 1]) || s[bracketStart - 1] is ')' or ']'))
        {
            var rb = FindClosingBracket(s, bracketStart + 1, lineEnd);
            return rb < 0 || rb + 1 >= lineEnd || s[rb + 1] != '(';
        }
        return false;
    }

    private static int FindClosingChar(string s, int start, int end, char ch)
    {
        for (var i = start; i < end; i++)
        {
            if (s[i] == '\\' && i + 1 < end) { i++; continue; }
            if (s[i] == ch) return i;
        }
        return -1;
    }

    private static int FindClosingBracket(string s, int start, int end)
    {
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            if (s[i] == '\\' && i + 1 < end) { i++; continue; }
            if (s[i] == '[') depth++;
            else if (s[i] == ']')
            {
                if (depth == 0) return i;
                depth--;
            }
        }
        return -1;
    }

    private static int FindClosingParen(string s, int start, int end)
    {
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            if (s[i] == '\\' && i + 1 < end) { i++; continue; }
            if (s[i] == '(') depth++;
            else if (s[i] == ')')
            {
                if (depth == 0) return i;
                depth--;
            }
        }
        return -1;
    }

    private static int MatchDelimLen(string s, int i, int end)
    {
        var ch = s[i];
        if (ch is not ('*' or '_' or '~')) return 0;
        var run = 1;
        while (i + run < end && s[i + run] == ch && run < 3) run++;
        if (ch == '~') return run >= 2 ? 2 : 0;
        return run;
    }

    private static int FindClosingDelim(string s, int start, int end, char ch, int len)
    {
        var inCode = false;
        for (var i = start; i < end; i++)
        {
            if (s[i] == '\\' && i + 1 < end) { i++; continue; }
            if (s[i] == '`') { inCode = !inCode; continue; }
            if (inCode) continue;
            if (s[i] != ch) continue;
            var avail = 1;
            while (i + avail < end && s[i + avail] == ch) avail++;
            if (avail >= len && !char.IsWhiteSpace(s[i - 1]))
            {
                if (ch == '_' && len == 1 && i > start && i + 1 < end &&
                    char.IsLetterOrDigit(s[i - 1]) && char.IsLetterOrDigit(s[i + 1]))
                {
                    i += avail - 1;
                    continue;
                }
                return i;
            }
            i += avail - 1;
        }
        return -1;
    }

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
            var isTaskPrefix = trimmed.Length >= 5 &&
                trimmed[0] is '-' or '*' or '+' && trimmed[1] == ' ' && trimmed[2] == '[' &&
                trimmed[3] is ' ' or 'x' or 'X' && trimmed[4] == ']';
            if (!isTaskPrefix)
            {
                var openIdx = s.LastIndexOf('[');
                var isIndexExpr = openIdx > 0 && (char.IsLetterOrDigit(s[openIdx - 1]) || s[openIdx - 1] is ')' or ']');
                if (!isIndexExpr && openIdx >= 0 && openIdx > s.Length - MaxLinkHoldChars && !s[(openIdx + 1)..].Contains(']'))
                    s = s[..openIdx] + s[(openIdx + 1)..];
            }
        }

        var inCode = false;
        var boldStar = false;
        var boldUnder = false;
        var strike = false;
        var italStar = false;
        var italUnder = false;

        var start = SkipListBulletPrefix(s);
        for (var i = start; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\\' && i + 1 < s.Length) { i++; continue; }

            if (ch == '`') { inCode = !inCode; continue; }
            if (inCode) continue;

            if (ch == '*' && i + 1 < s.Length && s[i + 1] == '*') { boldStar = !boldStar; i++; continue; }
            if (ch == '_' && i + 1 < s.Length && s[i + 1] == '_') { boldUnder = !boldUnder; i++; continue; }
            if (ch == '~' && i + 1 < s.Length && s[i + 1] == '~') { strike = !strike; i++; continue; }
            if (ch == '*') { italStar = !italStar; continue; }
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

        var suffix = new StringBuilder();
        if (boldStar && HasUnclosedToken(s, "**")) suffix.Append("**");
        if (boldUnder && HasUnclosedToken(s, "__")) suffix.Append("__");
        if (strike && HasUnclosedToken(s, "~~")) suffix.Append("~~");
        if (italStar && HasUnclosedSingle(s, '*')) suffix.Append('*');
        if (italUnder && HasUnclosedSingle(s, '_')) suffix.Append('_');

        return suffix.Length > 0 ? s + suffix : s;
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
