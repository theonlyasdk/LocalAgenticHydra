// Automated unit tests for LocalAgenticHydra C# core, GGUF, runtime, Markdown, highlighter, and virtualizer.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Tools;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static string _temp = "";

    [STAThread]
    private static int Main()
    {
        _temp = Path.Combine(Path.GetTempPath(), $"LocalAgenticHydraCsTests-{Guid.NewGuid():N}");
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
        Test("SettingsStore persists ToolPermissionMode", () =>
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"ToolPermissionMode":"WorkspaceAuto"}""");
            var m = SettingsStore.Merge(new AppSettings(), raw);
            Eq("WorkspaceAuto", m.ToolPermissionMode);
        });
        Test("WorkspaceGuard blocks 0.x, CGNAT, and IPv6 ULA addresses", () =>
        {
            True(WorkspaceGuard.IsPrivateOrReserved(System.Net.IPAddress.Parse("0.1.2.3")));
            True(WorkspaceGuard.IsPrivateOrReserved(System.Net.IPAddress.Parse("100.64.0.1")));
            True(WorkspaceGuard.IsPrivateOrReserved(System.Net.IPAddress.Parse("fd00::1")));
            True(!WorkspaceGuard.IsPrivateOrReserved(System.Net.IPAddress.Parse("8.8.8.8")));
        });
        Test("ChatClient.ReadToolCalls handles null index, object args, repeated names, and negative index", () =>
        {
            var calls = new List<ToolCall>();
            using (var d1 = JsonDocument.Parse("""[{"index":null,"id":"c1","function":{"name":"web_search","arguments":{"query":"hello"}}}]"""))
                ChatClient.ReadToolCalls(d1.RootElement, calls);
            Eq(1, calls.Count);
            Eq("c1", calls[0].Id);
            Eq("web_search", calls[0].Name);
            True(calls[0].Arguments.Contains("hello"));

            using (var d2 = JsonDocument.Parse("""[{"index":-1,"id":"c1","function":{"name":"web_search","arguments":""}}]"""))
                ChatClient.ReadToolCalls(d2.RootElement, calls);
            Eq(1, calls.Count);
            Eq("web_search", calls[0].Name);
        });
        Test("ChatClient.ReadToolCalls handles fragmented deltas without index", () =>
        {
            var calls = new List<ToolCall>();
            using (var d1 = JsonDocument.Parse("""[{"id":"a1","function":{"name":"read_file","arguments":"{\"pa"}} ]"""))
                ChatClient.ReadToolCalls(d1.RootElement, calls);
            using (var d2 = JsonDocument.Parse("""[{"function":{"arguments":"th\":\"x.txt\"}"}}]"""))
                ChatClient.ReadToolCalls(d2.RootElement, calls);
            using (var d3 = JsonDocument.Parse("""[{"id":"a2","function":{"name":"list_files","arguments":"{}"}}]"""))
                ChatClient.ReadToolCalls(d3.RootElement, calls);
            Eq(2, calls.Count);
            Eq("read_file", calls[0].Name);
            Eq("{\"path\":\"x.txt\"}", calls[0].Arguments);
            Eq("list_files", calls[1].Name);
        });
        Test("ChatTools handles CRLF/LF edits, rejects ambiguous targets, and reports invalid JSON", () =>
        {
            var crlf = Path.Combine(wsDir, "crlf.txt");
            File.WriteAllText(crlf, "alpha\r\nbeta\r\ngamma\r\n");
            var eOk = ChatTools.ExecuteAsync(new ToolCall { Id = "c1", Name = "edit_file", Arguments = JsonSerializer.Serialize(new { path = "crlf.txt", target = "alpha\nbeta", replacement = "alpha\nBETA" }) }, wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(eOk.Ok && File.ReadAllText(crlf).Contains("alpha\r\nBETA\r\n"));

            var dup = Path.Combine(wsDir, "dup.txt");
            File.WriteAllText(dup, "same\nmid\nsame\n");
            var eDup = ChatTools.ExecuteAsync(new ToolCall { Id = "c2", Name = "edit_file", Arguments = JsonSerializer.Serialize(new { path = "dup.txt", target = "same", replacement = "diff" }) }, wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(!eDup.Ok && eDup.Content.Contains("multiple locations", StringComparison.OrdinalIgnoreCase));

            var badJson = ChatTools.ExecuteAsync(new ToolCall { Id = "c3", Name = "create_file", Arguments = "{\"path\":\"a.txt\",\"content\":\"cut off" }, wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(!badJson.Ok && badJson.Content.Contains("invalid JSON", StringComparison.OrdinalIgnoreCase));
        });
        Test("ChatTools ListFiles skips .git, node_modules, bin, obj", () =>
        {
            var listWs = Path.Combine(_temp, "listws");
            Directory.CreateDirectory(Path.Combine(listWs, ".git", "objects"));
            Directory.CreateDirectory(Path.Combine(listWs, "node_modules", "pkg"));
            Directory.CreateDirectory(Path.Combine(listWs, "bin", "Debug"));
            Directory.CreateDirectory(Path.Combine(listWs, "obj", "Debug"));
            Directory.CreateDirectory(Path.Combine(listWs, "src"));
            File.WriteAllText(Path.Combine(listWs, ".git", "objects", "x"), "1");
            File.WriteAllText(Path.Combine(listWs, "node_modules", "pkg", "index.js"), "1");
            File.WriteAllText(Path.Combine(listWs, "src", "main.cs"), "1");
            var res = ChatTools.ExecuteAsync(new ToolCall { Id = "l1", Name = "list_files", Arguments = "{}" }, listWs, null, CancellationToken.None).GetAwaiter().GetResult();
            True(res.Ok);
            True(res.Content.Contains("src/main.cs"));
            True(!res.Content.Contains(".git"));
            True(!res.Content.Contains("node_modules"));
            True(!res.Content.Contains("bin/"));
            True(!res.Content.Contains("obj/"));
        });
        Test("ChatTools ReadOnly blocks write and download tools", () =>
        {
            var r1 = ChatTools.ExecuteAsync(
                new ToolCall { Id = "ro1", Name = "create_file", Arguments = "{\"path\":\"x.txt\",\"content\":\"hi\"}" },
                wsDir, (_, _) => true, CancellationToken.None, "ReadOnly").GetAwaiter().GetResult();
            True(!r1.Ok && r1.Content.Contains("Read Only", StringComparison.OrdinalIgnoreCase));

            var r2 = ChatTools.ExecuteAsync(
                new ToolCall { Id = "ro2", Name = "download_url", Arguments = "{\"url\":\"https://example.com/a.txt\",\"path\":\"a.txt\"}" },
                wsDir, (_, _) => true, CancellationToken.None, "ReadOnly").GetAwaiter().GetResult();
            True(!r2.Ok && r2.Content.Contains("Read Only", StringComparison.OrdinalIgnoreCase));
        });
        Test("ChatStreamingController strips tool and thought fences and extracts Windows partial paths", () =>
        {
            var stripped = LocalAgenticHydra.Ui.Chat.ChatStreamingController.StripToolAndThoughtFences(
                "Intro\n```tool\n{\"id\":\"1\"}\n```\n```thought\n{\"id\":\"t1\",\"text\":\"hi\"}\n```\nFinal answer");
            True(stripped.Contains("Intro") && stripped.Contains("Final answer"));
            True(!stripped.Contains("```tool") && !stripped.Contains("```thought"));

            var p = LocalAgenticHydra.Ui.Chat.ChatStreamingController.ExtractPartialArg("{\"path\":\"C:\\\\Users\\\\Me\\\\notes.txt");
            Eq(@"C:\Users\Me\notes.txt", p);
        });
        Test("ChatStreamingController ApplyFinalToolPayloads replaces both tool and thought cards", () =>
        {
            var map = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
            map["c1"] = "{\"id\":\"c1\",\"name\":\"read_file\",\"status\":\"ok\",\"detail\":\"12 lines\"}";
            map["t1"] = "{\"id\":\"t1\",\"status\":\"done\",\"seconds\":1.2,\"text\":\"checked\"}";
            var src = "```tool\n{\"id\":\"c1\",\"status\":\"running\"}\n```\n```thought\n{\"id\":\"t1\",\"status\":\"thinking\"}\n```";
            var outMd = LocalAgenticHydra.Ui.Chat.ChatStreamingController.ApplyFinalToolPayloads(src, map);
            True(outMd.Contains("\"status\":\"ok\"") && outMd.Contains("\"status\":\"done\""));
            True(!outMd.Contains("\"running\"") && !outMd.Contains("\"thinking\""));
        });
        Test("ToolProgressHub and ThoughtProgressHub retain latest snapshots for late subscribers", () =>
        {
            ToolProgressHub.Clear();
            ThoughtProgressHub.Clear();
            ToolProgressHub.Report("cid", 0.5, "Halfway", "a.txt");
            ToolProgressHub.Complete("cid", true, "Done ok");
            True(ToolProgressHub.TryGetLatest("cid", out var ts) && ts.DoneOk == true && ts.Arg == "a.txt" && ts.Detail == "Done ok");
            ThoughtProgressHub.Report("tid", 2.5, "reasoning", true);
            True(ThoughtProgressHub.TryGetLatest("tid", out var th) && th.Done && th.Text == "reasoning");
            ToolProgressHub.Clear();
            ThoughtProgressHub.Clear();
        });
        Test("UpdateTail preserves committedBlocks with consecutive tool cards", () =>
        {
            var doc = MessageRenderer.BuildDocument("");
            var cLen = 0;
            var cBlk = 0;
            var s1 = "```tool\n{\"id\":\"1\",\"name\":\"read_file\",\"arg\":\"a\",\"status\":\"ok\"}\n```\n";
            MessageRenderer.UpdateTail(doc, s1, ref cLen, ref cBlk);
            Eq(cBlk, doc.Blocks.Count);
            var s2 = s1 + "```tool\n{\"id\":\"2\",\"name\":\"read_file\",\"arg\":\"b\",\"status\":\"ok\"}\n```\n\nNext paragraph";
            MessageRenderer.UpdateTail(doc, s2, ref cLen, ref cBlk);
            Eq(cBlk, doc.Blocks.Count - 1);
        });
        Test("SummarizeToolArg preserves path on truncated JSON and BuildDocument drops blank lines around cards", () =>
        {
            var tc = new ToolCall { Name = "create_file", Arguments = "{\"path\":\"homepage.html\",\"content\":\"<!DOCTYPE html>..." };
            Eq("homepage.html", LocalAgenticHydra.Ui.Chat.ChatStreamingController.SummarizeToolArg(tc));

            var doc = MessageRenderer.BuildDocument("\n```tool\n{\"id\":\"1\",\"name\":\"list_files\",\"status\":\"ok\"}\n```\n\n```tool\n{\"id\":\"2\",\"name\":\"create_file\",\"arg\":\"homepage.html\",\"status\":\"ok\"}\n```\n\n");
            Eq(2, doc.Blocks.Count);
            True(doc.Blocks.All(b => b is System.Windows.Documents.BlockUIContainer));
        });
        Test("ExtractPartialContent decodes streamed JSON content and stops cleanly on incomplete escapes", () =>
        {
            var raw = "{\"path\":\"index.html\",\"content\":\"<h1>Hi</h1>\\n<p>\\\"Yo\\\"</p>\\u0021\\";
            Eq("<h1>Hi</h1>\n<p>\"Yo\"</p>!", LocalAgenticHydra.Ui.Chat.ChatStreamingController.ExtractPartialContent(raw, "content"));

            var editRaw = "{\"path\":\"a.txt\",\"target\":\"x\",\"replacement\":\"line1\\nline2\"}";
            Eq("line1\nline2", LocalAgenticHydra.Ui.Chat.ChatStreamingController.ExtractPartialContent(editRaw, "replacement"));
        });
        Test("ToolPreviewHub retains latest preview snapshot for late subscribers", () =>
        {
            ToolPreviewHub.Clear();
            ToolPreviewHub.Report("p1", "<html>\n</html>", 14, 2, false);
            True(ToolPreviewHub.TryGetLatest("p1", out var snap) && !snap.Done && snap.LineCount == 2 && snap.TotalChars == 14);
            ToolPreviewHub.Clear();
        });
        Test("ChatTools repairs unescaped quotes/newlines in completed create_file JSON and rejects truncated ones", () =>
        {
            var broken = "{\"path\":\"page.html\",\"content\":\"<div class=\"card\">\nhello\\nworld</div>\"}";
            True(ChatTools.TryRepairCreateFileArgs(broken, out var rPath, out var rContent));
            Eq("page.html", rPath);
            Eq("<div class=\"card\">\nhello\nworld</div>", rContent);

            var truncated = "{\"path\":\"page.html\",\"content\":\"<html><body>cut off";
            True(!ChatTools.TryRepairCreateFileArgs(truncated, out _, out _));

            var res = ChatTools.ExecuteAsync(new ToolCall { Id = "rp1", Name = "create_file", Arguments = broken },
                wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(res.Ok && File.ReadAllText(Path.Combine(wsDir, "page.html")).Contains("<div class=\"card\">"));

            var noRepair = ChatTools.ExecuteAsync(new ToolCall { Id = "rp2", Name = "create_file", Arguments = broken.Replace("page.html", "page2.html") },
                wsDir, null, CancellationToken.None, "WorkspaceAuto", allowJsonRepair: false).GetAwaiter().GetResult();
            True(!noRepair.Ok);
        });
        Test("ChatTools append_file creates, appends, and is blocked in ReadOnly", () =>
        {
            var f = Path.Combine(wsDir, "chunked.html");
            var r1 = ChatTools.ExecuteAsync(new ToolCall { Id = "ap1", Name = "append_file", Arguments = "{\"path\":\"chunked.html\",\"content\":\"<html>\"}" },
                wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(r1.Ok && File.ReadAllText(f) == "<html>");

            var r2 = ChatTools.ExecuteAsync(new ToolCall { Id = "ap2", Name = "append_file", Arguments = "{\"file_path\":\"chunked.html\",\"text\":\"<body>hi</body></html>\"}" },
                wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(r2.Ok && File.ReadAllText(f) == "<html><body>hi</body></html>");

            var blocked = ChatTools.ExecuteAsync(new ToolCall { Id = "ap3", Name = "append_file", Arguments = "{\"path\":\"chunked.html\",\"content\":\"!\"}" },
                wsDir, null, CancellationToken.None, "ReadOnly").GetAwaiter().GetResult();
            True(!blocked.Ok && blocked.Content.Contains("Read Only"));
        });
        Test("ChatTools edit_file resists dumb-model mistakes (line prefixes, indent drift, aliases, line ranges, diagnostics)", () =>
        {
            var rel = "resilient.html";
            var full = Path.Combine(wsDir, rel);
            File.WriteAllText(full, "<div>\n    <p>alpha</p>\n    <p>beta</p>\n    <p>alpha</p>\n</div>\n", new UTF8Encoding(false));

            // 1. Multiple matches report exact line numbers.
            var dup = ChatTools.ExecuteAsync(new ToolCall
            {
                Id = "ed1", Name = "edit_file",
                Arguments = JsonSerializer.Serialize(new { path = rel, target = "<p>alpha</p>", replacement = "<p>gamma</p>" })
            }, wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(!dup.Ok && dup.Content.Contains("2") && dup.Content.Contains("4"));

            // 2. start_line/end_line narrows duplicate match and strips accidental 'N: ' prefixes.
            var narrowed = ChatTools.ExecuteAsync(new ToolCall
            {
                Id = "ed2", Name = "edit_file",
                Arguments = JsonSerializer.Serialize(new { file_path = rel, old_text = "4: <p>alpha</p>", new_text = "<p>FOUR</p>", start_line = 4, end_line = 4 })
            }, wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(narrowed.Ok, narrowed.Content);
            True(File.ReadAllText(full).Contains("    <p>FOUR</p>"));
            True(File.ReadAllText(full).Contains("    <p>alpha</p>"));

            // 3. Direct line-range replacement without target.
            var byLine = ChatTools.ExecuteAsync(new ToolCall
            {
                Id = "ed3", Name = "edit_file",
                Arguments = JsonSerializer.Serialize(new { path = rel, start_line = 3, end_line = 3, replacement = "    <p>BETA2</p>" })
            }, wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(byLine.Ok && File.ReadAllText(full).Contains("    <p>BETA2</p>"));

            // 4. Trimmed-line match with indentation drift + re-indent.
            var drift = ChatTools.ExecuteAsync(new ToolCall
            {
                Id = "ed4", Name = "edit_file",
                Arguments = JsonSerializer.Serialize(new { path = rel, target = "<p>BETA2</p>", replacement = "<p>BETA3</p>" })
            }, wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(drift.Ok && File.ReadAllText(full).Contains("    <p>BETA3</p>"));

            // 5. replace_all replaces every occurrence.
            var all = ChatTools.ExecuteAsync(new ToolCall
            {
                Id = "ed5", Name = "edit_file",
                Arguments = JsonSerializer.Serialize(new { path = rel, target = "p>", replacement = "span>", replace_all = true })
            }, wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(all.Ok && !File.ReadAllText(full).Contains("<p>") && File.ReadAllText(full).Contains("<span>BETA3</span>"));

            // 6. Not found returns closest matching lines.
            var miss = ChatTools.ExecuteAsync(new ToolCall
            {
                Id = "ed6", Name = "edit_file",
                Arguments = JsonSerializer.Serialize(new { path = rel, target = "<span>BETA999</span>", replacement = "x" })
            }, wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(!miss.Ok && miss.Content.Contains("Closest lines") && miss.Content.Contains("3:"));

            // 7. Unescaped quotes repair in completed edit_file JSON.
            var brokenEdit = "{\"path\":\"resilient.html\",\"target\":\"<span>BETA3</span>\",\"replacement\":\"<span class=\"hi\">BETA4</span>\"}";
            True(ChatTools.TryRepairEditFileArgs(brokenEdit, out var ep, out var et, out var er, out _, out _));
            Eq("resilient.html", ep);
            Eq("<span>BETA3</span>", et);
            Eq("<span class=\"hi\">BETA4</span>", er);
            var repOk = ChatTools.ExecuteAsync(new ToolCall { Id = "ed7", Name = "edit_file", Arguments = brokenEdit },
                wsDir, null, CancellationToken.None, "WorkspaceAuto").GetAwaiter().GetResult();
            True(repOk.Ok && File.ReadAllText(full).Contains("<span class=\"hi\">BETA4</span>"));
        });
        Test("SummarizeToolResult lists multiple entries for list_files", () =>
        {
            var s = LocalAgenticHydra.Ui.Chat.ChatStreamingController.SummarizeToolResult(
                new ToolResult("l1", "list_files", "index.html\nstyles.css", true));
            True(s.Contains("index.html") && s.Contains("styles.css") && s.Contains("2 items"), s);
        });
        Test("SearchTools grep_search and glob_files locate matches and skip build dirs", () =>
        {
            var sws = Path.Combine(_temp, "searchws");
            Directory.CreateDirectory(Path.Combine(sws, "src"));
            Directory.CreateDirectory(Path.Combine(sws, "node_modules"));
            File.WriteAllText(Path.Combine(sws, "src", "app.html"), "<header>HelloWorld</header>\n<footer>bye</footer>");
            File.WriteAllText(Path.Combine(sws, "src", "style.css"), ".card { color: red; }");
            File.WriteAllText(Path.Combine(sws, "node_modules", "skip.html"), "HelloWorld");

            var g = SearchTools.GrepSearch(sws, "HelloWorld", ".", "*.html", false, false, false);
            True(g.Contains("src/app.html:1:") && !g.Contains("node_modules"), g);

            var gl = SearchTools.GlobFiles(sws, "**/*.css", ".", false);
            True(gl.Contains("src/style.css") && !gl.Contains("app.html"), gl);
        });
        Test("OutlineTool extracts HTML, C#, and Markdown symbols with line numbers", () =>
        {
            var ows = Path.Combine(_temp, "outlinews");
            Directory.CreateDirectory(ows);
            File.WriteAllText(Path.Combine(ows, "p.html"), "<header id=\"top\">\n</header>\n<script>\n</script>\n");
            File.WriteAllText(Path.Combine(ows, "doc.md"), "# Intro\nText\n## Details\n");
            var ho = OutlineTool.GetFileOutline(ows, "p.html", false);
            True(ho.Contains("1: <header#top>") && ho.Contains("3: <script>"), ho);
            var mo = OutlineTool.GetFileOutline(ows, "doc.md", false);
            True(mo.Contains("1: # Intro") && mo.Contains("3: ## Details"), mo);
        });
        Test("FileCheckpointStore captures, reverts, and detects external edits", () =>
        {
            var cws = Path.Combine(_temp, "chkws");
            Directory.CreateDirectory(cws);
            FileCheckpointStore.BackupDir = Path.Combine(_temp, "chkbak");
            FileCheckpointStore.ClearAll();

            var r1 = ChatTools.ExecuteAsync(new ToolCall { Id = "k1", Name = "create_file", Arguments = "{\"path\":\"a.txt\",\"content\":\"v1\"}" },
                cws, null, CancellationToken.None, "WorkspaceAuto", turnId: "t1").GetAwaiter().GetResult();
            True(r1.Ok && !string.IsNullOrEmpty(r1.CheckpointId));

            var r2 = ChatTools.ExecuteAsync(new ToolCall { Id = "k2", Name = "edit_file", Arguments = "{\"path\":\"a.txt\",\"target\":\"v1\",\"replacement\":\"v2\"}" },
                cws, null, CancellationToken.None, "WorkspaceAuto", turnId: "t2").GetAwaiter().GetResult();
            True(r2.Ok && !string.IsNullOrEmpty(r2.CheckpointId) && r2.Diff != null && r2.Diff.Contains("-   1  v1") && r2.Diff.Contains("+   1  v2"));

            var (rvOk, _) = FileCheckpointStore.Revert(r2.CheckpointId);
            True(rvOk && File.ReadAllText(Path.Combine(cws, "a.txt")) == "v1");

            // External edit causes conflict protection on revert.
            File.WriteAllText(Path.Combine(cws, "a.txt"), "external");
            var (confOk, confMsg) = FileCheckpointStore.Revert(r1.CheckpointId);
            True(!confOk && confMsg.Contains("externally"));
        });
        Test("ChatTools move_rename_file moves and reverts, run_command obeys gating", () =>
        {
            var mws = Path.Combine(_temp, "movews");
            Directory.CreateDirectory(mws);
            File.WriteAllText(Path.Combine(mws, "old.txt"), "data");
            var mv = ChatTools.ExecuteAsync(new ToolCall { Id = "m1", Name = "move_rename_file", Arguments = "{\"source\":\"old.txt\",\"destination\":\"new.txt\"}" },
                mws, null, CancellationToken.None, "WorkspaceAuto", turnId: "tm").GetAwaiter().GetResult();
            True(mv.Ok && File.Exists(Path.Combine(mws, "new.txt")) && !File.Exists(Path.Combine(mws, "old.txt")));
            var (back, _) = FileCheckpointStore.Revert(mv.CheckpointId);
            True(back && File.Exists(Path.Combine(mws, "old.txt")));

            var disabled = ChatTools.ExecuteAsync(new ToolCall { Id = "sh1", Name = "run_command", Arguments = "{\"command\":\"echo hi\"}" },
                mws, (_, _) => true, CancellationToken.None, "Turbo", allowShell: false).GetAwaiter().GetResult();
            True(!disabled.Ok && disabled.Content.Contains("disabled"));

            var okShell = ChatTools.ExecuteAsync(new ToolCall { Id = "sh2", Name = "run_command", Arguments = "{\"command\":\"Write-Output 'ok123'\"}" },
                mws, (_, _) => true, CancellationToken.None, "Turbo", allowShell: true).GetAwaiter().GetResult();
            True(okShell.Ok && okShell.Content.Contains("ok123"), okShell.Content);
        });
        Test("DiffBuilder generates compact unified diffs", () =>
        {
            var d = DiffBuilder.BuildUnifiedDiff("a\nb\nc\nd\n", "a\nB\nc\nd\n");
            True(d.Contains("@@") && d.Contains("-   2  b") && d.Contains("+   2  B"), d);
        });
        Test("ToolCallFallbackParser extracts XML and JSON tool calls cleanly", () =>
        {
            var xml = "Thinking out loud\n<tool_call>{\"name\":\"list_files\",\"arguments\":{\"path\":\".\"}}</tool_call>\nDone";
            var calls = ToolCallFallbackParser.ExtractLeakedToolCalls(xml, out var clean);
            Eq(1, calls.Count);
            Eq("list_files", calls[0].Name);
            True(!clean.Contains("<tool_call>") && clean.Contains("Thinking out loud"));

            var prose = ToolCallFallbackParser.ExtractLeakedToolCalls("Just regular markdown text.", out _);
            Eq(0, prose.Count);
        });
        Test("ToolSchemas BuildAll honors Basic, Coding, Full profiles and allowShell", () =>
        {
            var basic = ToolSchemas.BuildAll("Basic", false).Count;
            var coding = ToolSchemas.BuildAll("Coding", false).Count;
            var full = ToolSchemas.BuildAll("Full", false).Count;
            var fullShell = ToolSchemas.BuildAll("Full", true).Count;
            True(basic < coding && coding < full && fullShell == full + 1);
        });
        Test("ChatLifecycleController forks, regenerates, edits, and searches turns", () =>
        {
            var conv = new Conversation
            {
                Title = "Main",
                Messages =
                [
                    new() { Role = "user", Content = "First question" },
                    new() { Role = "assistant", Content = "First answer alpha" },
                    new() { Role = "user", Content = "Second question" },
                    new() { Role = "assistant", Content = "Second answer beta", Reasoning = "deep thought" }
                ]
            };
            var hits = LocalAgenticHydra.Ui.Chat.ChatLifecycleController.FindMatchingTurnIndices(conv, "deep thought");
            Eq(1, hits.Count);
            Eq(3, hits[0]);

            var fork = LocalAgenticHydra.Ui.Chat.ChatLifecycleController.ForkFromTurn(conv, 1);
            Eq(2, fork.Messages.Count);
            True(fork.Title.Contains("branch"));

            True(LocalAgenticHydra.Ui.Chat.ChatLifecycleController.PrepareRegenerate(fork, 1));
            Eq(1, fork.Messages.Count);

            True(LocalAgenticHydra.Ui.Chat.ChatLifecycleController.PrepareEditUserTurn(fork, 0, "Edited question"));
            Eq("Edited question", fork.Messages[0].Content);
        });
        Test("ChatStore HTML export, ChatUsage tool rollups, and new settings persistence", () =>
        {
            var conv = new Conversation
            {
                Title = "Test <Chat>",
                Messages =
                [
                    new() { Role = "user", Content = "hi" },
                    new() { Role = "assistant", Content = "<b>hello</b>", Reasoning = "plan", ThoughtSeconds = 1.2, TokensPerSecond = 40, ElapsedSeconds = 2,
                        ToolStats = new TurnToolStats { Total = 3, Ok = 2, Failed = 1, FilesCreated = 1, FilesEdited = 1 } }
                ]
            };
            var html = ChatStore.ToHtmlExport(conv);
            True(html.Contains("&lt;Chat&gt;") && html.Contains("&lt;b&gt;hello&lt;/b&gt;") && html.Contains("<details>"));

            var roll = ChatUsage.Compute(conv);
            Eq(3, roll.ToolCalls);
            Eq(1, roll.ToolFailed);
            Eq(1, roll.FilesCreated);
            Eq(1, roll.FilesEdited);

            var cfg = new AppSettings { EnableShellTool = true, ToolProfile = "Coding", ShellTimeoutSeconds = 45 };
            var tmp = Path.Combine(_temp, "settings30.json");
            SettingsStore.Save(cfg, tmp);
            var (loaded, _) = SettingsStore.Load(tmp);
            True(loaded.EnableShellTool && loaded.ToolProfile == "Coding" && loaded.ShellTimeoutSeconds == 45);
        });

        Console.WriteLine("Streaming Markdown, SystemPromptBuilder & FileValidator");
        Test("StreamingMarkdownSanitizer closes unclosed inline tokens cleanly", () =>
        {
            Eq("Hello **world**", StreamingMarkdownSanitizer.Sanitize("Hello **world"));
            Eq("Run `npm test`", StreamingMarkdownSanitizer.Sanitize("Run `npm test"));
            Eq("See Docs", StreamingMarkdownSanitizer.Sanitize("See [Docs](https://exa"));
            Eq("snake_case_var", StreamingMarkdownSanitizer.Sanitize("snake_case_var"));
            Eq("", StreamingMarkdownSanitizer.Sanitize("``"));
            Eq("Hello ", StreamingMarkdownSanitizer.Sanitize("Hello **"));
            True(StreamingMarkdownSanitizer.Sanitize("* list item").StartsWith("* list item"));
        });
        Test("SystemPromptBuilder respects profile, permission mode, shell toggle, and AGENTS.md", () =>
        {
            var ws = Path.Combine(_temp, "sys_ws");
            Directory.CreateDirectory(ws);
            File.WriteAllText(Path.Combine(ws, "AGENTS.md"), "Always prefer dark themes.");
            File.WriteAllText(Path.Combine(ws, "index.html"), "<html></html>");

            var basic = SystemPromptBuilder.Build(true, "Basic", false, "ReadOnly", ws, 4096, 32768, "Be concise.", "Focus on UI.", ["User prefers C#"]);
            True(basic.Text.Contains("PowerShell 5.1"));
            True(basic.Text.Contains("ReadOnly"));
            True(!basic.Text.Contains("grep_search"));
            True(!basic.Text.Contains("run_command executes"));
            True(basic.LoadedAgentsFile && basic.AgentsFileName == "AGENTS.md");
            True(basic.Text.Contains("Always prefer dark themes."));
            True(basic.Text.Contains("index.html"));
            True(basic.Text.Contains("User prefers C#"));

            var full = SystemPromptBuilder.Build(true, "Full", true, "Turbo", ws, 8192);
            True(full.Text.Contains("grep_search") && full.Text.Contains("run_command"));
        });
        Test("FileValidator catches invalid JSON, HTML tag mismatch, and brace mismatch", () =>
        {
            True(FileValidator.Validate("a.json", "{\"ok\":true}") == null);
            True(FileValidator.Validate("a.json", "{bad") != null);
            True(FileValidator.Validate("a.html", "<div><span>hi</span></div>") == null);
            True(FileValidator.Validate("a.html", "<div><span>hi</div>")?.Contains("span") == true);
            True(FileValidator.Validate("a.js", "function f() { return 1; }") == null);
            True(FileValidator.Validate("a.js", "function f() { return 1;")?.Contains("unclosed") == true);
        });
        Test("MarkdownParser parses callout boxes and GFM task items", () =>
        {
            var blocks = MarkdownParser.ParseBlocks("> [!WARNING]\n> Watch out!\n\n- [x] Done\n- [ ] Todo");
            True(blocks.Count >= 2);
            True(blocks[0] is System.Windows.Documents.BlockUIContainer);
            True(blocks[1] is System.Windows.Documents.List);
        });
        Test("ChatVirtualizer EstimateHeight accounts for fences and tools", () =>
        {
            var plain = new ChatTurn { Content = "hello world" };
            var rich = new ChatTurn { Content = "```tool\n{\"id\":\"1\"}\n```\n```html\n<div>hi</div>\n```", Reasoning = "thinking..." };
            True(ChatVirtualizer.EstimateHeight(rich) > ChatVirtualizer.EstimateHeight(plain) + 80);
        });
        Test("MessageQueue isolates conversations and supports FIFO, MoveToFront, Edit, Delete", () =>
        {
            var mq = new MessageQueue();
            Eq(0, mq.Count("c1"));
            True(mq.Enqueue("c1", "   ") == null);
            var a = mq.Enqueue("c1", "first");
            var b = mq.Enqueue("c1", "second");
            var c = mq.Enqueue("c2", "other", "ctx", "a.txt");
            Eq(2, mq.Count("c1"));
            Eq(1, mq.Count("c2"));
            True(mq.MoveToFront("c1", b.Id));
            True(mq.ReplaceText("c1", b.Id, "second edited"));
            var d1 = mq.Dequeue("c1");
            Eq("second edited", d1.Text);
            var d2 = mq.TakeById("c1", a.Id);
            Eq("first", d2.Text);
            Eq(0, mq.Count("c1"));
            var dc = mq.Dequeue("c2");
            Eq("ctx", dc.HiddenContext);
            Eq("a.txt", dc.DisplayNote);
            mq.Enqueue("c3", "drop me");
            mq.Clear("c3");
            Eq(0, mq.Count("c3"));
        });

        Console.WriteLine("Loyal Puli 1.5 integration");
        Test("clones Puli custom settings cleanly", () =>
        {
            var src = new AppSettings
            {
                PuliModelDir = @"C:\models\Puli1.5",
                PuliPythonPath = @"C:\venv\Scripts\python.exe",
                PuliStrength = "high",
                PuliPrefill = 512,
                PuliMaxContext = 16384,
                PuliVerifyChecksums = false,
                PuliRecoverLoops = false,
                PuliSdpaFallback = true,
                PuliTorchIndex = "cu128",
                PuliSpecMode = "lookup",
                PuliPrefixCache = false,
                PuliKvDtype = "q8",
                PuliDFlashPath = @"C:\dflash.gguf"
            };
            var clone = src.Clone();
            Eq(src.PuliModelDir, clone.PuliModelDir);
            Eq(src.PuliPythonPath, clone.PuliPythonPath);
            Eq("high", clone.PuliStrength);
            Eq(512, clone.PuliPrefill);
            Eq(16384, clone.PuliMaxContext);
            Eq(false, clone.PuliVerifyChecksums);
            Eq(false, clone.PuliRecoverLoops);
            Eq(true, clone.PuliSdpaFallback);
            Eq("cu128", clone.PuliTorchIndex);
            Eq("lookup", clone.PuliSpecMode);
            Eq(false, clone.PuliPrefixCache);
            Eq("q8", clone.PuliKvDtype);
            Eq(@"C:\dflash.gguf", clone.PuliDFlashPath);
        });
        Test("detects valid Puli packed directory and builds ModelEntry", () =>
        {
            var pdir = Path.Combine(_temp, "PuliPack");
            Directory.CreateDirectory(pdir);
            File.WriteAllText(Path.Combine(pdir, "pack.json"), """{"format":"glimmer-ternary-v1"}""");
            File.WriteAllText(Path.Combine(pdir, "chat.py"), "");
            File.WriteAllText(Path.Combine(pdir, "SHA256SUMS"), "");
            File.WriteAllBytes(Path.Combine(pdir, "layer-00.st"), new byte[64]);
            True(PuliLaunchHelper.IsPuliPackDir(pdir));
            True(PuliLaunchHelper.IsPuliPackFile(Path.Combine(pdir, "pack.json")));
            Eq(64L, PuliLaunchHelper.GetPackWeightBytes(pdir));
            var entry = ModelEntry.FromPuliDir(pdir);
            True(entry.IsPuliPacked);
            Eq("loyal-puli-1.5-30b", entry.Id);
            Eq("Puli 1.5 CUDA", RuntimeResolver.GetSelectedBrand(new AppSettings(), entry));
        });
        Test("builds Puli server arguments with custom settings", () =>
        {
            var cfg = new AppSettings
            {
                PuliStrength = "medium",
                PuliPrefill = 2048,
                PuliMaxContext = 16384,
                PuliSpecMode = "lookup",
                PuliKvDtype = "bf16",
                PuliPrefixCache = false,
                PuliVerifyChecksums = false,
                PuliRecoverLoops = false,
                PuliSdpaFallback = false
            };
            var args = PuliLaunchHelper.BuildServerArgs(cfg, @"C:\Puli1.5", "127.0.0.1", 9123, "secret", 16384);
            True(args.Contains("--strength") && args.Contains("medium"));
            True(args.Contains("--prefill") && args.Contains("2048"));
            True(args.Contains("--max-context") && args.Contains("16384"));
            True(args.Contains("--spec-mode") && args.Contains("lookup"));
            True(args.Contains("--kv-dtype") && args.Contains("bf16"));
            True(args.Contains("--no-prefix-cache"));
            True(args.Contains("--skip-verify"));
            True(args.Contains("--no-recover"));
            True(args.Contains("--no-sdpa-fallback"));
        });
        Test("resolves optional DFlash-2 path cleanly", () =>
        {
            var dfDir = Path.Combine(_temp, "Models", "DFlash2");
            Directory.CreateDirectory(dfDir);
            var dfFile = Path.Combine(dfDir, PuliLaunchHelper.DFlashFilename);
            File.WriteAllBytes(dfFile, [1, 2, 3]);
            Eq(dfFile, PuliLaunchHelper.FindDFlashPath(new AppSettings(), Path.Combine(_temp, "Models")));
            Eq(dfFile, PuliLaunchHelper.FindDFlashPath(new AppSettings { PuliDFlashPath = dfFile }));
        });
        Test("formats actionable Puli exit errors", () =>
        {
            True(PuliLaunchHelper.FormatExitError(1, "torch.cuda.OutOfMemoryError: CUDA out of memory", "Puli").Contains("GPU memory"));
            True(PuliLaunchHelper.FormatExitError(1, "ValueError: Checksum failed for layer-00.st", "Puli").Contains("SHA-256"));
            True(PuliLaunchHelper.FormatExitError(1, "RuntimeError: USE_FLASH_ATTENTION was not enabled", "Puli").Contains("SDPA fallback"));
            True(PuliLaunchHelper.FormatExitError(1, "ModuleNotFoundError: No module named 'triton'", "Puli").Contains("Auto-Setup"));
        });
        Test("resolves PyTorch CUDA wheel index by driver version", () =>
        {
            Eq("cu130", PuliLaunchHelper.ResolveTorchIndex("auto", 13));
            Eq("cu128", PuliLaunchHelper.ResolveTorchIndex("auto", 12));
            Eq("cu128", PuliLaunchHelper.ResolveTorchIndex("cu128", 13));
        });
        Test("writes all 6 Puli server and kernel scripts cleanly", () =>
        {
            var dir = Path.Combine(_temp, "puli_scripts");
            var script = Path.Combine(dir, "puli_server.py");
            PuliServerScript.WriteScript(script);
            foreach (var name in PuliServerScript.ScriptNames)
                True(File.Exists(Path.Combine(dir, name)), $"Missing deployed script {name}");
            Eq(6, PuliServerScript.ScriptNames.Length);
            var src = File.ReadAllText(script);
            True(src.Contains("/v1/chat/completions"));
            True(src.Contains("_sdpa_flash_fallback"));
            True(src.Contains("ChannelStreamParser"));
            True(src.Contains("parse_atem_calls"));
            True(src.Contains("stream_generate"));
            True(src.Contains("_IncrementalDecoder"));
        });
        Test("HidePartialMarkdown defaults true, clones, and persists via SettingsStore.Merge", () =>
        {
            var def = new AppSettings();
            True(def.HidePartialMarkdown);
            def.HidePartialMarkdown = false;
            True(!def.Clone().HidePartialMarkdown);
            var map = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("{\"HidePartialMarkdown\":false}");
            True(!SettingsStore.Merge(new AppSettings(), map).HidePartialMarkdown);
        });
        Test("StreamingMarkdownSanitizer holds back partial formatting and snaps completed spans atomically", () =>
        {
            // Exact 63-char partial link from screenshot on a bullet line.
            const string partialBullet = "- [Hugging Face Local LLM Leaderboard (v0.1) — Emergent.sh repor";
            Eq(2, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", partialBullet, 40));
            Eq(0, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("- ", partialBullet[2..], 20));
            // Once the link completes, advance snaps past ')' even when desiredCount is smaller than the link.
            const string fullLink = "[Hugging Face Local LLM Leaderboard (v0.1) — Emergent.sh report](https://emergent.sh) ok";
            Eq(fullLink.Length - 3, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("- ", fullLink, 15));
            // Long >40-char partial link also strips leading '[' in Sanitize mode (toggle off).
            Eq("- Hugging Face Local LLM Leaderboard (v0.1) — Emergent.sh repor", StreamingMarkdownSanitizer.Sanitize(partialBullet));

            // Bold, italic, inline code, strike, image, trailing [label].
            Eq(6, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "Hello **world", 12));
            Eq(15, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "Hello **world**!", 8));
            Eq(4, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "Run `dotnet bui", 10));
            Eq(18, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "Run `dotnet build` now", 6));
            Eq(5, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "Look ![chart](https://exa", 12));
            Eq(4, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "See [Docs]", 10));
            Eq(11, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "See [Docs] ", 11));
            Eq(0, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("Hi\n", "``", 2));

            // Must not stall on list bullets, task checkboxes, snake_case, index expressions, callouts, newlines, or code fences.
            Eq(11, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "* list item", 11));
            Eq(10, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "- [ ] task", 10));
            Eq(14, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "snake_case_var", 14));
            Eq(6, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "arr[0]", 6));
            Eq(9, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "> [!NOTE]", 9));
            Eq(14, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "foo * 2 = bar!", 14));
            Eq(18, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("", "unclosed [a\nNext!!", 18));
            Eq(12, StreamingMarkdownSanitizer.ComputeSafeStreamingAdvance("```py\n", "x = [1, 2, 3", 12));
        });
        Test("MessageRenderer.UpdateTail patches growing paragraphs and bullet lists in place", () =>
        {
            var pDoc = MessageRenderer.BuildDocument("");
            var pLen = 0;
            var pBlk = 0;
            MessageRenderer.UpdateTail(pDoc, "Hello wor", ref pLen, ref pBlk, streaming: true);
            var origP = pDoc.Blocks.FirstBlock as System.Windows.Documents.Paragraph;
            True(origP != null);
            MessageRenderer.UpdateTail(pDoc, "Hello world, how are you?", ref pLen, ref pBlk, streaming: true);
            True(ReferenceEquals(origP, pDoc.Blocks.FirstBlock), "Paragraph instance should be patched in place.");

            var doc = MessageRenderer.BuildDocument("");
            var cLen = 0;
            var cBlk = 0;
            MessageRenderer.UpdateTail(doc, "- First bullet\n- Sec", ref cLen, ref cBlk, streaming: true);
            Eq(1, doc.Blocks.Count);
            var origList = doc.Blocks.FirstBlock as System.Windows.Documents.List;
            True(origList != null && origList.ListItems.Count == 2);
            var firstItem = origList.ListItems.FirstListItem;

            MessageRenderer.UpdateTail(doc, "- First bullet\n- Second bullet\n- Third", ref cLen, ref cBlk, streaming: true);
            True(ReferenceEquals(origList, doc.Blocks.FirstBlock), "List instance should be patched in place.");
            True(ReferenceEquals(firstItem, origList.ListItems.FirstListItem), "Unchanged earlier ListItem should be preserved.");
            Eq(3, origList.ListItems.Count);
        });
        Test("ConjoinToolCards keeps running write-tool cards ungrouped so live previews stay mounted", () =>
        {
            var running = "```tool\n{\"id\":\"w1\",\"name\":\"create_file\",\"arg\":\"a.html\",\"status\":\"running\"}\n```\n```tool\n{\"id\":\"w2\",\"name\":\"create_file\",\"arg\":\"b.html\",\"status\":\"running\"}\n```\n";
            var streamDoc = MessageRenderer.BuildDocument(running, streaming: true);
            Eq(2, streamDoc.Blocks.Count);

            var done = "```tool\n{\"id\":\"d1\",\"name\":\"create_file\",\"arg\":\"a.html\",\"status\":\"ok\"}\n```\n```tool\n{\"id\":\"d2\",\"name\":\"create_file\",\"arg\":\"b.html\",\"status\":\"ok\"}\n```\n";
            var doneDoc = MessageRenderer.BuildDocument(done, streaming: false);
            Eq(1, doneDoc.Blocks.Count);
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
