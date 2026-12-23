// GGUF file validation, split-shard checks, and combined weight size calculation.
using System.Text;
using System.Text.RegularExpressions;

namespace LocalAgenticHydra.Gguf;

public static class GgufValidator
{
    public static readonly Regex AuxiliaryPattern = new(
        @"^(mmproj|mtp)[-.]|-(?!00001)\d{5}-of-\d{5}\.gguf$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex ExcludedDirPattern = new(
        @"[\\/](sentence-transformer[^\\/]*|parakeet[^\\/]*|\.(?:incoming|previous)-[a-f0-9]{32})[\\/]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ShardPattern = new(@"^(.*)-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FirstShardPattern = new(@"^(.*)-00001-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static FileInfo Confirm(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || !string.Equals(fi.Extension, ".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a GGUF model file.");
        if (Regex.IsMatch(fi.Name, @"^(mmproj|mtp)[-.]", RegexOptions.IgnoreCase))
            throw new InvalidOperationException("Choose the main model GGUF file.");

        var m = ShardPattern.Match(fi.Name);
        if (m.Success)
        {
            var prefix = m.Groups[1].Value;
            var idx = int.Parse(m.Groups[2].Value);
            var count = int.Parse(m.Groups[3].Value);
            if (idx != 1 || count < 1) throw new InvalidOperationException("Choose the first shard of the GGUF model.");
            for (var s = 1; s <= count; s++)
            {
                var name = $"{prefix}-{s:00000}-of-{count:00000}.gguf";
                var part = new FileInfo(Path.Combine(fi.DirectoryName!, name));
                if (!part.Exists || part.Length < 24)
                    throw new InvalidOperationException($"A model shard is missing or incomplete: {name}");
            }
        }

        using var fs = File.Open(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var magic = new byte[4];
        if (fs.Length < 24 || fs.Read(magic, 0, 4) != 4 || Encoding.ASCII.GetString(magic) != "GGUF")
            throw new InvalidOperationException("This file is not a complete GGUF model. Check the download.");
        return fi;
    }

    public static long? GetWeightBytes(FileInfo file)
    {
        if (file == null || !file.Exists) return null;
        var m = FirstShardPattern.Match(file.Name);
        if (!m.Success) return file.Length;
        var prefix = m.Groups[1].Value;
        var count = int.Parse(m.Groups[2].Value);
        if (count < 1) return null;
        long total = 0;
        for (var s = 1; s <= count; s++)
        {
            var part = new FileInfo(Path.Combine(file.DirectoryName!, $"{prefix}-{s:00000}-of-{count:00000}.gguf"));
            if (!part.Exists || part.Length < 24) return null;
            total += part.Length;
        }
        return total;
    }
}
