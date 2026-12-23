// Chat window coordinating sidebar, virtualizer, streaming replies, export, and menus.
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LocalAgenticHydra.Chat;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Gguf;
using LocalAgenticHydra.Runtime;
using LocalAgenticHydra.Ui.Dialogs;
using LocalAgenticHydra.Ui.Helpers;
using LocalAgenticHydra.Ui.Launcher;

namespace LocalAgenticHydra.Ui.Chat;

public partial class ChatWindow : Window
{
    private static double _savedSidebarWidth = 196;

    private readonly LauncherWindow _launcher;
    private readonly ObservableCollection<Conversation> _history = new();
    private readonly ChatVirtualizer _virt;
    private readonly ChatInfoController _info;
    private readonly ChatPromptPopupController _prompts;
    private readonly ChatQuoteController _quote;
    private readonly ChatSettingsController _settingsPopup;
    private readonly ChatStreamingController _stream = new();
    private ChatAttachmentsController _attachments;
    private WorkspaceDrawerController _workspace;
    private ToolApprovalBanner _approval;
    private SlashCommandController _slash;
    private MessageQueueController _msgQueue;
    private string _forceNextQueuedConvId;
    private string _forceNextQueuedId;
    private readonly HashSet<string> _touchedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<Conversation> _filteredHistory = new();
    private List<int> _findHits = [];
    private int _findIdx = -1;
    private int _jumpIdx = -1;
    private int _recallIdx = -1;
    private bool _loadingDraft;
    private long _lastStreamSaveTick;
    private bool _scrollQueued;
    private readonly ThinkingView _thinking = ThinkingPatterns.CreateView();
    private readonly DispatcherTimer _queueTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _visualTimer = new() { Interval = TimeSpan.FromMilliseconds(17) };

    private ThinkingPattern _waitPattern;
    private StackPanel _activeWaitSlot;
    private long _lastWaitWordTick;
    private static readonly string[] WaitWords =
    [
        "Working...", "Thinking...", "Discombobulating...", "Pondering...", "Synthesizing...",
        "Percolating...", "Ruminating...", "Untangling...", "Calibrating...", "Concocting...",
        "Brewing...", "Conjuring...", "Assembling...", "Decoding...", "Brainstorming...",
        "Noodling...", "Finessing...", "Tinkering...", "Orchestrating...", "Extrapolating...",
        "Daydreaming...", "Spelunking...", "Alchemizing...", "Weaving...", "Crystallizing...",
        "Distilling...", "Improvising...", "Harmonizing...", "Illuminating...", "Musing...",
        "Contemplating...", "Polishing...", "Refracting...", "Architecting...", "Bamboozling...",
        "Combobulating...", "Defragmenting...", "Enchanting...", "Fathoming...", "Gesticulating...",
        "Incubating...", "Juggling...", "Knitpicking...", "Levitating...", "Marinating...",
        "Navigating...", "Oscillating...", "Philosophizing...", "Quantizing...", "Rewiring...",
        "Scaffolding...", "Transmuting...", "Unraveling...", "Wrangling...", "Zooming..."
    ];
    private ReplyUiHandle _pendingReply;
    private bool _canSave = true;
    private string _storageError = "";
    private bool _followBottom = true;
    private sealed record PermissionOption(string Id, string Label, Geometry IconGeometry, string Tip, Brush ColorBrush);

    private bool _refreshing;
    private double _bubbleRenderedH = double.NaN;
    private FrameworkElement _interpBubble;
    private bool _pendingStart;
    private bool _settingModel;
    private bool _closing;
    private string _pickerMode = "";
    private AppSettings _pickerSettings;
    private TextBox _modelSearchBox;
    private List<object> _pickerItems = [];
    private bool _filteringModel;

    public Conversation CurrentConversation { get; private set; }

    public ChatWindow(LauncherWindow launcher)
    {
        _launcher = launcher;
        InitializeComponent();
        SmoothScroll.Attach(this);
        Icon = launcher.Icon;
        Tag = ChatTitle;
        ChatWaitAnim.Child = _thinking.Root;

        _virt = new ChatVirtualizer(ChatMessages, ChatScroll, (turn, pop) =>
        {
            var r = BuildMessageControl(turn, pop);
            _pendingReply = r;
            return r.Root;
        });
        _info = new ChatInfoController(this, _launcher.GetChatTarget, () => RuntimeResolver.GetSelectedBrand(App.Settings, _launcher.SelectedModel));
        _prompts = new ChatPromptPopupController(this);
        _quote = new ChatQuoteController(this, ChatQuotePopup);
        _quote.Attach();
        _settingsPopup = new ChatSettingsController(this, densityChanged =>
        {
            ChatThinkingPicker.SelectedItem = App.Settings.ThinkingEffort is "Off" or "Low" or "Medium" or "High"
                ? App.Settings.ThinkingEffort : "Medium";
            if (densityChanged)
            {
                _virt.Clear();
                if (CurrentConversation != null) ShowConversation(CurrentConversation);
            }
            UpdateControls();
        });

        var (chats, canSave, err) = ChatStore.Load();
        foreach (var c in chats) _history.Add(c);
        _canSave = canSave;
        _storageError = err;
        ChatList.ItemsSource = _filteredHistory;

        _attachments = new ChatAttachmentsController(this, ChatAttachmentChips, ChatMentionPopup, ChatMentionList, ActiveWorkspaceRoot);
        _workspace = new WorkspaceDrawerController(this, ChatWorkspacePanel, ChatWorkspaceRootLabel, ChatWorkspaceFileList,
            ActiveWorkspaceRoot, () => _touchedFiles, path => _attachments.AttachPaths([path]));
        _approval = new ToolApprovalBanner(ChatApprovalBanner, ApprovalIconBadge, ApprovalTitle, ApprovalDetail,
            ApprovalAllowOnceBtn, ApprovalAllowChatBtn, ApprovalAutoWsBtn, ApprovalDenyBtn, () =>
            {
                var next = App.Settings.Clone();
                next.ToolPermissionMode = "WorkspaceAuto";
                try { SettingsStore.Save(next); App.Settings = next; PopulatePermissionPicker(); }
                catch (Exception ex) { AppPaths.Log($"Could not switch permission mode: {ex.Message}", "Warning"); }
            });
        _slash = new SlashCommandController(ChatDraft, ChatSlashPopup, ChatSlashList,
        [
            new("new", "Start a new conversation", "message-square-plus", () => NewChat_OnClick(null, null)),
            new("compact", "Compact earlier history into a summary", "history", () => CompactHistory_OnClick(null, null)),
            new("workspace", "Toggle workspace explorer (Ctrl+E)", "folder-open", () => WorkspaceButton_OnClick(null, null)),
            new("prompt", "View system prompt & memories", "shield-check", OpenSystemPromptViewer),
            new("checkpoints", "Browse & revert file checkpoints", "undo-2", () => CheckpointsDialog.Show(this, ActiveWorkspaceRoot())),
            new("export", "Export conversation (MD/JSON/HTML)", "download", () => Export_OnClick(null, null)),
            new("info", "Toggle chat information panel", "info", () => InfoButton_OnClick(null, null)),
            new("shortcuts", "Show keyboard shortcuts (Ctrl+/)", "keyboard", () => ShortcutController.ShowCheatSheet(this)),
            new("palette", "Open command palette (Ctrl+K)", "command", OpenCommandPalette)
        ]);
        _msgQueue = new MessageQueueController(
            ChatQueuePanel, ChatQueueHeader, ChatQueueCount, ChatQueueSubtitle, ChatQueueChevron,
            ChatQueueScroller, ChatQueueList, FindResource("ChatIconButton") as Style,
            OnQueueSendNow, OnQueueEdit, OnQueueDelete);
        MarkdownParser.WorkspaceRootProvider = ActiveWorkspaceRoot;
        MarkdownParser.ExpandThinking = App.Settings.ExpandThinking;
        MarkdownParser.ToolNoticeHandler = (_, msg) => Dispatcher.BeginInvoke(() => ChatFeedback.Text = msg);
        MarkdownParser.HtmlPreviewHandler = (code, lang) => Dispatcher.BeginInvoke(() => FilePreviewWindow.OpenSnippet(this, code, lang));
        MarkdownParser.DiffViewerHandler = (cpId, rel, root) => Dispatcher.BeginInvoke(() => DiffViewerWindow.Open(this, cpId, rel, root));
        FilePreviewWindow.SendErrorsToAiHandler = msg => Dispatcher.BeginInvoke(() => { ChatDraft.Text = msg; ChatDraft.Focus(); ChatDraft.CaretIndex = msg.Length; });
        ApplySidebarFilter();

        AttachHandlers();
        PositionBesideLauncher();
        var restore = !string.IsNullOrEmpty(App.Settings.LastConversationId)
            ? _history.FirstOrDefault(c => c.Id == App.Settings.LastConversationId)
            : null;
        ShowConversation(restore);
        if (App.Settings.WorkspaceDrawerOpen) _workspace.SetVisible(true);
        _queueTimer.Start();
        Animations.WindowFadeIn(this);
        Loaded += (_, _) => ChatDraft.Focus();
    }

    public void UpdateControls()
    {
        var busy = _stream.IsBusy;
        var target = _launcher.GetChatTarget();
        SetWaiting(busy && _stream.Active?.Conv == CurrentConversation && !_stream.Active!.Cts.IsCancellationRequested);
        ChatModel.Text = target?.Name ?? (_launcher.Server.Server != null ? "Model is loading" : "Start a server in Local Agentic Hydra to send messages");

        var mode = busy ? "Stop reply" : _pendingStart ? "Cancel queued message" : "Send";
        var key = App.Settings.SendShortcut == "Ctrl+Enter" ? "Ctrl+Enter" : "Enter";
        ChatShortcut.Text = $"{key} to send / Shift+Enter for a new line";
        ChatSend.ToolTip = mode == "Send" ? $"Send ({key})" : mode;
        if (ChatSend.Tag as string != mode)
        {
            ChatSend.Tag = mode;
            ChatSend.Content = Icons.Create(busy || _pendingStart ? "square" : "arrow-up", 21, "#0D233A");
            AutomationProperties.SetName(ChatSend, mode);
        }
        var starting = App.Settings.ChatServer == "Local" && _launcher.Server.Server != null && !_launcher.Server.Ready;
        var isEmpty = CurrentConversation == null;
        if (isEmpty && starting)
        {
            var modelName = _launcher.Server.ActiveModel?.Name ?? _launcher.SelectedModel?.Name ?? "model";
            ChatLoadingTitle.Text = $"Loading {modelName}...";
            ChatLoadingHint.Text = _pendingStart
                ? "Your message will send automatically when the model is ready."
                : "Starting local server...";
            ChatLoading.Visibility = Visibility.Visible;
            ChatEmpty.Visibility = Visibility.Collapsed;
        }
        else
        {
            ChatLoading.Visibility = Visibility.Collapsed;
            var wasHidden = ChatEmpty.Visibility != Visibility.Visible;
            ChatEmpty.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
            if (isEmpty && wasHidden) RefreshWelcomeMessage();
        }
        ChatSend.IsEnabled = busy ? !_stream.Active!.Cts.IsCancellationRequested
            : !starting && (_pendingStart || ((target != null || App.Settings.ChatServer == "Local") && !string.IsNullOrWhiteSpace(ChatDraft.Text)));
        NewChat.IsEnabled = true;
        ChatList.IsEnabled = true;
        ChatDraft.IsReadOnly = _pendingStart || starting;
        ChatDraft.IsEnabled = !starting;
        if (busy && !string.IsNullOrWhiteSpace(ChatDraft.Text))
            ChatFeedback.Text = $"Press {key} to queue message.";
        else if (starting && !busy && !_pendingStart)
            ChatFeedback.Text = "Model is starting...";
        ChatInfoButton.IsEnabled = CurrentConversation != null;
        ChatExport.IsEnabled = !busy && CurrentConversation?.Messages.Count > 0;
        _msgQueue?.Refresh(busy && _stream.Active?.Conv == CurrentConversation);
        UpdateModelPicker();
    }

    private void AttachHandlers()
    {
        Menus.AttachText(ChatDraft);
        Menus.AttachCopy(ChatFeedback);
        ChatThinkingPicker.ItemsSource = new[] { "Off", "Low", "Medium", "High" };
        ChatThinkingPicker.SelectedItem = App.Settings.ThinkingEffort is "Off" or "Low" or "Medium" or "High"
            ? App.Settings.ThinkingEffort : "Medium";
        PopulatePermissionPicker();
        ChatMessages.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not Button { Tag: MessageTag { Action: "copy" } tag } copyBtn) return;
            e.Handled = true;
            try
            {
                Clipboard.SetText(GetTurnText(tag.Turn));
                ChatFeedback.Text = "Message copied.";
                ShowCopyCheck(copyBtn);
            }
            catch (Exception ex) { ChatFeedback.Text = ex.Message; }
        }));

        ChatList.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not Button { Tag: string act, DataContext: Conversation conv }) return;
            if (act != "rename" && act != "delete" && act != "pin") return;
            e.Handled = true;
            try
            {
                if (act == "pin")
                {
                    conv.Pinned = !conv.Pinned;
                    ApplySidebarFilter();
                    SaveHistoryAsync();
                }
                else if (act == "rename")
                {
                    if (!_stream.IsBusy) RenameConversation(conv);
                }
                else
                {
                    var skip = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                    var targets = ChatList.SelectedItems.Count > 1 && ChatList.SelectedItems.Contains(conv)
                        ? ChatList.SelectedItems.OfType<Conversation>().ToList()
                        : [conv];
                    DeleteConversations(targets, skip);
                }
            }
            catch (Exception ex) { ChatFeedback.Text = ex.Message; }
        }));

        ChatList.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Delete || ChatList.SelectedItems.Count == 0) return;
            e.Handled = true;
            var skip = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            DeleteConversations(ChatList.SelectedItems.OfType<Conversation>().ToList(), skip);
        };

        Menus.Attach(ChatList,
        [
            new() { Label = "New chat", Enable = _ => true, Run = c => Menus.InvokeButton(c.Control, "NewChat") },
            new() { Label = "Copy title", Enable = c => c.Row is Conversation, Run = c => Clipboard.SetText(((Conversation)c.Row).Title) },
            new() { Label = "Rename chat", Enable = c => c.Row is Conversation && !_stream.IsBusy, Run = c => RenameConversation((Conversation)c.Row) },
            new() { Label = "Delete chat", Enable = c => c.Row is Conversation, Run = c =>
            {
                var conv = (Conversation)c.Row;
                var skip = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                var targets = ChatList.SelectedItems.Count > 1 && ChatList.SelectedItems.Contains(conv)
                    ? ChatList.SelectedItems.OfType<Conversation>().ToList()
                    : [conv];
                DeleteConversations(targets, skip);
            }}
        ], rows: true);

        Menus.Attach(this,
        [
            new() { Label = "New chat", Enable = _ => !(_stream.IsBusy || _pendingStart), Run = c => Menus.InvokeButton(c.Control, "NewChat") },
            new() { Label = "Copy conversation", Enable = _ => CurrentConversation?.Messages.Count > 0, Run = _ =>
            {
                var lines = CurrentConversation!.Messages.Select(t =>
                    $"{(t.Role == "user" ? "You" : !string.IsNullOrEmpty(t.ModelShortName) ? t.ModelShortName : "Assistant")}\n{t.Content}");
                Clipboard.SetText(string.Join("\r\n\r\n", lines));
            } },
            new() { Label = "Export conversation", Enable = _ => ChatExport.IsEnabled, Run = _ => ExportConversation() }
        ]);

        _queueTimer.Tick += (_, _) =>
        {
            if (!_pendingStart) return;
            if (App.Settings.ChatServer != "Local")
            {
                _pendingStart = false;
                ChatFeedback.Text = "Chat provider changed. Your draft is still here.";
            }
            else if (_launcher.Server.Ready)
            {
                _pendingStart = false;
                SendDraft();
            }
            else if (_launcher.Server.Server == null)
            {
                _pendingStart = false;
                ChatFeedback.Text = "Your draft is still here.";
            }
            else return;
            UpdateControls();
        };

        _visualTimer.Tick += (_, _) =>
        {
            TickReply();
            if (_stream.StepTitleReveal(CurrentConversation, ChatTitle)) UpdateTitleRing();
            if (!_stream.IsBusy && _stream.Reveal == null) _visualTimer.Stop();
        };

        Closing += (_, e) =>
        {
            if (_stream.IsBusy)
            {
                e.Cancel = true;
                _closing = true;
                _stream.Active!.Cts.Cancel();
            }
        };
        Closed += (_, _) =>
        {
            SetWaiting(false);
            SetTitleRing(false);
            _queueTimer.Stop();
            _visualTimer.Stop();
            if (ChatSidebar.ActualWidth > 0) _savedSidebarWidth = ChatSidebar.ActualWidth;
            var active = _stream.Active;
            if (active?.Conv != null)
            {
                active.Conv.IsGenerating = false;
                if (active.Turn != null && !active.Conv.Messages.Contains(active.Turn) &&
                    (!string.IsNullOrEmpty(active.Turn.Content) || !string.IsNullOrEmpty(active.Turn.Reasoning) || active.Received.Length > 0))
                {
                    if (active.Received.Length > 0)
                        active.Turn.Content = ChatStreamingController.ApplyFinalToolPayloads(active.Received.ToString(), active.FinalToolPayloads);
                    active.Conv.Messages.Add(active.Turn);
                }
            }
            SaveHistoryNow();
            _workspace?.Dispose();
            _stream.DisposeAll();
            _virt.Clear();
        };
    }

    private void PositionBesideLauncher()
    {
        var area = WindowBounds.GetWorkArea(_launcher);
        const double gap = 12;
        var avail = area.Width - _launcher.ActualWidth - gap;
        Height = Math.Min(area.Height, Height);
        double mainLeft;
        if (avail >= MinWidth)
        {
            Width = Math.Min(avail, Width);
            var group = _launcher.ActualWidth + gap + Width;
            mainLeft = Math.Max(area.Left, Math.Min(_launcher.Left, area.Right - group));
            Left = mainLeft + _launcher.ActualWidth + gap;
        }
        else
        {
            Width = Math.Min(area.Width, Width);
            mainLeft = area.Left;
            Left = area.Right - Width;
        }
        Top = Math.Max(area.Top, Math.Min(_launcher.Top, area.Bottom - Height));
        var side = Math.Min(_savedSidebarWidth, Width - 325);
        ChatSidebar.Width = new GridLength(Math.Max(ChatSidebar.MinWidth, side));
        _launcher.AnimateLeft(mainLeft);
    }

    private void ShowConversation(Conversation conv)
    {
        CurrentConversation = conv;
        ClearBubbleHeightInterp();
        _quote.Hide();
        _stream.ClearReveal();
        ChatTitle.Text = conv?.Title ?? "New chat";
        UpdateTitleRing();
        if (conv == null)
        {
            _info.SetVisible(false);
            _info.UpdateContext(null);
        }
        else if (ChatInfoPanel.Visibility == Visibility.Visible) _info.Update(conv);
        else _info.UpdateContext(conv);
        _virt.SetTurns(conv?.Messages, conv);
        if (conv != null && conv == _stream.Active?.Conv && _stream.Active.Turn != null)
        {
            _virt.AddTurn(_stream.Active.Turn, false);
            _stream.Active.Reply = _pendingReply;
            if (_stream.Active.Turn.Reasoning != null && _stream.Active.Reply.ThinkPanel != null &&
                (_stream.Active.IsThinking || _stream.Active.ThoughtDone))
            {
                _stream.Active.Reply.ThinkPanel.Visibility = Visibility.Visible;
                _stream.Active.Reply.ThinkBody.Text = _stream.Active.Reasoning.ToString();
            }
            if (_stream.Active.Shown.Length > 0)
            {
                var snapshot = ChatStreamingController.ApplyFinalToolPayloads(
                    _stream.Active.Shown.ToString(), _stream.Active.FinalToolPayloads);
                if (_stream.Active.Reply?.TextControl is RichTextBox rtb)
                {
                    rtb.Document = MessageRenderer.BuildDocument(snapshot);
                    rtb.MaxWidth = MarkdownParser.EstimateMaxWidth(snapshot);
                    _stream.Active.CommittedLen = 0;
                    _stream.Active.CommittedBlocks = 0;
                    _stream.Active.ActiveRun = null;
                    _stream.Active.Reply.CopyButton.IsEnabled = true;
                }
            }
        }
        var wasHidden = ChatEmpty.Visibility != Visibility.Visible;
        ChatEmpty.Visibility = conv != null ? Visibility.Collapsed : Visibility.Visible;
        if (conv == null && wasHidden) RefreshWelcomeMessage();
        ChatFeedback.Text = _storageError;
        _loadingDraft = true;
        try { ChatDraft.Text = conv?.Draft ?? ""; ChatDraft.CaretIndex = ChatDraft.Text.Length; }
        finally { _loadingDraft = false; }
        _recallIdx = -1;
        _findHits.Clear();
        _findIdx = -1;
        _jumpIdx = -1;
        _attachments?.Clear();
        ChatRetryBanner.Visibility = Visibility.Collapsed;
        UpdateCompactBanner(conv);
        UpdateFollowUpBar(conv);
        _msgQueue?.ShowConversation(conv?.Id, _stream.IsBusy && _stream.Active?.Conv == conv);
        if (_workspace?.IsOpen == true) _workspace.Refresh();
        if (conv != null && !string.Equals(App.Settings.LastConversationId, conv.Id, StringComparison.Ordinal))
        {
            var next = App.Settings.Clone();
            next.LastConversationId = conv.Id;
            try { SettingsStore.Save(next); App.Settings = next; } catch { }
        }
        ScrollToBottom();
        UpdateControls();
    }

    private void SendDraft(string overrideText = null, string extraHiddenCtx = null, string extraDispNote = null)
    {
        if (_stream.IsBusy || _pendingStart) return;
        var text = (overrideText ?? ChatDraft.Text).Trim();
        var (hiddenCtx, dispNote) = overrideText == null ? _attachments.ConsumeAttachments() : (extraHiddenCtx ?? "", extraDispNote ?? "");
        if (text.Length == 0 && hiddenCtx.Length == 0) return;
        if (text.Length == 0) text = $"Review attached file(s): {dispNote}";
        else if (dispNote.Length > 0) text = $"{text}\n\n{dispNote}";

        var target = _launcher.GetChatTarget();
        if (target == null)
        {
            if (App.Settings.ChatServer == "Local")
            {
                // Preserve override prompts (e.g. follow-up chips) so _queueTimer sends them once the model is ready.
                if (overrideText != null)
                {
                    _loadingDraft = true;
                    try { ChatDraft.Text = text; ChatDraft.CaretIndex = text.Length; }
                    finally { _loadingDraft = false; }
                }
                RequestStartup();
            }
            return;
        }

        if (CurrentConversation == null)
        {
            var title = string.Join(" ", text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            if (title.Length > 48) title = title[..48] + "...";
            CurrentConversation = new Conversation { Title = title, TitleMode = "pending", UpdatedAt = DateTimeOffset.Now.ToString("o") };
            _history.Insert(0, CurrentConversation);
            ApplySidebarFilter();
            ChatList.SelectedItem = CurrentConversation;
        }

        var turn = new ChatTurn
        {
            TurnId = Guid.NewGuid().ToString("N"),
            Role = "user",
            Content = text,
            HiddenContext = string.IsNullOrEmpty(hiddenCtx) ? null : hiddenCtx,
            CreatedAt = DateTimeOffset.Now.ToString("o")
        };
        CurrentConversation.Messages.Add(turn);
        CurrentConversation.Draft = "";
        CurrentConversation.UpdatedAt = turn.CreatedAt;
        _loadingDraft = true;
        try { ChatDraft.Clear(); }
        finally { _loadingDraft = false; }
        _recallIdx = -1;
        ChatEmpty.Visibility = Visibility.Collapsed;
        ChatRetryBanner.Visibility = Visibility.Collapsed;
        _virt.AddTurn(turn, true);
        ScrollToBottom();
        if (ChatInfoPanel.Visibility == Visibility.Visible) _info.Update(CurrentConversation);
        else _info.UpdateContext(CurrentConversation);
        ChatFeedback.Text = "Waiting for the model...";
        SaveHistoryAsync();
        StartAssistantTurn(target);
    }

    private void StartAssistantTurn(ChatTarget target)
    {
        if (CurrentConversation == null || target == null) return;
        try
        {
            ChatFollowUpBar.Visibility = Visibility.Collapsed;
            CurrentConversation.IsGenerating = true;
            _stream.StartReply(target, CurrentConversation, (title, msg) =>
            {
                if (_stream.Active?.Cts.IsCancellationRequested == true) return false;
                var isFetch = title.Contains("web fetch", StringComparison.OrdinalIgnoreCase);
                var mode = App.Settings.ToolPermissionMode ?? "Ask";
                if (isFetch && App.Settings.AllowWebFetch && string.Equals(mode, "Ask", StringComparison.OrdinalIgnoreCase))
                    return true;
                return _approval.RequestApproval(title, msg, () => _closing || _stream.Active?.Cts.IsCancellationRequested == true);
            });
            _visualTimer.Start();
        }
        catch (Exception ex)
        {
            CurrentConversation.IsGenerating = false;
            ChatFeedback.Text = ex.Message;
        }
        UpdateControls();
    }

    private void TickReply()
    {
        var job = _stream.Active;
        if (job == null) return;
        var viewingJob = CurrentConversation == job.Conv;
        var done = job.Task.IsCompleted;

        if (viewingJob && (ChatWaiting.Visibility == Visibility.Visible || _activeWaitSlot?.Visibility == Visibility.Visible) && Environment.TickCount64 - _lastWaitWordTick >= 2400)
        {
            _lastWaitWordTick = Environment.TickCount64;
            var nextWord = WaitWords[Random.Shared.Next(WaitWords.Length)];
            if (nextWord == ChatWaitText.Text && WaitWords.Length > 1)
                nextWord = WaitWords[(Array.IndexOf(WaitWords, nextWord) + 1) % WaitWords.Length];
            ChatWaitText.Text = nextWord;
        }

        // Drain reasoning stream first so the thinking shimmer and timer start immediately.
        var rAdded = false;
        while (job.ReasoningQueue.TryDequeue(out var rChunk))
        {
            if (!job.IsThinking && !job.ThoughtDone)
            {
                job.IsThinking = true;
                job.ThinkClock.Start();
            }
            job.Reasoning.Append(rChunk);
            rAdded = true;
        }
        if (rAdded && job.Reply == null)
        {
            job.Turn = new ChatTurn
            {
                Role = "assistant",
                Content = "",
                CreatedAt = DateTimeOffset.Now.ToString("o"),
                ModelShortName = ChatUsage.ShortModelName(job.Target),
                ModelName = job.Target.Name,
                Provider = job.Target.Provider,
                RuntimeBrand = job.Target.IsLocal ? _launcher.Server.RuntimeBrand : ""
            };
            if (viewingJob)
            {
                _virt.AddTurn(job.Turn, true);
                job.Reply = _pendingReply;
                SetWaiting(true);
                ChatFeedback.Text = "Thinking...";
                UpdateThinkingVisibility();
            }
        }
        if (viewingJob && job.Reply?.ThinkPanel != null && (job.IsThinking || job.ThoughtDone))
        {
            job.Reply.ThinkPanel.Visibility = Visibility.Visible;
            if (job.IsThinking)
            {
                job.Reply.ThinkLabel.Text = $"Thinking... {job.ThinkClock.Elapsed.TotalSeconds:0.0}s";
                if (job.Reply.ThinkLabel.Foreground is not LinearGradientBrush)
                    job.Reply.ThinkLabel.Foreground = CreateThinkingShimmerBrush();
            }
            if (rAdded && (job.Reply.ThinkBody.Visibility == Visibility.Visible || App.Settings.ExpandThinking))
            {
                if (App.Settings.ExpandThinking && job.Reply.ThinkBody.Visibility != Visibility.Visible)
                    job.Reply.ThinkBody.Visibility = Visibility.Visible;
                job.Reply.ThinkBody.Text = job.Reasoning.ToString();
            }
        }

        // Crash-safe periodic save of partial streamed output every 4 seconds.
        if (job.Turn != null && job.Shown.Length > 0 && Environment.TickCount64 - _lastStreamSaveTick >= 4000)
        {
            _lastStreamSaveTick = Environment.TickCount64;
            job.Turn.Content = job.Shown.ToString();
            SaveHistoryAsync();
        }

        var delta = _stream.DrainVisibleDelta(done);
        if (delta.Length > 0)
        {
            if (job.IsThinking)
            {
                job.IsThinking = false;
                job.ThoughtDone = true;
                job.ThinkClock.Stop();
                if (viewingJob && job.Reply?.ThinkLabel != null)
                {
                    job.Reply.ThinkLabel.Foreground = MarkdownParser.GetBrush("#8EA0B5");
                    job.Reply.ThinkLabel.Text = $"Thought for {job.ThinkClock.Elapsed.TotalSeconds:0.0}s";
                    ChatFeedback.Text = "Generating reply...";
                }
            }
            if (job.Reply == null)
            {
                job.Turn = new ChatTurn
                {
                    Role = "assistant",
                    Content = "",
                    CreatedAt = DateTimeOffset.Now.ToString("o"),
                    ModelShortName = ChatUsage.ShortModelName(job.Target),
                    ModelName = job.Target.Name,
                    Provider = job.Target.Provider,
                    RuntimeBrand = job.Target.IsLocal ? _launcher.Server.RuntimeBrand : ""
                };
                if (viewingJob)
                {
                    _virt.AddTurn(job.Turn, true);
                    job.Reply = _pendingReply;
                    SetWaiting(true);
                    ChatFeedback.Text = "Generating reply...";
                }
            }
            if (viewingJob && job.Reply != null) _stream.AppendVisibleText(delta);
            else job.Shown.Append(delta);
        }

        if (viewingJob && job.Reply != null && !done) StepBubbleHeight(job.Reply);

        if (!done || job.ShownLen < job.Received.Length || !job.ReasoningQueue.IsEmpty) return;

        ClearBubbleHeightInterp();

        if (job.IsThinking)
        {
            job.IsThinking = false;
            job.ThoughtDone = true;
            job.ThinkClock.Stop();
        }
        if (job.Turn != null && job.Reasoning.Length > 0)
        {
            job.Turn.Reasoning = job.Reasoning.ToString();
            job.Turn.ThoughtSeconds = job.ThinkClock.Elapsed.TotalSeconds;
            job.ToolStats.Total++;
            job.ToolStats.Ok++;
            if (viewingJob && job.Reply?.ThinkLabel != null)
            {
                job.Reply.ThinkLabel.Foreground = MarkdownParser.GetBrush("#8EA0B5");
                job.Reply.ThinkLabel.Text = $"Thought for {job.Turn.ThoughtSeconds:0.0}s";
            }
        }

        var errMsg = "";
        if (job.Task.IsFaulted)
            errMsg = job.Task.Exception?.GetBaseException().Message ?? "Reply failed.";
        else if (job.Reply == null)
            errMsg = "The model returned no reply text.";
        if (job.Cts.IsCancellationRequested) errMsg = "Reply stopped.";

        if (job.Turn != null && job.Conv != null)
        {
            job.Turn.TurnId = job.TurnId;
            job.Turn.ToolStats = job.ToolStats.Total > 0 ? job.ToolStats : null;
            job.Turn.TruncatedByLength = job.TruncatedByLength;
            foreach (var tf in job.TouchedFiles) _touchedFiles.Add(tf);
            job.Turn.Content = ChatStreamingController.ApplyFinalToolPayloads(job.Received.ToString(), job.FinalToolPayloads);
            job.Conv.UpdatedAt = DateTimeOffset.Now.ToString("o");
            var tot = job.Metrics.TotalTokens ??
                (job.Metrics.InputTokens.HasValue && job.Metrics.CompletionTokens.HasValue
                    ? job.Metrics.InputTokens + job.Metrics.CompletionTokens : null);
            job.Turn.Usage = new TurnUsage
            {
                Input = job.Metrics.InputTokens,
                Output = job.Metrics.CompletionTokens,
                Cached = job.Metrics.CachedTokens,
                Total = tot
            };
            job.Turn.ContextLimit = job.Target.ContextLimit;
            job.Turn.ContextSource = job.Target.ContextSource;
            job.Turn.ElapsedSeconds = Math.Max(0.1, job.Clock.Elapsed.TotalSeconds);
            job.Turn.TokensPerSecond = job.Metrics.TokensPerSecond;
            if (job.Turn.TokensPerSecond <= 0)
            {
                var estTokens = job.Metrics.CompletionTokens is > 0
                    ? job.Metrics.CompletionTokens.Value
                    : job.Turn.Content.Length / 4.0;
                if (estTokens > 0)
                {
                    job.Turn.TokensPerSecond = estTokens / Math.Max(0.1, job.Clock.Elapsed.TotalSeconds);
                    job.Turn.RateEstimated = true;
                }
            }
            if (viewingJob && job.Reply != null)
            {
                if (job.Turn.ElapsedSeconds > 0) AddElapsedBadge(job.Reply.RatePanel, job.Turn);
                if (job.Turn.TokensPerSecond > 0) AddRateBadge(job.Reply.RatePanel, job.Turn);
                _stream.FinalizeControl(job.Reply, job.Turn.Content);
                _virt.UpdateTurnHeight(job.Reply.Root);
                if (ChatInfoPanel.Visibility == Visibility.Visible) _info.Update(job.Conv);
                else _info.UpdateContext(job.Conv);
            }
            job.Conv.Messages.Add(job.Turn);
            if (viewingJob)
            {
                ChatRetryBanner.Visibility = job.Turn.TruncatedByLength ? Visibility.Visible : Visibility.Collapsed;
                UpdateCompactBanner(job.Conv);
                UpdateFollowUpBar(job.Conv);
                if (_workspace?.IsOpen == true) _workspace.Refresh();
            }
            SaveHistoryAsync();
        }

        var finishedConv = job.Conv;
        if (finishedConv != null) finishedConv.IsGenerating = false;
        var finishedTarget = job.Target;
        var hadReply = job.Turn != null;
        _stream.ClearActive();
        ChatFeedback.Text = string.Join(" ", new[] { errMsg, _storageError }.Where(s => !string.IsNullOrEmpty(s)));

        if (_closing) { SaveHistoryNow(); Close(); return; }

        // Auto-send next queued message or fulfill a "Send now" request once the active reply finishes.
        QueuedMessage nextQueued = null;
        if (finishedConv != null && !string.IsNullOrEmpty(_forceNextQueuedId) &&
            string.Equals(_forceNextQueuedConvId, finishedConv.Id, StringComparison.Ordinal))
        {
            nextQueued = _msgQueue.TakeById(finishedConv.Id, _forceNextQueuedId);
            _forceNextQueuedConvId = null;
            _forceNextQueuedId = null;
        }
        else if (errMsg.Length == 0 && finishedConv != null && finishedConv == CurrentConversation)
        {
            nextQueued = _msgQueue.Dequeue(finishedConv.Id);
        }

        UpdateControls();
        if (nextQueued != null && finishedConv == CurrentConversation)
        {
            SendDraft(nextQueued.Text, nextQueued.HiddenContext, nextQueued.DisplayNote);
            return;
        }

        if (IsActive) ChatDraft.Focus();
        if (errMsg.Length == 0 && hadReply && finishedConv != null)
        {
            _stream.StartAutoTitleAsync(finishedConv, finishedTarget, (conv, title) =>
            {
                Dispatcher.Invoke(() =>
                {
                    if (!_history.Contains(conv) || conv.TitleMode != "pending") return;
                    if (!string.IsNullOrEmpty(title))
                    {
                        conv.Title = title;
                        RefreshConversations(true);
                        if (_stream.StartTitleReveal(conv, CurrentConversation, ChatTitle)) _visualTimer.Start();
                    }
                    conv.TitleMode = "auto";
                    SaveHistoryAsync();
                    UpdateTitleRing();
                });
            }, () => Dispatcher.Invoke(UpdateTitleRing));
            UpdateTitleRing();
        }
    }

    private void RequestStartup()
    {
        if (_launcher.SelectedModel == null)
        {
            ChatFeedback.Text = "Select or download a GGUF model in the main window first.";
            return;
        }
        if (_launcher.Server.Server == null)
        {
            if (App.Settings.ChatAutoStart == "Never")
            {
                ChatFeedback.Text = "Start the server in the main window, then send the draft.";
                return;
            }
            if (App.Settings.ChatAutoStart != "Always")
            {
                var msg = $"Start {_launcher.SelectedBrandNoun()} with {_launcher.SelectedModel.Name} and send this message when the model is ready?";
                var res = AppDialog.Show(this, "Start local server?", msg, "Start and send", "Not now", remember: true);
                if (res.Remember)
                {
                    var next = App.Settings.Clone();
                    next.ChatAutoStart = res.Accepted ? "Always" : "Never";
                    try { SettingsStore.Save(next); App.Settings = next; }
                    catch (Exception ex) { _storageError = $"Could not save the startup choice. {ex.Message}"; }
                }
                if (!res.Accepted) return;
            }
            try { _launcher.StartSelectedModel(); _launcher.UpdateButtons(); }
            catch (Exception ex) { ChatFeedback.Text = ex.Message; _launcher.SetStatus(ex.Message); _launcher.UpdateButtons(); return; }
        }
        _pendingStart = true;
        ChatFeedback.Text = "Your message will send when the model is ready.";
        UpdateControls();
    }

    private ReplyUiHandle BuildMessageControl(ChatTurn turn, bool pop)
    {
        var isUser = turn.Role == "user";
        var align = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        var root = new StackPanel { Margin = isUser ? new Thickness(56, 0, 0, 16) : new Thickness(0, 0, 28, 16) };
        var bubble = new Border
        {
            HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            MaxWidth = isUser ? 680 : MessageRenderer.ReadableMaxWidth + 24,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(isUser ? 13 : 14, isUser ? 9 : 12, isUser ? 13 : 14, isUser ? 9 : 12),
            Background = MarkdownParser.GetBrush(isUser ? "#25405C" : "#1C2530"),
            BorderBrush = MarkdownParser.GetBrush(isUser ? "#325374" : "#283647"),
            BorderThickness = new Thickness(1)
        };
        var textCtrl = MessageRenderer.CreateMessageControl(turn.Content, isUser, streaming: !isUser && _stream.Active?.Turn == turn);
        Menus.AttachText((Control)textCtrl, true);
        var surf = new Grid();
        Border thinkPanel = null;
        TextBlock thinkLabel = null;
        TextBox thinkBody = null;
        StackPanel waitSlot = null;
        if (!isUser)
        {
            var hasThought = !string.IsNullOrEmpty(turn.Reasoning) || turn.ThoughtSeconds > 0;
            thinkLabel = new TextBlock
            {
                Text = hasThought ? $"Thought for {turn.ThoughtSeconds:0.0}s" : "Thinking...",
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = MarkdownParser.GetBrush("#8EA0B5"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var thinkHeader = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent
            };
            thinkHeader.Children.Add(MarkdownParser.CreateThoughtIcon());
            thinkHeader.Children.Add(thinkLabel);
            thinkBody = new TextBox
            {
                Style = null,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(22, 4, 4, 2),
                Margin = new Thickness(0, 2, 0, 0),
                Foreground = MarkdownParser.GetBrush("#8FA3BA"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsReadOnly = true,
                Text = turn.Reasoning ?? "",
                Visibility = hasThought && App.Settings.ExpandThinking && !string.IsNullOrEmpty(turn.Reasoning) ? Visibility.Visible : Visibility.Collapsed
            };
            var thinkStack = new StackPanel();
            thinkStack.Children.Add(thinkHeader);
            thinkStack.Children.Add(thinkBody);
            thinkPanel = new Border
            {
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0, 2, 0, 2),
                Margin = new Thickness(0, 0, 0, 4),
                Child = thinkStack,
                Visibility = hasThought ? Visibility.Visible : Visibility.Collapsed
            };
            thinkHeader.PreviewMouseLeftButtonDown += (_, e) =>
            {
                var show = thinkBody.Visibility != Visibility.Visible;
                if (show && _stream.Active?.Turn == turn)
                    thinkBody.Text = _stream.Active.Reasoning.ToString();
                if (string.IsNullOrEmpty(thinkBody.Text)) return;
                thinkBody.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                e.Handled = true;
            };
            waitSlot = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed
            };
            var wrap = new StackPanel();
            wrap.Children.Add(thinkPanel);
            wrap.Children.Add(textCtrl);
            wrap.Children.Add(waitSlot);
            surf.Children.Add(wrap);
        }
        else
        {
            surf.Children.Add(textCtrl);
        }
        bubble.Child = surf;
        root.Children.Add(bubble);

        var details = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = align,
            Margin = new Thickness(2, 3, 2, 0)
        };
        TextElement.SetForeground(details, MarkdownParser.GetBrush("#ACB9CA"));
        TextElement.SetFontSize(details, 11);

        var who = isUser ? "You" : !string.IsNullOrEmpty(turn.ModelShortName) ? turn.ModelShortName : "Assistant";
        var whoTip = !isUser && !string.IsNullOrEmpty(turn.ModelName) ? turn.ModelName : who;
        AddDetail(details, isUser ? "user-round" : "bot", who, whoTip);

        if (DateTimeOffset.TryParse(turn.CreatedAt, out var dt))
        {
            var loc = dt.ToLocalTime();
            AddDetail(details, "clock-3", loc.ToString("MMM d, h:mm tt"), loc.ToString("f"));
        }

        var rate = new StackPanel { Orientation = Orientation.Horizontal };
        if (turn.ElapsedSeconds > 0) AddElapsedBadge(rate, turn);
        if (turn.TokensPerSecond > 0) AddRateBadge(rate, turn);
        details.Children.Add(rate);

        var tag = new MessageTag { Control = textCtrl, Turn = turn, Action = "copy" };
        var copy = new Button
        {
            Style = FindResource("ChatIconButton") as Style,
            Content = Icons.Create("copy", 14, "#BCD2EC"),
            ToolTip = "Copy message",
            IsEnabled = !string.IsNullOrEmpty(turn.Content),
            Tag = tag
        };
        AutomationProperties.SetName(copy, "Copy message");
        details.Children.Add(copy);

        // Quick lifecycle action buttons with Lucide icons & crisp compact style.
        var turnBtnStyle = FindResource("TurnActionButton") as Style;
        Button MakeTurnBtn(string iconName, string label, string tip, Action onClick, string iconHex = "#8EA0B5")
        {
            var b = new Button
            {
                Style = turnBtnStyle,
                Content = Icons.ButtonLabel(iconName, label, iconHex, 11, 4),
                ToolTip = tip,
                Margin = new Thickness(2, 0, 0, 0)
            };
            b.Click += (_, _) => onClick();
            return b;
        }
        if (isUser)
            details.Children.Add(MakeTurnBtn("pencil", "Edit", "Edit and resend message", () => BeginEditUserTurn(turn)));
        else
            details.Children.Add(MakeTurnBtn("refresh-cw", "Retry", "Regenerate reply", () => RegenerateTurn(turn)));
        details.Children.Add(MakeTurnBtn("git-branch", "Fork", "Branch conversation from here", () => ForkFromTurn(turn)));
        if (!isUser && turn.ToolStats is { Total: > 0 })
        {
            var ts = turn.ToolStats;
            var summaryTxt = $"{ts.Total} {(ts.Total == 1 ? "tool" : "tools")}" +
                (ts.FilesCreated > 0 ? $" · {ts.FilesCreated} created" : "") +
                (ts.FilesEdited > 0 ? $" · {ts.FilesEdited} edited" : "") +
                (ts.Failed > 0 ? $" · {ts.Failed} err" : "");
            var toolMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0) };
            toolMeta.Children.Add(Icons.Create("zap", 11, ts.Failed > 0 ? "#F59A9A" : "#ACB9CA"));
            toolMeta.Children.Add(new TextBlock { Text = summaryTxt, FontSize = 11, Foreground = MarkdownParser.GetBrush(ts.Failed > 0 ? "#F59A9A" : "#ACB9CA"), Margin = new Thickness(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            details.Children.Add(toolMeta);
            if (!string.IsNullOrEmpty(turn.TurnId) && (ts.FilesCreated > 0 || ts.FilesEdited > 0))
            {
                details.Children.Add(MakeTurnBtn("undo-2", "Undo turn", "Revert all file edits from this turn", () =>
                {
                    var (ok, fail, sumMsg) = LocalAgenticHydra.Tools.FileCheckpointStore.RevertTurn(turn.TurnId);
                    ChatFeedback.Text = fail > 0 ? $"Reverted {ok}, failed {fail}." : $"Reverted {ok} file change(s).";
                    if (_workspace?.IsOpen == true) _workspace.Refresh();
                    if (fail > 0) AppDialog.Show(this, "Partial revert", sumMsg, kind: DialogKind.Info);
                }, "#F3C37A"));
            }
        }
        root.Children.Add(details);
        root.Tag = tag;

        Menus.Attach(root,
        [
            new() { Label = "Copy clean text", Enable = _ => !string.IsNullOrEmpty(GetTurnText(turn)), Run = _ =>
            {
                Clipboard.SetText(ChatStreamingController.StripToolAndThoughtFences(GetTurnText(turn)));
                ChatFeedback.Text = "Clean text copied.";
            } },
            new() { Label = "Copy raw Markdown", Enable = _ => !string.IsNullOrEmpty(GetTurnText(turn)), Run = _ =>
            {
                Clipboard.SetText(GetTurnText(turn));
                ChatFeedback.Text = "Markdown copied.";
            } },
            new() { Label = "Fork conversation here", Enable = _ => !_stream.IsBusy && CurrentConversation != null, Run = _ => ForkFromTurn(turn) },
            new() { Label = isUser ? "Edit & resend" : "Regenerate reply", Enable = _ => !_stream.IsBusy && CurrentConversation != null, Run = _ =>
            {
                if (isUser) BeginEditUserTurn(turn);
                else RegenerateTurn(turn);
            } },
            new() { Label = "Inspect turn JSON", Enable = _ => true, Run = _ => TurnInspectorDialog.Show(this, turn) }
        ]);
        if (pop) Animations.BubblePop(bubble, isUser);
        return new ReplyUiHandle
        {
            Root = root,
            Bubble = bubble,
            Surface = surf,
            TextControl = textCtrl,
            RatePanel = rate,
            CopyButton = copy,
            Tag = tag,
            ThinkPanel = thinkPanel,
            ThinkLabel = thinkLabel,
            ThinkBody = thinkBody,
            WaitSlot = waitSlot
        };
    }

    private static LinearGradientBrush CreateThinkingShimmerBrush()
    {
        var g1 = new GradientStop(Color.FromRgb(0x7B, 0x90, 0xA8), -0.4);
        var g2 = new GradientStop(Color.FromRgb(0xEC, 0xF4, 0xFF), -0.15);
        var g3 = new GradientStop(Color.FromRgb(0x7B, 0x90, 0xA8), 0.1);
        var brush = new LinearGradientBrush(new GradientStopCollection { g1, g2, g3 }, new Point(0, 0.5), new Point(1, 0.5));
        if (SystemParameters.ClientAreaAnimation)
        {
            var dur = new Duration(TimeSpan.FromSeconds(1.35));
            g1.BeginAnimation(GradientStop.OffsetProperty, new DoubleAnimation(-0.4, 1.0, dur) { RepeatBehavior = RepeatBehavior.Forever });
            g2.BeginAnimation(GradientStop.OffsetProperty, new DoubleAnimation(-0.15, 1.25, dur) { RepeatBehavior = RepeatBehavior.Forever });
            g3.BeginAnimation(GradientStop.OffsetProperty, new DoubleAnimation(0.1, 1.5, dur) { RepeatBehavior = RepeatBehavior.Forever });
        }
        return brush;
    }

    private string GetTurnText(ChatTurn turn)
    {
        if (_stream.Active?.Turn == turn) return _stream.Active.Shown.ToString();
        return turn.Content ?? "";
    }

    private static void AddDetail(StackPanel panel, string icon, string value, string tip)
    {
        var grp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0), ToolTip = tip };
        grp.Children.Add(Icons.Create(icon, 12, "#ACB9CA"));
        grp.Children.Add(new TextBlock { Margin = new Thickness(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Text = value });
        panel.Children.Add(grp);
    }

    private static void AddElapsedBadge(StackPanel panel, ChatTurn turn)
    {
        var secs = turn.ElapsedSeconds;
        var lbl = secs >= 60 ? $"{(int)(secs / 60)}m {secs % 60:0.0}s" : $"{secs:0.0}s";
        AddDetail(panel, "clock-3", lbl, $"Total task time: {secs:0.0}s");
    }

    private void AddRateBadge(StackPanel panel, ChatTurn turn)
    {
        var lbl = $"{turn.TokensPerSecond:N1} tok/s";
        if (turn.RateEstimated) lbl = "~" + lbl;
        var brand = turn.Provider == "Local"
            ? (!string.IsNullOrEmpty(turn.RuntimeBrand) ? turn.RuntimeBrand : RuntimeResolver.GetSelectedBrand(App.Settings, _launcher.SelectedModel))
            : "llama.cpp";
        AddDetail(panel, "gauge", lbl, turn.RateEstimated ? "Average across the request" : $"Generation speed reported by {brand}");
    }

    public void RefreshModels()
    {
        _pickerMode = "";
        UpdateModelPicker();
        UpdateControls();
    }

    private void UpdateModelPicker()
    {
        var cfg = App.Settings;
        var local = cfg.ChatServer == "Local";
        _settingModel = true;
        try
        {
            object selected;
            if (local)
            {
                var models = _launcher.PickerModels.Cast<object>().ToList();
                if (_pickerMode != "Local" || _pickerItems.Count != models.Count)
                {
                    _pickerItems = models;
                    ChatModelPicker.ItemTemplate = FindResource("ChatLocalModelItem") as DataTemplate;
                    if (!_filteringModel) ChatModelPicker.ItemsSource = _pickerItems;
                    _pickerMode = "Local";
                }
                selected = _launcher.SelectedModel;
                ChatModelPicker.ToolTip = _launcher.SelectedModel?.Name ?? "Add a GGUF in the main window.";
            }
            else
            {
                if (_pickerMode != "External" || !ReferenceEquals(_pickerSettings, cfg))
                {
                    _pickerItems = new[] { cfg.ServerModel }.Concat(cfg.ServerModels ?? [])
                        .Where(s => !string.IsNullOrEmpty(s)).Distinct().OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                        .Cast<object>().ToList();
                    ChatModelPicker.ItemTemplate = FindResource("ChatExternalModelItem") as DataTemplate;
                    if (!_filteringModel) ChatModelPicker.ItemsSource = _pickerItems;
                    _pickerMode = "External";
                    _pickerSettings = cfg;
                }
                selected = cfg.ServerModel;
                ChatModelPicker.ToolTip = !string.IsNullOrEmpty(cfg.ServerModel) ? $"{cfg.ServerModel} ({cfg.ChatServer})" : "Choose a model in Settings > Servers.";
            }
            if (!_filteringModel && !Equals(ChatModelPicker.SelectedItem, selected)) ChatModelPicker.SelectedItem = selected;
            ChatModelPicker.IsEnabled = !(_stream.IsBusy || _pendingStart) && (_pickerItems.Count > 0 || ChatModelPicker.HasItems);
            UpdateThinkingVisibility();
        }
        finally { _settingModel = false; }
    }

    private void UpdateThinkingVisibility()
    {
        var name = App.Settings.ChatServer == "Local" ? _launcher.SelectedModel?.Name : App.Settings.ServerModel;
        var show = ChatClient.IsThinkingModel(name);
        ChatThinkingPicker.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ChatThinkingPicker.IsEnabled = !(_stream.IsBusy || _pendingStart);
    }

    private void StepBubbleHeight(ReplyUiHandle reply)
    {
        if (!SystemParameters.ClientAreaAnimation || reply?.Bubble == null || reply.Surface == null) return;
        var b = reply.Bubble;
        var padV = b.Padding.Top + b.Padding.Bottom + b.BorderThickness.Top + b.BorderThickness.Bottom;
        var padH = b.Padding.Left + b.Padding.Right + b.BorderThickness.Left + b.BorderThickness.Right;
        var availW = Math.Max(120, (b.ActualWidth > 0 ? b.ActualWidth : MessageRenderer.ReadableMaxWidth + 24) - padH);
        reply.Surface.Measure(new Size(availW, double.PositiveInfinity));
        var targetH = Math.Ceiling(reply.Surface.DesiredSize.Height + padV);
        if (targetH <= padV + 2) return;

        if (_interpBubble != b || double.IsNaN(_bubbleRenderedH))
        {
            _interpBubble = b;
            _bubbleRenderedH = b.ActualHeight > 0 ? b.ActualHeight : targetH;
            b.ClipToBounds = true;
            return;
        }
        var diff = targetH - _bubbleRenderedH;
        if (Math.Abs(diff) < 0.8)
        {
            _bubbleRenderedH = targetH;
            if (!double.IsNaN(b.Height)) b.Height = double.NaN;
            return;
        }
        _bubbleRenderedH += diff * 0.28;
        b.Height = _bubbleRenderedH;
    }

    private void ClearBubbleHeightInterp()
    {
        if (_interpBubble != null)
        {
            _interpBubble.Height = double.NaN;
            _interpBubble = null;
        }
        _bubbleRenderedH = double.NaN;
    }

    private void PopulatePermissionPicker()
    {
        var modes = new (string Id, string Label, string Icon, string Tip)[]
        {
            ("Ask", "Ask", "info", "Ask before editing files or fetching URLs"),
            ("ReadOnly", "Read Only", "file-search", "Allow reads and web search only; block file writes & downloads"),
            ("WorkspaceAuto", "Workspace Auto", "folder-open", "Auto-allow file edits in workspace; ask for web"),
            ("AutoWeb", "Auto Web", "link", "Auto-allow web fetch & download; ask for file edits"),
            ("Turbo", "Turbo", "gauge", "Allow modifying, creating, or deleting ANY files without prompting")
        };
        Icons.EnsureLoaded();
        var items = new List<PermissionOption>(modes.Length);
        foreach (var m in modes)
        {
            Icons.All.TryGetValue(m.Icon, out var geo);
            var brush = MarkdownParser.GetBrush(m.Id == "Turbo" ? "#F3C37A" : "#B9C9DC");
            items.Add(new PermissionOption(m.Id, m.Label, geo, m.Tip, brush));
        }
        var cur = App.Settings.ToolPermissionMode ?? "Ask";
        ChatPermissionPicker.ItemsSource = items;
        ChatPermissionPicker.SelectedItem = items.FirstOrDefault(x => string.Equals(x.Id, cur, StringComparison.OrdinalIgnoreCase)) ?? items[0];
    }

    private void ChatPermissionPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChatPermissionPicker.SelectedItem is not PermissionOption opt) return;
        if (string.Equals(App.Settings.ToolPermissionMode, opt.Id, StringComparison.OrdinalIgnoreCase)) return;
        var next = App.Settings.Clone();
        next.ToolPermissionMode = opt.Id;
        try { SettingsStore.Save(next); App.Settings = next; }
        catch (Exception ex) { AppPaths.Log($"Could not save tool permission mode: {ex.Message}", "Warning"); }
    }

    private void ChatThinkingPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || ChatThinkingPicker.SelectedItem is not string eff) return;
        if (string.Equals(App.Settings.ThinkingEffort, eff, StringComparison.OrdinalIgnoreCase)) return;
        var next = App.Settings.Clone();
        next.ThinkingEffort = eff;
        try { SettingsStore.Save(next); App.Settings = next; } catch { }
    }

    private void ChatModelPicker_OnDropDownOpened(object sender, EventArgs e)
    {
        if (_modelSearchBox == null)
        {
            ChatModelPicker.ApplyTemplate();
            _modelSearchBox = ChatModelPicker.Template.FindName("ModelSearchBox", ChatModelPicker) as TextBox;
            if (_modelSearchBox != null)
            {
                _modelSearchBox.TextChanged += (_, _) => ApplyModelFilter();
                _modelSearchBox.PreviewKeyDown += ModelSearchBox_OnPreviewKeyDown;
            }
        }
        if (_modelSearchBox != null)
        {
            _modelSearchBox.Text = "";
            ApplyModelFilter();
            Dispatcher.BeginInvoke(() => _modelSearchBox.Focus(), DispatcherPriority.Input);
        }
    }

    private void ChatModelPicker_OnDropDownClosed(object sender, EventArgs e)
    {
        _filteringModel = false;
        if (_modelSearchBox != null && _modelSearchBox.Text.Length > 0) _modelSearchBox.Text = "";
        _settingModel = true;
        try
        {
            ChatModelPicker.ItemsSource = _pickerItems;
            var sel = App.Settings.ChatServer == "Local" ? (object)_launcher.SelectedModel : App.Settings.ServerModel;
            if (!Equals(ChatModelPicker.SelectedItem, sel)) ChatModelPicker.SelectedItem = sel;
        }
        finally { _settingModel = false; }
    }

    private void ApplyModelFilter()
    {
        var q = _modelSearchBox?.Text.Trim() ?? "";
        _filteringModel = q.Length > 0;
        var filtered = q.Length == 0
            ? _pickerItems
            : _pickerItems.Where(item => (item is ModelEntry m ? m.Name : item?.ToString() ?? "")
                .Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        _settingModel = true;
        try
        {
            ChatModelPicker.ItemsSource = filtered;
            if (!_filteringModel)
            {
                var sel = App.Settings.ChatServer == "Local" ? (object)_launcher.SelectedModel : App.Settings.ServerModel;
                ChatModelPicker.SelectedItem = sel;
            }
        }
        finally { _settingModel = false; }
    }

    private void ModelSearchBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { ChatModelPicker.IsDropDownOpen = false; e.Handled = true; }
        else if (e.Key == Key.Enter && ChatModelPicker.Items.Count > 0)
        {
            var first = ChatModelPicker.Items[0];
            ChatModelPicker.IsDropDownOpen = false;
            ChatModelPicker.SelectedItem = first;
            e.Handled = true;
        }
    }

    private void SetWaiting(bool visible)
    {
        var targetSlot = visible && _stream.Active?.Conv == CurrentConversation ? _stream.Active?.Reply?.WaitSlot : null;
        var wasWaiting = ChatWaiting.Visibility == Visibility.Visible || _activeWaitSlot?.Visibility == Visibility.Visible;

        if (!visible)
        {
            if (!wasWaiting) return;
            ThinkingPatterns.Apply(_thinking, _waitPattern ?? ThinkingPatterns.All[0], false);
            ChatWaiting.Visibility = Visibility.Collapsed;
            if (_activeWaitSlot != null) { _activeWaitSlot.Visibility = Visibility.Collapsed; _activeWaitSlot = null; }
            MoveWaitContentTo(ChatWaitStack);
            return;
        }

        if (!wasWaiting)
        {
            _waitPattern = App.Settings.ThinkingRandom
                ? ThinkingPatterns.All.Where(p => p.Id != _waitPattern?.Id).OrderBy(_ => Random.Shared.Next()).First()
                : ThinkingPatterns.Get(App.Settings.ThinkingPattern);
            ChatWaitText.Text = WaitWords[Random.Shared.Next(WaitWords.Length)];
            _lastWaitWordTick = Environment.TickCount64;
        }

        if (targetSlot != null)
        {
            if (_activeWaitSlot != targetSlot)
            {
                if (_activeWaitSlot != null) _activeWaitSlot.Visibility = Visibility.Collapsed;
                MoveWaitContentTo(targetSlot);
                targetSlot.Visibility = Visibility.Visible;
                _activeWaitSlot = targetSlot;
            }
            ChatWaiting.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (_activeWaitSlot != null) { _activeWaitSlot.Visibility = Visibility.Collapsed; _activeWaitSlot = null; }
            MoveWaitContentTo(ChatWaitStack);
            ChatWaiting.Visibility = Visibility.Visible;
        }

        ThinkingPatterns.Apply(_thinking, _waitPattern ?? ThinkingPatterns.All[0], true);
        if (_followBottom) ScrollToBottom();
    }

    private void MoveWaitContentTo(Panel dest)
    {
        if (ChatWaitAnim.Parent is Panel p1 && p1 != dest) p1.Children.Remove(ChatWaitAnim);
        if (ChatWaitText.Parent is Panel p2 && p2 != dest) p2.Children.Remove(ChatWaitText);
        if (!dest.Children.Contains(ChatWaitAnim)) dest.Children.Add(ChatWaitAnim);
        if (!dest.Children.Contains(ChatWaitText)) dest.Children.Add(ChatWaitText);
    }

    private void SetTitleRing(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        if (ChatTitleRing.Visibility == vis) return;
        ChatTitleRing.Visibility = vis;
        DoubleAnimation spin = null;
        if (visible && SystemParameters.ClientAreaAnimation)
            spin = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(940))) { RepeatBehavior = RepeatBehavior.Forever };
        ChatTitleSpin.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    private void UpdateTitleRing() =>
        SetTitleRing(_stream.Reveal != null || (_stream.IsTitleWorking && _stream.TitleConv == CurrentConversation));

    private void RefreshConversations(bool keepHeader = false)
    {
        _refreshing = true;
        try
        {
            ApplySidebarFilter();
            ChatList.SelectedItem = CurrentConversation;
            if (CurrentConversation != null && !keepHeader)
            {
                _stream.ClearReveal();
                ChatTitle.Text = CurrentConversation.Title;
                UpdateTitleRing();
            }
            if (ChatInfoPanel.Visibility == Visibility.Visible) _info.Update(CurrentConversation);
            else _info.UpdateContext(CurrentConversation);
        }
        finally { _refreshing = false; }
    }

    private void RenameConversation(Conversation conv)
    {
        var res = AppDialog.Show(this, "Rename chat", "", "Save", "Cancel", inputLabel: "_Title", value: conv.Title, inputLimit: 72);
        if (!res.Accepted) return;
        conv.Title = res.Text;
        conv.TitleMode = "manual";
        RefreshConversations();
        SaveHistoryAsync();
    }

    private void DeleteConversation(Conversation conv, bool skipConfirm = false) =>
        DeleteConversations([conv], skipConfirm);

    private void DeleteConversations(IReadOnlyList<Conversation> convs, bool skipConfirm = false)
    {
        var active = _stream.Active?.Conv;
        var list = convs.Where(c => c != null && c != active).Distinct().ToList();
        if (list.Count == 0)
        {
            if (convs.Contains(active)) ChatFeedback.Text = "Stop the active reply before deleting that chat.";
            return;
        }
        if (!skipConfirm)
        {
            var title = list.Count == 1 ? "Delete chat?" : $"Delete {list.Count} chats?";
            var msg = list.Count == 1
                ? $"Delete '{list[0].Title}' and its messages from this PC?"
                : $"Delete {list.Count} selected chats and their messages from this PC?";
            var res = AppDialog.Show(this, title, msg, list.Count == 1 ? "Delete chat" : "Delete chats", "Keep chats", DialogKind.Danger);
            if (!res.Accepted) return;
        }
        var deletedCurrent = CurrentConversation != null && list.Contains(CurrentConversation);
        _refreshing = true;
        try
        {
            foreach (var conv in list)
            {
                _msgQueue?.Clear(conv.Id);
                _virt.RemoveConversation(conv);
                _history.Remove(conv);
            }
            ApplySidebarFilter();
        }
        finally { _refreshing = false; }
        if (deletedCurrent)
        {
            ChatList.SelectedIndex = -1;
            ShowConversation(null);
        }
        SaveHistoryAsync();
    }

    private void ExportConversation()
    {
        if (CurrentConversation == null || CurrentConversation.Messages.Count == 0) return;
        var invalid = Path.GetInvalidFileNameChars();
        var fname = new string(CurrentConversation.Title.Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim(' ', '.');
        if (fname.Length == 0) fname = "Conversation";
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export conversation",
            Filter = "Markdown (*.md)|*.md|JSON (*.json)|*.json|HTML transcript (*.html)|*.html",
            DefaultExt = ".md",
            OverwritePrompt = false,
            FileName = fname
        };
        if (dlg.ShowDialog(this) != true) return;
        var replace = File.Exists(dlg.FileName);
        if (replace && !AppDialog.Show(this, "Replace chat export?", $"Replace the existing file?\n\n{dlg.FileName}", "Replace", "Cancel").Accepted) return;
        var ext = Path.GetExtension(dlg.FileName);
        var asHtml = dlg.FilterIndex == 3 || string.Equals(ext, ".html", StringComparison.OrdinalIgnoreCase);
        var asJson = !asHtml && (dlg.FilterIndex == 2 || string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase));
        var payload = asHtml ? ChatStore.ToHtmlExport(CurrentConversation) : ChatStore.ToExport(CurrentConversation, asJson);
        ChatStore.WriteAtomic(dlg.FileName, payload, replace);
        ChatFeedback.Text = $"Exported {Path.GetFileName(dlg.FileName)}.";
    }

    private void SaveHistoryNow()
    {
        if (!_canSave) return;
        try { ChatStore.Save(_history.ToList()); }
        catch (Exception ex) { _storageError = $"Could not save chats. {ex.Message}"; }
    }

    private void SaveHistoryAsync()
    {
        if (!_canSave) return;
        var snap = _history.ToList();
        _ = ChatStore.SaveAsync(snap).ContinueWith(t =>
        {
            if (t.IsFaulted)
                Dispatcher.Invoke(() => _storageError = $"Could not save chats. {t.Exception?.GetBaseException().Message}");
        });
    }

    private static void ShowCopyCheck(Button btn)
    {
        var orig = btn.Content;
        btn.Content = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 20 6 L 9 17 L 4 12"),
            Stroke = MarkdownParser.GetBrush("#9BE7B5"),
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        t.Tick += (_, _) => { t.Stop(); btn.Content = orig; };
        t.Start();
    }

    private void ScrollToBottom()
    {
        _followBottom = true;
        QueueScrollBottom();
    }

    private void QueueScrollBottom()
    {
        if (_scrollQueued) return;
        _scrollQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _scrollQueued = false;
            if (!_followBottom) return;
            SmoothScroll.Cancel(ChatScroll);
            ChatScroll.ScrollToVerticalOffset(ChatScroll.ScrollableHeight);
        }, DispatcherPriority.Background);
    }

    private void UpdateJumpButton()
    {
        var avail = ChatScroll.ScrollableHeight > 0 && ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset > 54;
        var vis = avail ? Visibility.Visible : Visibility.Collapsed;
        var hasMsgs = CurrentConversation?.Messages.Count > 1;
        ChatJumpPrev.Visibility = hasMsgs ? Visibility.Visible : Visibility.Collapsed;
        ChatJumpNext.Visibility = hasMsgs ? Visibility.Visible : Visibility.Collapsed;
        if (ChatJumpBottom.Visibility == vis) return;
        ChatJumpBottom.Visibility = vis;
        if (avail)
        {
            Animations.Ease(ChatJumpScale, ScaleTransform.ScaleXProperty, 0.83, 1.0);
            Animations.Ease(ChatJumpScale, ScaleTransform.ScaleYProperty, 0.83, 1.0);
            Animations.Ease(ChatJumpBottom, UIElement.OpacityProperty, 0, 1.0);
        }
    }

    private void ChatScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource != ChatScroll) return;
        if (e.VerticalChange < -0.5 && e.ExtentHeightChange <= 0.1)
            _followBottom = ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset < 36;
        else if (e.VerticalChange != 0 && e.ExtentHeightChange == 0)
            _followBottom = ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset < 36;
        if (e.ExtentHeightChange > 0 && _followBottom) QueueScrollBottom();
        if (e.VerticalChange != 0) { _quote.Hide(); _virt.UpdateViewport(); }
        UpdateJumpButton();
    }

    private void ChatScroll_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        _quote.Hide();
        var w = ChatScroll.ViewportWidth > 44 ? ChatScroll.ViewportWidth - 44 : 680.0;
        _virt.ResetHeights(w);
        _virt.UpdateViewport();
    }

    private void ChatModelPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingModel || ChatModelPicker.SelectedItem == null) return;
        if (_stream.IsBusy || _pendingStart) { UpdateModelPicker(); return; }
        try
        {
            if (App.Settings.ChatServer == "Local" && ChatModelPicker.SelectedItem is ModelEntry entry)
            {
                if (entry == _launcher.SelectedModel) return;
                if (_launcher.Server.Server != null && !string.Equals(entry.Path, _launcher.Server.ActiveModel?.Path, StringComparison.OrdinalIgnoreCase))
                {
                    if (!AppDialog.Show(this, "Switch local model?",
                        $"Stop {_launcher.Server.ActiveModel?.Name} and select {entry.Name} for the next chat message?",
                        "Switch model", "Keep current").Accepted) return;
                    _launcher.StopServerAndReset();
                }
                _launcher.SelectOrAddModel(entry.Path);
                ChatFeedback.Text = $"Selected {entry.Name}.";
            }
            else if (ChatModelPicker.SelectedItem is string modelId && modelId != App.Settings.ServerModel)
            {
                var next = App.Settings.Clone();
                next.ServerModel = modelId;
                SettingsStore.Save(next);
                App.Settings = next;
                ChatFeedback.Text = $"Selected {modelId}.";
            }
        }
        catch (Exception ex) { ChatFeedback.Text = ex.Message; }
        finally { UpdateControls(); _info.UpdateContext(CurrentConversation); }
    }

    private void NewChat_OnClick(object sender, RoutedEventArgs e) { ChatList.SelectedIndex = -1; ShowConversation(null); ChatDraft.Focus(); }

    private void ChatSettings_OnClick(object sender, RoutedEventArgs e) => _settingsPopup.Toggle();
    private void ChatList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || ChatList.SelectedItems.Count != 1) return;
        if (ChatList.SelectedItem is Conversation c && c != CurrentConversation) ShowConversation(c);
    }
    private void ContextButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!ChatContextPopup.IsOpen) _info.UpdateContext(CurrentConversation);
        ChatContextPopup.IsOpen = !ChatContextPopup.IsOpen;
    }
    private void InfoButton_OnClick(object sender, RoutedEventArgs e)
    {
        var open = ChatInfoPanel.Visibility != Visibility.Visible;
        if (open) _workspace?.SetVisible(false);
        _info.SetVisible(open);
    }
    private void InfoClose_OnClick(object sender, RoutedEventArgs e) { _info.SetVisible(false); ChatInfoButton.Focus(); }
    private void Export_OnClick(object sender, RoutedEventArgs e) { try { ExportConversation(); } catch (Exception ex) { AppDialog.Show(this, "Could not export chat", ex.Message, kind: DialogKind.Error); } }
    private void JumpBottom_OnClick(object sender, RoutedEventArgs e) => ScrollToBottom();
    private void PlusButton_OnClick(object sender, RoutedEventArgs e) => ChatPlusPopup.IsOpen = !ChatPlusPopup.IsOpen;
    private void AttachFileItem_OnClick(object sender, RoutedEventArgs e) { ChatPlusPopup.IsOpen = false; _attachments.BrowseAndAttach(); }
    private void PromptLibraryItem_OnClick(object sender, RoutedEventArgs e) { ChatPlusPopup.IsOpen = false; _prompts.Show(); }
    private void PromptSaveDraft_OnClick(object sender, RoutedEventArgs e) => _prompts.SaveDraft();
    private void QuoteButton_OnClick(object sender, RoutedEventArgs e) => _quote.ApplyQuote();

    private void Draft_OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadingDraft && CurrentConversation != null) CurrentConversation.Draft = ChatDraft.Text;
        _attachments?.UpdateMentions();
        _slash?.Update();
        UpdateControls();
    }

    private void Draft_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_slash?.HandleKey(e) == true) return;
        if (_attachments?.HandleMentionKey(e) == true) return;
        if (e.Key == Key.Up && string.IsNullOrEmpty(ChatDraft.Text) && CurrentConversation != null)
        {
            var users = CurrentConversation.Messages.Where(m => m.Role == "user").ToList();
            if (users.Count > 0)
            {
                _recallIdx = _recallIdx < 0 ? users.Count - 1 : Math.Max(0, _recallIdx - 1);
                _loadingDraft = true;
                try { ChatDraft.Text = users[_recallIdx].Content; ChatDraft.CaretIndex = ChatDraft.Text.Length; }
                finally { _loadingDraft = false; }
                e.Handled = true;
                return;
            }
        }
        var want = App.Settings.SendShortcut == "Ctrl+Enter" ? ModifierKeys.Control : ModifierKeys.None;
        if (e.Key == Key.Return && Keyboard.Modifiers == want)
        {
            e.Handled = true;
            if (_stream.IsBusy)
            {
                EnqueueDraft();
                return;
            }
            if (ChatSend.IsEnabled) SendDraft();
        }
    }

    private void EnqueueDraft()
    {
        if (CurrentConversation == null) return;
        var text = ChatDraft.Text.Trim();
        var (hiddenCtx, dispNote) = _attachments.ConsumeAttachments();
        var item = _msgQueue.Enqueue(CurrentConversation.Id, text, hiddenCtx, dispNote);
        if (item == null) return;
        _loadingDraft = true;
        try { ChatDraft.Clear(); }
        finally { _loadingDraft = false; }
        CurrentConversation.Draft = "";
        ChatFeedback.Text = $"Queued message ({_msgQueue.Count(CurrentConversation.Id)} pending).";
    }

    private void OnQueueSendNow(QueuedMessage item)
    {
        if (CurrentConversation == null || item == null) return;
        if (!_stream.IsBusy)
        {
            var taken = _msgQueue.TakeById(CurrentConversation.Id, item.Id);
            if (taken != null) SendDraft(taken.Text, taken.HiddenContext, taken.DisplayNote);
            return;
        }
        _msgQueue.MoveToFront(CurrentConversation.Id, item.Id);
        _forceNextQueuedConvId = CurrentConversation.Id;
        _forceNextQueuedId = item.Id;
        _approval?.CancelPending();
        _stream.Active?.Cts.Cancel();
        ChatFeedback.Text = "Stopping reply to send queued message...";
        UpdateControls();
    }

    private void OnQueueEdit(QueuedMessage item)
    {
        if (CurrentConversation == null || item == null) return;
        if (string.IsNullOrWhiteSpace(ChatDraft.Text) && string.IsNullOrEmpty(item.HiddenContext))
        {
            var taken = _msgQueue.TakeById(CurrentConversation.Id, item.Id);
            if (taken == null) return;
            _loadingDraft = true;
            try { ChatDraft.Text = taken.Text; ChatDraft.CaretIndex = taken.Text.Length; }
            finally { _loadingDraft = false; }
            ChatDraft.Focus();
            ChatFeedback.Text = "Editing queued message.";
        }
        else
        {
            var res = AppDialog.Show(this, "Edit queued message", "", "Save", "Cancel", inputLabel: "Message", value: item.Text, inputLimit: 8000);
            if (res.Accepted && !string.IsNullOrWhiteSpace(res.Text))
                _msgQueue.ReplaceText(CurrentConversation.Id, item.Id, res.Text);
        }
    }

    private void OnQueueDelete(QueuedMessage item)
    {
        if (CurrentConversation == null || item == null) return;
        _msgQueue.TakeById(CurrentConversation.Id, item.Id);
        if (string.Equals(_forceNextQueuedId, item.Id, StringComparison.Ordinal))
        {
            _forceNextQueuedConvId = null;
            _forceNextQueuedId = null;
        }
        ChatFeedback.Text = "Removed queued message.";
    }

    private void Send_OnClick(object sender, RoutedEventArgs e)
    {
        if (_stream.IsBusy) { _approval?.CancelPending(); _stream.Active!.Cts.Cancel(); ChatFeedback.Text = "Stopping reply..."; UpdateControls(); }
        else if (_pendingStart) { _pendingStart = false; ChatFeedback.Text = "Queued message cancelled. Your draft is still here."; UpdateControls(); }
        else SendDraft();
    }

    private string ActiveWorkspaceRoot() =>
        string.IsNullOrWhiteSpace(App.Settings.ToolsWorkspace) ? AppPaths.WorkspaceDir : App.Settings.ToolsWorkspace;

    private void ApplySidebarFilter()
    {
        var q = ChatSidebarSearch?.Text?.Trim() ?? "";
        var list = _history
            .Where(c => string.IsNullOrEmpty(q) ||
                        c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        c.Messages.Any(m => !string.IsNullOrEmpty(m.Content) && m.Content.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(c => c.Pinned)
            .ToList();
        _refreshing = true;
        try
        {
            if (_filteredHistory.SequenceEqual(list)) return;
            _filteredHistory.Clear();
            foreach (var c in list) _filteredHistory.Add(c);
            ChatList.SelectedItem = CurrentConversation;
        }
        finally { _refreshing = false; }
    }

    private void SidebarSearch_OnTextChanged(object sender, TextChangedEventArgs e) => ApplySidebarFilter();

    private void WorkspaceButton_OnClick(object sender, RoutedEventArgs e)
    {
        var open = !_workspace.IsOpen;
        if (open) _info.SetVisible(false);
        _workspace.SetVisible(open);
        var next = App.Settings.Clone();
        next.WorkspaceDrawerOpen = open;
        try { SettingsStore.Save(next); App.Settings = next; } catch { }
    }
    private void WorkspaceRefresh_OnClick(object sender, RoutedEventArgs e) => _workspace.Refresh();
    private void WorkspaceClose_OnClick(object sender, RoutedEventArgs e) => _workspace.SetVisible(false);
    private void WorkspaceOpenFolder_OnClick(object sender, RoutedEventArgs e)
    {
        var root = ActiveWorkspaceRoot();
        try { Directory.CreateDirectory(root); System.Diagnostics.Process.Start("explorer.exe", $"\"{root}\""); } catch { }
    }

    private void StarterCard_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string prompt } && !string.IsNullOrWhiteSpace(prompt))
            SendDraft(prompt);
    }

    private void Window_OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            _attachments.AttachPaths(files);
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_approval?.HandleKey(e) == true) return;
        var mod = Keyboard.Modifiers;
        if (mod == ModifierKeys.Control && e.Key == Key.N) { NewChat_OnClick(null, null); e.Handled = true; }
        else if (mod == ModifierKeys.Control && e.Key == Key.F) { ToggleFindBar(true); e.Handled = true; }
        else if (mod == ModifierKeys.Control && e.Key == Key.K) { OpenCommandPalette(); e.Handled = true; }
        else if (mod == ModifierKeys.Control && e.Key == Key.E) { WorkspaceButton_OnClick(null, null); e.Handled = true; }
        else if (mod == ModifierKeys.Control && e.Key == Key.OemQuestion) { ShortcutController.ShowCheatSheet(this); e.Handled = true; }
        else if (mod == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.C)
        {
            var last = ChatUsage.GetLatestAssistant(CurrentConversation);
            if (last != null) { Clipboard.SetText(ChatStreamingController.StripToolAndThoughtFences(last.Content)); ChatFeedback.Text = "Copied last reply."; }
            e.Handled = true;
        }
        else if (mod == ModifierKeys.Alt && e.Key == Key.Up) { JumpTurn(-1); e.Handled = true; }
        else if (mod == ModifierKeys.Alt && e.Key == Key.Down) { JumpTurn(1); e.Handled = true; }
        else if (e.Key == Key.Escape)
        {
            if (ChatFindBar.Visibility == Visibility.Visible) { ToggleFindBar(false); e.Handled = true; }
            else if (ChatMentionPopup.IsOpen) { _attachments.HideMentions(); e.Handled = true; }
            else if (_stream.IsBusy) { Send_OnClick(null, null); e.Handled = true; }
        }
    }

    private void ToggleFindBar(bool show)
    {
        ChatFindBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) { ChatFindInput.Focus(); ChatFindInput.SelectAll(); RunFind(); }
        else ChatDraft.Focus();
    }

    private void FindInput_OnTextChanged(object sender, TextChangedEventArgs e) => RunFind();
    private void FindInput_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { StepFind((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1); e.Handled = true; }
        else if (e.Key == Key.Escape) { ToggleFindBar(false); e.Handled = true; }
    }
    private void FindPrev_OnClick(object sender, RoutedEventArgs e) => StepFind(-1);
    private void FindNext_OnClick(object sender, RoutedEventArgs e) => StepFind(1);
    private void FindClose_OnClick(object sender, RoutedEventArgs e) => ToggleFindBar(false);

    private void RunFind()
    {
        _findHits = ChatLifecycleController.FindMatchingTurnIndices(CurrentConversation, ChatFindInput.Text);
        _findIdx = _findHits.Count > 0 ? 0 : -1;
        UpdateFindCount();
        if (_findIdx >= 0) ScrollToTurnIndex(_findHits[_findIdx]);
    }

    private void StepFind(int delta)
    {
        if (_findHits.Count == 0) return;
        _findIdx = (_findIdx + delta + _findHits.Count) % _findHits.Count;
        UpdateFindCount();
        ScrollToTurnIndex(_findHits[_findIdx]);
    }

    private void UpdateFindCount() =>
        ChatFindCount.Text = _findHits.Count == 0 ? "0 / 0" : $"{_findIdx + 1} / {_findHits.Count}";

    private void JumpPrevTurn_OnClick(object sender, RoutedEventArgs e) => JumpTurn(-1);
    private void JumpNextTurn_OnClick(object sender, RoutedEventArgs e) => JumpTurn(1);

    private void JumpTurn(int delta)
    {
        var count = CurrentConversation?.Messages.Count ?? 0;
        if (count == 0) return;
        _jumpIdx = _jumpIdx < 0 ? (delta < 0 ? count - 1 : 0) : Math.Clamp(_jumpIdx + delta, 0, count - 1);
        ScrollToTurnIndex(_jumpIdx);
    }

    private void ScrollToTurnIndex(int idx)
    {
        if (ChatMessages.Children.Count == 0 || CurrentConversation == null || CurrentConversation.Messages.Count == 0) return;
        var ratio = Math.Clamp((double)idx / Math.Max(1, CurrentConversation.Messages.Count - 1), 0, 1);
        _followBottom = ratio >= 0.99;
        ChatScroll.ScrollToVerticalOffset(ChatScroll.ScrollableHeight * ratio);
    }

    private void ForkFromTurn(ChatTurn turn)
    {
        if (_stream.IsBusy || CurrentConversation == null) return;
        var idx = CurrentConversation.Messages.IndexOf(turn);
        if (idx < 0) return;
        var branch = ChatLifecycleController.ForkFromTurn(CurrentConversation, idx);
        if (branch == null) return;
        _history.Insert(0, branch);
        ApplySidebarFilter();
        ShowConversation(branch);
        SaveHistoryAsync();
        ChatFeedback.Text = "Created branched conversation.";
    }

    private void RegenerateTurn(ChatTurn turn)
    {
        if (_stream.IsBusy || CurrentConversation == null) return;
        var target = _launcher.GetChatTarget();
        if (target == null) { ChatFeedback.Text = "No model selected."; return; }
        var idx = CurrentConversation.Messages.IndexOf(turn);
        if (!ChatLifecycleController.PrepareRegenerate(CurrentConversation, idx)) return;
        _virt.SetTurns(CurrentConversation.Messages, CurrentConversation);
        SaveHistoryAsync();
        StartAssistantTurn(target);
    }

    private void BeginEditUserTurn(ChatTurn turn)
    {
        if (_stream.IsBusy || CurrentConversation == null) return;
        var idx = CurrentConversation.Messages.IndexOf(turn);
        if (idx < 0) return;
        var res = AppDialog.Show(this, "Edit & resend message", "Editing this message will replace replies after it.",
            "Save & send", "Cancel", inputLabel: "Message", value: turn.Content, inputLimit: 8000);
        if (!res.Accepted || string.IsNullOrWhiteSpace(res.Text)) return;
        var target = _launcher.GetChatTarget();
        if (target == null) { ChatFeedback.Text = "No model selected."; return; }
        if (!ChatLifecycleController.PrepareEditUserTurn(CurrentConversation, idx, res.Text)) return;
        _virt.SetTurns(CurrentConversation.Messages, CurrentConversation);
        SaveHistoryAsync();
        StartAssistantTurn(target);
    }

    private void UpdateCompactBanner(Conversation conv)
    {
        var latest = ChatUsage.GetLatestAssistant(conv);
        var show = ContextCompactor.NeedsCompaction(latest) && conv?.Messages.Count > ContextCompactor.KeepRecentMessages;
        ChatCompactBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            var pct = 100.0 * latest.Usage.Total.Value / latest.ContextLimit.Value;
            ChatCompactText.Text = $"Context is {pct:0}% full ({latest.Usage.Total:N0} / {latest.ContextLimit:N0} tokens).";
        }
    }

    private async void CompactHistory_OnClick(object sender, RoutedEventArgs e)
    {
        if (_stream.IsBusy || CurrentConversation == null) return;
        var target = _launcher.GetChatTarget();
        if (target == null) return;
        ChatCompactBtn.IsEnabled = false;
        ChatFeedback.Text = "Compacting conversation history...";
        try
        {
            var (ok, summary, cut, err) = await ContextCompactor.CompactAsync(CurrentConversation, target, CancellationToken.None);
            if (!ok) { ChatFeedback.Text = $"Compact failed: {err}"; return; }
            CurrentConversation.CompactedSummary = summary;
            CurrentConversation.CompactedUpToIndex = cut;
            SaveHistoryAsync();
            ChatCompactBanner.Visibility = Visibility.Collapsed;
            ChatFeedback.Text = $"Compacted {cut} earlier messages into a summary.";
        }
        finally { ChatCompactBtn.IsEnabled = true; }
    }

    private void BumpAndRetry_OnClick(object sender, RoutedEventArgs e)
    {
        if (_stream.IsBusy || CurrentConversation == null) return;
        var curMax = CurrentConversation.MaxTokensOverride ?? App.Settings.ReplyTokens;
        var nextMax = curMax < 4096 ? 4096 : curMax < 8192 ? 8192 : Math.Min(16384, curMax * 2);
        var nextCfg = App.Settings.Clone();
        nextCfg.ReplyTokens = nextMax;
        try { SettingsStore.Save(nextCfg); App.Settings = nextCfg; } catch { }
        ChatRetryBanner.Visibility = Visibility.Collapsed;
        var last = ChatUsage.GetLatestAssistant(CurrentConversation);
        ChatFeedback.Text = $"Raised max reply tokens to {nextMax:N0}. Retrying...";
        if (last != null) RegenerateTurn(last);
    }

    private void ChatOverrides_OnLostFocus(object sender, RoutedEventArgs e)
    {
        if (CurrentConversation == null) return;
        CurrentConversation.SystemPrompt = string.IsNullOrWhiteSpace(ChatInfoSysPrompt.Text) ? null : ChatInfoSysPrompt.Text.Trim();
        var t = ChatInfoTempOverride.Text.Trim();
        CurrentConversation.TemperatureOverride = string.IsNullOrEmpty(t) ? null : t;
        var m = ChatInfoMaxTokOverride.Text.Trim();
        CurrentConversation.MaxTokensOverride = int.TryParse(m, out var mv) && mv >= 64 ? mv : null;
        SaveHistoryAsync();
    }

    private void CompactDismiss_OnClick(object sender, RoutedEventArgs e) => ChatCompactBanner.Visibility = Visibility.Collapsed;
    private void RetryDismiss_OnClick(object sender, RoutedEventArgs e) => ChatRetryBanner.Visibility = Visibility.Collapsed;

    private void UpdateFollowUpBar(Conversation conv)
    {
        ChatFollowUpBar.Children.Clear();
        var latest = ChatUsage.GetLatestAssistant(conv);
        if (latest == null || _stream.IsBusy)
        {
            ChatFollowUpBar.Visibility = Visibility.Collapsed;
            return;
        }
        var miniStyle = FindResource("MiniActionButton") as Style;
        void AddChip(string icon, string label, Action onClick)
        {
            var b = new Button
            {
                Style = miniStyle,
                Content = Icons.ButtonLabel(icon, label, "#9ACDFF", 11, 5),
                Margin = new Thickness(0, 0, 6, 2),
                Padding = new Thickness(9, 0, 9, 0)
            };
            b.Click += (_, _) => onClick();
            ChatFollowUpBar.Children.Add(b);
        }
        AddChip("play", "Continue", () => SendDraft("Continue where you left off."));
        AddChip("sparkles", "Explain simply", () => SendDraft("Explain your last response more simply."));
        var wsRoot = ActiveWorkspaceRoot();
        var indexHtml = Path.Combine(wsRoot, "index.html");
        if (File.Exists(indexHtml))
            AddChip("globe", "Preview index.html", () => FilePreviewWindow.Open(this, indexHtml, "index.html"));
        ChatFollowUpBar.Visibility = Visibility.Visible;
    }

    private void OpenSystemPromptViewer()
    {
        var built = SystemPromptBuilder.Build(
            App.Settings.EnableTools,
            App.Settings.ToolProfile ?? "Full",
            App.Settings.EnableShellTool,
            App.Settings.ToolPermissionMode ?? "Ask",
            ActiveWorkspaceRoot(),
            CurrentConversation?.MaxTokensOverride ?? App.Settings.ReplyTokens,
            _launcher.GetChatTarget()?.ContextLimit,
            App.Settings.GlobalInstructions,
            CurrentConversation?.SystemPrompt,
            MemoryStore.GetEnabledTexts());
        SystemPromptViewerDialog.Show(this, built.Text, built.LoadedAgentsFile, built.AgentsFileName);
    }

    private void OpenCommandPalette()
    {
        var actions = new List<PaletteAction>
        {
            new("Action", "New chat", "Ctrl+N", () => NewChat_OnClick(null, null), "message-square-plus"),
            new("Action", "Toggle Workspace Explorer", "Ctrl+E", () => WorkspaceButton_OnClick(null, null), "folder-open"),
            new("Action", "Toggle Chat Info", "", () => InfoButton_OnClick(null, null), "info"),
            new("Action", "Find in chat", "Ctrl+F", () => ToggleFindBar(true), "search"),
            new("Action", "View system prompt & memory", "/prompt", OpenSystemPromptViewer, "shield-check"),
            new("Action", "Browse session checkpoints", "/checkpoints", () => CheckpointsDialog.Show(this, ActiveWorkspaceRoot()), "history"),
            new("Action", "Export conversation", "", () => Export_OnClick(null, null), "download"),
            new("Action", "Compact history", "", () => CompactHistory_OnClick(null, null), "history"),
            new("Action", "Keyboard shortcuts", "Ctrl+/", () => ShortcutController.ShowCheatSheet(this), "keyboard"),
            new("Action", "Settings", "", () => _settingsPopup.Toggle(), "settings"),
            new("Mode", "Permission: Ask", "", () => SwitchPermission("Ask"), "shield"),
            new("Mode", "Permission: Read Only", "", () => SwitchPermission("ReadOnly"), "file-search"),
            new("Mode", "Permission: Workspace Auto", "", () => SwitchPermission("WorkspaceAuto"), "folder-open"),
            new("Mode", "Permission: Turbo", "", () => SwitchPermission("Turbo"), "zap")
        };
        foreach (var c in _history.Take(14))
        {
            var conv = c;
            actions.Add(new("Chat", conv.Title, conv.Pinned ? "Pinned" : conv.GroupLabel, () => ShowConversation(conv), conv.Pinned ? "star" : "message-square"));
        }
        new CommandPaletteWindow(this, actions).ShowDialog();
    }

    private void SwitchPermission(string mode)
    {
        var next = App.Settings.Clone();
        next.ToolPermissionMode = mode;
        try { SettingsStore.Save(next); App.Settings = next; PopulatePermissionPicker(); ChatFeedback.Text = $"Permission mode: {mode}"; }
        catch (Exception ex) { ChatFeedback.Text = ex.Message; }
    }

    private void RefreshWelcomeMessage()
    {
        var hasChats = ChatList.Items.Count > 0;
        var hasWorkspace = !string.IsNullOrWhiteSpace(ActiveWorkspaceRoot());
        ChatWelcomeTitle.Text = WelcomeMessages.Pick(DateTime.Now, hasChats, hasWorkspace);
    }
}
