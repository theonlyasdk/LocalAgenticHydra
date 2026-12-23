// Live animated thinking pattern preview control for dropdowns and settings.
using System.Windows;
using System.Windows.Controls;
using LocalAgenticHydra.Chat;

namespace LocalAgenticHydra.Ui.Controls;

public sealed class ThinkingPreview : Border
{
    public static readonly DependencyProperty PatternIdProperty = DependencyProperty.Register(
        nameof(PatternId), typeof(string), typeof(ThinkingPreview),
        new PropertyMetadata("", (d, _) => ((ThinkingPreview)d).Sync()));

    private readonly ThinkingView _view = ThinkingPatterns.CreateView();

    public string PatternId
    {
        get => (string)GetValue(PatternIdProperty);
        set => SetValue(PatternIdProperty, value);
    }

    public ThinkingPreview()
    {
        Width = 64;
        Height = 22;
        CornerRadius = new CornerRadius(5);
        Background = MarkdownParser.GetBrush("#141B23");
        ClipToBounds = true;
        _view.Root.HorizontalAlignment = HorizontalAlignment.Center;
        _view.Root.VerticalAlignment = VerticalAlignment.Center;
        Child = _view.Root;
        IsVisibleChanged += (_, _) => Sync();
    }

    private void Sync()
    {
        var pat = ThinkingPatterns.Get(PatternId);
        ThinkingPatterns.Apply(_view, pat, IsVisible);
    }
}
