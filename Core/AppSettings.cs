// Strongly typed persisted application settings with cloning.
namespace LocalAgenticHydra.Core;

public sealed class AppSettings
{
    public string RuntimeSource { get; set; } = "Auto";
    public string RuntimePath { get; set; } = "";
    public string RuntimeDevice { get; set; } = "Auto";
    public string RuntimePackage { get; set; } = "vulkan";
    public string ChatServer { get; set; } = "Local";
    public string ServerUrl { get; set; } = "";
    public string ServerModel { get; set; } = "";
    public string ServerSecret { get; set; } = "";
    public string LastModelPath { get; set; } = "";
    public List<string> ServerModels { get; set; } = new();
    public string ModelRoot { get; set; } = "";
    public string TunedModelPath { get; set; } = "";
    public int ReplyTokens { get; set; } = 4096;
    public string Temperature { get; set; } = "";
    public bool AutoTitles { get; set; } = true;
    public bool TokenFade { get; set; } = true;
    public bool HidePartialMarkdown { get; set; } = true;
    public bool SmoothScroll { get; set; } = true;
    public bool EnableTools { get; set; } = true;
    public bool AllowWebFetch { get; set; }
    public string ToolsWorkspace { get; set; } = "";
    public string ChatAutoStart { get; set; } = "Ask";
    public string OpenChatOnLaunch { get; set; } = "Ask";
    public string ThinkingEffort { get; set; } = "Medium";
    public string SendShortcut { get; set; } = "Enter";
    public bool ThinkingRandom { get; set; } = true;
    public bool ExpandThinking { get; set; }
    public string ThinkingPattern { get; set; } = "tap";
    public string ToolCallDensity { get; set; } = "Standard";
    public string ToolPermissionMode { get; set; } = "Ask";
    public bool EnableShellTool { get; set; }
    public string ToolProfile { get; set; } = "Full";
    public int ShellTimeoutSeconds { get; set; } = 20;
    public string GlobalInstructions { get; set; } = "";
    public double MessageFontSize { get; set; } = 14.0;
    public double CodeFontSize { get; set; } = 12.5;
    public bool FlatAssistantLayout { get; set; }
    public bool AutoContinueTruncated { get; set; }
    public string LastConversationId { get; set; } = "";
    public bool WorkspaceDrawerOpen { get; set; }
    public string DefaultContext { get; set; } = "";
    public string DefaultThreads { get; set; } = "";
    public string DefaultBatch { get; set; } = "";
    public string DefaultHeadroom { get; set; } = "";
    public bool DefaultLan { get; set; }
    public string PuliModelDir { get; set; } = "";
    public string PuliPythonPath { get; set; } = "";
    public string PuliStrength { get; set; } = "low";
    public int PuliPrefill { get; set; } = 1024;
    public int PuliMaxContext { get; set; } = 8192;
    public bool PuliVerifyChecksums { get; set; } = true;
    public bool PuliRecoverLoops { get; set; } = true;
    public bool PuliSdpaFallback { get; set; } = true;
    public string PuliTorchIndex { get; set; } = "auto";
    public string PuliSpecMode { get; set; } = "auto";
    public bool PuliPrefixCache { get; set; } = true;
    public string PuliKvDtype { get; set; } = "bf16";
    public string PuliDFlashPath { get; set; } = "";

    public AppSettings Clone() => new()
    {
        RuntimeSource = RuntimeSource,
        RuntimePath = RuntimePath,
        RuntimeDevice = RuntimeDevice,
        RuntimePackage = RuntimePackage,
        ChatServer = ChatServer,
        ServerUrl = ServerUrl,
        ServerModel = ServerModel,
        ServerSecret = ServerSecret,
        LastModelPath = LastModelPath,
        ServerModels = ServerModels != null ? new List<string>(ServerModels) : new List<string>(),
        ModelRoot = ModelRoot,
        TunedModelPath = TunedModelPath,
        ReplyTokens = ReplyTokens,
        Temperature = Temperature,
        AutoTitles = AutoTitles,
        TokenFade = TokenFade,
        HidePartialMarkdown = HidePartialMarkdown,
        SmoothScroll = SmoothScroll,
        EnableTools = EnableTools,
        AllowWebFetch = AllowWebFetch,
        ToolsWorkspace = ToolsWorkspace,
        ChatAutoStart = ChatAutoStart,
        OpenChatOnLaunch = OpenChatOnLaunch,
        ThinkingEffort = ThinkingEffort,
        SendShortcut = SendShortcut,
        ThinkingRandom = ThinkingRandom,
        ExpandThinking = ExpandThinking,
        ThinkingPattern = ThinkingPattern,
        ToolCallDensity = ToolCallDensity,
        ToolPermissionMode = ToolPermissionMode,
        EnableShellTool = EnableShellTool,
        ToolProfile = ToolProfile,
        ShellTimeoutSeconds = ShellTimeoutSeconds,
        GlobalInstructions = GlobalInstructions,
        MessageFontSize = MessageFontSize,
        CodeFontSize = CodeFontSize,
        FlatAssistantLayout = FlatAssistantLayout,
        AutoContinueTruncated = AutoContinueTruncated,
        LastConversationId = LastConversationId,
        WorkspaceDrawerOpen = WorkspaceDrawerOpen,
        DefaultContext = DefaultContext,
        DefaultThreads = DefaultThreads,
        DefaultBatch = DefaultBatch,
        DefaultHeadroom = DefaultHeadroom,
        DefaultLan = DefaultLan,
        PuliModelDir = PuliModelDir,
        PuliPythonPath = PuliPythonPath,
        PuliStrength = PuliStrength,
        PuliPrefill = PuliPrefill,
        PuliMaxContext = PuliMaxContext,
        PuliVerifyChecksums = PuliVerifyChecksums,
        PuliRecoverLoops = PuliRecoverLoops,
        PuliSdpaFallback = PuliSdpaFallback,
        PuliTorchIndex = PuliTorchIndex,
        PuliSpecMode = PuliSpecMode,
        PuliPrefixCache = PuliPrefixCache,
        PuliKvDtype = PuliKvDtype,
        PuliDFlashPath = PuliDFlashPath
    };
}
