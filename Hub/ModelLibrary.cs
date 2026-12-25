// Local model library scanning, safe path checks, Recycle Bin removal, and reinstall helpers.
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;
using LocalAgenticHydra.Runtime;
using Microsoft.VisualBasic.FileIO;

namespace LocalAgenticHydra.Hub;

public static class ModelLibrary
{
    private static readonly Regex FirstShardRx = new(@"^(.*)-00001-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ShaRx = new(@"^[0-9a-f]{40}$", RegexOptions.Compiled);

    public static bool IsInsideLibrary(string modelRoot, string path)
    {
        var lib = Path.GetFullPath(modelRoot).TrimEnd('\\');
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(lib + "\\", StringComparison.OrdinalIgnoreCase)) return false;

        FileSystemInfo cur = File.Exists(full) ? new FileInfo(full) : Directory.Exists(full) ? new DirectoryInfo(full) : null;
        while (cur != null && cur.FullName.Length >= lib.Length)
        {
            if ((cur.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            cur = cur is DirectoryInfo d ? d.Parent : ((FileInfo)cur).Directory;
        }
        return true;
    }

    public static List<ModelEntry> Scan(string modelRoot, string tunedPath, AppSettings cfg = null)
    {
        var list = new List<ModelEntry>();
        if (Directory.Exists(modelRoot))
        {
            list.AddRange(Directory.EnumerateFiles(modelRoot, "*.gguf", System.IO.SearchOption.AllDirectories)
                .Where(f => !GgufValidator.AuxiliaryPattern.IsMatch(Path.GetFileName(f)) &&
                            !GgufValidator.ExcludedDirPattern.IsMatch(f))
                .Select(f => ModelEntry.FromFile(new FileInfo(f), modelRoot, tunedPath))
                .OrderByDescending(e => e.TunedGemma)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase));

            foreach (var pack in Directory.EnumerateFiles(modelRoot, "pack.json", System.IO.SearchOption.AllDirectories))
            {
                var dir = Path.GetDirectoryName(pack);
                if (dir != null && PuliLaunchHelper.IsPuliPackDir(dir))
                    list.Add(ModelEntry.FromPuliDir(dir, downloaded: true));
            }
        }

        var extraPuli = PuliLaunchHelper.FindModelDir(cfg, modelRoot);
        if (!string.IsNullOrEmpty(extraPuli))
        {
            var packPath = Path.Combine(extraPuli, "pack.json");
            if (!list.Any(e => string.Equals(e.Path, packPath, StringComparison.OrdinalIgnoreCase)))
                list.Insert(0, ModelEntry.FromPuliDir(extraPuli, downloaded: false));
        }
        return list;
    }

    public static HubDownloadRecord ReadDownloadRecord(string modelRoot, ModelEntry entry)
    {
        if (!entry.Downloaded || !IsInsideLibrary(modelRoot, entry.Path)) return null;
        var recPath = Path.Combine(Path.GetDirectoryName(entry.Path)!, "LocalAgenticHydraSource.json");
        if (!File.Exists(recPath)) return null;
        try
        {
            return JsonSerializer.Deserialize<HubDownloadRecord>(
                File.ReadAllText(recPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            throw new InvalidOperationException("The saved source could not be read. Use the downloader to find the original variant.");
        }
    }

    public static HubInstallPayload BuildReinstallPayload(string modelRoot, ModelEntry entry, HubDownloadRecord src)
    {
        if (!entry.Downloaded || !IsInsideLibrary(modelRoot, entry.Path))
            throw new InvalidOperationException("Choose a downloaded model in the library.");

        var filename = src.SourcePath.Split('/')[^1];
        var dst = HubClient.GetDownloadPath(modelRoot, src.Repo, src.SourcePath);
        if (!string.Equals(Path.Combine(dst, filename), entry.Path, StringComparison.OrdinalIgnoreCase) ||
            src.Files == null || src.Files.Count == 0 || !ShaRx.IsMatch(src.Revision ?? ""))
            throw new InvalidOperationException("The source does not match the downloaded GGUF.");

        var bytes = src.Files.Sum(f => f.Size);
        if (bytes < 24) throw new InvalidOperationException("Hugging Face did not provide valid file sizes for this model.");

        return new HubInstallPayload
        {
            Repo = src.Repo,
            Revision = src.Revision,
            Reinstall = true,
            Variant = new HubVariant
            {
                Destination = dst,
                EntryPath = entry.Path,
                Name = entry.Name,
                SourcePath = src.SourcePath,
                Files = src.Files,
                Bytes = bytes
            }
        };
    }

    public static List<FileInfo> GetShardsForDelete(ModelEntry entry)
    {
        var fi = new FileInfo(entry.Path);
        if (!fi.Exists) return new();
        var m = FirstShardRx.Match(fi.Name);
        if (!m.Success) return [fi];
        var prefix = Regex.Escape(m.Groups[1].Value);
        var total = m.Groups[2].Value;
        var rx = new Regex($@"^{prefix}-\d{{5}}-of-{total}\.gguf$", RegexOptions.IgnoreCase);
        return fi.Directory!.EnumerateFiles("*.gguf").Where(f => rx.IsMatch(f.Name)).ToList();
    }

    public static void SendToRecycleBin(string modelRoot, ModelEntry entry, IReadOnlyList<FileInfo> parts)
    {
        foreach (var p in parts)
        {
            if (!IsInsideLibrary(modelRoot, p.FullName))
                throw new InvalidOperationException("The model files changed while confirmation was open.");
        }
        foreach (var p in parts.OrderBy(x => string.Equals(x.FullName, entry.Path, StringComparison.OrdinalIgnoreCase)))
        {
            FileSystem.DeleteFile(p.FullName, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
        }
        if (entry.Downloaded)
        {
            var dir = Path.GetDirectoryName(entry.Path)!;
            var rem = Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).ToList();
            if (rem.All(n => string.Equals(n, "LocalAgenticHydraSource.json", StringComparison.OrdinalIgnoreCase)))
            {
                var src = Path.Combine(dir, "LocalAgenticHydraSource.json");
                if (File.Exists(src)) File.Delete(src);
                Directory.Delete(dir);
            }
        }
    }
}
