// Automated unit tests for LocalModelChat C# core, GGUF, runtime, Markdown, highlighter, and virtualizer.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using LocalModelChat.Chat;
using LocalModelChat.Core;
using LocalModelChat.Gguf;
using LocalModelChat.Runtime;
using LocalModelChat.Tools;
using LocalModelChat.Ui.Helpers;

namespace LocalModelChat.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static string _temp = "";

    [STAThread]
    private static int Main()
    {
        _temp = Path.Combine(Path.GetTempPath(), $"LocalModelChatCsTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_temp);
        try
        {
            RunSuite();
        }
        finally
        {
            try { Directory.Delete(_temp, true); } catch { /* Best effort. */ }
        }
        Console.WriteLine($"\n{_passed} passed, {_failed} failed.");
        return _failed > 0 ? 1 : 0;
    }

    private static void RunSuite()
    {
        Console.WriteLine("Core helpers");
        Test("app version is semantic", () => True(System.Text.RegularExpressions.Regex.IsMatch(AppPaths.AppVersion, @"^\d+\.\d+\.\d+$")));
        Test("quotes single argument with spaces", () => Eq("\"two words\"", ProcessArgs.Quote("two words")));
        Test("leaves simple argument alone", () => Eq("plain", ProcessArgs.Quote("plain")));
        Test("quotes empty argument", () => Eq("\"\"", ProcessArgs.Quote("")));
        Test("escapes embedded quotes", () => Eq("\"say \\\"hi\\\"\"", ProcessArgs.Quote("say \"hi\"")));
        Test("doubles trailing backslash before closing quote", () => Eq("\"C:\\path with space\\\\\"", ProcessArgs.Quote(@"C:\path with space\")));
        Test("joins argument list", () => Eq("\"a b\" c", ProcessArgs.Join(["a b", "c"])));
        Test("formats disk page usage", () => Eq("2.0 / 8.0 GiB (25%)", AppPaths.FormatPageUsage(25, 8L << 30)));
        Test("clamps disk page usage", () => Eq("8.0 / 8.0 GiB (100%)", AppPaths.FormatPageUsage(140, 8L << 30)));

        Console.WriteLine("Settings & DPAPI");
        Test("merges saved settings over defaults", () =>
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"ReplyTokens":4096,"ServerModels":["z"],"Unknown":"x"}""");
            var m = SettingsStore.Merge(new AppSettings(), raw);
            Eq(4096, m.ReplyTokens);
            Eq("z", m.ServerModels[0]);
            True(m.AutoTitles);
        });
        Test("normalizes valid server URL", () => Eq("http://127.0.0.1:11434/v1", SettingsStore.ResolveServerUrl("http://127.0.0.1:11434/v1/")));
        Test("rejects invalid server URLs", () =>
        {
            Throws(() => SettingsStore.ResolveServerUrl("ftp://example.com/v1"));
            Throws(() => SettingsStore.ResolveServerUrl("http://user:pass@example.com/v1"));
            Throws(() => SettingsStore.ResolveServerUrl("http://example.com/v1?x=1"));
        });
        Test("round-trips DPAPI secret", () =>
        {
            var enc = SettingsStore.ProtectSecret("sk-test-12345");
            True(enc.Length > 10 && enc != "sk-test-12345");
            Eq("sk-test-12345", SettingsStore.UnprotectSecret(enc));
        });

        Console.WriteLine("GGUF metadata & validation");
        var ggufDir = Path.Combine(_temp, "gguf");
        Directory.CreateDirectory(ggufDir);
        var metaPath = Path.Combine(ggufDir, "metadata.gguf");
        WriteGguf(metaPath, SampleMeta());

        Test("reads metadata and skips arrays", () =>
        {
            var (ver, meta) = GgufReader.ReadMetadata(metaPath);
            Eq(3, ver);
            Eq("llama", meta["general.architecture"]);
            Eq("Test Model", meta["general.name"]);
            Eq((uint)131072, meta["llama.context_length"]);
        });
        Test("extracts model info", () =>
        {
            var info = GgufReader.GetInfo(metaPath);
            Eq("llama", info.Architecture);
            Eq("Test Model", info.Name);
            Eq("Q4_K_M", info.Quant);
            Eq(8, info.ExpertCount);
            Eq(32, info.BlockCount);
            Eq(131072L, info.Context);
        });
        Test("rejects non-GGUF and unsupported version", () =>
        {
            var bad = Path.Combine(ggufDir, "bad.gguf");
            File.WriteAllText(bad, "plain text that is long enough");
            Throws(() => GgufReader.ReadMetadata(bad));
            var v4 = Path.Combine(ggufDir, "v4.gguf");
            WriteGguf(v4, SampleMeta(), 4);
            Throws(() => GgufReader.ReadMetadata(v4));
        });
        Test("validates shards and weight sizes", () =>
        {
            var sd = Path.Combine(_temp, "shards");
            Directory.CreateDirectory(sd);
            var s1 = Path.Combine(sd, "big-00001-of-00002.gguf");
            var s2 = Path.Combine(sd, "big-00002-of-00002.gguf");
            WriteHeader(s1);
            WriteHeader(s2);
            Eq("big-00001-of-00002.gguf", GgufValidator.Confirm(s1).Name);
            Throws(() => GgufValidator.Confirm(s2));
            Eq(48L, GgufValidator.GetWeightBytes(new FileInfo(s1)));
        });
        Test("builds model entry and detects tuned Gemma", () =>
        {
            var e = ModelEntry.FromFile(new FileInfo(metaPath), ggufDir, metaPath);
            Eq("Gemma 4 26B A4B / Q4_K_M", e.Name);
            Eq("gemma-4-26b-a4b", e.Id);
            True(e.TunedGemma);
        });

        Console.WriteLine("Runtime & BasinKV");
        Test("returns BasinKV args for bin-basinkv Bonsai", () =>
        {
            var args = RuntimeResolver.GetBasinKvArgs(@"C:\rt\bin-basinkv\llama-server.exe", @"C:\m\Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf");
            Eq(11, args.Length);
            Eq("--oasiskv", args[0]);
            Eq("BasinKV", RuntimeResolver.GetBrand(@"C:\rt\bin-basinkv\llama-server.exe", @"C:\m\Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf", "CUDA0", false));
            Eq("llama.cpp", RuntimeResolver.GetBrand(@"C:\rt\bin-basinkv\llama-server.exe", @"C:\m\Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf", "none", false));
            Eq("llama.cpp", RuntimeResolver.GetBrand(@"C:\rt\bin-basinkv\llama-server.exe", @"C:\m\Ternary-Bonsai-2.5-27B-PTQ1_0-mtp.gguf", "CUDA0", true));
        });
        Test("kills attached process when job closes", () =>
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul") { CreateNoWindow = true, UseShellExecute = false })!;
            using (var job = new ProcessJob()) job.Attach(p);
            True(p.WaitForExit(3000));
        });

        Console.WriteLine("Chat rendering");
        Test("reuses frozen brushes", () =>
        {
            var b1 = MarkdownParser.GetBrush("#2B3848");
            var b2 = MarkdownParser.GetBrush("#2B3848");
            True(b1.IsFrozen);
            True(ReferenceEquals(b1, b2));
        });
        Test("parses Markdown blocks", () =>
        {
            var doc = MessageRenderer.BuildDocument("# Title\n\nA **bold** line with `code`.\n\n- one\n- two\n\n| A | B |\n| --- | --- |\n| 1 | 2 |\n\n```csharp\nint x = 1;\n```");
            True(doc.Blocks.Count >= 4);
        });
        Test("estimates MaxWidth without shaping", () =>
        {
            var w = MarkdownParser.EstimateMaxWidth("Hello world");
            True(w > 50 && w < 300);
            True(double.IsPositiveInfinity(MarkdownParser.EstimateMaxWidth("```js\nconst x = 1;\n```")));
        });
        Test("finds safe incremental commit offsets", () =>
        {
            var s = "First para\n\nSecond para\n";
            Eq(s.IndexOf("Second para", StringComparison.Ordinal), MarkdownParser.FindCommitOffset(s));
            var open = "Intro\n\n```js\nconst x = 1;\n\nstill in fence\n";
            Eq(open.IndexOf("```js", StringComparison.Ordinal), MarkdownParser.FindCommitOffset(open));
        });
        Test("preserves committed blocks across tail updates", () =>
        {
            var doc = MessageRenderer.BuildDocument("");
            var cLen = 0;
            var cBlk = 0;
            MessageRenderer.UpdateTail(doc, "First para\n\n", ref cLen, ref cBlk);
            var first = doc.Blocks.FirstBlock;
            True(cBlk >= 1);
            MessageRenderer.UpdateTail(doc, "First para\n\nSecond streaming", ref cLen, ref cBlk);
            True(ReferenceEquals(first, doc.Blocks.FirstBlock));
        });
        Test("caps SyntaxHighlighter on oversized blocks", () =>
        {
            var big = string.Concat(Enumerable.Repeat("x = 1; ", 2000));
            True(!SyntaxHighlighter.ShouldHighlight(big));
            var tb = new TextBlock();
            SyntaxHighlighter.AddHighlightedRuns(tb.Inlines, big, "js");
            Eq(1, tb.Inlines.Count);
        });
        Test("virtualizer prefix sums and binary search are exact", () =>
        {
            var virt = new ChatVirtualizer(new StackPanel(), new ScrollViewer(), (t, _) => new TextBlock { Text = t.Content });
            var turns = new[] { new ChatTurn { Content = "a" }, new ChatTurn { Content = "b" }, new ChatTurn { Content = "c" }, new ChatTurn { Content = "d" }, new ChatTurn { Content = "e" } };
            virt.SetTurns(turns, new Conversation());
            double[] hs = [80, 120, 60, 200, 90];
            for (var i = 0; i < hs.Length; i++) virt.SetHeight(i, hs[i], true);
            virt.SyncPrefix();
            Eq(550.0, virt.Prefix[5]);
            Eq(0, virt.FindIndex(0));
            Eq(1, virt.FindIndex(80));
            Eq(3, virt.FindIndex(270));
            Eq(4, virt.FindIndex(500));
            virt.SetHeight(1, 150, true);
            virt.SyncPrefix();
            Eq(580.0, virt.Prefix[5]);
            Eq(230.0, virt.Prefix[2]);
            virt.Clear();
            Eq(0, virt.Count);
        });
        Test("SmoothScroll tolerates AdjustOffset when idle", () =>
        {
            SmoothScroll.AdjustOffset(new ScrollViewer(), 42);
        });

        Console.WriteLine("Tools & guardrails");
        var wsDir = Path.Combine(_temp, "workspace");
        Directory.CreateDirectory(wsDir);
        Test("WorkspaceGuard blocks traversal, absolute, sensitive, and executable writes", () =>
        {
            Throws(() => WorkspaceGuard.ResolvePath(wsDir, "../escape.txt"));
            Throws(() => WorkspaceGuard.ResolvePath(wsDir, @"C:\Windows\System32\cmd.exe"));
            Throws(() => WorkspaceGuard.ResolvePath(wsDir, @"\\server\share\a.txt"));
            Throws(() => WorkspaceGuard.ResolvePath(wsDir, ".env", allowWrite: true));
            Throws(() => WorkspaceGuard.ResolvePath(wsDir, "payload.exe", allowWrite: true));
            Throws(() => WorkspaceGuard.ResolvePath(wsDir, "script.ps1", allowWrite: true));
            var ok = WorkspaceGuard.ResolvePath(wsDir, "notes/hello.txt", allowWrite: true);
            True(ok.StartsWith(wsDir, StringComparison.OrdinalIgnoreCase));
        });
        Test("WorkspaceGuard blocks private/loopback/non-http URLs", () =>
        {
            Throws(() => WorkspaceGuard.ValidatePublicUrl("file:///C:/Windows/win.ini"));
            Throws(() => WorkspaceGuard.ValidatePublicUrl("http://127.0.0.1:8080/api"));
            Throws(() => WorkspaceGuard.ValidatePublicUrl("http://localhost:1234/v1"));
            Throws(() => WorkspaceGuard.ValidatePublicUrl("http://192.168.1.1/admin"));
            Throws(() => WorkspaceGuard.ValidatePublicUrl("http://10.0.0.5/internal"));
            Eq("example.com", WorkspaceGuard.ValidatePublicUrl("https://example.com/page").Host);
        });
        Test("ChatTools create, read, edit, list, and delete inside workspace", () =>
        {
            var cRes = ChatTools.ExecuteAsync(new ToolCall { Id = "1", Name = "create_file", Arguments = "{\"path\":\"sub/a.txt\",\"content\":\"hello world\"}" }, wsDir, (_, _) => true, CancellationToken.None).GetAwaiter().GetResult();
            True(cRes.Ok);
            var rRes = ChatTools.ExecuteAsync(new ToolCall { Id = "2", Name = "read_file", Arguments = "{\"path\":\"sub/a.txt\"}" }, wsDir, null, CancellationToken.None).GetAwaiter().GetResult();
            True(rRes.Ok && rRes.Content.Contains("hello world"));
            var eRes = ChatTools.ExecuteAsync(new ToolCall { Id = "3", Name = "edit_file", Arguments = "{\"path\":\"sub/a.txt\",\"target\":\"world\",\"replacement\":\"tools\"}" }, wsDir, (_, _) => true, CancellationToken.None).GetAwaiter().GetResult();
            True(eRes.Ok);
            var r2 = ChatTools.ExecuteAsync(new ToolCall { Id = "4", Name = "read_file", Arguments = "{\"path\":\"sub/a.txt\"}" }, wsDir, null, CancellationToken.None).GetAwaiter().GetResult();
            True(r2.Content.Contains("hello tools"));
            var lRes = ChatTools.ExecuteAsync(new ToolCall { Id = "5", Name = "list_files", Arguments = "{}" }, wsDir, null, CancellationToken.None).GetAwaiter().GetResult();
            True(lRes.Ok && lRes.Content.Contains("sub/a.txt"));
            var dRes = ChatTools.ExecuteAsync(new ToolCall { Id = "6", Name = "delete_file", Arguments = "{\"path\":\"sub/a.txt\"}" }, wsDir, (_, _) => true, CancellationToken.None).GetAwaiter().GetResult();
            True(dRes.Ok && !File.Exists(Path.Combine(wsDir, "sub", "a.txt")));
        });
    }

    private static void Test(string name, Action body)
    {
        try { body(); _passed++; Console.WriteLine($"  PASS  {name}"); }
        catch (Exception ex) { _failed++; Console.WriteLine($"  FAIL  {name}\n        {ex.Message}"); }
    }

    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected [{expected}] but got [{actual}].");
    }

    private static void True(bool cond, string msg = "Condition was false.") { if (!cond) throw new Exception(msg); }

    private static void Throws(Action body)
    {
        try { body(); }
        catch { return; }
        throw new Exception("Expected an exception, but none was thrown.");
    }

    private static void WriteHeader(string path)
    {
        var buf = new byte[24];
        Encoding.ASCII.GetBytes("GGUF").CopyTo(buf, 0);
        File.WriteAllBytes(path, buf);
    }

    private static (string Key, uint Type, object Val)[] SampleMeta() =>
    [
        ("general.architecture", 8, "llama"),
        ("general.name", 8, "Test Model"),
        ("general.file_type", 4, (uint)15),
        ("llama.context_length", 4, (uint)131072),
        ("llama.expert_count", 4, (uint)8),
        ("llama.block_count", 4, (uint)32),
        ("tokenizer.ggml.tokens", 9, new[] { "a", "b", "c" })
    ];

    private static void WriteGguf(string path, (string Key, uint Type, object Val)[] meta, uint ver = 3)
    {
        using var bw = new BinaryWriter(File.Create(path), Encoding.UTF8);
        bw.Write(Encoding.ASCII.GetBytes("GGUF"));
        bw.Write(ver);
        bw.Write(0UL);
        bw.Write((ulong)meta.Length);
        foreach (var (k, t, v) in meta)
        {
            WriteStr(bw, k);
            bw.Write(t);
            switch (t)
            {
                case 4: bw.Write((uint)v); break;
                case 8: WriteStr(bw, (string)v); break;
                case 9:
                    var arr = (string[])v;
                    bw.Write(8U);
                    bw.Write((ulong)arr.Length);
                    foreach (var s in arr) WriteStr(bw, s);
                    break;
            }
        }
    }

    private static void WriteStr(BinaryWriter bw, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        bw.Write((ulong)b.Length);
        bw.Write(b);
    }
}
