// Stores file snapshots before mutating tool calls so edits can be undone safely.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace LocalAgenticHydra.Tools;

public sealed record FileCheckpoint(
    string Id,
    string TurnId,
    string CallId,
    string FullPath,
    string RelPath,
    bool Existed,
    string BackupFile,
    string NewHash,
    string MovedFromFullPath,
    string MovedFromRelPath,
    DateTimeOffset CreatedAt);

public static class FileCheckpointStore
{
    private const int MaxEntries = 200;
    private static readonly ConcurrentDictionary<string, FileCheckpoint> Entries = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> Order = new();
    private static readonly object DiskLock = new();

    public static string BackupDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ASDK", "LocalAgenticHydra", "Data", "Checkpoints");

    public static string CaptureBeforeWrite(string turnId, string callId, string fullPath, string relPath, string movedFromFull = null, string movedFromRel = null)
    {
        var id = $"chk_{Guid.NewGuid():N}";
        var existed = File.Exists(fullPath);
        string backupPath = null;
        if (existed)
        {
            try
            {
                lock (DiskLock)
                {
                    Directory.CreateDirectory(BackupDir);
                    backupPath = Path.Combine(BackupDir, $"{id}.bak");
                    File.Copy(fullPath, backupPath, true);
                }
            }
            catch
            {
                backupPath = null;
            }
        }

        Entries[id] = new FileCheckpoint(id, turnId ?? "", callId ?? "", fullPath, relPath, existed, backupPath, "", movedFromFull, movedFromRel, DateTimeOffset.UtcNow);
        Order.Enqueue(id);
        PruneOld();
        return id;
    }

    public static void RecordAfterWrite(string id, string fullPath)
    {
        if (string.IsNullOrEmpty(id) || !Entries.TryGetValue(id, out var cp)) return;
        Entries[id] = cp with { NewHash = ComputeHash(fullPath) };
    }

    public static bool TryGet(string id, out FileCheckpoint cp)
    {
        if (string.IsNullOrEmpty(id)) { cp = null; return false; }
        return Entries.TryGetValue(id, out cp);
    }

    public static List<FileCheckpoint> GetAll() =>
        Entries.Values.OrderByDescending(e => e.CreatedAt).ToList();

    public static List<FileCheckpoint> GetForTurn(string turnId)
    {
        if (string.IsNullOrEmpty(turnId)) return [];
        return Entries.Values
            .Where(e => string.Equals(e.TurnId, turnId, StringComparison.Ordinal))
            .OrderByDescending(e => e.CreatedAt)
            .ToList();
    }

    public static (bool Ok, string Message) Revert(string id, bool force = false)
    {
        if (!TryGet(id, out var cp)) return (false, "Checkpoint not found (may have expired).");
        try
        {
            if (!force && !string.IsNullOrEmpty(cp.NewHash))
            {
                var curHash = ComputeHash(cp.FullPath);
                if (!string.Equals(curHash, cp.NewHash, StringComparison.OrdinalIgnoreCase))
                    return (false, $"'{cp.RelPath}' changed externally since this edit.");
            }

            if (!string.IsNullOrEmpty(cp.MovedFromFullPath))
            {
                var parent = Path.GetDirectoryName(cp.MovedFromFullPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                if (File.Exists(cp.FullPath))
                {
                    if (File.Exists(cp.MovedFromFullPath)) File.Delete(cp.MovedFromFullPath);
                    File.Move(cp.FullPath, cp.MovedFromFullPath);
                    return (true, $"Moved '{cp.RelPath}' back to '{cp.MovedFromRelPath}'.");
                }
                if (Directory.Exists(cp.FullPath))
                {
                    Directory.Move(cp.FullPath, cp.MovedFromFullPath);
                    return (true, $"Moved '{cp.RelPath}' back to '{cp.MovedFromRelPath}'.");
                }
                return (false, $"'{cp.RelPath}' no longer exists.");
            }

            if (!cp.Existed)
            {
                if (File.Exists(cp.FullPath)) File.Delete(cp.FullPath);
                return (true, $"Removed created file '{cp.RelPath}'.");
            }

            if (string.IsNullOrEmpty(cp.BackupFile) || !File.Exists(cp.BackupFile))
                return (false, $"Backup snapshot missing for '{cp.RelPath}'.");

            var dir = Path.GetDirectoryName(cp.FullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(cp.BackupFile, cp.FullPath, true);
            return (true, $"Reverted '{cp.RelPath}'.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not revert '{cp.RelPath}': {ex.Message}");
        }
    }

    public static (int Reverted, int Failed, string Summary) RevertTurn(string turnId)
    {
        var list = GetForTurn(turnId);
        if (list.Count == 0) return (0, 0, "No reversible edits in this turn.");
        var okCount = 0;
        var failCount = 0;
        var notes = new List<string>();
        foreach (var cp in list)
        {
            var (ok, msg) = Revert(cp.Id);
            if (ok) okCount++; else failCount++;
            notes.Add(msg);
        }
        return (okCount, failCount, string.Join("\n", notes));
    }

    public static string ComputeHash(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return "";
            using var fs = File.OpenRead(fullPath);
            return Convert.ToHexString(SHA256.HashData(fs));
        }
        catch { return ""; }
    }

    public static void ClearAll()
    {
        Entries.Clear();
        while (Order.TryDequeue(out _)) { }
    }

    private static void PruneOld()
    {
        while (Order.Count > MaxEntries && Order.TryDequeue(out var oldId))
        {
            if (Entries.TryRemove(oldId, out var cp) && !string.IsNullOrEmpty(cp.BackupFile))
            {
                try { if (File.Exists(cp.BackupFile)) File.Delete(cp.BackupFile); } catch { }
            }
        }
    }
}
