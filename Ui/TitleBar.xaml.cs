// Custom dark window titlebar with WindowChrome, DWM dark frame attributes, and caption buttons.
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace LocalAgenticHydra.Ui.Controls;

public partial class TitleBar : UserControl
{
    private static readonly Geometry MaxGeo = Freeze(Geometry.Parse("M 0.5,0.5 H 9.5 V 9.5 H 0.5 Z"));
    private static readonly Geometry RestoreGeo = Freeze(Geometry.Parse("M 2.5,0.5 H 9.5 V 7.5 M 0.5,2.5 H 7.5 V 9.5 H 0.5 Z"));
    private static readonly SolidColorBrush ActiveText = Freeze(new SolidColorBrush(Color.FromRgb(0xA9, 0xBC, 0xD0)));
    private static readonly SolidColorBrush InactiveText = Freeze(new SolidColorBrush(Color.FromRgb(0x6D, 0x80, 0x96)));

    private Window _win;

    public bool ShowMinimize { get; set; } = true;
    public bool ShowMaximize { get; set; } = true;
    public bool ShowIcon { get; set; } = true;

    public TitleBar()
    {
        InitializeComponent();
        Loaded += (_, _) => Attach();
    }

    public static void ApplyChrome(Window win)
    {
        if (win == null) return;
        var resizable = win.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;
        WindowChrome.SetWindowChrome(win, new WindowChrome
        {
            CaptionHeight = 32,
            ResizeBorderThickness = resizable ? new Thickness(6) : new Thickness(0),
            GlassFrameThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        win.SourceInitialized += (_, _) => ApplyDwmDark(win);
        if (new WindowInteropHelper(win).Handle != IntPtr.Zero) ApplyDwmDark(win);
    }

    private void Attach()
    {
        if (_win != null) return;
        _win = Window.GetWindow(this);
        if (_win == null) return;

        ApplyChrome(_win);
        MinButton.Visibility = ShowMinimize ? Visibility.Visible : Visibility.Collapsed;
        MaxButton.Visibility = ShowMaximize ? Visibility.Visible : Visibility.Collapsed;
        BarIcon.Visibility = ShowIcon && _win.Icon != null ? Visibility.Visible : Visibility.Collapsed;

        BarTitle.SetBinding(TextBlock.TextProperty, new Binding(nameof(Window.Title)) { Source = _win });
        BarIcon.SetBinding(Image.SourceProperty, new Binding(nameof(Window.Icon)) { Source = _win });

        _win.Activated += (_, _) => BarTitle.Foreground = ActiveText;
        _win.Deactivated += (_, _) => BarTitle.Foreground = InactiveText;
        _win.StateChanged += (_, _) => SyncState();
        SyncState();
    }

    private void SyncState()
    {
        if (_win == null) return;
        var max = _win.WindowState == WindowState.Maximized;
        MaxGlyph.Data = max ? RestoreGeo : MaxGeo;
        MaxButton.ToolTip = max ? "Restore" : "Maximize";
        if (_win.Content is FrameworkElement root)
            root.Margin = max ? new Thickness(7) : new Thickness(0);
    }

    private void Min_OnClick(object sender, RoutedEventArgs e)
    {
        if (_win != null) SystemCommands.MinimizeWindow(_win);
    }

    private void Max_OnClick(object sender, RoutedEventArgs e)
    {
        if (_win == null) return;
        if (_win.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(_win);
        else SystemCommands.MaximizeWindow(_win);
    }

    private void Close_OnClick(object sender, RoutedEventArgs e)
    {
        if (_win != null) SystemCommands.CloseWindow(_win);
    }

    private static void ApplyDwmDark(Window win)
    {
        try
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            var border = 0x00463626; // COLORREF BGR for #263646
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
            var caption = 0x00201914; // COLORREF BGR for #141920
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
        }
        catch
        {
            // Older Windows builds ignore DWMWA_CAPTION_COLOR / BORDER_COLOR.
        }
    }

    private static T Freeze<T>(T obj) where T : Freezable
    {
        if (obj.CanFreeze) obj.Freeze();
        return obj;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
}
