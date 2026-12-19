// Tool-call request/result types and OpenAI-compatible function schema definitions.
namespace LocalModelChat.Tools;

public sealed class ToolCall
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
}

public sealed record ToolResult(string CallId, string Name, string Content, bool Ok);

public static class ToolSchemas
{
    public static List<Dictionary<string, object>> BuildAll() =>
    [
        Fn("list_files", "List files and directories inside the workspace.", new()
        {
            ["path"] = Str("Relative folder path inside the workspace. Omit or pass '.' for root.")
        }),
        Fn("read_file", "Read a UTF-8 text file inside the workspace.", new()
        {
            ["path"] = Str("Relative file path inside the workspace."),
            ["start_line"] = Int("Optional 1-indexed start line."),
            ["end_line"] = Int("Optional 1-indexed end line (inclusive).")
        }, "path"),
        Fn("create_file", "Create a new text file inside the workspace.", new()
        {
            ["path"] = Str("Relative file path inside the workspace."),
            ["content"] = Str("Full text content to write.")
        }, "path", "content"),
        Fn("edit_file", "Replace exact text inside an existing workspace file.", new()
        {
            ["path"] = Str("Relative file path inside the workspace."),
            ["target"] = Str("Exact existing text to replace."),
            ["replacement"] = Str("Replacement text.")
        }, "path", "target", "replacement"),
        Fn("delete_file", "Delete a file inside the workspace.", new()
        {
            ["path"] = Str("Relative file path inside the workspace.")
        }, "path"),
        Fn("web_search", "Search the web using DuckDuckGo and return top results with URLs and snippets.", new()
        {
            ["query"] = Str("Search query.")
        }, "query"),
        Fn("fetch_url", "Fetch plain text content from a public http or https URL.", new()
        {
            ["url"] = Str("Public http:// or https:// URL to fetch.")
        }, "url")
    ];

    private static Dictionary<string, object> Fn(string name, string desc, Dictionary<string, object> props, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new Dictionary<string, object>
        {
            ["name"] = name,
            ["description"] = desc,
            ["parameters"] = new Dictionary<string, object>
            {
                ["type"] = "object",
                ["properties"] = props,
                ["required"] = required
            }
        }
    };

    private static Dictionary<string, object> Str(string desc) => new() { ["type"] = "string", ["description"] = desc };
    private static Dictionary<string, object> Int(string desc) => new() { ["type"] = "integer", ["description"] = desc };
}
