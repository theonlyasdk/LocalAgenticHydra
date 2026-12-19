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
using LocalModelChat.Chat;
using LocalModelChat.Core;
using LocalModelChat.Gguf;
using LocalModelChat.Runtime;
using LocalModelChat.Ui.Dialogs;
using LocalModelChat.Ui.Helpers;
using LocalModelChat.Ui.Launcher;

namespace LocalModelChat.Ui.Chat;

public partial class ChatWindow : Window
{
    private static double _savedSidebarWidth = 196;

    private readonly LauncherWindow _launcher;
    private readonly ObservableCollection<Conversation> _history = new();
    private readonly ChatVirtualizer _virt;
    private readonly ChatInfoController _info;
    private readonly ChatPromptPopupController _prompts;
    private readonly ChatQuoteController _quote;
    private readonly ChatStreamingController _stream = new();
    private readonly ThinkingView _thinking = ThinkingPatterns.CreateView();
    private readonly DispatcherTimer _queueTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _visualTimer = new() { Interval = TimeSpan.FromMilliseconds(17) };

    private ThinkingPattern _waitPattern;
    private ReplyUiHandle _pendingReply;
    private bool _canSave = true;
    private string _storageError = "";
    private bool _followBottom = true;
    private bool _refreshing;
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
        ChatWaiting.Child = _thinking.Root;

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

        var (chats, canSave, err) = ChatStore.Load();
        foreach (var c in chats) _history.Add(c);
        _canSave = canSave;
        _storageError = err;
        ChatList.ItemsSource = _history;

        AttachHandlers();
        PositionBesideLauncher();
        ShowConversation(null);
        _queueTimer.Start();
        Animations.WindowFadeIn(this);
        Loaded += (_, _) => ChatDraft.Focus();
    }

    public void UpdateControls()
    {
        var busy = _stream.IsBusy;
        var target = _launcher.GetChatTarget();
        SetWaiting(busy && _stream.Active?.Reply == null && !_stream.Active!.Cts.IsCancellationRequested);
        ChatModel.Text = target?.Name ?? (_launcher.Server.Server != null ? "Model is loading" : "Start a server in Local Model Chat to send messages");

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
        ChatSend.IsEnabled = busy ? !_stream.Active!.Cts.IsCancellationRequested
            : !starting && (_pendingStart || ((target != null || App.Settings.ChatServer == "Local") && !string.IsNullOrWhiteSpace(ChatDraft.Text)));
        NewChat.IsEnabled = true;
        ChatList.IsEnabled = true;
        ChatDraft.IsReadOnly = busy || _pendingStart || starting;
        ChatDraft.IsEnabled = !starting;
        if (starting && !busy && !_pendingStart) ChatFeedback.Text = "Model is starting...";
        ChatInfoButton.IsEnabled = CurrentConversation != null;
        ChatExport.IsEnabled = !busy && CurrentConversation?.Messages.Count > 0;
        UpdateModelPicker();
    }

    private void AttachHandlers()
    {
        Menus.AttachText(ChatDraft);
        Menus.AttachCopy(ChatFeedback);
        ChatThinkingPicker.ItemsSource = new[] { "Off", "Low", "Medium", "High" };
        ChatThinkingPicker.SelectedItem = App.Settings.ThinkingEffort is "Off" or "Low" or "Medium" or "High"
            ? App.Settings.ThinkingEffort : "Medium";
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
            if (act != "rename" && act != "delete") return;
            e.Handled = true;
            try
            {
                if (act == "rename")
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
        ChatEmpty.Visibility = conv != null ? Visibility.Collapsed : Visibility.Visible;
        ChatFeedback.Text = _storageError;
        ChatDraft.Clear();
        ScrollToBottom();
        UpdateControls();
    }

    private void SendDraft()
    {
        if (_stream.IsBusy || _pendingStart) return;
        var text = ChatDraft.Text.Trim();
        if (text.Length == 0) return;

        var target = _launcher.GetChatTarget();
        if (target == null)
        {
            if (App.Settings.ChatServer == "Local") RequestStartup();
            return;
        }

        if (CurrentConversation == null)
        {
            var title = string.Join(" ", text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            if (title.Length > 48) title = title[..48] + "...";
            CurrentConversation = new Conversation { Title = title, TitleMode = "pending" };
            _history.Insert(0, CurrentConversation);
            ChatList.SelectedItem = CurrentConversation;
        }

        var turn = new ChatTurn { Role = "user", Content = text, CreatedAt = DateTimeOffset.Now.ToString("o") };
        CurrentConversation.Messages.Add(turn);
        ChatDraft.Clear();
        ChatEmpty.Visibility = Visibility.Collapsed;
        _virt.AddTurn(turn, true);
        ScrollToBottom();
        if (ChatInfoPanel.Visibility == Visibility.Visible) _info.Update(CurrentConversation);
        else _info.UpdateContext(CurrentConversation);
        ChatFeedback.Text = "Waiting for the model...";
        SaveHistoryAsync();

        try
        {
            CurrentConversation.IsGenerating = true;
            _stream.StartReply(target, CurrentConversation, (title, msg) =>
            {
                var isFetch = title.Contains("web fetch", StringComparison.OrdinalIgnoreCase);
                if (isFetch && App.Settings.AllowWebFetch) return true;
                return Dispatcher.Invoke(() =>
                {
                    var res = AppDialog.Show(this, title, msg, "Allow", "Deny", remember: isFetch);
                    if (isFetch && res.Accepted && res.Remember)
                    {
                        var next = App.Settings.Clone();
                        next.AllowWebFetch = true;
                        try { SettingsStore.Save(next); App.Settings = next; } catch { }
                    }
                    return res.Accepted;
                });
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
                SetWaiting(false);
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
            if (rAdded)
            {
                job.Reply.ThinkBody.Text = job.Reasoning.ToString();
            }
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
                    SetWaiting(false);
                    ChatFeedback.Text = "Generating reply...";
                }
            }
            if (viewingJob && job.Reply != null) _stream.AppendVisibleText(delta);
            else job.Shown.Append(delta);
        }

        if (!done || job.ShownLen < job.Received.Length || !job.ReasoningQueue.IsEmpty) return;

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
            job.Turn.Content = job.Received.ToString();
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
                if (job.Turn.TokensPerSecond > 0) AddRateBadge(job.Reply.RatePanel, job.Turn);
                _stream.FinalizeControl(job.Reply, job.Turn.Content);
                _virt.UpdateTurnHeight(job.Reply.Root);
                if (ChatInfoPanel.Visibility == Visibility.Visible) _info.Update(job.Conv);
                else _info.UpdateContext(job.Conv);
            }
            job.Conv.Messages.Add(job.Turn);
            SaveHistoryAsync();
        }

        var finishedConv = job.Conv;
        if (finishedConv != null) finishedConv.IsGenerating = false;
        var finishedTarget = job.Target;
        var hadReply = job.Turn != null;
        _stream.ClearActive();
        ChatFeedback.Text = string.Join(" ", new[] { errMsg, _storageError }.Where(s => !string.IsNullOrEmpty(s)));

        if (_closing) { Close(); return; }
        UpdateControls();
        ChatDraft.Focus();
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
        var root = new StackPanel { Margin = isUser ? new Thickness(46, 0, 0, 16) : new Thickness(0, 0, 36, 16) };
        var bubble = new Border
        {
            HorizontalAlignment = align,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(10),
            Background = MarkdownParser.GetBrush(isUser ? "#25405C" : "#202A36")
        };
        var textCtrl = MessageRenderer.CreateMessageControl(turn.Content, isUser);
        Menus.AttachText((Control)textCtrl, true);
        var surf = new Grid();
        Border thinkPanel = null;
        TextBlock thinkLabel = null;
        TextBox thinkBody = null;
        if (!isUser)
        {
            var hasThought = !string.IsNullOrEmpty(turn.Reasoning) || turn.ThoughtSeconds > 0;
            thinkLabel = new TextBlock
            {
                Text = hasThought ? $"Thought for {turn.ThoughtSeconds:0.0}s" : "Thinking...",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = MarkdownParser.GetBrush("#8EA0B5"),
                Cursor = Cursors.Hand
            };
            thinkBody = new TextBox
            {
                Style = null,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 6, 4, 2),
                Margin = new Thickness(0, 4, 0, 0),
                Foreground = MarkdownParser.GetBrush("#8FA3BA"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsReadOnly = true,
                Text = turn.Reasoning ?? "",
                Visibility = Visibility.Collapsed
            };
            var thinkStack = new StackPanel();
            thinkStack.Children.Add(thinkLabel);
            thinkStack.Children.Add(thinkBody);
            thinkPanel = new Border
            {
                BorderBrush = MarkdownParser.GetBrush("#2E4257"),
                BorderThickness = new Thickness(2, 0, 0, 0),
                Padding = new Thickness(8, 2, 0, 2),
                Margin = new Thickness(0, 0, 0, 8),
                Child = thinkStack,
                Visibility = hasThought ? Visibility.Visible : Visibility.Collapsed
            };
            thinkLabel.MouseLeftButtonUp += (_, _) =>
            {
                if (string.IsNullOrEmpty(thinkBody.Text)) return;
                thinkBody.Visibility = thinkBody.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            };
            var wrap = new StackPanel();
            wrap.Children.Add(thinkPanel);
            wrap.Children.Add(textCtrl);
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
        root.Children.Add(details);
        root.Tag = tag;

        Menus.Attach(root,
        [
            new() { Label = "Copy message", Enable = _ => !string.IsNullOrEmpty(GetTurnText(turn)), Run = _ =>
            {
                Clipboard.SetText(GetTurnText(turn));
                ChatFeedback.Text = "Message copied.";
            } }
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
            ThinkBody = thinkBody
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
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        if (ChatWaiting.Visibility == vis) return;
        if (visible)
        {
            _waitPattern = App.Settings.ThinkingRandom
                ? ThinkingPatterns.All.Where(p => p.Id != _waitPattern?.Id).OrderBy(_ => Random.Shared.Next()).First()
                : ThinkingPatterns.Get(App.Settings.ThinkingPattern);
        }
        ThinkingPatterns.Apply(_thinking, _waitPattern ?? ThinkingPatterns.All[0], visible);
        ChatWaiting.Visibility = vis;
        if (visible && _followBottom) ScrollToBottom();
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
            ChatList.Items.Refresh();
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
                _virt.RemoveConversation(conv);
                _history.Remove(conv);
            }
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
            Filter = "Markdown (*.md)|*.md|JSON (*.json)|*.json",
            DefaultExt = ".md",
            OverwritePrompt = false,
            FileName = fname
        };
        if (dlg.ShowDialog(this) != true) return;
        var replace = File.Exists(dlg.FileName);
        if (replace && !AppDialog.Show(this, "Replace chat export?", $"Replace the existing file?\n\n{dlg.FileName}", "Replace", "Cancel").Accepted) return;
        var asJson = dlg.FilterIndex == 2 || string.Equals(Path.GetExtension(dlg.FileName), ".json", StringComparison.OrdinalIgnoreCase);
        ChatStore.WriteAtomic(dlg.FileName, ChatStore.ToExport(CurrentConversation, asJson), replace);
        ChatFeedback.Text = $"Exported {Path.GetFileName(dlg.FileName)}.";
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

    private void ScrollToBottom() { _followBottom = true; ChatScroll.ScrollToEnd(); }

    private void UpdateJumpButton()
    {
        var avail = ChatScroll.ScrollableHeight > 0 && ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset > 54;
        var vis = avail ? Visibility.Visible : Visibility.Collapsed;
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
        if (e.VerticalChange < 0 || (e.VerticalChange != 0 && e.ExtentHeightChange == 0))
            _followBottom = ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset < 30;
        if (e.ExtentHeightChange > 0 && _followBottom) ChatScroll.ScrollToEnd();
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
    private void InfoButton_OnClick(object sender, RoutedEventArgs e) => _info.SetVisible(ChatInfoPanel.Visibility != Visibility.Visible);
    private void InfoClose_OnClick(object sender, RoutedEventArgs e) { _info.SetVisible(false); ChatInfoButton.Focus(); }
    private void Export_OnClick(object sender, RoutedEventArgs e) { try { ExportConversation(); } catch (Exception ex) { AppDialog.Show(this, "Could not export chat", ex.Message, kind: DialogKind.Error); } }
    private void JumpBottom_OnClick(object sender, RoutedEventArgs e) => ScrollToBottom();
    private void PlusButton_OnClick(object sender, RoutedEventArgs e) => ChatPlusPopup.IsOpen = !ChatPlusPopup.IsOpen;
    private void PromptLibraryItem_OnClick(object sender, RoutedEventArgs e) { ChatPlusPopup.IsOpen = false; _prompts.Show(); }
    private void PromptSaveDraft_OnClick(object sender, RoutedEventArgs e) => _prompts.SaveDraft();
    private void QuoteButton_OnClick(object sender, RoutedEventArgs e) => _quote.ApplyQuote();
    private void Draft_OnTextChanged(object sender, TextChangedEventArgs e) => UpdateControls();

    private void Draft_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var want = App.Settings.SendShortcut == "Ctrl+Enter" ? ModifierKeys.Control : ModifierKeys.None;
        if (e.Key == Key.Return && Keyboard.Modifiers == want)
        {
            e.Handled = true;
            if (!_stream.IsBusy && ChatSend.IsEnabled) SendDraft();
        }
    }

    private void Send_OnClick(object sender, RoutedEventArgs e)
    {
        if (_stream.IsBusy) { _stream.Active!.Cts.Cancel(); ChatFeedback.Text = "Stopping reply..."; UpdateControls(); }
        else if (_pendingStart) { _pendingStart = false; ChatFeedback.Text = "Queued message cancelled. Your draft is still here."; UpdateControls(); }
        else SendDraft();
    }
}
