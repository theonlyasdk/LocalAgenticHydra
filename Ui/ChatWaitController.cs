// Manages the animated waiting/thinking status pill and rotating status words in the chat window.
using System.Windows;
using System.Windows.Controls;
using LocalAgenticHydra.Chat;

namespace LocalAgenticHydra.Ui.Chat;

internal sealed class ChatWaitController
{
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

    private readonly Border _chatWaiting;
    private readonly StackPanel _chatWaitStack;
    private readonly Border _chatWaitAnim;
    private readonly TextBlock _chatWaitText;
    private readonly ThinkingView _thinking;

    private ThinkingPattern _waitPattern;
    private StackPanel _activeWaitSlot;
    private long _lastWaitWordTick;

    public ChatWaitController(
        Border chatWaiting,
        StackPanel chatWaitStack,
        Border chatWaitAnim,
        TextBlock chatWaitText,
        ThinkingView thinking)
    {
        _chatWaiting = chatWaiting;
        _chatWaitStack = chatWaitStack;
        _chatWaitAnim = chatWaitAnim;
        _chatWaitText = chatWaitText;
        _thinking = thinking;
    }

    public bool IsVisible =>
        _chatWaiting.Visibility == Visibility.Visible || _activeWaitSlot?.Visibility == Visibility.Visible;

    public void TickWord()
    {
        if (!IsVisible || Environment.TickCount64 - _lastWaitWordTick < 2400) return;
        _lastWaitWordTick = Environment.TickCount64;
        var nextWord = WaitWords[Random.Shared.Next(WaitWords.Length)];
        if (nextWord == _chatWaitText.Text && WaitWords.Length > 1)
            nextWord = WaitWords[(Array.IndexOf(WaitWords, nextWord) + 1) % WaitWords.Length];
        _chatWaitText.Text = nextWord;
    }

    public bool SetWaiting(bool visible, StackPanel targetSlot)
    {
        var wasWaiting = IsVisible;
        if (!visible)
        {
            if (!wasWaiting) return false;
            ThinkingPatterns.Apply(_thinking, _waitPattern ?? ThinkingPatterns.All[0], false);
            _chatWaiting.Visibility = Visibility.Collapsed;
            if (_activeWaitSlot != null) { _activeWaitSlot.Visibility = Visibility.Collapsed; _activeWaitSlot = null; }
            MoveWaitContentTo(_chatWaitStack);
            return false;
        }

        if (!wasWaiting)
        {
            _waitPattern = App.Settings.ThinkingRandom
                ? ThinkingPatterns.All.Where(p => p.Id != _waitPattern?.Id).OrderBy(_ => Random.Shared.Next()).First()
                : ThinkingPatterns.Get(App.Settings.ThinkingPattern);
            _chatWaitText.Text = WaitWords[Random.Shared.Next(WaitWords.Length)];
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
            _chatWaiting.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (_activeWaitSlot != null) { _activeWaitSlot.Visibility = Visibility.Collapsed; _activeWaitSlot = null; }
            MoveWaitContentTo(_chatWaitStack);
            _chatWaiting.Visibility = Visibility.Visible;
        }

        ThinkingPatterns.Apply(_thinking, _waitPattern ?? ThinkingPatterns.All[0], true);
        return true;
    }

    private void MoveWaitContentTo(Panel dest)
    {
        if (_chatWaitAnim.Parent is Panel p1 && p1 != dest) p1.Children.Remove(_chatWaitAnim);
        if (_chatWaitText.Parent is Panel p2 && p2 != dest) p2.Children.Remove(_chatWaitText);
        if (!dest.Children.Contains(_chatWaitAnim)) dest.Children.Add(_chatWaitAnim);
        if (!dest.Children.Contains(_chatWaitText)) dest.Children.Add(_chatWaitText);
    }
}
