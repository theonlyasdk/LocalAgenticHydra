// Loads Lucide SVG icons into frozen WPF Geometry objects and creates flat Path icons.
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using LocalAgenticHydra.Chat;

namespace LocalAgenticHydra.Ui.Helpers;

public static class Icons
{
    private const string Prefix = "LocalAgenticHydra.Icons.";
    private static readonly Dictionary<string, Geometry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;

    public static IReadOnlyDictionary<string, Geometry> All
    {
        get { EnsureLoaded(); return Cache; }
    }

    public static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        var asm = typeof(Icons).Assembly;
        foreach (var resName in asm.GetManifestResourceNames())
        {
            if (!resName.StartsWith(Prefix, StringComparison.Ordinal) || !resName.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                continue;
            using var stream = asm.GetManifestResourceStream(resName);
            if (stream == null) continue;
            var doc = new XmlDocument();
            doc.Load(stream);
            if (doc.DocumentElement == null) continue;
            var group = new GeometryGroup();
            foreach (XmlNode node in doc.DocumentElement.ChildNodes)
            {
                if (node is not XmlElement el) continue;
                Geometry part = el.LocalName switch
                {
                    "path" => Geometry.Parse(el.GetAttribute("d")),
                    "line" => new LineGeometry(
                        new Point(Num(el, "x1"), Num(el, "y1")),
                        new Point(Num(el, "x2"), Num(el, "y2"))),
                    "circle" => new EllipseGeometry(
                        new Point(Num(el, "cx"), Num(el, "cy")),
                        Num(el, "r"), Num(el, "r")),
                    "rect" => new RectangleGeometry(
                        new Rect(Num(el, "x"), Num(el, "y"), Num(el, "width"), Num(el, "height")),
                        Num(el, "rx"), Num(el, "rx")),
                    "polyline" => Geometry.Parse("M " + el.GetAttribute("points")),
                    "polygon" => Geometry.Parse("M " + el.GetAttribute("points") + " Z"),
                    _ => null
                };
                if (part != null) group.Children.Add(part);
            }
            group.Freeze();
            var name = resName[Prefix.Length..^4];
            Cache[name] = group;
        }
    }

    public static void AddToResources(ResourceDictionary dict, params string[] names)
    {
        EnsureLoaded();
        IEnumerable<string> keys = names.Length > 0 ? names : Cache.Keys;
        foreach (var name in keys)
        {
            if (Cache.TryGetValue(name, out var geo))
                dict[$"Icon-{name}"] = geo;
        }
    }

    public static System.Windows.Shapes.Path Create(string name, double size, string hexColor) =>
        Create(name, size, MarkdownParser.GetBrush(hexColor));

    public static System.Windows.Shapes.Path Create(string name, double size, Brush stroke)
    {
        EnsureLoaded();
        Cache.TryGetValue(name, out var geo);
        return new System.Windows.Shapes.Path
        {
            Data = geo,
            Stroke = stroke,
            StrokeThickness = 1.85,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform,
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    public static System.Windows.Controls.StackPanel ButtonLabel(string iconName, string text, string iconHex, double size = 12, double gap = 5)
    {
        var sp = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        sp.Children.Add(Create(iconName, size, iconHex));
        sp.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = text,
            Margin = new Thickness(gap, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        return sp;
    }

    public static System.Windows.Controls.Border Badge(string iconName, string iconHex, string bgHex, double boxSize = 30, double iconSize = 15, double radius = 8) => new()
    {
        Width = boxSize,
        Height = boxSize,
        CornerRadius = new CornerRadius(radius),
        Background = MarkdownParser.GetBrush(bgHex),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new System.Windows.Controls.Grid
        {
            Children = { Create(iconName, iconSize, iconHex) },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    private static double Num(XmlElement el, string attr)
    {
        var s = el.GetAttribute(attr);
        return string.IsNullOrEmpty(s) ? 0 : double.Parse(s, CultureInfo.InvariantCulture);
    }
}
