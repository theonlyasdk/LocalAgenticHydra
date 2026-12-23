// Models for Hugging Face repositories, GGUF variants, download records, and memory budgets.
using System.Text.Json.Serialization;

namespace LocalAgenticHydra.Hub;

public sealed class HubFile
{
    [JsonPropertyName("rfilename")] public string Rfilename { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("lfs")] public HubLfs Lfs { get; set; }
}

public sealed class HubLfs
{
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
}

public sealed class HubCount
{
    [JsonPropertyName("total")] public long Total { get; set; }
}

public sealed class HubRepo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("sha")] public string Sha { get; set; } = "";
    [JsonPropertyName("private")] public bool Private { get; set; }
    [JsonPropertyName("gated")] public bool Gated { get; set; }
    [JsonPropertyName("downloads")] public long Downloads { get; set; }
    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("lastModified")] public string LastModified { get; set; } = "";
    [JsonPropertyName("gguf")] public HubCount Gguf { get; set; }
    [JsonPropertyName("safetensors")] public HubCount Safetensors { get; set; }
    [JsonPropertyName("siblings")] public List<HubFile> Siblings { get; set; } = new();
}

public sealed record MemoryBudget(long? Ram, long? Gpu, bool UseCuda);

public sealed class HubVariant
{
    public string Name { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string SizeLabel { get; set; } = "";
    public string MemoryLabel { get; set; } = "";
    public string Fit { get; set; } = "Unknown";
    public bool Downloaded { get; set; }
    public long Bytes { get; set; }
    public List<HubFile> Files { get; set; } = new();
    public string Destination { get; set; } = "";
    public string EntryPath { get; set; } = "";
}

public sealed class HubDownloadRecord
{
    public string Repo { get; set; } = "";
    public string Revision { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public List<HubFile> Files { get; set; } = new();
}

public sealed class HubInstallPayload
{
    public string Repo { get; set; } = "";
    public string Revision { get; set; } = "";
    public bool Reinstall { get; set; }
    public HubVariant Variant { get; set; } = new();
}

public sealed class TransferProgress
{
    private long _bytes;
    public long Bytes { get => Interlocked.Read(ref _bytes); set => Interlocked.Exchange(ref _bytes, value); }
    public void AddBytes(long delta) => Interlocked.Add(ref _bytes, delta);
    public int Part { get; set; }
    public int Streams { get; set; }
    public bool Verifying { get; set; }
}
