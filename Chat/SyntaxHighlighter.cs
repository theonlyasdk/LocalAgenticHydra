// Lightweight syntax highlighter emitting WPF Run inlines with safety caps for huge blocks.
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace LocalAgenticHydra.Chat;

public static class SyntaxHighlighter
{
    public const int MaxHighlightChars = 12000;
    public const int MaxHighlightLines = 400;
    public const int MaxRuns = 1500;

    private const byte KindPlain = 0, KindKeyword = 1, KindControl = 2, KindString = 3, KindComment = 4;
    private const byte KindNumber = 5, KindType = 6, KindVar = 7, KindFunc = 8, KindPunct = 9;

    private static readonly Brush[] Brushes =
    [
        MakeBrush(216, 226, 238), MakeBrush(86, 156, 214), MakeBrush(197, 134, 192),
        MakeBrush(206, 145, 120), MakeBrush(106, 153, 85), MakeBrush(181, 206, 168),
        MakeBrush(78, 201, 176), MakeBrush(156, 220, 254), MakeBrush(220, 220, 170),
        MakeBrush(168, 181, 196)
    ];

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "function", "fn", "def", "class", "struct", "enum", "interface", "trait", "impl", "type",
        "var", "let", "const", "val", "mut", "static", "readonly", "public", "private", "protected",
        "internal", "export", "import", "from", "using", "namespace", "package", "module", "async",
        "await", "new", "delete", "typeof", "sizeof", "instanceof", "in", "is", "as", "of", "and",
        "or", "not", "true", "false", "null", "nil", "none", "None", "True", "False", "this",
        "self", "super", "base", "void", "param", "begin", "process", "end", "filter", "select",
        "where", "order", "by", "group", "join", "on", "into", "values", "set", "create", "alter",
        "drop", "table", "insert", "update", "with", "lambda", "global", "nonlocal", "pass", "del"
    };

    private static readonly HashSet<string> Controls = new(StringComparer.Ordinal)
    {
        "if", "else", "elif", "elseif", "switch", "case", "default", "for", "foreach", "while",
        "do", "until", "break", "continue", "return", "yield", "throw", "try", "catch", "except",
        "finally", "raise", "trap", "match", "when", "goto", "defer"
    };

    private static readonly HashSet<string> Types = new(StringComparer.Ordinal)
    {
        "int", "long", "short", "byte", "float", "double", "decimal", "bool", "boolean", "char",
        "string", "str", "object", "any", "unknown", "never", "number", "uint", "ulong", "usize",
        "isize", "i32", "i64", "u32", "u64", "f32", "f64", "list", "dict", "tuple", "hashtable",
        "array", "Promise", "List", "Dictionary", "HashSet", "StringBuilder", "DateTime", "TimeSpan"
    };

    private static readonly HashSet<string> PsKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "function", "param", "begin", "process", "end", "if", "else", "elseif", "switch", "for",
        "foreach", "while", "do", "until", "break", "continue", "return", "throw", "try", "catch",
        "finally", "trap", "filter", "class", "enum", "using", "in", "data", "dynamicparam"
    };

    private static readonly HashSet<string> SqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE", "CREATE",
        "ALTER", "DROP", "TABLE", "INDEX", "VIEW", "JOIN", "INNER", "LEFT", "RIGHT", "OUTER", "ON",
        "GROUP", "BY", "ORDER", "ASC", "DESC", "HAVING", "LIMIT", "OFFSET", "AS", "AND", "OR", "NOT",
        "NULL", "IS", "IN", "EXISTS", "BETWEEN", "LIKE", "UNION", "ALL", "DISTINCT", "CASE", "WHEN",
        "THEN", "ELSE", "END", "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "DEFAULT", "TRUE", "FALSE"
    };

    public static bool ShouldHighlight(string code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > MaxHighlightChars) return false;
        var lines = 1;
        for (var i = 0; i < code.Length; i++)
        {
            if (code[i] == '\n' && ++lines > MaxHighlightLines) return false;
        }
        return true;
    }

    public static void AddHighlightedRuns(InlineCollection inlines, string code, string language)
    {
        if (string.IsNullOrEmpty(code)) return;
        if (!ShouldHighlight(code))
        {
            inlines.Add(new Run(code) { Foreground = Brushes[KindPlain] });
            return;
        }

        var lang = (language ?? "").Trim().ToLowerInvariant();
        var isPs = lang is "ps1" or "powershell" or "pwsh";
        var isHash = isPs || lang is "py" or "python" or "sh" or "bash" or "zsh" or "yaml" or "yml" or "toml" or "rb" or "ruby" or "r" or "";
        var isSlash = !isPs && lang is not ("py" or "python" or "sql" or "html" or "xml" or "xaml");
        var isSql = lang == "sql";
        var isJson = lang is "json" or "jsonc";
        var isMarkup = lang is "html" or "xml" or "xaml" or "svg";

        var len = code.Length;
        var i = 0;
        var runs = new List<Run>(Math.Max(16, len / 10));
        var buf = new StringBuilder();
        var bufKind = KindPlain;

        while (i < len)
        {
            if (runs.Count >= MaxRuns)
            {
                Flush(runs, buf, bufKind);
                Emit(runs, code, i, len - i, KindPlain);
                break;
            }

            var c = code[i];
            if (isMarkup && c == '<')
            {
                if (i + 3 < len && code[i + 1] == '!' && code[i + 2] == '-' && code[i + 3] == '-')
                {
                    var end = code.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    var next = end >= 0 ? end + 3 : len;
                    Flush(runs, buf, bufKind);
                    Emit(runs, code, i, next - i, KindComment);
                    i = next;
                    continue;
                }
                var tag = i + 1;
                if (tag < len && code[tag] == '/') tag++;
                var nameStart = tag;
                while (tag < len && (char.IsLetterOrDigit(code[tag]) || code[tag] is ':' or '-' or '_' or '.')) tag++;
                if (tag > nameStart)
                {
                    Flush(runs, buf, bufKind);
                    Emit(runs, code, i, nameStart - i, KindPunct);
                    Emit(runs, code, nameStart, tag - nameStart, KindType);
                    i = tag;
                    continue;
                }
            }

            if (isSlash && c == '/' && i + 1 < len)
            {
                var n = code[i + 1];
                if (n == '/')
                {
                    var end = code.IndexOf('\n', i + 2);
                    var next = end >= 0 ? end : len;
                    Flush(runs, buf, bufKind);
                    Emit(runs, code, i, next - i, KindComment);
                    i = next;
                    continue;
                }
                if (n == '*')
                {
                    var end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    var next = end >= 0 ? end + 2 : len;
                    Flush(runs, buf, bufKind);
                    Emit(runs, code, i, next - i, KindComment);
                    i = next;
                    continue;
                }
            }

            if ((isHash && c == '#') || (isSql && c == '-' && i + 1 < len && code[i + 1] == '-'))
            {
                var end = code.IndexOf('\n', i + 1);
                var next = end >= 0 ? end : len;
                Flush(runs, buf, bufKind);
                Emit(runs, code, i, next - i, KindComment);
                i = next;
                continue;
            }

            if (isPs && c == '<' && i + 1 < len && code[i + 1] == '#')
            {
                var end = code.IndexOf("#>", i + 2, StringComparison.Ordinal);
                var next = end >= 0 ? end + 2 : len;
                Flush(runs, buf, bufKind);
                Emit(runs, code, i, next - i, KindComment);
                i = next;
                continue;
            }

            if (c is '"' or '\'' || (!isPs && c == '`'))
            {
                var next = ScanString(code, i, c, isPs ? '`' : '\\');
                Flush(runs, buf, bufKind);
                var kind = KindString;
                if (isJson && c == '"')
                {
                    var look = next;
                    while (look < len && code[look] is ' ' or '\t') look++;
                    if (look < len && code[look] == ':') kind = KindVar;
                }
                Emit(runs, code, i, next - i, kind);
                i = next;
                continue;
            }

            if (c == '$' && (isPs || lang is "sh" or "bash" or "zsh" or "php" or ""))
            {
                var end = i + 1;
                if (end < len && code[end] == '{')
                {
                    var close = code.IndexOf('}', end + 1);
                    if (close > end) end = close + 1;
                }
                else
                {
                    while (end < len && (char.IsLetterOrDigit(code[end]) || code[end] is '_' or ':')) end++;
                }
                if (end > i + 1)
                {
                    Flush(runs, buf, bufKind);
                    Emit(runs, code, i, end - i, KindVar);
                    i = end;
                    continue;
                }
            }

            if (c is >= '0' and <= '9' && (i == 0 || !IsIdentPart(code[i - 1])))
            {
                var end = ScanNumber(code, i);
                Flush(runs, buf, bufKind);
                Emit(runs, code, i, end - i, KindNumber);
                i = end;
                continue;
            }

            if (IsIdentStart(c))
            {
                var end = i + 1;
                while (end < len && IsIdentPart(code[end])) end++;
                var word = code[i..end];
                var kind = ClassifyWord(word, code, end, len, isPs, isSql);
                if (kind == KindPlain)
                {
                    if (buf.Length > 0 && bufKind != KindPlain) Flush(runs, buf, bufKind);
                    bufKind = KindPlain;
                    buf.Append(word);
                }
                else
                {
                    Flush(runs, buf, bufKind);
                    Emit(runs, code, i, end - i, kind);
                }
                i = end;
                continue;
            }

            if (c is ' ' or '\t' or '\r' or '\n') buf.Append(c);
            else
            {
                if (buf.Length > 0 && bufKind != KindPunct) Flush(runs, buf, bufKind);
                bufKind = KindPunct;
                buf.Append(c);
            }
            i++;
        }

        Flush(runs, buf, bufKind);
        if (runs.Count > 0) inlines.AddRange(runs);
    }

    private static byte ClassifyWord(string word, string code, int end, int len, bool isPs, bool isSql)
    {
        if (isSql && SqlKeywords.Contains(word)) return KindKeyword;
        if (isPs && PsKeywords.Contains(word)) return KindControl;
        if (Controls.Contains(word)) return KindControl;
        if (Keywords.Contains(word)) return KindKeyword;
        if (Types.Contains(word)) return KindType;

        var look = end;
        while (look < len && code[look] is ' ' or '\t') look++;
        if (look < len && code[look] == '(') return KindFunc;
        if (word.Length > 1 && char.IsUpper(word[0]) && !IsAllUpper(word)) return KindType;
        return KindPlain;
    }

    private static bool IsAllUpper(string s)
    {
        foreach (var ch in s)
            if (char.IsLetter(ch) && !char.IsUpper(ch)) return false;
        return true;
    }

    private static bool IsIdentStart(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_';
    private static bool IsIdentPart(char c) => IsIdentStart(c) || c is >= '0' and <= '9' or '-';

    private static int ScanString(string code, int start, char quote, char esc)
    {
        var i = start + 1;
        while (i < code.Length)
        {
            var c = code[i];
            if (c == esc && i + 1 < code.Length) { i += 2; continue; }
            if (c == quote) return i + 1;
            if (c == '\n' && quote != '`') return i;
            i++;
        }
        return code.Length;
    }

    private static int ScanNumber(string code, int start)
    {
        var i = start;
        var len = code.Length;
        if (code[i] == '0' && i + 1 < len && code[i + 1] is 'x' or 'X' or 'b' or 'B')
        {
            i += 2;
            while (i < len && code[i] is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F' or '_') i++;
            return i;
        }
        while (i < len && code[i] is >= '0' and <= '9' or '.' or '_') i++;
        if (i < len && code[i] is 'e' or 'E')
        {
            i++;
            if (i < len && code[i] is '+' or '-') i++;
            while (i < len && code[i] is >= '0' and <= '9') i++;
        }
        while (i < len && code[i] is >= 'a' and <= 'z' or >= 'A' and <= 'Z') i++;
        return i;
    }

    private static void Flush(List<Run> runs, StringBuilder buf, byte kind)
    {
        if (buf.Length == 0) return;
        runs.Add(new Run(buf.ToString()) { Foreground = Brushes[kind] });
        buf.Clear();
    }

    private static void Emit(List<Run> runs, string code, int start, int len, byte kind)
    {
        var r = new Run(code.Substring(start, len)) { Foreground = Brushes[kind] };
        if (kind == KindComment) r.FontStyle = FontStyles.Italic;
        runs.Add(r);
    }

    private static Brush MakeBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }
}
