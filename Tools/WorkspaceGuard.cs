// Security guardrails for sandboxed workspace file operations and public URL checks.
using System.Net;

namespace LocalAgenticHydra.Tools;

public static class WorkspaceGuard
{
    public const int MaxReadBytes = 256 * 1024;
    public const int MaxWriteBytes = 512 * 1024;
    public const int MaxReadLines = 400;
    public const int MaxListEntries = 200;
    public const int MaxWebChars = 16 * 1024;

    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".bat", ".cmd", ".ps1", ".vbs", ".msi", ".scr", ".com", ".pif", ".reg"
    };

    private static readonly HashSet<string> BlockedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", "credentials.json", "secrets.json", "id_rsa", "id_ed25519", ".git-credentials", ".netrc", ".npmrc"
    };

    public static string ResolvePath(string root, string relPath, bool allowWrite = false, bool turbo = false)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("Workspace root is not configured.");
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var rel = string.IsNullOrWhiteSpace(relPath) ? "." : relPath.Trim();

        if (turbo)
        {
            return Path.IsPathRooted(rel)
                ? Path.GetFullPath(rel)
                : Path.GetFullPath(Path.Combine(fullRoot, rel));
        }

        if (rel.StartsWith(@"\\", StringComparison.Ordinal) || rel.StartsWith("//", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Network/UNC paths are blocked.");
        if (Path.IsPathRooted(rel))
            throw new UnauthorizedAccessException("Absolute paths are not allowed. Use a path relative to the workspace.");

        var combined = Path.GetFullPath(Path.Combine(fullRoot, rel));
        if (!combined.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) &&
            !combined.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Path escapes the workspace directory.");

        // Reject symlink/junction segments that could point outside the sandbox.
        var cur = combined;
        while (cur.Length > fullRoot.Length)
        {
            if (File.Exists(cur) || Directory.Exists(cur))
            {
                var info = new FileInfo(cur);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new UnauthorizedAccessException("Symlinks and junctions are blocked in tool paths.");
            }
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || parent == cur) break;
            cur = parent;
        }

        if (allowWrite)
        {
            var fileName = Path.GetFileName(combined).TrimEnd('.', ' ');
            var ext = Path.GetExtension(fileName);
            if (BlockedNames.Contains(fileName) || fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException($"Writing to sensitive file '{fileName}' is blocked.");
            if (BlockedExtensions.Contains(ext))
                throw new UnauthorizedAccessException($"Writing executable or script file type '{ext}' is blocked.");
            if (combined.EndsWith($"{Path.DirectorySeparatorChar}.git", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Modifying files inside .git is blocked.");
        }

        return combined;
    }

    public static Uri ValidatePublicUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
            throw new ArgumentException("Invalid URL.");
        if (uri.Scheme is not ("http" or "https"))
            throw new UnauthorizedAccessException("Only http and https URLs are allowed.");
        if (uri.IsLoopback)
            throw new UnauthorizedAccessException("Loopback URLs are blocked.");
        var host = uri.Host.Trim('[', ']').TrimEnd('.');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Local network hostnames are blocked.");

        if (IPAddress.TryParse(host, out var ip) && IsPrivateOrReserved(ip))
            throw new UnauthorizedAccessException("Private or reserved IP addresses are blocked.");

        return uri;
    }

    public static bool IsPrivateOrReserved(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 0
                || b[0] == 10
                || b[0] == 127
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168);
        }
        var v6 = ip.GetAddressBytes();
        var isUniqueLocal = (v6[0] & 0xFE) == 0xFC;
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || isUniqueLocal;
    }
}
