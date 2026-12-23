// Workspace literal/regex grep search and wildcard glob file finder.
using System.Text;
using System.Text.RegularExpressions;

namespace LocalAgenticHydra.Tools;

public static class SearchTools
{
    public const int MaxGrepMatches = 80;
    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", "dist"
    };

    public static string GrepSearch(string root, string query, string relDir, string glob, bool isRegex, bool caseSensitive, bool turbo)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Search query is required.");
        Directory.CreateDirectory(root);
        var dir = WorkspaceGuard.ResolvePath(root, relDir, false, turbo);
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"Directory not found: {relDir}");

        var opts = caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
        Regex rx;
        try { rx = new Regex(isRegex ? query : Regex.Escape(query), opts, TimeSpan.FromSeconds(1)); }
        catch (ArgumentException ex) { throw new ArgumentException($"Invalid search regex: {ex.Message}"); }

        var globRx = string.IsNullOrWhiteSpace(glob) ? null : BuildGlobRegex(glob);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var hits = new List<string>();
        var total = 0;

        foreach (var file in EnumerateFiles(dir))
        {
            var rel = ToRel(fullRoot, file, turbo);
            if (globRx != null && !globRx.IsMatch(rel) && !globRx.IsMatch(Path.GetFileName(file))) continue;
            var fi = new FileInfo(file);
            if (fi.Length > WorkspaceGuard.MaxReadBytes) continue;
            string text;
            try
            {
                var bytes = File.ReadAllBytes(file);
                if (IsBinary(bytes)) continue;
                text = Encoding.UTF8.GetString(bytes);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }

            var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                bool match;
                try { match = rx.IsMatch(lines[i]); }
                catch (RegexMatchTimeoutException) { break; }
                if (!match) continue;
                total++;
                if (hits.Count < MaxGrepMatches)
                {
                    var snip = lines[i].Trim();
                    if (snip.Length > 140) snip = snip[..137] + "...";
                    hits.Add($"{rel}:{i + 1}: {snip}");
                }
            }
        }

        if (hits.Count == 0) return $"No matches for '{query}'.";
        var suffix = total > hits.Count ? $"\n... ({total - hits.Count} more matches omitted; total {total})" : "";
        return string.Join("\n", hits) + suffix;
    }

    public static string GlobFiles(string root, string pattern, string relDir, bool turbo)
    {
        var pat = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern.Trim();
        Directory.CreateDirectory(root);
        var dir = WorkspaceGuard.ResolvePath(root, relDir, false, turbo);
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"Directory not found: {relDir}");

        var rx = BuildGlobRegex(pat);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var results = new List<string>();
        var matchFileOnly = !pat.Contains('/') && !pat.Contains('\\');

        foreach (var file in EnumerateFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var rel = ToRel(fullRoot, file, turbo);
            var target = matchFileOnly ? Path.GetFileName(file) : rel;
            if (!rx.IsMatch(target) && !rx.IsMatch(rel)) continue;
            var size = 0L;
            try { size = new FileInfo(file).Length; } catch { }
            results.Add($"{rel} ({FormatSize(size)})");
            if (results.Count >= WorkspaceGuard.MaxListEntries)
            {
                results.Add("... (truncated)");
                break;
            }
        }
        return results.Count == 0 ? $"No files matched '{pat}'." : string.Join("\n", results);
    }

    public static IEnumerable<string> EnumerateWorkspaceFiles(string root, int max = 500)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) yield break;
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var count = 0;
        foreach (var file in EnumerateFiles(fullRoot).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            yield return Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            if (++count >= max) yield break;
        }
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(cur); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }
            var subDirs = new List<string>();
            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                if (Directory.Exists(entry))
                {
                    if (!SkippedDirs.Contains(name)) subDirs.Add(entry);
                }
                else
                {
                    yield return entry;
                }
            }
            for (var i = subDirs.Count - 1; i >= 0; i--) stack.Push(subDirs[i]);
        }
    }

    public static Regex BuildGlobRegex(string pattern)
    {
        var norm = pattern.Replace('\\', '/').TrimStart('/');
        var sb = new StringBuilder("^");
        for (var i = 0; i < norm.Length; i++)
        {
            var c = norm[i];
            if (c == '*')
            {
                if (i + 1 < norm.Length && norm[i + 1] == '*')
                {
                    sb.Append(".*");
                    i++;
                    if (i + 1 < norm.Length && norm[i + 1] == '/') i++;
                }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    private static bool IsBinary(byte[] bytes)
    {
        var len = Math.Min(bytes.Length, 4096);
        for (var i = 0; i < len; i++) if (bytes[i] == 0) return true;
        return false;
    }

    private static string ToRel(string fullRoot, string entry, bool turbo) =>
        turbo && !entry.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
            ? entry.Replace('\\', '/')
            : Path.GetRelativePath(fullRoot, entry).Replace('\\', '/');

    private static string FormatSize(long bytes) =>
        bytes >= 1048576 ? $"{bytes / 1048576.0:0.0} MB" :
        bytes >= 1024 ? $"{bytes / 1024.0:0.0} KB" :
        $"{bytes} B";
}
