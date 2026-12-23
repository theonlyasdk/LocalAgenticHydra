// Prefix-sum virtualizer with O(log N) lookup, LRU element cache, and metadata-only history cache.
using System.Windows;
using System.Windows.Controls;
using LocalAgenticHydra.Core;
using LocalAgenticHydra.Ui.Helpers;

namespace LocalAgenticHydra.Chat;

public sealed class VirtualTurn
{
    public ChatTurn Turn { get; init; }
    public double Height { get; set; }
    public FrameworkElement Element { get; set; }
    public bool Measured { get; set; }
}

public sealed class ChatVirtualizer
{
    private const int MaxCachedElements = 36;
    private const int MaxCachedConvs = 6;

    private sealed class ConvMeta
    {
        public double[] Heights;
        public bool[] Measured;
        public double Width;
    }

    private readonly StackPanel _host;
    private readonly ScrollViewer _scroll;
    private readonly Func<ChatTurn, bool, FrameworkElement> _factory;
    private readonly Border _topSpacer = new() { Height = 0 };
    private readonly Border _bottomSpacer = new() { Height = 0 };
    private readonly LinkedList<int> _lru = new();
    private readonly Dictionary<int, LinkedListNode<int>> _lruMap = new();
    private readonly Dictionary<Conversation, ConvMeta> _convCache = new();
    private readonly List<Conversation> _convOrder = new();

    private List<VirtualTurn> _items = new();
    private readonly List<double> _prefix = new() { 0.0 };
    private int _dirtyFrom;
    private int _start;
    private int _end = -1;
    private double _lastOffset = -1;
    private double _lastWidth;
    private Conversation _curConv;
    private bool _updating;

    public ChatVirtualizer(StackPanel host, ScrollViewer scroll, Func<ChatTurn, bool, FrameworkElement> factory)
    {
        _host = host;
        _scroll = scroll;
        _factory = factory;
        _host.Children.Clear();
        _host.Children.Add(_topSpacer);
        _host.Children.Add(_bottomSpacer);
    }

    public int Count => _items.Count;
    public IReadOnlyList<double> Prefix => _prefix;

    public static double EstimateHeight(ChatTurn turn)
    {
        var s = turn?.Content ?? "";
        var r = turn?.Reasoning ?? "";
        if (s.Length == 0 && r.Length == 0) return 72.0;

        var nl = 0;
        var fenceCount = 0;
        var toolCount = 0;
        var tableLines = 0;
        var pos = 0;
        while (pos < s.Length)
        {
            var next = s.IndexOf('\n', pos);
            var end = next < 0 ? s.Length : next;
            var lineLen = end - pos;
            if (lineLen >= 3 && s[pos] == '`' && s[pos + 1] == '`' && s[pos + 2] == '`')
            {
                fenceCount++;
                if (lineLen >= 7 && s.AsSpan(pos, 7).SequenceEqual("```tool")) toolCount++;
            }
            else if (lineLen > 2 && s[pos] == '|') tableLines++;
            nl++;
            if (next < 0) break;
            pos = next + 1;
        }

        var lines = Math.Max(1, nl + s.Length / 92);
        var codeBonus = (fenceCount / 2) * 38.0;
        var toolBonus = toolCount * 46.0;
        var tableBonus = tableLines * 10.0;
        var thoughtBonus = r.Length > 0 ? 32.0 : 0.0;
        return Math.Max(68.0, Math.Min(2400.0, 48.0 + lines * 20.5 + codeBonus + toolBonus + tableBonus + thoughtBonus));
    }

    public void SetTurns(IReadOnlyList<ChatTurn> turns, Conversation conv)
    {
        if (_curConv != null && _curConv != conv && _items.Count > 0) SaveMeta();

        _host.Children.Clear();
        _host.Children.Add(_topSpacer);
        _host.Children.Add(_bottomSpacer);
        _curConv = conv;
        _lastOffset = -1;
        _lru.Clear();
        _lruMap.Clear();
        _items = new List<VirtualTurn>(turns?.Count ?? 0);
        _prefix.Clear();
        _prefix.Add(0.0);
        _dirtyFrom = 0;
        _start = 0;
        _end = -1;
        _topSpacer.Height = 0;
        _bottomSpacer.Height = 0;

        if (turns != null && turns.Count > 0)
        {
            var w = CurrentWidth();
            _lastWidth = w;
            ConvMeta meta = null;
            var useMeta = conv != null && _convCache.TryGetValue(conv, out meta) &&
                meta.Heights.Length == turns.Count && Math.Abs(meta.Width - w) <= 2.0;
            for (var i = 0; i < turns.Count; i++)
            {
                _items.Add(new VirtualTurn
                {
                    Turn = turns[i],
                    Height = useMeta ? meta.Heights[i] : EstimateHeight(turns[i]),
                    Measured = useMeta && meta.Measured[i]
                });
            }
        }
        UpdateViewport(true);
    }

    public FrameworkElement AddTurn(ChatTurn turn, bool pop)
    {
        var entry = new VirtualTurn { Turn = turn, Height = EstimateHeight(turn) };
        _items.Add(entry);
        var el = _factory(turn, pop);
        entry.Element = el;
        var idx = _items.Count - 1;
        if (_end < 0) { _start = idx; _end = idx; }
        else _end = idx;

        _host.Children.Insert(Math.Max(1, _host.Children.Count - 1), el);
        TouchLru(idx);

        var evicted = 0.0;
        while (_end - _start + 1 > 28 && _start < _end)
        {
            var old = _items[_start];
            if (old.Element != null)
            {
                if (old.Element.ActualHeight > 0) SetHeight(_start, old.Element.ActualHeight + 16.0, true);
                _host.Children.Remove(old.Element);
                old.Element = null;
            }
            RemoveLru(_start);
            evicted += old.Height;
            _start++;
        }
        if (evicted > 0) _topSpacer.Height += evicted;
        SyncPrefix();
        return el;
    }

    public void UpdateTurnHeight(FrameworkElement el)
    {
        if (el == null || _items.Count == 0) return;
        for (var i = _end; i >= _start && i >= 0; i--)
        {
            if (!ReferenceEquals(_items[i].Element, el)) continue;
            var h = el.ActualHeight;
            if (h <= 0)
            {
                el.Measure(new Size(CurrentWidth(), double.PositiveInfinity));
                h = el.DesiredSize.Height;
            }
            else h += 16.0;
            if (h > 0) SetHeight(i, h, true);
            return;
        }
    }

    public void ResetHeights(double newWidth)
    {
        if (_items.Count == 0) return;
        if (_lastWidth > 0 && Math.Abs(newWidth - _lastWidth) <= 2.0) return;
        _lastWidth = newWidth;
        for (var i = 0; i < _items.Count; i++)
        {
            var it = _items[i];
            if (i >= _start && i <= _end && it.Element != null && it.Element.ActualHeight > 0)
                SetHeight(i, it.Element.ActualHeight + 16.0, true);
            else
                it.Measured = false;
        }
        _lastOffset = -1;
    }

    public void RemoveConversation(Conversation conv)
    {
        if (conv == null) return;
        _convOrder.Remove(conv);
        _convCache.Remove(conv);
        if (_curConv == conv) _curConv = null;
    }

    public void Clear()
    {
        _items.Clear();
        _prefix.Clear();
        _prefix.Add(0.0);
        _dirtyFrom = 0;
        _lru.Clear();
        _lruMap.Clear();
        _convCache.Clear();
        _convOrder.Clear();
        _curConv = null;
        _start = 0;
        _end = -1;
        _lastOffset = -1;
        _host.Children.Clear();
    }

    public void UpdateViewport(bool fromBottom = false)
    {
        if (_updating || _items.Count == 0) return;
        _updating = true;
        try
        {
            var count = _items.Count;
            var vh = _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight : 600.0;
            var buffer = 220.0;
            var offset = _scroll.VerticalOffset;

            if (!fromBottom && _lastOffset >= 0 && Math.Abs(offset - _lastOffset) < 80.0 &&
                offset > 20.0 && offset < _scroll.ScrollableHeight - 20.0)
                return;
            _lastOffset = offset;

            SyncPrefix();
            int first, last;
            if (fromBottom)
            {
                last = count - 1;
                first = last;
                var acc = _items[last].Height;
                while (first > 0 && acc < vh + buffer)
                {
                    first--;
                    acc += _items[first].Height;
                }
            }
            else
            {
                first = FindIndex(Math.Max(0.0, offset - buffer));
                last = Math.Max(first, FindIndex(offset + vh + buffer));
            }

            if (_end >= _start && first == _start && last == _end) return;

            var w = CurrentWidth();
            _lastWidth = w;
            var delta = 0.0;
            var scrollTop = _scroll.VerticalOffset;

            for (var i = _start; i <= _end; i++)
            {
                if (i >= 0 && i < count && (i < first || i > last) && _items[i].Element != null)
                {
                    var it = _items[i];
                    if (it.Element.ActualHeight > 0) SetHeight(i, it.Element.ActualHeight + 16.0, true);
                    _host.Children.Remove(it.Element);
                    TouchLru(i);
                }
            }

            var pos = 1;
            for (var i = first; i <= last; i++)
            {
                var it = _items[i];
                var created = false;
                if (it.Element == null)
                {
                    it.Element = _factory(it.Turn, false);
                    created = true;
                }
                if (it.Element.Parent != _host)
                    _host.Children.Insert(Math.Min(pos, Math.Max(1, _host.Children.Count - 1)), it.Element);
                TouchLru(i);
                if (created && !fromBottom)
                {
                    it.Element.Measure(new Size(w, double.PositiveInfinity));
                    var h = it.Element.DesiredSize.Height;
                    if (h > 0)
                    {
                        var d = SetHeight(i, h, true);
                        if (i < _start) delta += d;
                    }
                }
                pos++;
            }

            TrimLru(first, last);
            SyncPrefix();
            _topSpacer.Height = _prefix[first];
            _bottomSpacer.Height = Math.Max(0.0, _prefix[count] - _prefix[last + 1]);
            _start = first;
            _end = last;

            if (!fromBottom && Math.Abs(delta) > 1.0)
            {
                SmoothScroll.AdjustOffset(_scroll, delta);
                _scroll.ScrollToVerticalOffset(Math.Max(0.0, scrollTop + delta));
            }
        }
        finally
        {
            _updating = false;
        }
    }

    public void SyncPrefix()
    {
        var count = _items.Count;
        var need = count + 1;
        while (_prefix.Count < need) _prefix.Add(0.0);
        if (_prefix.Count > need) _prefix.RemoveRange(need, _prefix.Count - need);

        var start = Math.Max(0, Math.Min(_dirtyFrom, count));
        if (start == 0) _prefix[0] = 0.0;
        for (var i = start; i < count; i++) _prefix[i + 1] = _prefix[i] + _items[i].Height;
        _dirtyFrom = count;
    }

    public int FindIndex(double y)
    {
        var count = _items.Count;
        if (count <= 1 || y <= 0.0) return 0;
        var lo = 0;
        var hi = count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (_prefix[mid + 1] <= y) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public double SetHeight(int idx, double h, bool measured)
    {
        if (idx < 0 || idx >= _items.Count || h <= 0) return 0.0;
        var it = _items[idx];
        var d = h - it.Height;
        it.Height = h;
        if (measured) it.Measured = true;
        if (Math.Abs(d) > 0.01 && idx < _dirtyFrom) _dirtyFrom = idx;
        return d;
    }

    private void SaveMeta()
    {
        var n = _items.Count;
        var heights = new double[n];
        var meas = new bool[n];
        for (var i = 0; i < n; i++) { heights[i] = _items[i].Height; meas[i] = _items[i].Measured; }
        _convCache[_curConv] = new ConvMeta { Heights = heights, Measured = meas, Width = _lastWidth };
        _convOrder.Remove(_curConv);
        _convOrder.Add(_curConv);
        while (_convOrder.Count > MaxCachedConvs)
        {
            var drop = _convOrder[0];
            _convOrder.RemoveAt(0);
            _convCache.Remove(drop);
        }
    }

    private void TouchLru(int idx)
    {
        if (_lruMap.TryGetValue(idx, out var node))
        {
            _lru.Remove(node);
            _lru.AddLast(node);
            return;
        }
        _lruMap[idx] = _lru.AddLast(idx);
    }

    private void RemoveLru(int idx)
    {
        if (_lruMap.Remove(idx, out var node)) _lru.Remove(node);
    }

    private void TrimLru(int keepStart, int keepEnd)
    {
        while (_lru.Count > MaxCachedElements)
        {
            var oldest = _lru.First!.Value;
            _lru.RemoveFirst();
            _lruMap.Remove(oldest);
            if (oldest >= 0 && oldest < _items.Count && (oldest < keepStart || oldest > keepEnd))
                _items[oldest].Element = null;
        }
    }

    private double CurrentWidth() => _scroll.ViewportWidth > 44 ? _scroll.ViewportWidth - 44 : 680.0;
}
