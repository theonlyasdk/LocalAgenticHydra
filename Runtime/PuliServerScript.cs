// Deploys the shipped Loyal Puli 1.5 CUDA server and kernel scripts (scripts/puli_*.py).
using System.Reflection;
using System.Text;

namespace LocalAgenticHydra.Runtime;

public static class PuliServerScript
{
    public static readonly string[] ScriptNames =
    [
        "puli_server.py",
        "puli_cuda_kernels.py",
        "puli_cuda_graph.py",
        "puli_prefill.py",
        "puli_spec_lookup.py",
        "puli_dflash2.py"
    ];

    public static string ReadSource(string name = "puli_server.py")
    {
        var adjacent = Path.Combine(AppContext.BaseDirectory, "scripts", name);
        if (File.Exists(adjacent)) return File.ReadAllText(adjacent, Encoding.UTF8);

        var resName = $"LocalAgenticHydra.Scripts.{name}";
        var asm = typeof(PuliServerScript).Assembly;
        using var stream = asm.GetManifestResourceStream(resName)
            ?? throw new InvalidOperationException($"Shipped script resource '{resName}' was not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static string WriteScript(string destPath = null)
    {
        var serverPath = destPath ?? PuliLaunchHelper.ServerScriptPath;
        var dir = Path.GetDirectoryName(serverPath)!;
        Directory.CreateDirectory(dir);
        foreach (var name in ScriptNames)
        {
            var path = name == "puli_server.py" ? serverPath : Path.Combine(dir, name);
            var src = ReadSource(name);
            if (!File.Exists(path) || !string.Equals(File.ReadAllText(path, Encoding.UTF8), src, StringComparison.Ordinal))
                File.WriteAllText(path, src, new UTF8Encoding(false));
        }
        return serverPath;
    }
}
