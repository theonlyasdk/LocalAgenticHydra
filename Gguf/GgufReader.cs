// Binary GGUF header and metadata parser with safe skipping for large arrays.
using System.Text;

namespace LocalAgenticHydra.Gguf;

public enum Nvfp4Status { NotNvfp4, Ready, MissingScales, Unknown }

public sealed class GgufInfo
{
    public int Version { get; init; }
    public string Architecture { get; init; } = "llama";
    public string Name { get; init; } = "";
    public long Context { get; init; }
    public string Quant { get; init; } = "";
    public int ExpertCount { get; init; }
    public int BlockCount { get; init; }
    public Dictionary<string, object> Metadata { get; init; } = new();
}

public static class GgufReader
{
    private static readonly Dictionary<int, string> Quants = new()
    {
        [0] = "F32", [1] = "F16", [2] = "Q4_0", [3] = "Q4_1", [7] = "Q8_0", [8] = "Q5_0", [9] = "Q5_1",
        [10] = "Q2_K", [11] = "Q3_K_S", [12] = "Q3_K_M", [13] = "Q3_K_L", [14] = "Q4_K_S", [15] = "Q4_K_M",
        [16] = "Q5_K_S", [17] = "Q5_K_M", [18] = "Q6_K", [19] = "IQ2_XXS", [20] = "IQ2_XS", [21] = "Q2_K_S",
        [22] = "IQ3_XS", [23] = "IQ3_XXS", [24] = "IQ1_S", [25] = "IQ4_NL", [26] = "IQ3_S", [27] = "IQ3_M",
        [28] = "IQ2_S", [29] = "IQ2_M", [30] = "IQ4_XS", [31] = "IQ1_M", [32] = "BF16", [33] = "Q4_0_4_4",
        [34] = "Q4_0_4_8", [35] = "Q4_0_8_8", [36] = "TQ1_0", [37] = "TQ2_0", [38] = "MXFP4", [39] = "NVFP4"
    };

    private static readonly Dictionary<uint, int> FixedSizes = new()
    {
        [0] = 1, [1] = 1, [2] = 2, [3] = 2, [4] = 4, [5] = 4, [6] = 4, [7] = 1, [10] = 8, [11] = 8, [12] = 8
    };

    public static (int Version, Dictionary<string, object> Metadata) ReadMetadata(string path, int maxKeys = 512)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs, Encoding.UTF8, true);
        if (fs.Length < 24) throw new InvalidDataException("The GGUF header is incomplete.");

        var magic = Encoding.ASCII.GetString(br.ReadBytes(4));
        if (magic != "GGUF") throw new InvalidDataException("The file is not a GGUF model.");

        var ver = (int)br.ReadUInt32();
        if (ver < 2 || ver > 3) throw new NotSupportedException($"GGUF version {ver} is not supported.");

        br.ReadUInt64();
        var count = br.ReadUInt64();
        var limit = Math.Min(count, (ulong)maxKeys);
        var meta = new Dictionary<string, object>();

        for (ulong i = 0; i < limit; i++)
        {
            var key = ReadString(br);
            var type = br.ReadUInt32();
            if (type == 9) { SkipValue(br, type); continue; }
            meta[key] = ReadScalar(br, type);
        }
        return (ver, meta);
    }

    public static GgufInfo GetInfo(string path)
    {
        var (ver, meta) = ReadMetadata(path);
        var arch = meta.TryGetValue("general.architecture", out var a) && a is string s && s.Length > 0 ? s : "llama";
        long ctx = 0;
        foreach (var k in new[] { $"{arch}.context_length", "general.context_length", "llama.context_length" })
        {
            if (meta.TryGetValue(k, out var cv) && Convert.ToInt64(cv) > 0)
            {
                ctx = Convert.ToInt64(cv);
                break;
            }
        }
        var quant = "";
        if (meta.TryGetValue("general.file_type", out var ft) && Quants.TryGetValue(Convert.ToInt32(ft), out var q))
            quant = q;

        return new GgufInfo
        {
            Version = ver,
            Architecture = arch,
            Name = meta.TryGetValue("general.name", out var nm) ? Convert.ToString(nm) ?? "" : "",
            Context = ctx,
            Quant = quant,
            ExpertCount = meta.TryGetValue($"{arch}.expert_count", out var ec) ? Convert.ToInt32(ec) : 0,
            BlockCount = meta.TryGetValue($"{arch}.block_count", out var bc) ? Convert.ToInt32(bc) : 0,
            Metadata = meta
        };
    }

    public static (Nvfp4Status Status, string Quant, string Arch) InspectNvfp4(string path)
    {
        try
        {
            using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs, Encoding.UTF8, true);
            if (fs.Length < 24 || Encoding.ASCII.GetString(br.ReadBytes(4)) != "GGUF")
                return (Nvfp4Status.Unknown, "", "");
            var ver = (int)br.ReadUInt32();
            if (ver < 2 || ver > 3) return (Nvfp4Status.Unknown, "", "");
            var tensorCount = br.ReadUInt64();
            var kvCount = br.ReadUInt64();
            var arch = "llama";
            var quant = "";
            for (ulong i = 0; i < kvCount; i++)
            {
                var key = ReadString(br);
                var type = br.ReadUInt32();
                if (key == "general.architecture" && type == 8) arch = ReadString(br);
                else if (key == "general.file_type" && type is 4 or 5 or 10 or 11)
                {
                    var val = Convert.ToInt32(ReadScalar(br, type));
                    if (Quants.TryGetValue(val, out var q)) quant = q;
                }
                else SkipValue(br, type);
            }

            var isNvfp4 = string.Equals(quant, "NVFP4", StringComparison.OrdinalIgnoreCase) ||
                          Path.GetFileName(path).Contains("nvfp4", StringComparison.OrdinalIgnoreCase);
            if (!isNvfp4) return (Nvfp4Status.NotNvfp4, quant, arch);

            var hasScale = false;
            var scan = Math.Min(tensorCount, 20000UL);
            for (ulong i = 0; i < scan; i++)
            {
                var name = ReadString(br);
                if (name.EndsWith(".scale", StringComparison.OrdinalIgnoreCase)) { hasScale = true; break; }
                var ndims = br.ReadUInt32();
                EnsureBytes(br, (long)ndims * 8 + 12);
                br.BaseStream.Seek((long)ndims * 8 + 12, SeekOrigin.Current);
            }
            return (hasScale ? Nvfp4Status.Ready : Nvfp4Status.MissingScales, quant, arch);
        }
        catch
        {
            return (Nvfp4Status.Unknown, "", "");
        }
    }

    private static void EnsureBytes(BinaryReader br, long len)
    {
        if (len < 0 || len > br.BaseStream.Length - br.BaseStream.Position)
            throw new EndOfStreamException("The GGUF file ended unexpectedly.");
    }

    private static string ReadString(BinaryReader br)
    {
        var len = (long)br.ReadUInt64();
        if (len > 1024 * 1024) throw new InvalidDataException("The GGUF metadata contains an oversized string.");
        EnsureBytes(br, len);
        return len == 0 ? "" : Encoding.UTF8.GetString(br.ReadBytes((int)len));
    }

    private static object ReadScalar(BinaryReader br, uint type) => type switch
    {
        0 => br.ReadByte(),
        1 => br.ReadSByte(),
        2 => br.ReadUInt16(),
        3 => br.ReadInt16(),
        4 => br.ReadUInt32(),
        5 => br.ReadInt32(),
        6 => br.ReadSingle(),
        7 => br.ReadByte() != 0,
        8 => ReadString(br),
        10 => br.ReadUInt64(),
        11 => br.ReadInt64(),
        12 => br.ReadDouble(),
        _ => throw new InvalidDataException($"Unknown GGUF metadata type {type}.")
    };

    private static void SkipValue(BinaryReader br, uint type)
    {
        if (FixedSizes.TryGetValue(type, out var sz))
        {
            EnsureBytes(br, sz);
            br.BaseStream.Seek(sz, SeekOrigin.Current);
            return;
        }
        switch (type)
        {
            case 8:
                var len = (long)br.ReadUInt64();
                EnsureBytes(br, len);
                br.BaseStream.Seek(len, SeekOrigin.Current);
                break;
            case 9:
                var elType = br.ReadUInt32();
                var count = (long)br.ReadUInt64();
                if (count < 0 || count > 50_000_000) throw new InvalidDataException("The GGUF metadata contains an oversized array.");
                if (FixedSizes.TryGetValue(elType, out var elSz))
                {
                    var total = elSz * count;
                    EnsureBytes(br, total);
                    br.BaseStream.Seek(total, SeekOrigin.Current);
                }
                else if (elType == 8)
                {
                    var st = br.BaseStream;
                    for (long i = 0; i < count; i++)
                    {
                        if (st.Length - st.Position < 8) throw new EndOfStreamException("The GGUF file ended unexpectedly.");
                        var sLen = (long)br.ReadUInt64();
                        if (sLen > 1024 * 1024 || sLen > st.Length - st.Position) throw new EndOfStreamException("The GGUF file ended unexpectedly.");
                        st.Seek(sLen, SeekOrigin.Current);
                    }
                }
                else
                {
                    for (long i = 0; i < count; i++) SkipValue(br, elType);
                }
                break;
            default:
                throw new InvalidDataException($"Unknown GGUF metadata type {type}.");
        }
    }
}
