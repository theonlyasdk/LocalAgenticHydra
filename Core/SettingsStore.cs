// Atomic JSON settings persistence, URL validation, and DPAPI secret encryption.
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LocalAgenticHydra.Core;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static (AppSettings Settings, string Issue) Load(string path = null)
    {
        var file = path ?? AppPaths.SettingsPath;
        var def = new AppSettings();
        if (!File.Exists(file)) return (def, "");
        try
        {
            var raw = File.ReadAllText(file);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(raw);
            return (Merge(def, loaded), "");
        }
        catch
        {
            return (def, "Saved settings could not be read. Defaults are in use.");
        }
    }

    public static AppSettings Merge(AppSettings def, Dictionary<string, JsonElement> loaded)
    {
        var res = def.Clone();
        if (loaded == null) return res;

        string Str(string k, string cur) =>
            loaded.TryGetValue(k, out var el) && el.ValueKind != JsonValueKind.Null
                ? el.ValueKind == JsonValueKind.String ? el.GetString() ?? cur : el.ToString()
                : cur;

        int Int(string k, int cur) =>
            loaded.TryGetValue(k, out var el) && el.ValueKind != JsonValueKind.Null
                ? el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n) ? n
                    : int.TryParse(el.ToString(), out var p) ? p : cur
                : cur;

        bool Bool(string k, bool cur) =>
            loaded.TryGetValue(k, out var el) && el.ValueKind != JsonValueKind.Null
                ? el.ValueKind == JsonValueKind.True || (el.ValueKind != JsonValueKind.False && bool.TryParse(el.ToString(), out var b) && b)
                : cur;

        res.RuntimeSource = Str(nameof(AppSettings.RuntimeSource), res.RuntimeSource);
        res.RuntimePath = Str(nameof(AppSettings.RuntimePath), res.RuntimePath);
        res.RuntimeDevice = Str(nameof(AppSettings.RuntimeDevice), res.RuntimeDevice);
        res.RuntimePackage = Str(nameof(AppSettings.RuntimePackage), res.RuntimePackage);
        res.ChatServer = Str(nameof(AppSettings.ChatServer), res.ChatServer);
        res.ServerUrl = Str(nameof(AppSettings.ServerUrl), res.ServerUrl);
        res.ServerModel = Str(nameof(AppSettings.ServerModel), res.ServerModel);
        res.ServerSecret = Str(nameof(AppSettings.ServerSecret), res.ServerSecret);
        res.LastModelPath = Str(nameof(AppSettings.LastModelPath), res.LastModelPath);
        res.ModelRoot = Str(nameof(AppSettings.ModelRoot), res.ModelRoot);
        res.TunedModelPath = Str(nameof(AppSettings.TunedModelPath), res.TunedModelPath);
        res.ReplyTokens = Int(nameof(AppSettings.ReplyTokens), res.ReplyTokens);
        res.Temperature = Str(nameof(AppSettings.Temperature), res.Temperature);
        res.AutoTitles = Bool(nameof(AppSettings.AutoTitles), res.AutoTitles);
        res.TokenFade = Bool(nameof(AppSettings.TokenFade), res.TokenFade);
        res.HidePartialMarkdown = Bool(nameof(AppSettings.HidePartialMarkdown), res.HidePartialMarkdown);
        res.SmoothScroll = Bool(nameof(AppSettings.SmoothScroll), res.SmoothScroll);
        res.EnableTools = Bool(nameof(AppSettings.EnableTools), res.EnableTools);
        res.AllowWebFetch = Bool(nameof(AppSettings.AllowWebFetch), res.AllowWebFetch);
        res.ToolsWorkspace = Str(nameof(AppSettings.ToolsWorkspace), res.ToolsWorkspace);
        res.ChatAutoStart = Str(nameof(AppSettings.ChatAutoStart), res.ChatAutoStart);
        res.OpenChatOnLaunch = Str(nameof(AppSettings.OpenChatOnLaunch), res.OpenChatOnLaunch);
        res.ThinkingEffort = Str(nameof(AppSettings.ThinkingEffort), res.ThinkingEffort);
        res.SendShortcut = Str(nameof(AppSettings.SendShortcut), res.SendShortcut);
        res.ThinkingRandom = Bool(nameof(AppSettings.ThinkingRandom), res.ThinkingRandom);
        res.ThinkingPattern = Str(nameof(AppSettings.ThinkingPattern), res.ThinkingPattern);
        res.ToolCallDensity = Str(nameof(AppSettings.ToolCallDensity), res.ToolCallDensity);
        res.ToolPermissionMode = Str(nameof(AppSettings.ToolPermissionMode), res.ToolPermissionMode);
        res.EnableShellTool = Bool(nameof(AppSettings.EnableShellTool), res.EnableShellTool);
        res.ToolProfile = Str(nameof(AppSettings.ToolProfile), res.ToolProfile);
        res.ShellTimeoutSeconds = Int(nameof(AppSettings.ShellTimeoutSeconds), res.ShellTimeoutSeconds);
        res.DefaultContext = Str(nameof(AppSettings.DefaultContext), res.DefaultContext);
        res.DefaultThreads = Str(nameof(AppSettings.DefaultThreads), res.DefaultThreads);
        res.DefaultBatch = Str(nameof(AppSettings.DefaultBatch), res.DefaultBatch);
        res.DefaultHeadroom = Str(nameof(AppSettings.DefaultHeadroom), res.DefaultHeadroom);
        res.DefaultLan = Bool(nameof(AppSettings.DefaultLan), res.DefaultLan);

        if (loaded.TryGetValue(nameof(AppSettings.ServerModels), out var arr) && arr.ValueKind == JsonValueKind.Array)
            res.ServerModels = arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();

        return res;
    }

    public static void Save(AppSettings cfg, string path = null)
    {
        var file = path ?? AppPaths.SettingsPath;
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(cfg, JsonOpts);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            if (File.Exists(file)) File.Replace(tmp, file, null);
            else File.Move(tmp, file);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public static string ResolveServerUrl(string raw)
    {
        if (!Uri.TryCreate((raw ?? "").Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException("Enter an HTTP or HTTPS API base URL, such as http://127.0.0.1:11434/v1.");
        }
        return uri.AbsoluteUri.TrimEnd('/');
    }

    // Matches PowerShell ConvertFrom-SecureString (DPAPI CurrentUser hex blob over UTF-16LE bytes).
    public static string ProtectSecret(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var src = Encoding.Unicode.GetBytes(plain);
        var enc = Dpapi.Protect(src);
        return Convert.ToHexString(enc).ToLowerInvariant();
    }

    public static string UnprotectSecret(string hex)
    {
        if (string.IsNullOrEmpty(hex)) return "";
        try
        {
            var enc = Convert.FromHexString(hex.Trim());
            var dec = Dpapi.Unprotect(enc);
            return Encoding.Unicode.GetString(dec);
        }
        catch
        {
            return "";
        }
    }

    private static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob inBlob, string desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob outBlob);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob inBlob, IntPtr desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob outBlob);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr h);

        public static byte[] Protect(byte[] data) => Transform(data, true);
        public static byte[] Unprotect(byte[] data) => Transform(data, false);

        private static byte[] Transform(byte[] data, bool protect)
        {
            var inBuf = Marshal.AllocHGlobal(data.Length);
            var outBlob = new DataBlob();
            try
            {
                Marshal.Copy(data, 0, inBuf, data.Length);
                var inBlob = new DataBlob { Size = data.Length, Data = inBuf };
                var ok = protect
                    ? CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob);
                if (!ok) throw new InvalidOperationException($"DPAPI failed ({Marshal.GetLastWin32Error()}).");
                var res = new byte[outBlob.Size];
                Marshal.Copy(outBlob.Data, res, 0, outBlob.Size);
                return res;
            }
            finally
            {
                Marshal.FreeHGlobal(inBuf);
                if (outBlob.Data != IntPtr.Zero) LocalFree(outBlob.Data);
            }
        }
    }
}
