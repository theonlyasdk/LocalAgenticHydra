// Display row view models for Hugging Face repositories, variants, and managed library items.
using LocalAgenticHydra.Gguf;
using LocalAgenticHydra.Hub;

namespace LocalAgenticHydra.Ui.Downloader;

public sealed class HubRepoRow
{
    public string Id { get; init; } = "";
    public bool Downloaded { get; set; }
    public string Name { get; init; } = "";
    public string Summary { get; init; } = "";
    public long Parameters { get; init; }
    public bool HasParameters { get; init; }
    public bool HasCreated { get; init; }
    public bool HasUpdated { get; init; }
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset Updated { get; init; }
    public string CreatedLabel { get; init; } = "";
    public string UpdatedLabel { get; init; } = "";
    public long Downloads { get; init; }
    public string Details { get; init; } = "";

    public static HubRepoRow FromRepo(HubRepo model, string modelRoot)
    {
        var segs = model.Id.Split('/');
        var pub = segs.Length > 1 ? segs[0] : "";
        var parms = model.Gguf?.Total > 0 ? model.Gguf.Total : model.Safetensors?.Total ?? 0;
        var sum = new List<string>();
        if (!string.IsNullOrEmpty(pub)) sum.Add(pub);
        if (parms >= 1e9) sum.Add($"{parms / 1e9:0.#}B params");
        else if (parms > 0) sum.Add($"{parms / 1e6:0.#}M params");

        var hasC = DateTimeOffset.TryParse(model.CreatedAt, out var cDt);
        var hasU = DateTimeOffset.TryParse(model.LastModified, out var uDt);
        var cLbl = hasC ? $"Created {cDt:MMM d, yyyy}" : "";
        var uLbl = hasU ? $"Updated {uDt:MMM d, yyyy}" : "";

        var downloaded = false;
        var hfRoot = Path.Combine(modelRoot, "HuggingFace");
        if (Directory.Exists(hfRoot) && model.Siblings != null)
        {
            var invalid = Path.GetInvalidFileNameChars();
            foreach (var f in model.Siblings)
            {
                var name = (f.Rfilename ?? "").Split('/')[^1];
                if (!name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || GgufValidator.AuxiliaryPattern.IsMatch(name) ||
                    name.IndexOfAny(invalid) >= 0 || name.Length > 255) continue;
                var dir = HubClient.GetDownloadPath(modelRoot, model.Id, f.Rfilename);
                if (File.Exists(Path.Combine(dir, name))) { downloaded = true; break; }
            }
        }

        return new HubRepoRow
        {
            Id = model.Id,
            Downloaded = downloaded,
            Name = segs[^1],
            Summary = string.Join(" / ", sum),
            Parameters = parms,
            HasParameters = parms > 0,
            HasCreated = hasC,
            HasUpdated = hasU,
            Created = cDt,
            Updated = uDt,
            CreatedLabel = cLbl,
            UpdatedLabel = uLbl,
            Downloads = model.Downloads,
            Details = string.Join(Environment.NewLine, new[] { model.Id, cLbl, uLbl, $"{model.Downloads:N0} downloads" }.Where(s => !string.IsNullOrEmpty(s)))
        };
    }
}

public sealed class LibraryRow
{
    public ModelEntry Entry { get; init; }
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public string Info { get; init; } = "";
    public bool CanLocate { get; init; }
    public bool CanRemove { get; init; }
    public bool CanRedownload { get; init; }
    public string RemoveLabel { get; init; } = "";
}
