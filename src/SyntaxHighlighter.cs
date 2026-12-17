using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

public static class LocalModelChatSyntaxHighlighter
{
    private const byte KindPlain = 0;
    private const byte KindKeyword = 1;
    private const byte KindControl = 2;
    private const byte KindString = 3;
    private const byte KindComment = 4;
    private const byte KindNumber = 5;
    private const byte KindType = 6;
    private const byte KindVar = 7;
    private const byte KindFunc = 8;
    private const byte KindPunct = 9;

    private static readonly Brush[] Brushes = InitBrushes();

    private static readonly HashSet<string> Keywords = new HashSet<string>(StringComparer.Ordinal)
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

    private static readonly HashSet<string> Controls = new HashSet<string>(StringComparer.Ordinal)
    {
        "if", "else", "elif", "elseif", "switch", "case", "default", "for", "foreach", "while",
        "do", "until", "break", "continue", "return", "yield", "throw", "try", "catch", "except",
        "finally", "raise", "trap", "match", "when", "goto", "defer"
    };

    private static readonly HashSet<string> Types = new HashSet<string>(StringComparer.Ordinal)
    {
        "int", "long", "short", "byte", "float", "double", "decimal", "bool", "boolean", "char",
        "string", "str", "object", "any", "unknown", "never", "number", "uint", "ulong", "usize",
        "isize", "i32", "i64", "u32", "u64", "f32", "f64", "list", "dict", "tuple", "hashtable",
        "array", "Promise", "List", "Dictionary", "HashSet", "StringBuilder", "DateTime", "TimeSpan"
    };

    private static readonly HashSet<string> PsKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "function", "param", "begin", "process", "end", "if", "else", "elseif", "switch", "for",
        "foreach", "while", "do", "until", "break", "continue", "return", "throw", "try", "catch",
        "finally", "trap", "filter", "class", "enum", "using", "in", "data", "dynamicparam"
    };

    private static readonly HashSet<string> SqlKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE", "CREATE",
        "ALTER", "DROP", "TABLE", "INDEX", "VIEW", "JOIN", "INNER", "LEFT", "RIGHT", "OUTER", "ON",
        "GROUP", "BY", "ORDER", "ASC", "DESC", "HAVING", "LIMIT", "OFFSET", "AS", "AND", "OR", "NOT",
        "NULL", "IS", "IN", "EXISTS", "BETWEEN", "LIKE", "UNION", "ALL", "DISTINCT", "CASE", "WHEN",
        "THEN", "ELSE", "END", "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "DEFAULT", "TRUE", "FALSE"
    };

    private static Brush[] InitBrushes()
    {
        Brush[] arr = new Brush[10];
        arr[KindPlain] = MakeBrush(216, 226, 238);
        arr[KindKeyword] = MakeBrush(86, 156, 214);
        arr[KindControl] = MakeBrush(197, 134, 192);
        arr[KindString] = MakeBrush(206, 145, 120);
        arr[KindComment] = MakeBrush(106, 153, 85);
        arr[KindNumber] = MakeBrush(181, 206, 168);
        arr[KindType] = MakeBrush(78, 201, 176);
        arr[KindVar] = MakeBrush(156, 220, 254);
        arr[KindFunc] = MakeBrush(220, 220, 170);
        arr[KindPunct] = MakeBrush(168, 181, 196);
        return arr;
    }

    private static Brush MakeBrush(byte r, byte g, byte b)
    {
        SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public static void AddHighlightedRuns(InlineCollection inlines, string code, string language)
    {
        if (string.IsNullOrEmpty(code)) return;
        string lang = (language ?? string.Empty).Trim().ToLowerInvariant();
        bool isPs = lang == "ps1" || lang == "powershell" || lang == "pwsh";
        bool isHashComment = isPs || lang == "py" || lang == "python" || lang == "sh" || lang == "bash" ||
            lang == "zsh" || lang == "yaml" || lang == "yml" || lang == "toml" || lang == "rb" || lang == "ruby" || lang == "r" || lang == "";
        bool isSlashComment = !isPs && lang != "py" && lang != "python" && lang != "sql" && lang != "html" && lang != "xml" && lang != "xaml";
        bool isSql = lang == "sql";
        bool isJson = lang == "json" || lang == "jsonc";
        bool isMarkup = lang == "html" || lang == "xml" || lang == "xaml" || lang == "svg";

        int len = code.Length;
        int i = 0;
        List<Run> runs = new List<Run>(Math.Max(16, len / 10));
        StringBuilder buf = new StringBuilder();
        byte bufKind = KindPlain;

        while (i < len)
        {
            char c = code[i];

            if (isMarkup && c == '<')
            {
                if (i + 3 < len && code[i + 1] == '!' && code[i + 2] == '-' && code[i + 3] == '-')
                {
                    int end = code.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    int next = end >= 0 ? end + 3 : len;
                    FlushBuf(runs, buf, bufKind);
                    EmitRun(runs, code, i, next - i, KindComment);
                    i = next;
                    continue;
                }
                int tagEnd = i + 1;
                if (tagEnd < len && code[tagEnd] == '/') tagEnd++;
                int nameStart = tagEnd;
                while (tagEnd < len && (char.IsLetterOrDigit(code[tagEnd]) || code[tagEnd] == ':' || code[tagEnd] == '-' || code[tagEnd] == '_' || code[tagEnd] == '.')) tagEnd++;
                if (tagEnd > nameStart)
                {
                    FlushBuf(runs, buf, bufKind);
                    EmitRun(runs, code, i, nameStart - i, KindPunct);
                    EmitRun(runs, code, nameStart, tagEnd - nameStart, KindType);
                    i = tagEnd;
                    continue;
                }
            }

            if (isSlashComment && c == '/' && i + 1 < len)
            {
                char n = code[i + 1];
                if (n == '/')
                {
                    int end = code.IndexOf('\n', i + 2);
                    int next = end >= 0 ? end : len;
                    FlushBuf(runs, buf, bufKind);
                    EmitRun(runs, code, i, next - i, KindComment);
                    i = next;
                    continue;
                }
                if (n == '*')
                {
                    int end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    int next = end >= 0 ? end + 2 : len;
                    FlushBuf(runs, buf, bufKind);
                    EmitRun(runs, code, i, next - i, KindComment);
                    i = next;
                    continue;
                }
            }

            if ((isHashComment && c == '#') || (isSql && c == '-' && i + 1 < len && code[i + 1] == '-'))
            {
                int end = code.IndexOf('\n', i + 1);
                int next = end >= 0 ? end : len;
                FlushBuf(runs, buf, bufKind);
                EmitRun(runs, code, i, next - i, KindComment);
                i = next;
                continue;
            }

            if (isPs && c == '<' && i + 1 < len && code[i + 1] == '#')
            {
                int end = code.IndexOf("#>", i + 2, StringComparison.Ordinal);
                int next = end >= 0 ? end + 2 : len;
                FlushBuf(runs, buf, bufKind);
                EmitRun(runs, code, i, next - i, KindComment);
                i = next;
                continue;
            }

            if (c == '"' || c == '\'' || (!isPs && c == '`'))
            {
                int next = ScanString(code, i, c, isPs ? '`' : '\\');
                FlushBuf(runs, buf, bufKind);
                byte strKind = KindString;
                if (isJson && c == '"')
                {
                    int look = next;
                    while (look < len && (code[look] == ' ' || code[look] == '\t')) look++;
                    if (look < len && code[look] == ':') strKind = KindVar;
                }
                EmitRun(runs, code, i, next - i, strKind);
                i = next;
                continue;
            }

            if (c == '$' && (isPs || lang == "sh" || lang == "bash" || lang == "zsh" || lang == "php" || lang == ""))
            {
                int end = i + 1;
                if (end < len && code[end] == '{')
                {
                    int close = code.IndexOf('}', end + 1);
                    if (close > end) end = close + 1;
                }
                else
                {
                    while (end < len && (char.IsLetterOrDigit(code[end]) || code[end] == '_' || code[end] == ':')) end++;
                }
                if (end > i + 1)
                {
                    FlushBuf(runs, buf, bufKind);
                    EmitRun(runs, code, i, end - i, KindVar);
                    i = end;
                    continue;
                }
            }

            if (c >= '0' && c <= '9' && (i == 0 || !IsIdentPart(code[i - 1])))
            {
                int end = ScanNumber(code, i);
                FlushBuf(runs, buf, bufKind);
                EmitRun(runs, code, i, end - i, KindNumber);
                i = end;
                continue;
            }

            if (IsIdentStart(c))
            {
                int end = i + 1;
                while (end < len && IsIdentPart(code[end])) end++;
                string word = code.Substring(i, end - i);
                byte kind = ClassifyWord(word, code, end, len, isPs, isSql);
                if (kind == KindPlain)
                {
                    if (buf.Length > 0 && bufKind != KindPlain) { FlushBuf(runs, buf, bufKind); }
                    bufKind = KindPlain;
                    buf.Append(word);
                }
                else
                {
                    FlushBuf(runs, buf, bufKind);
                    EmitRun(runs, code, i, end - i, kind);
                }
                i = end;
                continue;
            }

            if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
            {
                buf.Append(c);
            }
            else
            {
                if (buf.Length > 0 && bufKind != KindPunct) { FlushBuf(runs, buf, bufKind); }
                bufKind = KindPunct;
                buf.Append(c);
            }
            i++;
        }

        FlushBuf(runs, buf, bufKind);
        if (runs.Count > 0) inlines.AddRange(runs);
    }

    private static byte ClassifyWord(string word, string code, int end, int len, bool isPs, bool isSql)
    {
        if (isSql)
        {
            if (SqlKeywords.Contains(word)) return KindKeyword;
        }
        else if (isPs)
        {
            if (PsKeywords.Contains(word)) return KindControl;
        }
        if (Controls.Contains(word)) return KindControl;
        if (Keywords.Contains(word)) return KindKeyword;
        if (Types.Contains(word)) return KindType;

        int look = end;
        while (look < len && (code[look] == ' ' || code[look] == '\t')) look++;
        if (look < len && code[look] == '(') return KindFunc;
        if (word.Length > 1 && char.IsUpper(word[0]) && !IsAllUpper(word)) return KindType;
        return KindPlain;
    }

    private static bool IsAllUpper(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsLetter(s[i]) && !char.IsUpper(s[i])) return false;
        }
        return true;
    }

    private static bool IsIdentStart(char c)
    {
        return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
    }

    private static bool IsIdentPart(char c)
    {
        return IsIdentStart(c) || (c >= '0' && c <= '9') || c == '-';
    }

    private static int ScanString(string code, int start, char quote, char escape)
    {
        int i = start + 1;
        int len = code.Length;
        while (i < len)
        {
            char c = code[i];
            if (c == escape && i + 1 < len)
            {
                i += 2;
                continue;
            }
            if (c == quote) return i + 1;
            if (c == '\n' && quote != '`') return i;
            i++;
        }
        return len;
    }

    private static int ScanNumber(string code, int start)
    {
        int i = start;
        int len = code.Length;
        if (code[i] == '0' && i + 1 < len && (code[i + 1] == 'x' || code[i + 1] == 'X' || code[i + 1] == 'b' || code[i + 1] == 'B'))
        {
            i += 2;
            while (i < len && IsHexOrBin(code[i])) i++;
            return i;
        }
        while (i < len && ((code[i] >= '0' && code[i] <= '9') || code[i] == '.' || code[i] == '_')) i++;
        if (i < len && (code[i] == 'e' || code[i] == 'E'))
        {
            i++;
            if (i < len && (code[i] == '+' || code[i] == '-')) i++;
            while (i < len && code[i] >= '0' && code[i] <= '9') i++;
        }
        while (i < len && ((code[i] >= 'a' && code[i] <= 'z') || (code[i] >= 'A' && code[i] <= 'Z'))) i++;
        return i;
    }

    private static bool IsHexOrBin(char c)
    {
        return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F') || c == '_';
    }

    private static void FlushBuf(List<Run> runs, StringBuilder buf, byte kind)
    {
        if (buf.Length == 0) return;
        Run r = new Run(buf.ToString());
        r.Foreground = Brushes[kind];
        runs.Add(r);
        buf.Clear();
    }

    private static void EmitRun(List<Run> runs, string code, int start, int length, byte kind)
    {
        Run r = new Run(code.Substring(start, length));
        r.Foreground = Brushes[kind];
        if (kind == KindComment) r.FontStyle = FontStyles.Italic;
        runs.Add(r);
    }
}
