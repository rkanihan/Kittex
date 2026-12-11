using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Kittex.Core;

namespace Kittex.Desktop;

public enum NoticeSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

internal sealed record VirtualStreamEntry(
    string Key,
    string PoolKey,
    double EstimatedHeight,
    Func<Control> CreateControl,
    Action<Control>? RecycleControl = null,
    object? Data = null);

/// <summary>
/// High-performance virtualized vertical stack panel (<c>m9-latency</c>, <c>m9-files</c>)
/// implementing <see cref="ILogicalScrollable"/> with O(log N) prefix-sum viewport lookup
/// and pooled container recycling while preserving <see cref="Panel.Children"/> compatibility.
/// </summary>
public sealed class VirtualizedStreamPanel : Panel, ILogicalScrollable
{
    public static readonly StyledProperty<Thickness> StreamPaddingProperty =
        AvaloniaProperty.Register<VirtualizedStreamPanel, Thickness>(nameof(StreamPadding));

    public static readonly StyledProperty<double> ItemSpacingProperty =
        AvaloniaProperty.Register<VirtualizedStreamPanel, double>(nameof(ItemSpacing), 0.0);

    public static readonly StyledProperty<double> MaxContentWidthProperty =
        AvaloniaProperty.Register<VirtualizedStreamPanel, double>(nameof(MaxContentWidth), double.PositiveInfinity);

    private const int OverscanItemCount = 5;
    private const int MaxRealizedContainers = 72;
    private const int MaxRecyclePoolPerKey = 48;
    private const double DefaultFallbackViewportWidth = 760.0;
    private const double DefaultFallbackViewportHeight = 680.0;

    private readonly List<VirtualStreamEntry> _entries = [];
    private readonly Dictionary<string, int> _indexByKey = new(StringComparer.Ordinal);
    private readonly SortedDictionary<int, Control> _realizedByIndex = [];
    private readonly Dictionary<Control, (int Index, string PoolKey)> _controlMeta = [];
    private readonly Dictionary<string, Stack<Control>> _recyclePools = new(StringComparer.Ordinal);

    private double[] _heights = [];
    private double[] _prefixY = [0.0];
    private Size _extent;
    private Size _viewport = new(DefaultFallbackViewportWidth, DefaultFallbackViewportHeight);
    private Vector _offset;
    private bool _virtualizedMode;
    private bool _suppressChildrenSweep;
    private bool _anchorBottomPending;

    static VirtualizedStreamPanel()
    {
        AffectsMeasure<VirtualizedStreamPanel>(StreamPaddingProperty, ItemSpacingProperty, MaxContentWidthProperty);
    }

    public Thickness StreamPadding
    {
        get => GetValue(StreamPaddingProperty);
        set => SetValue(StreamPaddingProperty, value);
    }

    public double ItemSpacing
    {
        get => GetValue(ItemSpacingProperty);
        set => SetValue(ItemSpacingProperty, value);
    }

    public double MaxContentWidth
    {
        get => GetValue(MaxContentWidthProperty);
        set => SetValue(MaxContentWidthProperty, value);
    }

    public bool CanHorizontallyScroll { get; set; }

    public bool CanVerticallyScroll { get; set; } = true;

    public bool IsLogicalScrollEnabled => true;

    public Size ScrollSize => new(24.0, 48.0);

    public Size PageScrollSize => new(
        Math.Max(1.0, _viewport.Width),
        Math.Max(48.0, _viewport.Height - 48.0));

    public Size Extent => _extent;

    public Size Viewport => _viewport;

    public event EventHandler? ScrollInvalidated;

    public Vector Offset
    {
        get => _offset;
        set
        {
            double maxX = Math.Max(0.0, _extent.Width - _viewport.Width);
            double maxY = Math.Max(0.0, _extent.Height - _viewport.Height);
            double clampedX = double.IsNaN(value.X) || double.IsInfinity(value.X) ? 0.0 : Math.Clamp(value.X, 0.0, maxX);
            double clampedY = double.IsNaN(value.Y) || double.IsInfinity(value.Y) ? 0.0 : Math.Clamp(value.Y, 0.0, maxY);
            var clamped = new Vector(clampedX, clampedY);

            if (Math.Abs(clamped.X - _offset.X) > 0.05 || Math.Abs(clamped.Y - _offset.Y) > 0.05)
            {
                _offset = clamped;
                _anchorBottomPending = false;
                if (_virtualizedMode)
                {
                    SyncRealizedWindowCore(ResolveEffectiveViewportWidth(), ResolveEffectiveViewportHeight(), measureRealized: false);
                }
                InvalidateMeasure();
                RaiseScrollInvalidated(EventArgs.Empty);
            }
        }
    }

    internal int VirtualItemCount => _virtualizedMode ? _entries.Count : Children.Count;

    internal int RealizedCount => _virtualizedMode ? _realizedByIndex.Count : Children.Count;

    internal void ClearVirtualizedItems(bool clearPools = false)
    {
        _entries.Clear();
        _indexByKey.Clear();
        _heights = [];
        _prefixY = [0.0];
        _anchorBottomPending = false;

        _suppressChildrenSweep = true;
        try
        {
            foreach (var kv in _realizedByIndex)
            {
                if (_controlMeta.TryGetValue(kv.Value, out var meta))
                    ReturnToPool(meta.PoolKey, kv.Value);
            }
            _realizedByIndex.Clear();
            _controlMeta.Clear();
            Children.Clear();
        }
        finally
        {
            _suppressChildrenSweep = false;
        }

        if (clearPools)
            _recyclePools.Clear();

        _virtualizedMode = false;
        _extent = default;
        _offset = default;
        InvalidateMeasure();
        RaiseScrollInvalidated(EventArgs.Empty);
    }

    internal void SetVirtualizedItems(
        IReadOnlyList<VirtualStreamEntry> items,
        bool scrollToEnd = false,
        double? preserveOffsetY = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        _virtualizedMode = true;

        // Remember prior measured heights keyed by (Key, quantized EstimatedHeight) so unchanged items stay stable
        // while offscreen expand/collapse toggles immediately adopt their new EstimatedHeight.
        Dictionary<(string Key, int EstBucket), double>? previousHeightsByKey = null;
        if (_entries.Count > 0 && _heights.Length == _entries.Count)
        {
            previousHeightsByKey = new Dictionary<(string Key, int EstBucket), double>(_entries.Count);
            for (int i = 0; i < _entries.Count; i++)
            {
                int bucket = (int)Math.Round(_entries[i].EstimatedHeight);
                previousHeightsByKey[(_entries[i].Key, bucket)] = _heights[i];
            }
        }

        _suppressChildrenSweep = true;
        try
        {
            foreach (var kv in _realizedByIndex)
            {
                if (_controlMeta.TryGetValue(kv.Value, out var meta))
                    ReturnToPool(meta.PoolKey, kv.Value);
            }
            _realizedByIndex.Clear();
            _controlMeta.Clear();
            Children.Clear();
        }
        finally
        {
            _suppressChildrenSweep = false;
        }

        _entries.Clear();
        _indexByKey.Clear();
        int count = items.Count;
        _heights = count == 0 ? [] : new double[count];
        _prefixY = new double[count + 1];

        for (int i = 0; i < count; i++)
        {
            var entry = items[i];
            _entries.Add(entry);
            _indexByKey[entry.Key] = i;
            double est = Math.Max(18.0, entry.EstimatedHeight);
            int bucket = (int)Math.Round(entry.EstimatedHeight);
            if (previousHeightsByKey is not null &&
                previousHeightsByKey.TryGetValue((entry.Key, bucket), out double prevH) &&
                prevH > 8.0)
            {
                est = prevH;
            }
            _heights[i] = est;
        }

        RecomputePrefixOffsetsFrom(0);

        double vpW = ResolveEffectiveViewportWidth();
        double vpH = ResolveEffectiveViewportHeight();
        var pad = StreamPadding;
        double totalH = pad.Top + pad.Bottom + _prefixY[count];
        _extent = new Size(vpW, Math.Max(0.0, totalH));

        if (scrollToEnd)
        {
            _anchorBottomPending = true;
            _offset = new Vector(0.0, Math.Max(0.0, _extent.Height - vpH));
        }
        else if (preserveOffsetY.HasValue)
        {
            _anchorBottomPending = false;
            double maxY = Math.Max(0.0, _extent.Height - vpH);
            _offset = new Vector(0.0, Math.Clamp(preserveOffsetY.Value, 0.0, maxY));
        }
        else
        {
            _anchorBottomPending = false;
            double maxY = Math.Max(0.0, _extent.Height - vpH);
            _offset = new Vector(_offset.X, Math.Clamp(_offset.Y, 0.0, maxY));
        }

        // Immediately realize the visible viewport window so callers inspecting .Children synchronously see live controls.
        SyncRealizedWindowCore(vpW, vpH, measureRealized: false);
        InvalidateMeasure();
        RaiseScrollInvalidated(EventArgs.Empty);
    }

    internal bool TryFindIndexByKey(string key, out int index) =>
        _virtualizedMode && !string.IsNullOrEmpty(key)
            ? _indexByKey.TryGetValue(key, out index)
            : (index = -1) >= 0;

    internal void UpdateVirtualizedEntryData(
        int index,
        VirtualStreamEntry updatedEntry,
        bool updateEstimatedHeightIfOffscreen = false)
    {
        if (!_virtualizedMode || index < 0 || index >= _entries.Count)
            return;

        string prevKey = _entries[index].Key;
        if (!string.Equals(prevKey, updatedEntry.Key, StringComparison.Ordinal))
            _indexByKey.Remove(prevKey);

        _entries[index] = updatedEntry;
        _indexByKey[updatedEntry.Key] = index;

        if (updateEstimatedHeightIfOffscreen &&
            !_realizedByIndex.ContainsKey(index) &&
            index < _heights.Length)
        {
            double nextEst = Math.Max(18.0, updatedEntry.EstimatedHeight);
            if (Math.Abs(_heights[index] - nextEst) > 1.0)
            {
                _heights[index] = nextEst;
                RecomputePrefixOffsetsFrom(index);
                var pad = StreamPadding;
                _extent = new Size(_extent.Width, Math.Max(0.0, pad.Top + pad.Bottom + _prefixY[_heights.Length]));
                RaiseScrollInvalidated(EventArgs.Empty);
            }
        }
    }

    internal void ReplaceRealizedControlInPlace(int index, Control replacement)
    {
        if (!_virtualizedMode || replacement is null || !_realizedByIndex.TryGetValue(index, out var existing))
            return;

        _suppressChildrenSweep = true;
        try
        {
            int childIdx = Children.IndexOf(existing);
            _controlMeta.Remove(existing);
            _realizedByIndex[index] = replacement;
            _controlMeta[replacement] = (index, _entries[index].PoolKey);
            if (childIdx >= 0 && childIdx < Children.Count)
                Children[childIdx] = replacement;
            else
                Children.Add(replacement);
        }
        finally
        {
            _suppressChildrenSweep = false;
        }

        InvalidateMeasure();
    }

    internal Control? TryGetRealizedControl(int index) =>
        _virtualizedMode && _realizedByIndex.TryGetValue(index, out var ctrl) ? ctrl : null;

    internal void NotifyRealizedItemContentChanged(int index, bool keepPinnedToBottom = false)
    {
        if (!_virtualizedMode || index < 0 || index >= _entries.Count)
            return;

        if (keepPinnedToBottom)
            _anchorBottomPending = true;

        InvalidateMeasure();
    }

    internal void ScrollToBottomImmediate()
    {
        double vpH = ResolveEffectiveViewportHeight();
        _anchorBottomPending = true;
        double maxY = Math.Max(0.0, _extent.Height - vpH);
        _offset = new Vector(0.0, maxY);
        if (_virtualizedMode)
            SyncRealizedWindowCore(ResolveEffectiveViewportWidth(), vpH, measureRealized: false);
        InvalidateMeasure();
        RaiseScrollInvalidated(EventArgs.Empty);
    }

    internal void SetVerticalOffsetImmediate(double offsetY)
    {
        _anchorBottomPending = false;
        double vpH = ResolveEffectiveViewportHeight();
        double maxY = Math.Max(0.0, _extent.Height - vpH);
        _offset = new Vector(_offset.X, Math.Clamp(offsetY, 0.0, maxY));
        if (_virtualizedMode)
            SyncRealizedWindowCore(ResolveEffectiveViewportWidth(), vpH, measureRealized: false);
        InvalidateMeasure();
        RaiseScrollInvalidated(EventArgs.Empty);
    }

    public bool BringIntoView(Control target, Rect targetRect)
    {
        if (!_virtualizedMode || target is null)
            return false;

        Control? rootChild = target;
        while (rootChild is not null && !ReferenceEquals(rootChild.Parent, this))
        {
            rootChild = rootChild.Parent as Control;
        }

        if (rootChild is null || !_controlMeta.TryGetValue(rootChild, out var meta))
            return false;

        int idx = meta.Index;
        if (idx < 0 || idx >= _heights.Length)
            return false;

        var pad = StreamPadding;
        double itemTop = pad.Top + _prefixY[idx];
        double itemBottom = itemTop + _heights[idx] + pad.Bottom;
        double vpH = ResolveEffectiveViewportHeight();

        double nextY = _offset.Y;
        if (itemTop < nextY)
            nextY = itemTop;
        else if (itemBottom > nextY + vpH)
            nextY = Math.Max(0.0, itemBottom - vpH);

        SetVerticalOffsetImmediate(nextY);
        return true;
    }

    public Control? GetControlInDirection(NavigationDirection direction, Control? from)
    {
        if (Children.Count == 0)
            return null;

        int currentIdx = from is not null ? Children.IndexOf(from) : -1;
        return direction switch
        {
            NavigationDirection.First => Children[0],
            NavigationDirection.Last => Children[^1],
            NavigationDirection.Next or NavigationDirection.Down or NavigationDirection.PageDown =>
                currentIdx >= 0 && currentIdx + 1 < Children.Count ? Children[currentIdx + 1] : null,
            NavigationDirection.Previous or NavigationDirection.Up or NavigationDirection.PageUp =>
                currentIdx > 0 ? Children[currentIdx - 1] : null,
            _ => null
        };
    }

    public void RaiseScrollInvalidated(EventArgs e) =>
        ScrollInvalidated?.Invoke(this, e);

    protected override Size MeasureOverride(Size availableSize)
    {
        double vpW = double.IsInfinity(availableSize.Width) || availableSize.Width <= 1.0
            ? ResolveEffectiveViewportWidth()
            : availableSize.Width;
        double vpH = double.IsInfinity(availableSize.Height) || availableSize.Height <= 1.0
            ? ResolveEffectiveViewportHeight()
            : availableSize.Height;

        var prevExtent = _extent;
        var prevViewport = _viewport;
        var prevOffset = _offset;
        _viewport = new Size(vpW, vpH);

        if (!_virtualizedMode)
        {
            return MeasureNonVirtualizedFallback(vpW, vpH, prevExtent, prevViewport);
        }

        SyncRealizedWindowCore(vpW, vpH, measureRealized: true);

        if (_anchorBottomPending)
        {
            double bottomY = Math.Max(0.0, _extent.Height - vpH);
            if (Math.Abs(bottomY - _offset.Y) > 0.5)
            {
                _offset = new Vector(_offset.X, bottomY);
                SyncRealizedWindowCore(vpW, vpH, measureRealized: true);
            }
            _anchorBottomPending = false;
        }

        if (_extent != prevExtent || _viewport != prevViewport || _offset != prevOffset)
        {
            RaiseScrollInvalidated(EventArgs.Empty);
        }

        double retW = double.IsInfinity(availableSize.Width) ? vpW : availableSize.Width;
        double retH = double.IsInfinity(availableSize.Height) ? Math.Min(_extent.Height, vpH) : availableSize.Height;
        return new Size(Math.Max(0.0, retW), Math.Max(0.0, retH));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var pad = StreamPadding;
        double availInnerW = Math.Max(0.0, finalSize.Width - pad.Left - pad.Right);
        double innerW = double.IsInfinity(MaxContentWidth) ? availInnerW : Math.Min(availInnerW, MaxContentWidth);
        double innerLeft = pad.Left + Math.Max(0.0, (availInnerW - innerW) * 0.5);

        if (!_virtualizedMode)
        {
            double y = pad.Top - _offset.Y;
            double spacing = ItemSpacing;
            foreach (var child in Children)
            {
                double h = child.DesiredSize.Height;
                child.Arrange(new Rect(innerLeft - _offset.X, y, innerW, h));
                y += h + spacing;
            }
            return finalSize;
        }

        foreach (var (idx, ctrl) in _realizedByIndex)
        {
            if (idx < 0 || idx >= _heights.Length)
                continue;

            double y = pad.Top + _prefixY[idx] - _offset.Y;
            double h = _heights[idx];
            ctrl.Arrange(new Rect(innerLeft - _offset.X, y, innerW, h));
        }

        return finalSize;
    }

    private Size MeasureNonVirtualizedFallback(double vpW, double vpH, Size prevExtent, Size prevViewport)
    {
        var pad = StreamPadding;
        double availInnerW = Math.Max(0.0, vpW - pad.Left - pad.Right);
        double innerW = double.IsInfinity(MaxContentWidth) ? availInnerW : Math.Min(availInnerW, MaxContentWidth);
        double totalH = pad.Top + pad.Bottom;
        double spacing = ItemSpacing;
        int visibleCount = 0;

        foreach (var child in Children)
        {
            child.Measure(new Size(innerW, double.PositiveInfinity));
            totalH += child.DesiredSize.Height;
            visibleCount++;
        }

        if (visibleCount > 1)
            totalH += spacing * (visibleCount - 1);

        _extent = new Size(vpW, Math.Max(0.0, totalH));
        double maxY = Math.Max(0.0, _extent.Height - vpH);
        _offset = new Vector(0.0, Math.Clamp(_offset.Y, 0.0, maxY));

        if (_extent != prevExtent || _viewport != prevViewport)
            RaiseScrollInvalidated(EventArgs.Empty);

        return new Size(vpW, Math.Min(_extent.Height, vpH));
    }

    private void SyncRealizedWindowCore(double vpW, double vpH, bool measureRealized)
    {
        int count = _entries.Count;
        var pad = StreamPadding;

        if (count == 0)
        {
            if (_realizedByIndex.Count > 0 || Children.Count > 0)
            {
                _suppressChildrenSweep = true;
                try
                {
                    foreach (var kv in _realizedByIndex)
                    {
                        if (_controlMeta.TryGetValue(kv.Value, out var meta))
                            ReturnToPool(meta.PoolKey, kv.Value);
                    }
                    _realizedByIndex.Clear();
                    _controlMeta.Clear();
                    Children.Clear();
                }
                finally
                {
                    _suppressChildrenSweep = false;
                }
            }
            _extent = new Size(vpW, pad.Top + pad.Bottom);
            _offset = default;
            return;
        }

        double availInnerW = Math.Max(1.0, vpW - pad.Left - pad.Right);
        double innerW = double.IsInfinity(MaxContentWidth) ? availInnerW : Math.Min(availInnerW, MaxContentWidth);

        for (int pass = 0; pass < 4; pass++)
        {
            double totalH = pad.Top + pad.Bottom + _prefixY[count];
            _extent = new Size(vpW, Math.Max(0.0, totalH));
            double maxOffsetY = Math.Max(0.0, _extent.Height - vpH);
            if (_offset.Y > maxOffsetY)
                _offset = new Vector(_offset.X, maxOffsetY);

            double queryTop = Math.Max(0.0, _offset.Y - pad.Top);
            double queryBottom = Math.Max(queryTop, _offset.Y + vpH - pad.Top);

            int firstVisible = FindFirstIndexIntersecting(queryTop);
            int lastVisible = FindLastIndexIntersecting(queryBottom, firstVisible);

            int startIdx = Math.Max(0, firstVisible - OverscanItemCount);
            int endIdx = Math.Min(count - 1, lastVisible + OverscanItemCount);
            if (endIdx - startIdx + 1 > MaxRealizedContainers)
            {
                endIdx = startIdx + MaxRealizedContainers - 1;
            }

            _suppressChildrenSweep = true;
            try
            {
                // Recycle containers outside [startIdx..endIdx]
                if (_realizedByIndex.Count > 0)
                {
                    List<int>? toRemove = null;
                    foreach (var (idx, ctrl) in _realizedByIndex)
                    {
                        if (idx < startIdx || idx > endIdx)
                        {
                            toRemove ??= [];
                            toRemove.Add(idx);
                            if (_controlMeta.Remove(ctrl, out var meta))
                                ReturnToPool(meta.PoolKey, ctrl);
                            Children.Remove(ctrl);
                        }
                    }

                    if (toRemove is not null)
                    {
                        foreach (int idx in toRemove)
                            _realizedByIndex.Remove(idx);
                    }
                }

                // Realize missing containers in [startIdx..endIdx] and keep Children ordered monotonically
                int childInsertPos = 0;
                for (int idx = startIdx; idx <= endIdx; idx++)
                {
                    if (!_realizedByIndex.TryGetValue(idx, out var ctrl))
                    {
                        var entry = _entries[idx];
                        ctrl = RentOrCreate(entry);
                        _realizedByIndex[idx] = ctrl;
                        _controlMeta[ctrl] = (idx, entry.PoolKey);
                        if (childInsertPos >= Children.Count)
                            Children.Add(ctrl);
                        else
                            Children.Insert(childInsertPos, ctrl);
                    }
                    childInsertPos++;
                }
            }
            finally
            {
                _suppressChildrenSweep = false;
            }

            if (!measureRealized)
                return;

            int earliestChangedIdx = int.MaxValue;
            double deltaBeforeViewport = 0.0;

            foreach (var (idx, ctrl) in _realizedByIndex)
            {
                ctrl.Measure(new Size(innerW, double.PositiveInfinity));
                double measuredH = Math.Max(0.0, ctrl.DesiredSize.Height);
                double prevH = _heights[idx];
                if (Math.Abs(measuredH - prevH) > 0.5)
                {
                    _heights[idx] = measuredH;
                    if (idx < earliestChangedIdx)
                        earliestChangedIdx = idx;
                    if (idx < firstVisible)
                        deltaBeforeViewport += (measuredH - prevH);
                }
            }

            if (earliestChangedIdx >= count)
                break;

            RecomputePrefixOffsetsFrom(earliestChangedIdx);
            double updatedTotalH = pad.Top + pad.Bottom + _prefixY[count];
            _extent = new Size(vpW, Math.Max(0.0, updatedTotalH));
            double nextOffsetY = _offset.Y + deltaBeforeViewport;
            double updatedMaxY = Math.Max(0.0, _extent.Height - vpH);
            _offset = new Vector(_offset.X, Math.Clamp(nextOffsetY, 0.0, updatedMaxY));

            double viewportBottomInContent = Math.Max(0.0, _offset.Y + vpH - pad.Top);
            bool needMoreBelow = endIdx < count - 1 &&
                                 _prefixY[endIdx + 1] < viewportBottomInContent &&
                                 (endIdx - startIdx + 1) < MaxRealizedContainers;
            bool needMoreAbove = startIdx > 0 &&
                                 FindFirstIndexIntersecting(Math.Max(0.0, _offset.Y - pad.Top)) < startIdx;
            if (!needMoreBelow && !needMoreAbove)
                break;
        }
    }

    private Control RentOrCreate(VirtualStreamEntry entry)
    {
        if (!string.IsNullOrEmpty(entry.PoolKey) &&
            entry.RecycleControl is not null &&
            _recyclePools.TryGetValue(entry.PoolKey, out var stack) &&
            stack.Count > 0)
        {
            var recycled = stack.Pop();
            entry.RecycleControl(recycled);
            return recycled;
        }

        return entry.CreateControl();
    }

    private void ReturnToPool(string poolKey, Control control)
    {
        if (_suppressChildrenSweep && string.IsNullOrEmpty(poolKey))
            return;
        if (string.IsNullOrEmpty(poolKey))
            return;

        if (!_recyclePools.TryGetValue(poolKey, out var stack))
        {
            stack = new Stack<Control>();
            _recyclePools[poolKey] = stack;
        }

        if (stack.Count < MaxRecyclePoolPerKey)
            stack.Push(control);
    }

    private void RecomputePrefixOffsetsFrom(int startIndex)
    {
        int count = _heights.Length;
        double spacing = ItemSpacing;
        if (startIndex <= 0)
        {
            startIndex = 0;
            _prefixY[0] = 0.0;
        }

        for (int i = startIndex; i < count; i++)
        {
            double extra = i < count - 1 ? spacing : 0.0;
            _prefixY[i + 1] = _prefixY[i] + _heights[i] + extra;
        }
    }

    private int FindFirstIndexIntersecting(double queryTop)
    {
        int count = _heights.Length;
        if (count <= 1 || queryTop <= 0.0)
            return 0;

        int lo = 0;
        int hi = count - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            double itemBottom = _prefixY[mid] + _heights[mid];
            if (itemBottom < queryTop)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    private int FindLastIndexIntersecting(double queryBottom, int minIndex)
    {
        int count = _heights.Length;
        if (count == 0)
            return 0;

        int lo = Math.Clamp(minIndex, 0, count - 1);
        int hi = count - 1;
        int ans = lo;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_prefixY[mid] <= queryBottom)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return ans;
    }

    private double ResolveEffectiveViewportWidth() =>
        _viewport.Width > 1.0 ? _viewport.Width : (Bounds.Width > 1.0 ? Bounds.Width : DefaultFallbackViewportWidth);

    private double ResolveEffectiveViewportHeight() =>
        _viewport.Height > 1.0 ? _viewport.Height : (Bounds.Height > 1.0 ? Bounds.Height : DefaultFallbackViewportHeight);
}

public partial class MainWindow : Window
{
    private const string ChatCardPoolKey = "chat-turn-card";

    private static readonly ChatConnection DemoConnection = new("local-demo", "Local demo", "Scripted");
    private readonly HttpClient _http;
    private readonly ICredentialStore _credentialStore;
    private readonly SemaphoreSlim _storageGate = new(1);
    private readonly DispatcherTimer _draftTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private TimeSpan _noticeAutoDismissDelay = TimeSpan.FromSeconds(5);
    private NoticeSeverity _activeNoticeSeverity = NoticeSeverity.Info;
    private string? _dismissedContextPreviewSignature;
    private MessageCard? _latestAssistantMessageCard;
    private string? _latestChatAssistantTurnId;
    private int _latestChatAssistantTurnIndex = -1;
    private bool _currentCanRegenerateLatest;
    private readonly List<ChatTurnRenderModel> _chatStreamItems = [];
    private readonly List<DiagnosticEvent> _diagnostics = [];
    private readonly List<ChatAttachment> _draftAttachments = [];
    private readonly IChatProvider _demo = new ScriptedChatProvider();
    private readonly string _profileDirectory;
    private ChatStore? _store;
    private ChatThread? _thread;
    private IReadOnlyList<ChatTurn> _completedHistory = [];
    private IReadOnlyList<ChatTurn>? _cachedWindowedHistorySource;
    private int _cachedWindowedHistoryCount = -1;
    private string? _cachedWindowedHistoryConnKey;
    private IReadOnlyList<ChatTurn> _cachedWindowedHistorySlice = [];
    private ReplyStream? _stream;
    private Task _action = Task.CompletedTask;
    private Task _phase2HydrationTask = Task.CompletedTask;
    private Task<Phase1StartupSnapshot>? _consumedPrewarmTask;
    private Task<bool> _draftSave = Task.FromResult(true);
    private IInputElement? _lastModalTriggerElement;
    private bool _phase2HydrationStarted;
    private bool _networkChangeSubscribed;
    private bool _ready;
    private bool _busy;
    private bool _closing;
    private bool _closeApproved;
    private bool _listUpdating;
    private bool _loadingDraft;
    private bool _draftDirty;
    private bool _hasUserTurn;
    private int _searchGeneration;

    private sealed record Phase1StartupSnapshot(
        ChatStore Chat,
        WorkspaceStore Workspace,
        WorkCoordinator Coordinator,
        IReadOnlyList<ChatConnection> Connections,
        IReadOnlyDictionary<string, ConnectionModelCatalogRecord> Catalogs,
        IReadOnlyList<WorkspaceProject> Projects,
        WorkspaceProject? ActiveProject,
        ChatThread Thread,
        IReadOnlyList<ChatTurn> Turns,
        IReadOnlyList<ChatAttachment> DraftAttachments,
        ProjectThreadBinding? Binding,
        ThreadModeState ModeState,
        string? SavedVisualMode);

    private sealed record DesktopStartupPrewarmEntry(
        string ProfileDirectory,
        Task<Phase1StartupSnapshot> Task);

    private static DesktopStartupPrewarmEntry? s_desktopStartupPrewarm;

    private sealed record ChatTurnRenderModel(
        ChatTurn Turn,
        IReadOnlyList<ConversationArtifactCard>? ArtifactCards,
        IReadOnlyList<ExternalCitationRecord>? Citations,
        bool ShowRegenerate,
        bool CanRegenerate);

    internal static string ResolveDefaultProfileDirectory() =>
        Environment.GetEnvironmentVariable("KITTEX_PROFILE_DIR") is { Length: > 0 } directory
            ? Path.GetFullPath(directory)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kittex");

    internal static void StartDesktopStartupPrewarm()
    {
        string profileDir = ResolveDefaultProfileDirectory();
        var task = Task.Run(() => LoadPhase1StartupSnapshot(profileDir));
        var next = new DesktopStartupPrewarmEntry(profileDir, task);
        if (Interlocked.CompareExchange(ref s_desktopStartupPrewarm, next, null) is not null)
        {
            _ = DisposePrewarmTaskResultAsync(task);
        }
    }

    private static Task<Phase1StartupSnapshot>? ConsumeMatchingPrewarmTask(string profileDirectory)
    {
        var entry = Interlocked.Exchange(ref s_desktopStartupPrewarm, null);
        if (entry is null)
            return null;

        if (string.Equals(
                Path.TrimEndingDirectorySeparator(entry.ProfileDirectory),
                Path.TrimEndingDirectorySeparator(profileDirectory),
                StringComparison.OrdinalIgnoreCase))
        {
            return entry.Task;
        }

        _ = DisposePrewarmTaskResultAsync(entry.Task);
        return null;
    }

    private static async Task DisposePrewarmTaskResultAsync(Task<Phase1StartupSnapshot> prewarmTask)
    {
        try
        {
            var snap = await prewarmTask.ConfigureAwait(false);
            await snap.Coordinator.DisposeAsync().ConfigureAwait(false);
            snap.Workspace.Dispose();
            snap.Chat.Dispose();
        }
        catch (Exception)
        {
        }
    }

    public MainWindow() : this(OriginCredentialGuard.CreateOriginBoundHandler()) { }

    internal MainWindow(
        HttpMessageHandler handler,
        ICredentialStore? credentialStore = null,
        string? customProfileDirectory = null,
        Action<ProcessStartInfo>? customRevealLauncher = null)
    {
        _http = new HttpClient(handler);
        _credentialStore = credentialStore ?? WindowsCredentialManagerStore.Instance;
        _profileDirectory = !string.IsNullOrWhiteSpace(customProfileDirectory)
            ? Path.GetFullPath(customProfileDirectory)
            : ResolveDefaultProfileDirectory();
        _consumedPrewarmTask = ConsumeMatchingPrewarmTask(_profileDirectory);
        InitializeComponent();
        InitializeWorkspaceSubsystem(customRevealLauncher);
        InitializeWorkSubsystem();
        InitializeDocumentPreviewSubsystem();
        WireAllFlyoutFocusRestorations();
        _draftTimer.Tick += (_, _) => QueueDraftSave();
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _ = SearchAsync();
        };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            if (!_closing && _activeNoticeSeverity == NoticeSeverity.Info)
                ClearNotice();
        };
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
        ActualThemeVariantChanged += (_, _) =>
        {
            SyncMarginVinesVisibility();
            SyncVisualModeControls();
            if (NoticePanel is { IsVisible: true })
            {
                NoticePanel.Background = Palette(_activeNoticeSeverity == NoticeSeverity.Info ? "Sidebar" : "Blush");
                NoticePanel.BorderBrush = Palette(_activeNoticeSeverity == NoticeSeverity.Error ? "AccentRose" : "Rule");
            }
        };
        SyncVisualModeControls();

        if (_consumedPrewarmTask is { IsCompletedSuccessfully: true } readyPrewarm)
        {
            _consumedPrewarmTask = null;
            ApplyPhase1SnapshotOnUi(readyPrewarm.Result);
        }

        Opened += (_, _) =>
        {
            if (_ready)
            {
                FocusComposer();
                StartPhase2HydrationIfNeeded(yieldToFirstPaint: true);
            }
            else
            {
                StartAction(() => InitializeProfileCoreAsync(awaitPhase2Hydration: false));
            }
        };
        Closing += CloseRequested;
        RefreshControls();
    }

    internal ChatThread? CurrentThread => _thread;
    internal FlyoutBase? TasksPopoverFlyout => TasksPopoverButton?.Flyout;
    internal FlyoutBase? VisualModeHeaderFlyout => VisualModeHeaderButton?.Flyout;
    internal FlyoutBase? VisualModeRailFlyout => VisualModeRailButton?.Flyout;
    internal FlyoutBase? ComposerPlusFlyout => ComposerPlusButton?.Flyout;
    internal FlyoutBase? ComposerModelFlyout => ComposerModelButton?.Flyout;
    internal FlyoutBase? ComposerThinkingFlyout => ComposerThinkingButton?.Flyout;
    internal FlyoutBase? ThreadOverflowFlyout => ThreadOverflowButton?.Flyout;

    internal int ChatStreamItemCount => _chatStreamItems.Count;
    internal int GetRealizedChatContainerCount() => MessageCards?.RealizedCount ?? 0;
    internal IReadOnlyList<MessageCard> GetRealizedMessageCards() =>
        MessageCards?.Children.OfType<MessageCard>().ToArray() ?? [];
    internal double GetChatScrollOffsetY() => MessageCards?.Offset.Y ?? Transcript?.Offset.Y ?? 0.0;
    internal void SetChatScrollOffsetY(double offsetY)
    {
        _chatScrollRestoreGen++;
        MessageCards?.SetVerticalOffsetImmediate(offsetY);
        double effectiveY = MessageCards?.Offset.Y ?? Math.Max(0.0, offsetY);
        _lastKnownChatScrollOffsetY = effectiveY;
        if (Transcript is not null)
        {
            bool prevRestoring = _restoringModeState;
            _restoringModeState = true;
            try
            {
                if (!IsVisible && Transcript.Bounds.Width > 0 && Transcript.Bounds.Height > 0 &&
                    MessageCards is not null && Math.Abs(Transcript.Extent.Height - MessageCards.Extent.Height) > 0.5)
                {
                    Transcript.Measure(Transcript.Bounds.Size);
                    Transcript.Arrange(new Rect(Transcript.Bounds.Size));
                    MessageCards.SetVerticalOffsetImmediate(effectiveY);
                }

                if (MessageCards is null ||
                    Transcript.Extent.Height >= MessageCards.Extent.Height - 1.0 ||
                    effectiveY <= Math.Max(0.0, Transcript.Extent.Height - Transcript.Viewport.Height))
                {
                    Transcript.Offset = new Vector(Transcript.Offset.X, effectiveY);
                }
            }
            finally
            {
                _restoringModeState = prevRestoring;
            }
        }
    }
    internal void ScrollChatStreamToBottom()
    {
        if (MessageCards is null)
            return;

        MessageCards.ScrollToBottomImmediate();
        if (Transcript is not null)
        {
            bool prevRestoring = _restoringModeState;
            _restoringModeState = true;
            try
            {
                if (!IsVisible && Transcript.Bounds.Width > 0 && Transcript.Bounds.Height > 0 &&
                    Math.Abs(Transcript.Extent.Height - MessageCards.Extent.Height) > 0.5)
                {
                    Transcript.Measure(Transcript.Bounds.Size);
                    Transcript.Arrange(new Rect(Transcript.Bounds.Size));
                    MessageCards.ScrollToBottomImmediate();
                }

                if (Transcript.Extent.Height >= MessageCards.Extent.Height - 1.0)
                {
                    Transcript.Offset = new Vector(Transcript.Offset.X, MessageCards.Offset.Y);
                }
            }
            finally
            {
                _restoringModeState = prevRestoring;
            }
        }
        _lastKnownChatScrollOffsetY = MessageCards.Offset.Y;
    }

    internal TimeSpan NoticeAutoDismissDelay
    {
        get => _noticeAutoDismissDelay;
        set
        {
            _noticeAutoDismissDelay = value > TimeSpan.Zero ? value : TimeSpan.FromMilliseconds(15);
            _noticeTimer.Interval = _noticeAutoDismissDelay;
        }
    }

    internal NoticeSeverity ActiveNoticeSeverity => _activeNoticeSeverity;
    internal bool IsNoticeTimerRunningForSelfCheck => _noticeTimer.IsEnabled;

    internal Task InitializeForSelfCheckAsync(Func<DestinationSwitchPreview, Task<bool>>? switchApprover = null)
    {
        _destinationSwitchApprover = switchApprover;
        return RunActionAsync(() => InitializeProfileCoreAsync(awaitPhase2Hydration: true));
    }

    internal Task<T> RunInStoresForSelfCheckAsync<T>(Func<ChatStore, WorkspaceStore, T> operation) =>
        InStorageAsync(() => operation(_store!, _workspaceStore!));

    internal Task WaitForStreamForSelfCheckAsync() => _stream?.Work ?? Task.CompletedTask;

    internal async Task DisposeStoresForSelfCheckAsync()
    {
        try
        {
            await _phase2HydrationTask;
        }
        catch (Exception)
        {
        }

        if (_ready && !_closing && _store is not null && _workspaceStore is not null)
        {
            await FlushDraftAsync();
        }

        _closing = true;
        _draftTimer.Stop();
        _searchTimer.Stop();
        _noticeTimer.Stop();
        _explorerFilterTimer.Stop();
        _explorerFilterCts?.Cancel();
        _explorerPageLoadCts?.Cancel();
        _ftsSearchCts?.Cancel();
        StopAutomationMirrorTimer();
        await StopStreamAsync();
        ClearDocumentPreviewPane();
        await DisposeDocumentPreviewSubsystemAsync();
        await StopAndDisposeWorkSubsystemAsync();
        await DisposeConnectorSubsystemAsync();
        await DisposeRemoteControlSubsystemAsync();
        await _draftSave;
        if (_consumedPrewarmTask is { } unusedPrewarm)
        {
            _consumedPrewarmTask = null;
            await DisposePrewarmTaskResultAsync(unusedPrewarm);
        }

        if (_networkChangeSubscribed)
        {
            _networkChangeSubscribed = false;
            NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
        }
        ClearPreviewPane();
        await InStorageAsync(() =>
        {
            _workspaceStore?.Dispose();
            _workspaceStore = null;
            _store?.Dispose();
            _store = null;
        });
        _http.Dispose();
    }

    private void WireAllFlyoutFocusRestorations()
    {
        WireFlyoutFocusRestoration(TasksPopoverButton);
        WireFlyoutFocusRestoration(VisualModeHeaderButton);
        WireFlyoutFocusRestoration(VisualModeRailButton);
        WireFlyoutFocusRestoration(ThreadOverflowButton);
        WireFlyoutFocusRestoration(ComposerPlusButton);
        WireFlyoutFocusRestoration(ComposerModelButton);
        WireFlyoutFocusRestoration(ComposerThinkingButton);
        WireFlyoutFocusRestoration(ComposerMicOptionsButton);
    }

    private void VisualModeFlyoutOpened(object? sender, EventArgs e) =>
        SyncVisualModeControls();

    private void SelectLightVisualModeClicked(object? sender, RoutedEventArgs e) =>
        _ = SetVisualModeAsync(KittexVisualMode.Light);

    private void SelectWarmVisualModeClicked(object? sender, RoutedEventArgs e) =>
        _ = SetVisualModeAsync(KittexVisualMode.Warm);

    private void SelectDarkVisualModeClicked(object? sender, RoutedEventArgs e) =>
        _ = SetVisualModeAsync(KittexVisualMode.Dark);

    internal async Task SetVisualModeAsync(KittexVisualMode mode, bool persist = true)
    {
        VisualModeHeaderButton?.Flyout?.Hide();
        VisualModeRailButton?.Flyout?.Hide();

        App.SetVisualMode(mode);
        SyncVisualModeControls();

        if (persist && _store is not null && !_closing)
        {
            string serialized = App.SerializeVisualMode(mode);
            try
            {
                await InStorageAsync(() => _store.SetAppPreference(ChatStore.VisualModePreferenceKey, serialized));
            }
            catch (Exception)
            {
            }
        }
    }

    private void SyncVisualModeControls()
    {
        KittexVisualMode mode = App.GetCurrentVisualMode();
        string modeLabel = App.GetVisualModeDisplayName(mode);
        StreamGeometry modeIcon = App.GetVisualModeIcon(mode);

        if (VisualModeHeaderButton is not null)
        {
            KittexIcons.SetIcon(VisualModeHeaderButton, modeIcon);
            ToolTip.SetTip(VisualModeHeaderButton, $"Visual mode: {modeLabel} (Light · Warm · Dark)");
            AutomationProperties.SetName(VisualModeHeaderButton, $"Visual mode ({modeLabel})");
        }

        if (VisualModeRailButton is not null)
        {
            VisualModeRailButton.Content = $"Visual mode: {modeLabel}";
            KittexIcons.SetIcon(VisualModeRailButton, modeIcon);
        }

        HeaderLightModeOptionButton?.Classes.Set("active", mode == KittexVisualMode.Light);
        HeaderWarmModeOptionButton?.Classes.Set("active", mode == KittexVisualMode.Warm);
        HeaderDarkModeOptionButton?.Classes.Set("active", mode == KittexVisualMode.Dark);

        RailLightModeOptionButton?.Classes.Set("active", mode == KittexVisualMode.Light);
        RailWarmModeOptionButton?.Classes.Set("active", mode == KittexVisualMode.Warm);
        RailDarkModeOptionButton?.Classes.Set("active", mode == KittexVisualMode.Dark);
    }

    private void WireFlyoutFocusRestoration(Button? triggerButton)
    {
        if (triggerButton?.Flyout is not { } flyout)
            return;

        IInputElement? preOpenMainWindowFocus = null;
        flyout.Opened += (_, _) =>
        {
            preOpenMainWindowFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        };

        flyout.Closed += (_, _) =>
        {
            if (_closing || _lastModalTriggerElement is not null)
                return;

            void ApplyTriggerFocusIfAppropriate()
            {
                if (_closing || _lastModalTriggerElement is not null)
                    return;

                var currentFocused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                bool intentionallyMovedToAnotherLiveControl =
                    currentFocused is InputElement { IsVisible: true, IsEnabled: true } liveEl &&
                    liveEl is not Window &&
                    !ReferenceEquals(liveEl, triggerButton) &&
                    !ReferenceEquals(liveEl, preOpenMainWindowFocus) &&
                    TopLevel.GetTopLevel(liveEl) == this;

                if (!intentionallyMovedToAnotherLiveControl &&
                    triggerButton is { IsVisible: true, IsEnabled: true, Focusable: true })
                {
                    triggerButton.Focus();
                }
            }

            ApplyTriggerFocusIfAppropriate();
            Dispatcher.UIThread.Post(ApplyTriggerFocusIfAppropriate, DispatcherPriority.Input);
        };
    }

    internal void RememberModalFocusTrigger(IInputElement? explicitTrigger = null)
    {
        _lastModalTriggerElement = explicitTrigger ?? TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
    }

    internal void RestoreRememberedFocus(IInputElement? fallback = null)
    {
        var target = _lastModalTriggerElement ?? fallback ?? Composer;
        _lastModalTriggerElement = null;

        void ApplyRestore()
        {
            if (_closing)
                return;

            if (target is InputElement { IsVisible: true, IsEnabled: true, Focusable: true } validTarget)
            {
                validTarget.Focus();
            }
            else if (fallback is InputElement { IsVisible: true, IsEnabled: true, Focusable: true } validFallback)
            {
                validFallback.Focus();
            }
            else if (Composer is { IsVisible: true, IsEnabled: true })
            {
                Composer.Focus();
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            ApplyRestore();
        Dispatcher.UIThread.Post(ApplyRestore, DispatcherPriority.Input);
    }

    /// <summary>
    /// Applies a simulated ~60 Hz live streaming token delta in-place ($O(1)$) to the active/latest assistant turn
    /// in Chat or Work mode and returns the elapsed UI update + layout pass duration in milliseconds (<c>m9-latency</c>).
    /// </summary>
    internal double SimulateLiveStreamDeltaInUi(string deltaText, bool workMode = false, bool measureLayout = true)
    {
        long startTs = Stopwatch.GetTimestamp();
        string chunk = deltaText ?? "";

        if (workMode)
        {
            _ = ApplyLiveWorkAssistantDeltaOnUi(chunk);
        }
        else if (MessageCards is not null && _chatStreamItems.Count > 0)
        {
            int targetIdx = _latestChatAssistantTurnIndex;
            if (targetIdx < 0 ||
                targetIdx >= _chatStreamItems.Count ||
                !string.Equals(_chatStreamItems[targetIdx].Turn.Role, "assistant", StringComparison.Ordinal))
            {
                targetIdx = -1;
            }

            if (targetIdx >= 0)
            {
                bool follow = IsFollowingTranscript();
                var prevModel = _chatStreamItems[targetIdx];
                string nextText = (prevModel.Turn.Text ?? "") + chunk;
                var updatedTurn = prevModel.Turn with
                {
                    Text = nextText,
                    Status = "streaming"
                };
                var updatedModel = prevModel with
                {
                    Turn = updatedTurn,
                    ShowRegenerate = false,
                    CanRegenerate = false
                };
                _chatStreamItems[targetIdx] = updatedModel;
                MessageCards.UpdateVirtualizedEntryData(
                    targetIdx,
                    CreateChatVirtualEntry(updatedModel),
                    updateEstimatedHeightIfOffscreen: true);

                if (MessageCards.TryGetRealizedControl(targetIdx) is MessageCard realizedCard &&
                    string.Equals(realizedCard.TurnId, updatedTurn.Id, StringComparison.Ordinal))
                {
                    realizedCard.Update(nextText, "streaming", updatedTurn.Usage);
                }

                MessageCards.NotifyRealizedItemContentChanged(targetIdx, keepPinnedToBottom: follow);
                if (follow)
                    ScrollChatStreamToBottom();
            }
        }

        if (measureLayout)
            UpdateLayout();

        return Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
    }

    private Task<T> InStorageAsync<T>(Func<T> operation) => Task.Run(async () =>
    {
        await _storageGate.WaitAsync();
        try
        {
            return operation();
        }
        finally
        {
            _storageGate.Release();
        }
    });

    private Task InStorageAsync(Action operation) => InStorageAsync(() =>
    {
        operation();
        return true;
    });

    private static Phase1StartupSnapshot LoadPhase1StartupSnapshot(string profileDirectory)
    {
        Directory.CreateDirectory(profileDirectory);
        var chat = new ChatStore(Path.Combine(profileDirectory, "conversations.db"));
        WorkspaceStore ws;
        try
        {
            ws = new WorkspaceStore(profileDirectory);
        }
        catch
        {
            chat.Dispose();
            throw;
        }

        try
        {
            var coordinator = new WorkCoordinator(ws);
            var connections = chat.ListConnections();
            var catalogs = chat.ListConnectionModelCatalogs();
            var projects = ws.ListProjects();
            string? activeProjectId = ws.GetActiveProjectId();
            var activeProj = !string.IsNullOrWhiteSpace(activeProjectId)
                ? projects.FirstOrDefault(p => p.Id == activeProjectId)
                : null;

            var thread = ResolveOrCreateInitialScopedThread(chat, ws, activeProj?.Id);
            var turns = chat.GetTurns(thread.Id);
            var draftAtts = chat.GetDraftAttachments(thread.Id);
            var binding = ws.GetThreadBinding(thread.Id);
            var modeState = coordinator.GetThreadModeState(thread.Id, chat, requireKnownThread: false);
            var savedVisualMode = chat.GetAppPreference(ChatStore.VisualModePreferenceKey);

            return new Phase1StartupSnapshot(
                chat,
                ws,
                coordinator,
                connections,
                catalogs,
                projects,
                activeProj,
                thread,
                turns,
                draftAtts,
                binding,
                modeState,
                savedVisualMode);
        }
        catch
        {
            ws.Dispose();
            chat.Dispose();
            throw;
        }
    }

    private static ChatThread ResolveOrCreateInitialScopedThread(ChatStore chat, WorkspaceStore ws, string? projectId)
    {
        var allThreads = chat.ListThreads();
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return allThreads.FirstOrDefault() ?? chat.CreateThread();
        }

        var boundIds = ws.ListProjectThreadIds(projectId);
        foreach (var tid in boundIds)
        {
            if (allThreads.FirstOrDefault(t => t.Id == tid) is { } match)
                return match;
        }

        var created = chat.CreateThread();
        ws.BindThread(created.Id, projectId, isPrivate: false, draft: "", title: created.Title);
        return created;
    }

    private void ApplyPhase1SnapshotOnUi(Phase1StartupSnapshot phase1)
    {
        _store = phase1.Chat;
        _workspaceStore = phase1.Workspace;
        _workCoordinator = phase1.Coordinator;

        string? envVisualMode = Environment.GetEnvironmentVariable("KITTEX_VISUAL_MODE");
        string? initialVisualModeRaw = !string.IsNullOrWhiteSpace(envVisualMode)
            ? envVisualMode
            : phase1.SavedVisualMode;
        App.SetVisualMode(App.ParseVisualMode(initialVisualModeRaw));
        SyncVisualModeControls();

        ApplyPhase1ConnectionsSnapshot(phase1.Connections, phase1.Catalogs);
        ApplyPhase1ProjectsSnapshot(phase1.Projects, phase1.ActiveProject);
        ApplyLoadedThreadCoreOnUi(
            phase1.Thread,
            phase1.Turns,
            phase1.DraftAttachments,
            phase1.Binding,
            phase1.ModeState);

        _ready = true;
        RefreshProjectPickerUi();
        RefreshControls();
    }

    private void StartPhase2HydrationIfNeeded(bool yieldToFirstPaint)
    {
        if (_phase2HydrationStarted || _closing || _store is null)
            return;

        _phase2HydrationStarted = true;
        _phase2HydrationTask = RunDeferredPhase2StartupHydrationAsync(yieldToFirstPaint);
    }

    private Task InitializeProfileAsync() => InitializeProfileCoreAsync(awaitPhase2Hydration: false);

    private async Task InitializeProfileCoreAsync(bool awaitPhase2Hydration)
    {
        if (_store is not null)
        {
            StartPhase2HydrationIfNeeded(yieldToFirstPaint: !awaitPhase2Hydration);
            if (awaitPhase2Hydration)
                await _phase2HydrationTask;
            return;
        }

        // Phase 1 critical path (m9-launch, m9-idle): consume prewarmed snapshot or open stores in a single hop.
        // Heavy M8AutomationRuntime, ConnectorRuntimeManager, DocumentWorker, and WorkAgentRunner remain strictly lazy (null).
        Phase1StartupSnapshot phase1;
        if (_consumedPrewarmTask is { } prewarmTask)
        {
            _consumedPrewarmTask = null;
            phase1 = await prewarmTask;
        }
        else
        {
            phase1 = await InStorageAsync(() => LoadPhase1StartupSnapshot(_profileDirectory));
        }

        ApplyPhase1SnapshotOnUi(phase1);
        FocusComposer();

        StartPhase2HydrationIfNeeded(yieldToFirstPaint: !awaitPhase2Hydration);
        if (awaitPhase2Hydration)
        {
            await _phase2HydrationTask;
        }
    }

    private async Task RunDeferredPhase2StartupHydrationAsync(bool yieldToFirstPaint)
    {
        if (_closing || _store is null || _workspaceStore is null)
            return;

        try
        {
            if (yieldToFirstPaint)
            {
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            }

            if (_closing || _store is null || _workspaceStore is null)
                return;

            if (!_networkChangeSubscribed)
            {
                _networkChangeSubscribed = true;
                NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
            }

            await HydrateRemainingStoredConnectionKeysAsync();
            if (_closing)
                return;

            await CompleteDeferredProjectStartupHydrationAsync();
            if (_closing)
                return;

            await RefreshThreadListAsync();
            if (_closing)
                return;

            if (_activeSurfaceMode == WorkSurfaceMode.Work || _activeProject is not null)
            {
                await RefreshWorkSurfaceAsync(
                    preferTaskId: _selectedWorkTask?.Id,
                    preserveScrollOffsetY: _lastKnownWorkScrollOffsetY);
            }

            if (_closing)
                return;

            await StartRemoteControlSubsystemInPhase2Async();

            if (!_closing)
                RefreshControls();
        }
        catch (Exception)
        {
        }
    }

    private void StartAction(Func<Task> action)
    {
        if (_busy || _closing)
            return;

        _action = RunActionAsync(action);
    }

    private async Task RunActionAsync(Func<Task> action)
    {
        _busy = true;
        RefreshControls();
        try
        {
            await action();
        }
        catch (Exception)
        {
            var message = _ready
                ? "Kittex couldn’t finish that action. Check that this profile is writable and try again."
                : "Kittex couldn’t open this profile. Close any other Kittex window using it and reopen the app.";
            ShowNotice(message, "profile", _ready ? "operation_failed" : "open_failed");
        }
        finally
        {
            _busy = false;
            RefreshControls();
        }
    }

    private void SearchChanged(object? sender, TextChangedEventArgs e)
    {
        _searchGeneration++;
        _searchTimer.Stop();
        if (_ready)
            _searchTimer.Start();
    }

    private async Task SearchAsync()
    {
        try
        {
            await RefreshThreadListAsync();
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t search the saved conversations.", "search", "read_failed");
        }
    }

    internal async Task RefreshThreadListAsync()
    {
        if (_store is null || _closing)
            return;

        var query = SearchInput.Text ?? "";
        var activeProjectId = _activeProject?.Id;
        var generation = ++_searchGeneration;
        var threads = await InStorageAsync(() =>
        {
            var allMatching = _store.ListThreads(query);
            if (string.IsNullOrWhiteSpace(activeProjectId) || _workspaceStore is null)
                return allMatching;

            var scopedIds = new HashSet<string>(_workspaceStore.ListProjectThreadIds(activeProjectId), StringComparer.Ordinal);
            return allMatching.Where(t => scopedIds.Contains(t.Id)).ToArray();
        });
        if (generation != _searchGeneration || _closing)
            return;

        _listUpdating = true;
        try
        {
            var selected = _thread?.Id;
            ThreadList.Items.Clear();
            foreach (var thread in threads)
            {
                var item = new ListBoxItem
                {
                    Tag = thread,
                    Content = new TextBlock
                    {
                        Text = thread.Title,
                        FontSize = 13,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                };
                AutomationProperties.SetName(item, thread.Title);
                ToolTip.SetTip(item, thread.Title);
                ThreadList.Items.Add(item);
                if (thread.Id == selected)
                    ThreadList.SelectedItem = item;
            }
        }
        finally
        {
            _listUpdating = false;
        }

        NoThreads.Text = string.IsNullOrWhiteSpace(query)
            ? (_activeProject is null ? "No saved conversations" : $"No conversations in {_activeProject.Name}")
            : "No matching conversations";
        NoThreads.IsVisible = threads.Count == 0;
    }

    private void ThreadSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_listUpdating && ThreadList.SelectedItem is ListBoxItem { Tag: ChatThread selected }
            && selected.Id != _thread?.Id)
        {
            StartAction(async () =>
            {
                if (!await FlushDraftAsync())
                {
                    await RefreshThreadListAsync();
                    return;
                }

                await StopStreamAsync();
                var current = await InStorageAsync(() => _store!.ListThreads().First(thread => thread.Id == selected.Id));
                ClearNotice();
                await LoadThreadAsync(current);
            });
        }
    }

    internal async Task LoadThreadAsync(ChatThread thread)
    {
        var (turns, draftAttachments, binding, modeState) = await InStorageAsync(() =>
            (_store!.GetTurns(thread.Id),
             _store.GetDraftAttachments(thread.Id),
             _workspaceStore?.GetThreadBinding(thread.Id),
             _workCoordinator?.GetThreadModeState(thread.Id, _store, requireKnownThread: false)));

        ApplyLoadedThreadCoreOnUi(thread, turns, draftAttachments, binding, modeState);

        await RefreshWorkSurfaceAsync(
            preferTaskId: modeState?.SelectedTaskId,
            preferStepId: modeState?.SelectedStepId,
            preserveScrollOffsetY: _lastKnownWorkScrollOffsetY);

        if (_activeSurfaceMode == WorkSurfaceMode.Chat && _lastKnownChatScrollOffsetY > 0 && turns.Count > 0)
            RestoreScrollViewerOffset(Transcript, _lastKnownChatScrollOffsetY, isChat: true);

        if (turns.LastOrDefault() is { Status: "failed", Role: "assistant", Text.Length: 0 })
            ShowNotice("The last reply failed. Select Regenerate reply to try again.");
    }

    private void ApplyLoadedThreadCoreOnUi(
        ChatThread thread,
        IReadOnlyList<ChatTurn> turns,
        IReadOnlyList<ChatAttachment> draftAttachments,
        ProjectThreadBinding? binding,
        ThreadModeState? modeState)
    {
        _thread = thread;
        _lastThreadByScope[CurrentScopeKey] = thread.Id;
        _currentThreadIsPrivate = binding?.IsPrivate ?? false;
        SyncPrivateThreadUi();
        _draftAttachments.Clear();
        _draftAttachments.AddRange(draftAttachments);

        _activeSurfaceMode = modeState?.ActiveMode ?? WorkSurfaceMode.Chat;
        _lastKnownChatScrollOffsetY = modeState?.ChatScrollOffsetY ?? 0;
        _lastKnownWorkScrollOffsetY = modeState?.WorkScrollOffsetY ?? 0;

        string effectiveDraft = ResolveEffectiveThreadDraft(thread, modeState);
        int selStart = modeState is not null ? modeState.SelectionStart : effectiveDraft.Length;
        int selEnd = modeState is not null ? modeState.SelectionEnd : effectiveDraft.Length;
        int caret = modeState is not null ? modeState.CaretIndex : effectiveDraft.Length;
        _thread = thread with { Draft = effectiveDraft };
        RestoreComposerState(effectiveDraft, selStart, selEnd, caret);

        RestoreWorkspaceSelectionsFromModeState(modeState);

        ThreadHeading.Text = thread.Title;
        bool scrollChatToEnd = _activeSurfaceMode == WorkSurfaceMode.Chat && _lastKnownChatScrollOffsetY <= 0;
        RenderTurns(turns, scrollToEnd: scrollChatToEnd);
        RenderDraftAttachments();
        SyncModeToggleUi();
    }

    private void NewThread(object? sender, RoutedEventArgs e) => StartAction(CreateNewThreadInternalAsync);

    internal async Task<ChatThread> CreateNewThreadInternalAsync()
    {
        if (!await FlushDraftAsync())
            return _thread!;

        await StopStreamAsync();
        bool makePrivate = PrivateThreadToggle?.IsChecked == true;
        string? activeProjectId = _activeProject?.Id;
        var thread = await InStorageAsync(() =>
        {
            var created = _store!.CreateThread();
            if (_workspaceStore is not null && (!string.IsNullOrWhiteSpace(activeProjectId) || makePrivate))
                _workspaceStore.BindThread(created.Id, activeProjectId, makePrivate, "", created.Title);
            return created;
        });
        SearchInput.Text = "";
        ClearNotice();
        await LoadThreadAsync(thread);
        await RefreshThreadListAsync();
        FocusComposer();
        return thread;
    }

    private void RenameThread(object? sender, RoutedEventArgs e)
    {
        RememberModalFocusTrigger(ThreadOverflowButton);
        ThreadOverflowFlyout?.Hide();
        StartAction(async () =>
        {
            if (_thread is not { } thread)
                return;

            var input = new TextBox { Text = thread.Title, MaxLength = 150 };
            AutomationProperties.SetName(input, "Conversation title");
            var dialog = new ChatDialog("Rename conversation");
            dialog.AddField("Title", input);
            dialog.AddCancel();
            var rename = dialog.AddButton("Save title", primary: true);
            rename.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
            input.TextChanged += (_, _) => rename.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
            rename.Click += (_, _) => dialog.Close(input.Text!.Trim());
            dialog.Opened += (_, _) =>
            {
                input.Focus();
                input.SelectAll();
            };

            try
            {
                if (await dialog.ShowDialog<string?>(this) is { } title)
                {
                    await InStorageAsync(() =>
                    {
                        _store!.RenameThread(thread.Id, title);
                        if (_workspaceStore?.GetThreadBinding(thread.Id) is { } binding)
                            _workspaceStore.BindThread(thread.Id, binding.ProjectId, binding.IsPrivate, binding.Draft, title);
                    });
                    _thread = _thread! with { Title = title };
                    ThreadHeading.Text = title;
                    await RefreshThreadListAsync();
                }
            }
            finally
            {
                RestoreRememberedFocus(ThreadOverflowButton);
            }
        });
    }

    private void DeleteThread(object? sender, RoutedEventArgs e)
    {
        RememberModalFocusTrigger(ThreadOverflowButton);
        ThreadOverflowFlyout?.Hide();
        StartAction(async () =>
        {
            if (_thread is not { } thread)
                return;

            var dialog = new ChatDialog("Delete conversation?");
            dialog.AddText($"“{thread.Title}” and its messages will be deleted from this profile.");
            dialog.AddCancel();
            var delete = dialog.AddButton("Delete conversation", primary: true);
            delete.Classes.Remove("primary");
            delete.Classes.Add("accent");
            delete.Click += (_, _) => dialog.Close(true);
            bool confirmed = await dialog.ShowDialog<bool>(this);
            if (!confirmed)
            {
                RestoreRememberedFocus(ThreadOverflowButton);
                return;
            }

            await StopStreamAsync();
            _draftTimer.Stop();
            await _draftSave;
            string? activeProjectId = _activeProject?.Id;
            var next = await InStorageAsync(() =>
            {
                _store!.DeleteThread(thread.Id);
                _workspaceStore?.DeleteThreadWorkspaceState(thread.Id);
                return ResolveOrCreateScopedThread(activeProjectId);
            });
            ClearNotice();
            SearchInput.Text = "";
            await LoadThreadAsync(next);
            await RefreshThreadListAsync();
            _lastModalTriggerElement = null;
            FocusComposer();
        });
    }

    private void AttachFiles(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_thread is not { } thread || _stream is not null)
            return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach files or images",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Supported documents, spreadsheets, slides, PDFs & images")
                {
                    Patterns =
                    [
                        "*.docx", "*.xlsx", "*.pptx", "*.pdf",
                        "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp",
                        "*.txt", "*.md", "*.markdown", "*.csv", "*.tsv", "*.json", "*.jsonl", "*.xml", "*.yaml", "*.yml", "*.toml",
                        "*.log", "*.cs", "*.py", "*.js", "*.ts", "*.html", "*.css", "*.sql", "*.ps1"
                    ]
                },
                FilePickerFileTypes.All
            ]
        });
        if (files.Count == 0 || _closing)
            return;

        var errors = new List<string>();
        var added = 0;
        foreach (var file in files)
        {
            if (_draftAttachments.Count >= ChatAttachmentValidator.MaxAttachmentsPerTurn)
            {
                errors.Add($"Attach at most {ChatAttachmentValidator.MaxAttachmentsPerTurn} files per message.");
                break;
            }

            var validation = await ReadAndValidatePickerFileAsync(file);
            if (!validation.IsValid)
            {
                errors.Add(validation.Error!);
                continue;
            }

            try
            {
                var saved = await InStorageAsync(() => _store!.AddDraftAttachment(thread.Id, validation.Attachment!));
                _draftAttachments.Add(saved);
                added++;
            }
            catch (InvalidOperationException limitError)
            {
                errors.Add(limitError.Message);
                break;
            }
            catch (Exception)
            {
                errors.Add($"Kittex couldn’t save “{file.Name}” to this profile.");
                RecordDiagnostic("attachment", "write_failed");
            }
        }

        RenderDraftAttachments();
        RefreshControls();
        if (errors.Count > 0)
        {
            ShowNotice(string.Join("\n", errors), "attachment", "unsupported_input");
        }
        else if (added > 0)
        {
            ClearNotice();
            RecordDiagnostic("attachment", "added");
        }

        FocusComposer();
    });

    private static async Task<AttachmentValidationResult> ReadAndValidatePickerFileAsync(IStorageFile file)
    {
        if (file.TryGetLocalPath() is { Length: > 0 } localPath)
            return await ChatAttachmentValidator.ValidateFileAsync(localPath).ConfigureAwait(false);

        try
        {
            await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
            const int maxRead = (int)ChatAttachmentValidator.MaxImageBytes + 1;
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, maxRead - (int)buffer.Length)))
                    .ConfigureAwait(false);
                if (read == 0)
                    break;

                buffer.Write(chunk, 0, read);
                if (buffer.Length >= maxRead)
                    return new(null, $"“{file.Name}” exceeds Kittex’s 20 MiB attachment limit.");
            }

            return ChatAttachmentValidator.Validate(file.Name, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
        catch (Exception)
        {
            return new(null, $"Kittex couldn’t read “{file.Name}”.");
        }
    }

    private void RemoveDraftAttachment(ChatAttachment attachment) => StartAction(async () =>
    {
        if (_thread is not { } thread || _stream is not null)
            return;

        try
        {
            await InStorageAsync(() => _store!.RemoveDraftAttachment(thread.Id, attachment.Id));
            _draftAttachments.RemoveAll(item => item.Id == attachment.Id);
            RenderDraftAttachments();
            ClearNotice();
            RecordDiagnostic("attachment", "removed");
        }
        catch (Exception)
        {
            ShowNotice($"Kittex couldn’t remove “{attachment.FileName}”.", "attachment", "remove_failed");
        }

        FocusComposer();
    });

    internal void RenderDraftAttachments()
    {
        if (DraftAttachmentsPanel is null)
            return;

        var connection = SelectedConnection;
        var capabilities = ChatContextInspector.GetCapabilities(connection);
        DraftAttachmentsPanel.Children.Clear();
        foreach (var attachment in _draftAttachments)
        {
            var issue = (connection.Provider == "local" || connection.Model.Length > 0)
                ? CheckUiAttachmentCompatibility(connection, capabilities, attachment)
                : null;
            var target = attachment;
            var remove = new Button
            {
                Content = "×",
                FontSize = 12,
                Padding = new Thickness(5, 1),
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            remove.Classes.Add("quiet");
            AutomationProperties.SetName(remove, $"Remove {attachment.FileName}");
            remove.IsEnabled = _ready && !_busy && !_closing && _stream is null;
            remove.Click += (_, _) => RemoveDraftAttachment(target);

            var iconPath = KittexIcons.Create(
                KittexIcons.File,
                size: 13.0,
                foreground: Palette(issue is null ? "SecondaryInk" : "AccentRose"));
            iconPath.Margin = new Thickness(0, 0, 2, 0);

            var label = new TextBlock
            {
                Text = $"{attachment.FileName} · {ChatAttachmentValidator.FormatSize(attachment.ByteLength)}",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 270
            };
            label.Classes.Add("tabular");

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { iconPath, label }
            };
            if (attachment.Kind != ChatAttachmentKind.Image)
            {
                var previewBtn = new Button
                {
                    Content = "Preview",
                    FontSize = 11,
                    Padding = new Thickness(5, 1),
                    MinHeight = 0,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = _ready && !_closing
                };
                previewBtn.Classes.Add("quiet");
                AutomationProperties.SetName(previewBtn, $"Preview {attachment.FileName}");
                previewBtn.Click += (_, _) => StartAction(() => OpenAttachmentInDocumentPreviewAsync(target));
                row.Children.Add(previewBtn);
            }
            row.Children.Add(remove);
            var chip = new Border
            {
                CornerRadius = new CornerRadius(999),
                BorderThickness = new Thickness(1),
                BorderBrush = Palette(issue is null ? "Rule" : "AccentRose"),
                Background = Palette(issue is null ? "Sidebar" : "Blush"),
                Padding = new Thickness(9, 2, 4, 2),
                Margin = new Thickness(0, 0, 6, 4),
                Child = row
            };
            ToolTip.SetTip(chip, issue ?? $"{attachment.FileName} ({attachment.MediaType})");
            DraftAttachmentsPanel.Children.Add(chip);
        }

        DraftAttachmentsPanel.IsVisible = _draftAttachments.Count > 0;
    }

    private void DraftChanged(object? sender, TextChangedEventArgs e)
    {
        RefreshControls();
        UpdateMentionAutocompleteOnDraftChange();
        if (_loadingDraft || _thread is null || _closing)
            return;

        _draftDirty = true;
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private void QueueDraftSave() =>
        QueueModeAndDraftSave(forceModeSnapshot: false);

    internal Task<bool> FlushDraftAsync()
    {
        QueueModeAndDraftSave(forceModeSnapshot: true);
        return _draftSave;
    }

    private void Send(object? sender, RoutedEventArgs e) => StartAction(() => StartReplyAsync(regenerate: false));

    private void Regenerate(object? sender, RoutedEventArgs e) => StartAction(() => StartReplyAsync(regenerate: true));

    internal async Task StartReplyAsync(bool regenerate)
    {
        if (_thread is not { } thread || _stream is not null)
            return;

        var text = Composer.Text ?? "";
        if (!regenerate && string.IsNullOrWhiteSpace(text) && _draftAttachments.Count == 0 && _selectedTurnAssetIds.Count == 0 && _selectedTurnCitationIds.Count == 0)
            return;
        if (regenerate && !_hasUserTurn)
            return;

        var selectedTurnCitations = !regenerate ? ResolveSelectedTurnCitationsSnapshot() : [];
        if (!regenerate && string.IsNullOrWhiteSpace(text) && _draftAttachments.Count == 0 && _selectedTurnAssetIds.Count == 0 && selectedTurnCitations.Count > 0)
        {
            text = $"Review cited resource: {string.Join(", ", selectedTurnCitations.Select(static c => c.Title))}";
        }

        var connection = SelectedConnection;
        if (_activeSurfaceMode == WorkSurfaceMode.Work && !ShouldUseLegacyCodexSelfCheckBridge(connection))
        {
            await StartWorkAgentReplyInUiAsync(thread, text, connection, regenerate);
            return;
        }

        var stagedAssetConversions = new List<ValidatedAttachment>();
        if (!regenerate && _selectedTurnAssetIds.Count > 0)
        {
            var selectedAssets = _activeProjectAssets.Where(a => _selectedTurnAssetIds.Contains(a.Id)).ToArray();
            if (_draftAttachments.Count + selectedAssets.Length > ChatAttachmentValidator.MaxAttachmentsPerTurn)
            {
                ShowNotice($"Attach at most {ChatAttachmentValidator.MaxAttachmentsPerTurn} files per message.", "attachment", "limit");
                return;
            }

            var targetCaps = ChatContextInspector.GetCapabilities(connection);
            foreach (var asset in selectedAssets)
            {
                var converted = ValidateOrConvertWorkspaceAssetForWire(asset);
                if (!converted.IsValid)
                {
                    ShowNotice(converted.Error!, "attachment", "unsupported_input");
                    return;
                }

                var tempAtt = ChatAttachment.CreateInline(
                    "stage-" + asset.Id,
                    converted.Attachment!.FileName,
                    converted.Attachment.MediaType,
                    converted.Attachment.Kind,
                    converted.Attachment.Bytes);
                if (CheckUiAttachmentCompatibility(connection, targetCaps, tempAtt) is { } compatIssue)
                {
                    ShowNotice(compatIssue, "context", "blocked_before_send");
                    return;
                }

                stagedAssetConversions.Add(converted.Attachment);
            }
        }

        string outboundContextPrefix = "";
        if (!regenerate && _workspaceStore is not null && (connectionForEval(connection) || selectedTurnCitations.Count > 0))
        {
            var outPreview = await BuildCurrentOutboundPreviewAsync();
            var contextHeader = new StringBuilder();
            if (outPreview is { IsPrivateThread: false } && connectionForEval(connection))
            {
                if (!string.IsNullOrWhiteSpace(outPreview.IncludedInstructions))
                    contextHeader.AppendLine($"[Project instructions: {outPreview.IncludedInstructions.Trim()}]");
                if (outPreview.IncludedMemories.Count > 0)
                {
                    string joinedFacts = string.Join("; ", outPreview.IncludedMemories.Select(m => m.FactText));
                    contextHeader.AppendLine($"[Pinned memory: {joinedFacts}]");
                }
            }
            if (selectedTurnCitations.Count > 0)
            {
                foreach (var cite in selectedTurnCitations)
                {
                    string revSuffix = string.IsNullOrWhiteSpace(cite.RemoteRevisionId) ? "" : $" · rev {cite.RemoteRevisionId}";
                    contextHeader.AppendLine($"[Cited source ({cite.ProviderLabel}{revSuffix} · {cite.ResourceUri}): {cite.Title} — {cite.Excerpt}]");
                }
            }
            outboundContextPrefix = contextHeader.ToString().Trim();
        }

        static bool connectionForEval(ChatConnection c) => c.Provider != "local";

        string evalPromptText = outboundContextPrefix.Length > 0 ? $"{outboundContextPrefix}\n\n{text}" : text;
        var candidateAttachmentsForEval = _draftAttachments
            .Concat(stagedAssetConversions.Select((v, idx) =>
                ChatAttachment.CreateInline($"eval-{idx}", v.FileName, v.MediaType, v.Kind, v.Bytes)))
            .ToArray();
        var evaluation = regenerate
            ? await InStorageAsync(() => EvaluateUiContext(
                connection,
                WindowRecentHistoryForContext(connection, _store!.GetPromptHistory(thread.Id), keepAtLeastLastTurn: true),
                "",
                []))
            : EvaluateUiContext(connection, GetWindowedCompletedHistory(connection), evalPromptText, candidateAttachmentsForEval);
        if (evaluation.HasBlockingIssues)
        {
            ShowNotice(string.Join("\n", evaluation.BlockingIssues), "context", "blocked_before_send");
            return;
        }

        if (stagedAssetConversions.Count > 0)
        {
            foreach (var validated in stagedAssetConversions)
            {
                var savedAtt = await InStorageAsync(() => _store!.AddDraftAttachment(thread.Id, validated));
                _draftAttachments.Add(savedAtt);
            }

            _selectedTurnAssetIds.Clear();
            RenderSelectedTurnAssetsUi();
            RenderDraftAttachments();
        }

        _draftTimer.Stop();
        var approved = false;
        try
        {
            approved = await ApproveReplyAsync(thread.Id, connection, regenerate, evaluation);
        }
        finally
        {
            if (!approved && _draftDirty && !_closing)
                _draftTimer.Start();
        }
        if (!approved || _closing)
            return;

        var provider = await PrepareEffectiveProviderAsync(connection);
        if (provider is null || _closing || !await FlushDraftAsync() || _closing)
        {
            if (_draftDirty && !_closing)
                _draftTimer.Start();
            return;
        }

        ChatTurn reply;
        try
        {
            reply = await InStorageAsync(() =>
            {
                var createdReply = regenerate
                    ? _store!.BeginRegeneration(thread.Id, connection)
                    : _store!.BeginReply(thread.Id, text, connection);
                if (!regenerate && selectedTurnCitations.Count > 0 && _activeProject is { } activeProj)
                {
                    string? userTurnId = _store.GetTurns(thread.Id).LastOrDefault(static t => t.Role == "user")?.Id;
                    BindCitationsToUserTurn(activeProj.Id, thread.Id, userTurnId, selectedTurnCitations);
                }
                return createdReply;
            });
        }
        catch (Exception)
        {
            ShowNotice("This reply couldn’t be started because the conversation couldn’t be saved. Your message is still available.", "conversation", "write_failed");
            return;
        }

        ClearNotice();
        if (!regenerate)
        {
            _draftDirty = false;
            _draftAttachments.Clear();
            _selectedTurnCitationIds.Clear();
            RenderSelectedTurnAssetsUi();
            RenderDraftAttachments();
            _thread = thread with { Draft = "" };
            _loadingDraft = true;
            try
            {
                Composer.Clear();
            }
            finally
            {
                _loadingDraft = false;
            }

            await ClearPersistedModeDraftOnSendAsync(thread.Id);
        }

        var stream = new ReplyStream(reply.Id);
        _stream = stream;
        if (_closing)
            stream.Cancel.Cancel();
        stream.Work = RunReplyAsync(
            stream,
            thread.Id,
            provider,
            connection,
            regenerate,
            outboundContextPrefix);
        RefreshControls();
        FocusComposer();
    }

    private async Task<bool> ApproveReplyAsync(
        string threadId,
        ChatConnection connection,
        bool regenerate,
        ChatContextEvaluation evaluation)
    {
        var (latestAttempt, history) = await InStorageAsync(() =>
        {
            var turns = _store!.GetTurns(threadId);
            return (turns.LastOrDefault(), regenerate
                ? _store.GetPromptHistory(threadId)
                : turns.Where(turn => turn.Status == "complete").ToArray());
        });
        bool UsesDifferentAccount(ChatTurn? turn) => turn is not null &&
            (turn.ConnectionId != connection.Id || turn.Provider != connection.Provider ||
             turn.CredentialRevision != connection.CredentialRevision);
        var changingAccount = connection.Provider != "local" &&
            (UsesDifferentAccount(latestAttempt) || UsesDifferentAccount(history.LastOrDefault()));
        if (!changingAccount && !evaluation.HasOmittedHistory)
            return true;

        var dialog = new ChatDialog(changingAccount ? "Share conversation history?" : "Continue with omitted attachments?");
        if (changingAccount)
        {
            var count = history.Count;
            dialog.AddText(
                $"Kittex will send {count} saved {(count == 1 ? "message" : "messages")}{(regenerate ? "" : " and your new message")} to {ProviderName(connection.Provider)}.");

            var outboundAttachments = ChatContextInspector.PrepareHistory(connection, history)
                .SelectMany(turn => turn.Attachments)
                .Concat(regenerate ? [] : _draftAttachments)
                .Select(item => item.FileName)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (outboundAttachments.Length > 0)
                dialog.AddText($"Attachments leaving this device: {string.Join(", ", outboundAttachments)}");
        }

        if (evaluation.HasOmittedHistory)
        {
            var omittedNames = string.Join(", ",
                evaluation.OmittedHistoryAttachments.Select(item => item.Attachment.FileName).Distinct(StringComparer.Ordinal));
            var targetLabel = connection.Provider == "local" ? "Local demo" : connection.Model;
            dialog.AddText(
                $"“{targetLabel}” cannot accept {evaluation.OmittedHistoryAttachments.Count} earlier {(evaluation.OmittedHistoryAttachments.Count == 1 ? "attachment" : "attachments")} ({omittedNames}). Kittex will omit the binary data and include a text note instead.");
        }

        if (changingAccount)
        {
            var workspace = connection.WorkspaceId is { } id ? $"\nWorkspace: {id}" : "";
            dialog.AddText($"Account: {connection.DisplayName}\nModel: {connection.Model}{workspace}\nThe selected API account may incur charges.");
        }

        dialog.AddCancel();
        var actionLabel = changingAccount
            ? (regenerate ? "Share and regenerate" : "Share and send")
            : (regenerate ? "Continue and regenerate" : "Continue and send");
        var send = dialog.AddButton(actionLabel, primary: true);
        send.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task RunReplyAsync(
        ReplyStream stream,
        string threadId,
        IChatProvider provider,
        ChatConnection connection,
        bool regenerate,
        string outboundContextPrefix,
        IReadOnlyList<string>? assetIds = null,
        IReadOnlyList<string>? libraryItemIds = null)
    {
        var text = new StringBuilder();
        var snapshotText = "";
        var displayedLength = 0;
        var savedLength = 0;
        TokenUsage? usage = null;
        TokenUsage? displayedUsage = null;
        TokenUsage? savedUsage = null;
        var checkpoint = Task.FromResult(true);
        var status = "complete";
        var recordedStatus = "";
        string? userMessage = null;
        int streamingTurnIndex = -1;
        long lastRenderTimestamp = 0;
        // ~60 Hz coalesced UI frame updates (m9-latency)
        var renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        var checkpointTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };

        string Snapshot()
        {
            if (snapshotText.Length != text.Length)
                snapshotText = text.ToString();
            return snapshotText;
        }

        MessageCard? TryGetRealizedStreamingCard() =>
            streamingTurnIndex >= 0 &&
            MessageCards?.TryGetRealizedControl(streamingTurnIndex) is MessageCard rc &&
            string.Equals(rc.TurnId, stream.Id, StringComparison.Ordinal)
                ? rc
                : null;

        void UpdateStreamingTurnModelAndCard(string currentText, string currentStatus, TokenUsage? currentUsage, bool followScroll)
        {
            if (streamingTurnIndex >= 0 && streamingTurnIndex < _chatStreamItems.Count)
            {
                var prevModel = _chatStreamItems[streamingTurnIndex];
                var updatedTurn = prevModel.Turn with
                {
                    Text = currentText,
                    Status = currentStatus,
                    Usage = currentUsage
                };
                var updatedModel = prevModel with { Turn = updatedTurn };
                _chatStreamItems[streamingTurnIndex] = updatedModel;
                MessageCards?.UpdateVirtualizedEntryData(
                    streamingTurnIndex,
                    CreateChatVirtualEntry(updatedModel),
                    updateEstimatedHeightIfOffscreen: true);
            }

            var realizedCard = TryGetRealizedStreamingCard();
            realizedCard?.Update(currentText, currentStatus, currentUsage);
            if (streamingTurnIndex >= 0)
            {
                MessageCards?.NotifyRealizedItemContentChanged(streamingTurnIndex, keepPinnedToBottom: followScroll);
            }
            if (followScroll)
                ScrollTranscriptToEnd();
        }

        void Render()
        {
            if (displayedLength == text.Length && displayedUsage == usage)
                return;

            var follow = IsFollowingTranscript();
            UpdateStreamingTurnModelAndCard(Snapshot(), "streaming", usage, followScroll: follow);
            displayedLength = text.Length;
            displayedUsage = usage;
            lastRenderTimestamp = Stopwatch.GetTimestamp();
        }

        async Task<bool> TryCheckpointAsync(string output, TokenUsage? reportedUsage)
        {
            try
            {
                await InStorageAsync(() => _store!.UpdateReply(stream.Id, output, "streaming", reportedUsage));
                savedLength = output.Length;
                savedUsage = reportedUsage;
                return true;
            }
            catch (Exception)
            {
                stream.Cancel.Cancel();
                return false;
            }
        }

        void Checkpoint()
        {
            if ((savedLength != text.Length || savedUsage != usage) && checkpoint.IsCompletedSuccessfully && checkpoint.Result)
                checkpoint = TryCheckpointAsync(Snapshot(), usage);
        }

        renderTimer.Tick += (_, _) => Render();
        checkpointTimer.Tick += (_, _) => Checkpoint();
        var first = true;
        try
        {
            var snapshot = await InStorageAsync(() =>
                (Thread: _store!.ListThreads().First(thread => thread.Id == threadId),
                 Turns: _store.GetTurns(threadId), Prompt: _store.GetPromptHistory(threadId)));
            _thread = snapshot.Thread;
            ThreadHeading.Text = snapshot.Thread.Title;
            _ = RenderTurns(snapshot.Turns, scrollToEnd: true);
            streamingTurnIndex = _chatStreamItems.FindIndex(item => item.Turn.Id == stream.Id);
            await RefreshThreadListAsync();

            var outboundPrompt = ChatContextInspector.PrepareHistory(
                connection,
                WindowRecentHistoryForContext(connection, snapshot.Prompt, keepAtLeastLastTurn: true));
            if (outboundContextPrefix.Length > 0 && outboundPrompt.Count > 0 && outboundPrompt[^1].Role == "user")
            {
                var enriched = outboundPrompt.ToArray();
                enriched[^1] = enriched[^1] with { Text = $"{outboundContextPrefix}\n\n{enriched[^1].Text}" };
                outboundPrompt = enriched;
            }
            renderTimer.Start();
            checkpointTimer.Start();
            stream.Cancel.Token.ThrowIfCancellationRequested();

            var artifactCoordinator = EnsureChatArtifactCoordinator();
            if (artifactCoordinator is not null && _workspaceStore is not null)
            {
                var latestRawUser = snapshot.Prompt.LastOrDefault(static t => t.Role == "user");
                var rawTurnAttachments = latestRawUser?.Attachments.Count > 0 ? latestRawUser.Attachments.ToArray() : null;
                await foreach (var chunk in artifactCoordinator.ExecuteInProgressReplyAsync(
                                   new ChatInProgressArtifactTurnRequest(
                                       ThreadId: threadId,
                                       AssistantTurnId: stream.Id,
                                       Connection: connection,
                                       OutboundHistory: outboundPrompt,
                                       FallbackChatProvider: provider,
                                       ProjectId: _currentThreadIsPrivate ? null : _activeProject?.Id,
                                       TurnAttachments: rawTurnAttachments,
                                       AssetIds: assetIds,
                                       LibraryItemIds: libraryItemIds,
                                       EnableAutomationTools: !_currentThreadIsPrivate && HasActiveBrowserSessionForCurrentContext()),
                                   stream.Cancel.Token).WithCancellation(stream.Cancel.Token))
                {
                    text.Append(chunk.Delta);
                    if (chunk.Usage is { } reported)
                        usage = new TokenUsage(reported.InputTokens ?? usage?.InputTokens, reported.OutputTokens ?? usage?.OutputTokens);
                    if (first && !string.IsNullOrEmpty(chunk.Delta))
                    {
                        first = false;
                        Render();
                        Checkpoint();
                    }
                    else if (!string.IsNullOrEmpty(chunk.Delta) &&
                             lastRenderTimestamp != 0 &&
                             Stopwatch.GetElapsedTime(lastRenderTimestamp).TotalMilliseconds >= MarkdownMessagePresenter.StreamingCoalesceIntervalMs)
                    {
                        Render();
                    }
                }
            }
            else
            {
                await foreach (var chunk in provider.StreamAsync(connection, outboundPrompt, stream.Cancel.Token)
                                   .WithCancellation(stream.Cancel.Token))
                {
                    text.Append(chunk.Delta);
                    if (chunk.Usage is { } reported)
                        usage = new TokenUsage(reported.InputTokens ?? usage?.InputTokens, reported.OutputTokens ?? usage?.OutputTokens);
                    if (first)
                    {
                        first = false;
                        Render();
                        Checkpoint();
                    }
                    else if (!string.IsNullOrEmpty(chunk.Delta) &&
                             lastRenderTimestamp != 0 &&
                             Stopwatch.GetElapsedTime(lastRenderTimestamp).TotalMilliseconds >= MarkdownMessagePresenter.StreamingCoalesceIntervalMs)
                    {
                        Render();
                    }
                }
            }

            if (status == "complete")
                stream.Cancel.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (stream.Cancel.IsCancellationRequested)
        {
            status = "interrupted";
        }
        catch (OpenAiChatException error)
        {
            status = error.Category is OpenAiChatError.Transport or OpenAiChatError.Incomplete ? "interrupted" : "failed";
            recordedStatus = error.Category.ToString();
            userMessage = error.Message;
        }
        catch (ProviderServiceException error)
        {
            status = error.Kind is ProviderErrorKind.Unavailable or ProviderErrorKind.Incomplete ? "interrupted" : "failed";
            recordedStatus = error.Kind.ToString();
            userMessage = error.Message;

            if (error.Kind == ProviderErrorKind.QuotaExhausted &&
                connection.AccessKind == ConnectionAccessKind.SubscriptionSession)
            {
                try
                {
                    var exhausted = await InStorageAsync(() =>
                        _store!.UpdateConnectionLifecycle(connection.Id, SessionLifecycleState.QuotaExhausted));
                    RememberConnection(exhausted);
                }
                catch (Exception)
                {
                }
            }
        }
        catch (HttpRequestException)
        {
            status = "interrupted";
            recordedStatus = "connection_interrupted";
            userMessage = "The connection was interrupted. Any received text is kept in the conversation.";
        }
        catch (IOException) when (ReferenceEquals(provider, _demo))
        {
            status = "interrupted";
            recordedStatus = "connection_interrupted";
            userMessage = "The local demo simulated a disconnect. Any received text is kept in the conversation.";
        }
        catch (Exception)
        {
            status = "failed";
            recordedStatus = "reply_failed";
            userMessage = "The reply could not continue. You can select Regenerate reply to try again.";
        }
        finally
        {
            renderTimer.Stop();
            checkpointTimer.Stop();
            if (!await checkpoint)
            {
                status = "interrupted";
                recordedStatus = "write_failed";
                userMessage = "Kittex stopped this reply because it couldn’t save a checkpoint.";
            }

            var output = Snapshot();
            bool hadFallbackArtifactXml = false;
            IReadOnlyList<ExtractedFallbackArtifactBlock> fallbackBlocks = [];
            if (status == "complete" &&
                MessageCard.TryExtractFallbackArtifactMarkdownBlocks(
                    output,
                    out string strippedXmlOutput,
                    out var parsedBlocks,
                    collapseBodyWhenCardPresent: true))
            {
                hadFallbackArtifactXml = true;
                fallbackBlocks = parsedBlocks;
                if (strippedXmlOutput.Length > 0 || parsedBlocks.Count > 0)
                    output = strippedXmlOutput;
            }

            try
            {
                await InStorageAsync(() => _store!.UpdateReply(stream.Id, output, status, usage));
            }
            catch (Exception)
            {
                status = "interrupted";
                recordedStatus = "write_failed";
                userMessage = "Kittex couldn’t finish saving this reply. Copy any text you need before leaving this conversation.";
            }

            bool followAtCompletion = IsFollowingTranscript();
            UpdateStreamingTurnModelAndCard(output, status, usage, followScroll: followAtCompletion);
            var activeCard = TryGetRealizedStreamingCard();

            if (_workspaceStore is not null && !_closing)
            {
                try
                {
                    var turnCards = await InStorageAsync(() =>
                        _workspaceStore.ListConversationArtifactCards(threadId: threadId, turnId: stream.Id));
                    if (turnCards.Count == 0 && hadFallbackArtifactXml && fallbackBlocks.Count > 0)
                    {
                        await MaterializeFallbackArtifactBlocksAsync(threadId, stream.Id, fallbackBlocks, connection);
                        turnCards = await InStorageAsync(() =>
                            _workspaceStore.ListConversationArtifactCards(threadId: threadId, turnId: stream.Id));
                    }

                    if (turnCards.Count > 0)
                    {
                        if (streamingTurnIndex >= 0 && streamingTurnIndex < _chatStreamItems.Count)
                        {
                            var updatedWithCards = _chatStreamItems[streamingTurnIndex] with { ArtifactCards = turnCards };
                            _chatStreamItems[streamingTurnIndex] = updatedWithCards;
                            MessageCards?.UpdateVirtualizedEntryData(
                                streamingTurnIndex,
                                CreateChatVirtualEntry(updatedWithCards),
                                updateEstimatedHeightIfOffscreen: true);
                        }
                        activeCard = TryGetRealizedStreamingCard();
                        activeCard?.SetArtifactCards(turnCards);
                        await RefreshDocumentPreviewArtifactPickerAsync();
                    }
                }
                catch (Exception)
                {
                }
            }
            if (activeCard is null || status == "complete" || regenerate)
            {
                try
                {
                    var turns = await InStorageAsync(() => _store!.GetTurns(threadId));
                    if (activeCard is null || regenerate)
                        RenderTurns(turns, scrollToEnd: followAtCompletion);
                    else
                        _completedHistory = turns.Where(turn => turn.Status == "complete").ToArray();
                }
                catch (Exception)
                {
                    userMessage = "Kittex couldn’t refresh the saved conversation.";
                    recordedStatus = "read_failed";
                }
            }

            if (userMessage is not null)
                ShowNotice(userMessage, "reply", recordedStatus);
            else
                RecordDiagnostic("reply", status);

            if (_activeSurfaceMode == WorkSurfaceMode.Work && !_closing)
            {
                try
                {
                    await RefreshWorkSurfaceAsync(preferTaskId: _selectedWorkTask?.Id);
                }
                catch (Exception)
                {
                }
            }

            _stream = null;
            stream.Cancel.Dispose();
            RefreshControls();
        }
    }

    private void Stop(object? sender, RoutedEventArgs e)
    {
        _stream?.Cancel.Cancel();
        if (_liveStreamingTaskId is { Length: > 0 } liveTaskId && _connectorRuntime is not null)
        {
            _ = _connectorRuntime.CancelTaskOperationsAsync(liveTaskId);
        }
        if (_m8AutomationRuntime?.HasActiveAutomation == true)
        {
            _ = _m8AutomationRuntime.EmergencyStopAllAsync("stop_button");
        }
    }

    private async Task StopStreamAsync()
    {
        if (_stream is { } stream)
        {
            stream.Cancel.Cancel();
            await stream.Work;
        }
    }

    private void NetworkChanged(object? sender, NetworkAvailabilityEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing)
                RefreshControls();
        });

    private void RefreshControls()
    {
        if (Composer is null || ComposerModelButton is null)
            return;

        var available = _ready && !_closing && !_busy;
        var threadAvailable = available && _thread is not null;
        var connection = SelectedConnection;
        var isLocalDemo = connection.Provider == "local";
        var streaming = _stream is not null;
        var isClientOrHandoff = !isLocalDemo &&
            (connection.Provider is "codex" or "claude-code" || connection.AccessKind != ConnectionAccessKind.NativeChat);
        var isExternalHandoffOnly = !isLocalDemo &&
            (connection.Provider == "claude-code" || connection.AccessKind == ConnectionAccessKind.ExternalHandoff);
        var configured = IsConnectionReadyToSend(connection);
        var workspaceSuffix = connection.WorkspaceId is { } id ? $" · project/workspace {id}" : "";
        var tierSuffix = connection.AccountTier is { Length: > 0 } tier
            ? (tier.Contains("entitlement", StringComparison.OrdinalIgnoreCase) || tier.Contains("tier", StringComparison.OrdinalIgnoreCase)
                ? $" · {tier}"
                : $" · {tier} tier")
            : "";
        var codexLimitsSuffix = connection.Provider == "codex" &&
                                _codexLimitsByConnection.TryGetValue(connection.Id, out var codexLimits) &&
                                codexLimits.Length > 0
            ? $" · {codexLimits}"
            : "";
        var evalHistory = GetWindowedCompletedHistory(connection);
        var evaluation = EvaluateUiContext(connection, evalHistory, Composer.Text ?? "", _draftAttachments);
        var regenerateEvaluation = _hasUserTurn
            ? EvaluateUiContext(connection, evalHistory, "", [])
            : evaluation;

        string routeStatusText;
        if (isLocalDemo)
        {
            routeStatusText = "Scripted · runs on this device";
        }
        else
        {
            string destinationLabel = DestinationSwitchInspector.FormatDataDestinationLabel(connection);
            if (connection.LifecycleState == SessionLifecycleState.QuotaExhausted)
            {
                routeStatusText = $"{destinationLabel} · subscription quota exhausted (paid API fallback waits for explicit switch)";
            }
            else if (connection.LifecycleState != SessionLifecycleState.Active)
            {
                routeStatusText = $"{destinationLabel} · session {ChatStore.FormatLifecycleState(connection.LifecycleState)}";
            }
            else if (isExternalHandoffOnly)
            {
                routeStatusText = $"{destinationLabel} · opens via client or handoff";
            }
            else if (!configured)
            {
                routeStatusText = connection.Provider == "codex"
                    ? $"{destinationLabel} · inspect account & choose model in Connections or Client status"
                    : $"{destinationLabel} · set up credentials and model in Connections";
            }
            else
            {
                string offlineTag = !NetworkInterface.GetIsNetworkAvailable() && connection.BillingKind != BillingProfileKind.LocalEndpoint
                    ? " · offline"
                    : "";
                routeStatusText = $"{connection.Model}{workspaceSuffix}{tierSuffix}{codexLimitsSuffix} · {destinationLabel}{offlineTag}";
            }
        }

        ComposerModelButton.Content = FormatComposerModelPillLabel(connection);
        ToolTip.SetTip(ComposerModelButton, $"{AccountLabel(connection)}\n{routeStatusText}");
        if (ComposerRouteStatusLabel is not null)
        {
            ComposerRouteStatusLabel.Text = routeStatusText;
            ToolTip.SetTip(ComposerRouteStatusLabel, routeStatusText);
        }

        if (ClientStatusButton is not null)
        {
            ClientStatusButton.IsVisible = isClientOrHandoff;
            ClientStatusButton.IsEnabled = available && !streaming;
        }

        if (ContextPreviewPanel is not null && ContextPreview is not null)
        {
            var previewText = !streaming && (_thread is not null) ? evaluation.BuildPreviewMessage() : "";
            if (previewText.Length == 0)
                _dismissedContextPreviewSignature = null;
            ContextPreview.Text = previewText;
            ContextPreviewPanel.IsVisible = previewText.Length > 0 &&
                                            !string.Equals(previewText, _dismissedContextPreviewSignature, StringComparison.Ordinal);
        }

        if (_draftAttachments.Count > 0)
            RenderDraftAttachments();

        var hasMessageInput = !string.IsNullOrWhiteSpace(Composer.Text) || _draftAttachments.Count > 0 || _selectedTurnAssetIds.Count > 0 || _selectedTurnCitationIds.Count > 0;
        bool hasProjectOrLibrary = _activeProject is not null || _libraryShareCountByItemId.Count > 0;
        bool hasProjectRoot = _activeProject?.RootPath is { Length: > 0 };

        Composer.IsEnabled = threadAvailable;
        if (ComposerPlusButton is not null)
            ComposerPlusButton.IsEnabled = threadAvailable && !streaming;
        if (PlusUploadFilesButton is not null)
            PlusUploadFilesButton.IsEnabled = threadAvailable && !streaming && _draftAttachments.Count < ChatAttachmentValidator.MaxAttachmentsPerTurn;
        if (PlusProjectLibraryButton is not null)
            PlusProjectLibraryButton.IsEnabled = threadAvailable && !streaming && hasProjectOrLibrary;
        if (PlusConnectorResourcesButton is not null)
            PlusConnectorResourcesButton.IsEnabled = threadAvailable && !streaming && _activeProject is not null;
        if (PlusMentionFileButton is not null)
            PlusMentionFileButton.IsEnabled = threadAvailable && !streaming && hasProjectRoot;
        if (PlusPersonalMemoryToggle is not null)
            PlusPersonalMemoryToggle.IsEnabled = threadAvailable && !streaming;
        if (PlusOutboundPreviewButton is not null)
            PlusOutboundPreviewButton.IsEnabled = threadAvailable && !streaming;
        if (PlusManageConnectorsButton is not null)
            PlusManageConnectorsButton.IsEnabled = available && !streaming;

        ComposerModelButton.IsEnabled = available && !streaming;
        if (ComposerRefreshModelsButton is not null)
        {
            ComposerRefreshModelsButton.IsEnabled = available && !streaming &&
                                                    connection.Provider is not ("local" or "claude-code") &&
                                                    connection.AccessKind != ConnectionAccessKind.ExternalHandoff;
        }
        if (ComposerCustomModelInput is not null)
            ComposerCustomModelInput.IsEnabled = available && !streaming && !isLocalDemo;
        if (ComposerApplyCustomModelButton is not null)
            ComposerApplyCustomModelButton.IsEnabled = available && !streaming && !isLocalDemo;
        if (ComposerManageConnectionsButton is not null)
            ComposerManageConnectionsButton.IsEnabled = available && !streaming;
        if (ComposerThinkingButton is not null)
            ComposerThinkingButton.IsEnabled = available && !streaming;

        if (ProjectPicker is not null)
            ProjectPicker.IsEnabled = available && !streaming;
        if (NewProjectButton is not null)
            NewProjectButton.IsEnabled = available && !streaming;
        if (EditProjectButton is not null)
            EditProjectButton.IsEnabled = available && !streaming && _activeProject is not null;
        if (PrivateThreadToggle is not null)
            PrivateThreadToggle.IsEnabled = threadAvailable && !streaming;
        if (WorkspaceToggleButton is not null)
            WorkspaceToggleButton.IsEnabled = available;
        if (WorkspaceHeaderButton is not null)
            WorkspaceHeaderButton.IsEnabled = available;
        if (MemoryButton is not null)
            MemoryButton.IsEnabled = available && !streaming;
        ThreadList.IsEnabled = available;
        NewThreadButton.IsEnabled = available;
        SyncWorkComposerPickersOnUi(available, streaming);
        ConnectionButton.IsEnabled = available && !streaming;
        if (ConnectorsButton is not null)
            ConnectorsButton.IsEnabled = available && !streaming;
        if (RemoteControlRailButton is not null)
            RemoteControlRailButton.IsEnabled = _ready && !_closing;
        SearchInput.IsEnabled = available;
        if (ThreadOverflowButton is not null)
            ThreadOverflowButton.IsEnabled = available;
        if (RenameButton is not null)
        {
            RenameButton.IsVisible = _thread is not null;
            RenameButton.IsEnabled = threadAvailable;
        }
        if (DeleteButton is not null)
        {
            DeleteButton.IsVisible = _thread is not null;
            DeleteButton.IsEnabled = threadAvailable;
        }
        if (ExportDiagnosticsMenuButton is not null)
            ExportDiagnosticsMenuButton.IsEnabled = available;

        bool canRegen = threadAvailable && !streaming && configured && _hasUserTurn && !regenerateEvaluation.HasBlockingIssues;
        _currentCanRegenerateLatest = canRegen;
        UpdateLatestChatCardCanRegenerate(canRegen);
        UpdateLatestWorkCardCanRegenerate(canRegen);

        SendButton.IsVisible = !streaming;
        SendButton.IsEnabled = threadAvailable && !streaming && configured && hasMessageInput && !evaluation.HasBlockingIssues;
        StopButton.IsVisible = streaming;
        StopButton.IsEnabled = streaming && !_closing;
        RefreshWorkControls(available, threadAvailable, streaming);
        RefreshDocumentPreviewControls(available, threadAvailable, streaming);
        RefreshM8ControlsOnUi(available, threadAvailable, streaming);
    }

    private void UpdateLatestChatCardCanRegenerate(bool canRegenerate)
    {
        _currentCanRegenerateLatest = canRegenerate;
        int latestAstIdx = -1;
        for (int i = _chatStreamItems.Count - 1; i >= 0; i--)
        {
            if (_chatStreamItems[i].Turn.Role == "assistant")
            {
                latestAstIdx = i;
                _latestChatAssistantTurnIndex = i;
                _latestChatAssistantTurnId = _chatStreamItems[i].Turn.Id;
                if (_chatStreamItems[i].CanRegenerate != canRegenerate || _chatStreamItems[i].ShowRegenerate != canRegenerate)
                {
                    var updated = _chatStreamItems[i] with { CanRegenerate = canRegenerate, ShowRegenerate = canRegenerate };
                    _chatStreamItems[i] = updated;
                    MessageCards?.UpdateVirtualizedEntryData(i, CreateChatVirtualEntry(updated));
                }
                break;
            }
        }

        if (latestAstIdx < 0)
        {
            _latestChatAssistantTurnIndex = -1;
            _latestChatAssistantTurnId = null;
            _latestAssistantMessageCard = null;
            return;
        }

        if (MessageCards?.TryGetRealizedControl(latestAstIdx) is MessageCard realized &&
            string.Equals(realized.TurnId, _latestChatAssistantTurnId, StringComparison.Ordinal))
        {
            _latestAssistantMessageCard = realized;
            realized.SetCanRegenerate(canRegenerate);
        }
        else
        {
            _latestAssistantMessageCard = null;
        }
    }

    internal static string? CheckUiAttachmentCompatibility(
        ChatConnection connection,
        ModelCapabilities capabilities,
        ChatAttachment attachment)
    {
        if (capabilities.SupportsChat)
        {
            if (attachment.Kind == ChatAttachmentKind.Pdf &&
                !capabilities.SupportsPdf &&
                attachment.ByteLength <= ChatAttachmentValidator.MaxPdfBytes)
            {
                return null;
            }

            if (attachment.Kind == ChatAttachmentKind.Text &&
                !capabilities.SupportsTextAttachments &&
                !ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType) &&
                attachment.ByteLength <= ChatAttachmentValidator.MaxTextBytes)
            {
                return null;
            }
        }

        return ChatContextInspector.CheckAttachmentCompatibility(connection, capabilities, attachment);
    }

    private const int MaxUnwindowedHistoryTurns = 32;
    private const int MaxWindowedOutboundTurns = 256;

    internal IReadOnlyList<ChatTurn> GetWindowedCompletedHistory(ChatConnection connection)
    {
        var source = _completedHistory;
        if (source.Count <= MaxUnwindowedHistoryTurns)
            return source;

        string connKey = $"{connection.Provider}|{connection.Model}";
        if (ReferenceEquals(_cachedWindowedHistorySource, source) &&
            _cachedWindowedHistoryCount == source.Count &&
            string.Equals(_cachedWindowedHistoryConnKey, connKey, StringComparison.Ordinal))
        {
            return _cachedWindowedHistorySlice;
        }

        var slice = WindowRecentHistoryForContext(connection, source, keepAtLeastLastTurn: false);
        _cachedWindowedHistorySource = source;
        _cachedWindowedHistoryCount = source.Count;
        _cachedWindowedHistoryConnKey = connKey;
        _cachedWindowedHistorySlice = slice;
        return slice;
    }

    internal static IReadOnlyList<ChatTurn> WindowRecentHistoryForContext(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        bool keepAtLeastLastTurn = false)
    {
        if (history.Count <= MaxUnwindowedHistoryTurns)
            return history;

        var capabilities = ChatContextInspector.GetCapabilities(connection);
        long maxContextTokens = capabilities.MaxContextTokens ?? 128_000L;
        long historyBudgetTokens = Math.Max(8_192L, (maxContextTokens * 3L) / 4L);

        int minStart = Math.Max(0, history.Count - MaxWindowedOutboundTurns);
        long accumulatedTokens = 0;
        int startIndex = history.Count;

        for (int i = history.Count - 1; i >= minStart; i--)
        {
            var turn = history[i];
            long turnTokens = 4L + (string.IsNullOrEmpty(turn.Text) ? 0L : (Encoding.UTF8.GetByteCount(turn.Text) + 3L) / 4L);
            foreach (var att in turn.Attachments)
            {
                turnTokens += Math.Max(100L, (att.ByteLength + 3L) / 4L);
            }

            if (accumulatedTokens + turnTokens > historyBudgetTokens)
            {
                if (keepAtLeastLastTurn && startIndex == history.Count)
                {
                    startIndex = i;
                }
                break;
            }

            accumulatedTokens += turnTokens;
            startIndex = i;
        }

        if (startIndex <= 0)
            return history;
        if (startIndex >= history.Count)
            return keepAtLeastLastTurn ? [history[^1]] : [];

        int length = history.Count - startIndex;
        var slice = new ChatTurn[length];
        for (int j = 0; j < length; j++)
            slice[j] = history[startIndex + j];
        return slice;
    }

    internal static ChatContextEvaluation EvaluateUiContext(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> completedHistory,
        string draftText,
        IReadOnlyList<ChatAttachment> draftAttachments)
    {
        if (connection.Provider != "local" && string.IsNullOrWhiteSpace(connection.Model))
            return ChatContextInspector.Evaluate(connection, completedHistory, draftText, draftAttachments);

        var capabilities = ChatContextInspector.GetCapabilities(connection);
        if (!capabilities.SupportsChat || (capabilities.SupportsPdf && capabilities.SupportsTextAttachments))
            return ChatContextInspector.Evaluate(connection, completedHistory, draftText, draftAttachments);

        var adaptedDraft = draftAttachments.Select(att => AdaptWorkerIngestedAttachmentForUiEval(capabilities, att)).ToArray();
        return ChatContextInspector.Evaluate(connection, completedHistory, draftText, adaptedDraft);
    }

    private static ChatAttachment AdaptWorkerIngestedAttachmentForUiEval(
        ModelCapabilities capabilities,
        ChatAttachment attachment)
    {
        bool convertPdf = attachment.Kind == ChatAttachmentKind.Pdf &&
                          !capabilities.SupportsPdf &&
                          attachment.ByteLength <= ChatAttachmentValidator.MaxPdfBytes;
        bool convertText = attachment.Kind == ChatAttachmentKind.Text &&
                           !capabilities.SupportsTextAttachments &&
                           !ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType) &&
                           attachment.ByteLength <= ChatAttachmentValidator.MaxTextBytes;
        if (!convertPdf && !convertText)
            return attachment;

        int estBytes = (int)Math.Clamp(attachment.ByteLength, 1L, 16_384L);
        return ChatAttachment.CreateInline(
            attachment.Id,
            attachment.FileName,
            ArtifactFormatters.DocxMediaType,
            ChatAttachmentKind.Text,
            new byte[estBytes]);
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            bool cancelled = false;
            if (_stream is { } stream)
            {
                stream.Cancel.Cancel();
                cancelled = true;
            }

            if (CancelActiveWorkExecutionFromEscape())
            {
                cancelled = true;
            }

            if (HandleM8ShortcutKeyDown(e))
            {
                cancelled = true;
            }

            if (cancelled)
                e.Handled = true;
        }
        else if (HandleM8ShortcutKeyDown(e))
        {
            return;
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control && Composer.IsFocused && SendButton.IsEnabled)
        {
            StartAction(() => StartReplyAsync(regenerate: false));
            e.Handled = true;
        }
        else if (e.Key == Key.N && e.KeyModifiers == KeyModifiers.Control && _ready && !_busy && !_closing)
        {
            StartAction(CreateNewThreadInternalAsync);
            e.Handled = true;
        }
        else if ((e.Key == Key.F || e.Key == Key.K) && e.KeyModifiers == KeyModifiers.Control && _ready && !_closing)
        {
            if (SearchInput is { IsEnabled: true, IsVisible: true })
            {
                SearchInput.Focus();
                SearchInput.SelectAll();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.W && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && _ready && !_busy && !_closing)
        {
            StartAction(ToggleSurfaceModeAsync);
            e.Handled = true;
        }
        else if (e.Key == Key.E && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && _ready && !_busy && !_closing)
        {
            StartAction(ToggleWorkspaceInspectorAsync);
            e.Handled = true;
        }
        else if (e.Key == Key.R && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && _ready && !_busy && !_closing && _stream is null && _hasUserTurn)
        {
            StartAction(() => StartReplyAsync(regenerate: true));
            e.Handled = true;
        }
    }

    private void PlusUploadFilesClicked(object? sender, RoutedEventArgs e)
    {
        ComposerPlusFlyout?.Hide();
        AttachFiles(sender, e);
    }

    private void PlusProjectLibraryClicked(object? sender, RoutedEventArgs e)
    {
        ComposerPlusFlyout?.Hide();
        SelectProjectAssetsClicked(sender, e);
    }

    private void PlusMentionFileClicked(object? sender, RoutedEventArgs e)
    {
        ComposerPlusFlyout?.Hide();
        InsertMentionQuickClicked(sender, e);
    }

    private void PlusOutboundPreviewClicked(object? sender, RoutedEventArgs e)
    {
        ComposerPlusFlyout?.Hide();
        PreviewOutboundContextClicked(sender, e);
    }

    private void ContextPreviewDismissClicked(object? sender, RoutedEventArgs e)
    {
        _dismissedContextPreviewSignature = ContextPreview?.Text;
        if (ContextPreviewPanel is not null)
            ContextPreviewPanel.IsVisible = false;
    }

    private void NoticeDismissClicked(object? sender, RoutedEventArgs e) => ClearNotice();

    internal async Task<bool> HandleMessageLinkClickAsync(string rawUri, string? turnId = null)
    {
        if (!ChatArtifactCoordinator.IsSandboxOrLocalArtifactUri(rawUri, out string? fileNameHint))
            return false;

        if (_workspaceStore is null || EnsureDocumentWorkerClient() is null)
            return false;

        string? threadId = _thread?.Id;
        string? projectId = _activeProject?.Id;
        string? taskId = _selectedWorkTask?.Id;

        var candidates = await InStorageAsync(() =>
        {
            var list = new List<ConversationArtifactCard>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(threadId) && !string.IsNullOrWhiteSpace(turnId))
            {
                foreach (var c in _workspaceStore.ListConversationArtifactCards(threadId: threadId, turnId: turnId))
                {
                    if (seen.Add(c.Id))
                        list.Add(c);
                }
            }

            if (!string.IsNullOrWhiteSpace(threadId))
            {
                foreach (var c in _workspaceStore.ListConversationArtifactCards(threadId: threadId))
                {
                    if (seen.Add(c.Id))
                        list.Add(c);
                }
            }

            if (!string.IsNullOrWhiteSpace(taskId))
            {
                foreach (var c in _workspaceStore.ListConversationArtifactCards(projectId: projectId, taskId: taskId))
                {
                    if (seen.Add(c.Id))
                        list.Add(c);
                }
            }

            if (!string.IsNullOrWhiteSpace(projectId))
            {
                foreach (var c in _workspaceStore.ListConversationArtifactCards(projectId: projectId))
                {
                    if (seen.Add(c.Id))
                        list.Add(c);
                }
            }

            return (IReadOnlyList<ConversationArtifactCard>)list;
        });

        if (ChatArtifactCoordinator.MatchArtifactCardForSandboxUri(rawUri, candidates) is { } matchedCard)
        {
            await OpenArtifactCardInDocumentPreviewAsync(matchedCard);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(fileNameHint))
        {
            var fallbackArt = await InStorageAsync(() =>
            {
                var arts = _workspaceStore.ListArtifacts(projectId: projectId, threadId: threadId);
                return arts.LastOrDefault(a =>
                           string.Equals(a.FileName, fileNameHint, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(Path.GetFileNameWithoutExtension(a.FileName), Path.GetFileNameWithoutExtension(fileNameHint), StringComparison.OrdinalIgnoreCase))
                       ?? arts.LastOrDefault();
            });

            if (fallbackArt is not null)
            {
                await OpenArtifactInDocumentPreviewAsync(fallbackArt.Id);
                return true;
            }

            if (_activeProject?.RootPath is { Length: > 0 } root)
            {
                try
                {
                    string candidatePath = ScopedFileExplorer.ResolveScopedPath(root, fileNameHint, allowRootItself: false);
                    if (File.Exists(candidatePath))
                    {
                        await OpenWorkspaceFileInDocumentPreviewAsync(root, fileNameHint);
                        return true;
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        return false;
    }

    internal async Task<IReadOnlyList<ConversationArtifactCard>> MaterializeFallbackArtifactBlocksAsync(
        string threadId,
        string turnId,
        IReadOnlyList<ExtractedFallbackArtifactBlock> blocks,
        ChatConnection connection)
    {
        if (_workspaceStore is null || blocks.Count == 0)
            return [];

        var worker = EnsureDocumentWorkerClient();
        if (worker is null)
            return [];

        var createdCards = new List<ConversationArtifactCard>();
        string authorLabel = string.IsNullOrWhiteSpace(connection.Model) ? "Kittex Model" : connection.Model;
        string? projectId = _currentThreadIsPrivate ? null : _activeProject?.Id;

        foreach (var block in blocks)
        {
            if (string.IsNullOrWhiteSpace(block.Body))
                continue;

            var format = ArtifactFormat.Markdown;
            if (!string.IsNullOrWhiteSpace(block.Format))
            {
                try
                {
                    format = ArtifactFormatters.ParseArtifactFormat(block.Format);
                }
                catch (Exception)
                {
                    format = ArtifactFormat.Markdown;
                }
            }

            string title = !string.IsNullOrWhiteSpace(block.Title)
                ? block.Title!
                : InferFallbackMarkdownTitle(block.Body);

            var built = await worker.CreateArtifactAsync(
                format,
                title,
                fileName: null,
                content: block.Body,
                spec: null);

            var card = await InStorageAsync(() =>
            {
                var (art, rev) = _workspaceStore.CreateArtifact(
                    format: format,
                    title: title,
                    fileName: ArtifactFormatters.EnsureFileNameForFormat(null, title, format),
                    bytes: built.ArtifactBytes,
                    authorKind: ArtifactAuthorKind.Model,
                    authorLabel: authorLabel,
                    operationKind: "create",
                    changeSummary: built.Summary,
                    projectId: projectId,
                    threadId: threadId,
                    taskId: _selectedWorkTask?.Id,
                    turnId: turnId,
                    pagePreviewPngs: built.PagePreviewPngs);

                return _workspaceStore.AddConversationArtifactCard(
                    threadId: threadId,
                    artifact: art,
                    revision: rev,
                    actionLabel: $"Created {ArtifactFormatters.FormatBadgeLabel(format)} · v1",
                    summary: built.Summary,
                    turnId: turnId,
                    projectId: projectId,
                    taskId: _selectedWorkTask?.Id);
            });

            createdCards.Add(card);
        }

        return createdCards;
    }

    private static string InferFallbackMarkdownTitle(string markdownBody)
    {
        foreach (string rawLine in markdownBody.Split('\n'))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.StartsWith('#'))
            {
                string heading = trimmed.TrimStart('#').Trim();
                if (heading.Length is >= 2 and <= 96)
                    return heading;
            }
        }

        return "Generated Document";
    }

    private void FocusComposer() =>
        Dispatcher.UIThread.Post(() =>
        {
            if (Composer.IsEnabled)
                Composer.Focus();
        });

    private static double EstimateChatTurnHeight(ChatTurn turn, int cardCount, int citationCount)
    {
        int len = turn.Text?.Length ?? 0;
        int lineEst = Math.Max(1, (len / 72) + CountNewlinesBounded(turn.Text, maxCount: 28));
        double baseH = turn.Role == "user" ? 64.0 : 88.0;
        double textH = Math.Min(680.0, lineEst * 20.0);
        double extraH = (turn.Attachments.Count > 0 ? 34.0 : 0.0) +
                        (cardCount * 62.0) +
                        (citationCount > 0 ? 30.0 : 0.0);
        return baseH + textH + extraH;
    }

    private static int CountNewlinesBounded(string? text, int maxCount)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        int count = 0;
        for (int i = 0; i < text.Length && count < maxCount; i++)
        {
            if (text[i] == '\n')
                count++;
        }
        return count;
    }

    private VirtualStreamEntry CreateChatVirtualEntry(ChatTurnRenderModel model)
    {
        double estH = EstimateChatTurnHeight(
            model.Turn,
            model.ArtifactCards?.Count ?? 0,
            model.Citations?.Count ?? 0);

        return new VirtualStreamEntry(
            Key: model.Turn.Id,
            PoolKey: ChatCardPoolKey,
            EstimatedHeight: estH,
            CreateControl: () =>
            {
                bool showNow = string.Equals(model.Turn.Id, _latestChatAssistantTurnId, StringComparison.Ordinal) && _currentCanRegenerateLatest;
                var card = new MessageCard(
                    model.Turn,
                    CopyReplyAsync,
                    model.ArtifactCards,
                    QueueOpenArtifactCardInPreviewAsync,
                    QueueOpenAttachmentInPreviewAsync,
                    onRegenerate: () => StartAction(() => StartReplyAsync(regenerate: true)),
                    showRegenerate: showNow || model.ShowRegenerate,
                    onSandboxLinkClick: (uri, tid) =>
                    {
                        StartAction(async () => { _ = await HandleMessageLinkClickAsync(uri, tid); });
                        return Task.CompletedTask;
                    },
                    citations: model.Citations,
                    openCitation: QueueOpenCitationInPreviewAsync);
                card.SetCanRegenerate(showNow || model.CanRegenerate);
                return card;
            },
            RecycleControl: ctrl =>
            {
                bool showNow = string.Equals(model.Turn.Id, _latestChatAssistantTurnId, StringComparison.Ordinal) && _currentCanRegenerateLatest;
                var card = (MessageCard)ctrl;
                card.BindTurn(
                    model.Turn,
                    model.ArtifactCards,
                    showNow,
                    model.Citations);
                card.SetCanRegenerate(showNow);
            },
            Data: model);
    }

    private MessageCard? RenderTurns(IReadOnlyList<ChatTurn> turns, bool scrollToEnd)
    {
        Dictionary<string, List<ConversationArtifactCard>>? cardsByTurn = null;
        List<ConversationArtifactCard>? unlinkedCards = null;
        if (turns.Count > 0 && _workspaceStore is not null && _thread is { } activeThread && !_closing)
        {
            try
            {
                var threadCards = _workspaceStore.ListConversationArtifactCards(threadId: activeThread.Id);
                if (threadCards.Count > 0)
                {
                    cardsByTurn = new Dictionary<string, List<ConversationArtifactCard>>(StringComparer.Ordinal);
                    unlinkedCards = [];
                    foreach (var c in threadCards)
                    {
                        if (!string.IsNullOrWhiteSpace(c.TurnId))
                        {
                            if (!cardsByTurn.TryGetValue(c.TurnId!, out var list))
                            {
                                list = [];
                                cardsByTurn[c.TurnId!] = list;
                            }
                            list.Add(c);
                        }
                        else
                        {
                            unlinkedCards.Add(c);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        string? lastAssistantTurnId = null;
        bool hasUserTurn = false;
        var completedTurns = new List<ChatTurn>(turns.Count);
        for (int i = 0; i < turns.Count; i++)
        {
            var t = turns[i];
            if (t.Role == "assistant")
                lastAssistantTurnId = t.Id;
            else if (t.Role == "user")
                hasUserTurn = true;
            if (t.Status == "complete")
                completedTurns.Add(t);
        }

        _completedHistory = completedTurns;
        _hasUserTurn = hasUserTurn;
        _chatHasTurns = turns.Count > 0;
        _latestChatAssistantTurnId = lastAssistantTurnId;

        bool canRegenLatest = false;
        if (lastAssistantTurnId is not null && _ready && !_closing && !_busy && _stream is null && _hasUserTurn)
        {
            var conn = SelectedConnection;
            canRegenLatest = IsConnectionReadyToSend(conn) && !EvaluateUiContext(conn, GetWindowedCompletedHistory(conn), "", []).HasBlockingIssues;
        }
        _currentCanRegenerateLatest = canRegenLatest;

        List<ExternalCitationRecord>? unlinkedCitations = null;
        var citationsByTurn = turns.Count > 0
            ? BuildThreadCitationsByTurn(_activeProject?.Id, _thread?.Id, out unlinkedCitations)
            : null;
        _chatStreamItems.Clear();
        var entries = new List<VirtualStreamEntry>(turns.Count);
        int lastAssistantIndex = -1;
        int streamingTurnIndex = -1;

        for (int i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            List<ConversationArtifactCard>? turnCards = null;
            if (cardsByTurn is not null && cardsByTurn.TryGetValue(turn.Id, out var matched))
                turnCards = [.. matched];
            if (unlinkedCards is { Count: > 0 } && turn.Id == lastAssistantTurnId)
            {
                turnCards ??= [];
                turnCards.AddRange(unlinkedCards);
            }

            List<ExternalCitationRecord>? turnCitations = null;
            if (citationsByTurn is not null && citationsByTurn.TryGetValue(turn.Id, out var matchedCites))
                turnCitations = [.. matchedCites];
            if (unlinkedCitations is { Count: > 0 } && turn.Id == lastAssistantTurnId)
            {
                turnCitations ??= [];
                turnCitations.AddRange(unlinkedCitations);
            }

            bool isLatestAssistant = turn.Id == lastAssistantTurnId;
            var model = new ChatTurnRenderModel(
                turn,
                turnCards,
                turnCitations,
                ShowRegenerate: isLatestAssistant && canRegenLatest,
                CanRegenerate: isLatestAssistant && canRegenLatest);

            _chatStreamItems.Add(model);
            entries.Add(CreateChatVirtualEntry(model));

            if (isLatestAssistant)
                lastAssistantIndex = i;
            if (turn.Id == _stream?.Id)
                streamingTurnIndex = i;
        }

        MessageCards.SetVirtualizedItems(entries, scrollToEnd: scrollToEnd && _activeSurfaceMode == WorkSurfaceMode.Chat);
        SyncSurfaceVisibility();
        if (scrollToEnd && _activeSurfaceMode == WorkSurfaceMode.Chat)
            ScrollTranscriptToEnd();

        _latestChatAssistantTurnIndex = lastAssistantIndex;
        _latestAssistantMessageCard = lastAssistantIndex >= 0 &&
                                      MessageCards.TryGetRealizedControl(lastAssistantIndex) is MessageCard realizedAst &&
                                      string.Equals(realizedAst.TurnId, lastAssistantTurnId, StringComparison.Ordinal)
            ? realizedAst
            : null;
        var currentStreamingCard = streamingTurnIndex >= 0 &&
                                   MessageCards.TryGetRealizedControl(streamingTurnIndex) is MessageCard realizedStream &&
                                   string.Equals(realizedStream.TurnId, _stream?.Id, StringComparison.Ordinal)
            ? realizedStream
            : null;

        return currentStreamingCard;
    }

    private bool IsFollowingTranscript() =>
        MessageCards is not null
            ? (MessageCards.Extent.Height - MessageCards.Viewport.Height - MessageCards.Offset.Y < 64.0)
            : (Transcript is null || Transcript.Extent.Height - Transcript.Viewport.Height - Transcript.Offset.Y < 64.0);

    private void ScrollTranscriptToEnd()
    {
        if (_closing || Transcript is null)
            return;

        ScrollChatStreamToBottom();
        long gen = _chatScrollRestoreGen;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closing || Transcript is null || _chatScrollRestoreGen != gen)
                return;
            ScrollChatStreamToBottom();
        }, DispatcherPriority.Loaded);
    }

    private async Task CopyReplyAsync(string reply)
    {
        try
        {
            if (Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(reply);
                if (_stream is null && !NoticePanel.IsVisible)
                    ShowNotice("Reply copied.");
            }
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t access the clipboard.", "clipboard", "write_failed");
        }
    }

    private void OpenPlan(object? sender, RoutedEventArgs e)
    {
        var plan = Path.Combine(AppContext.BaseDirectory, "docs", "development-plan.html");
        if (File.Exists(plan))
        {
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(plan) { UseShellExecute = true });
                return;
            }
            catch (Win32Exception)
            {
                ShowNotice("Kittex couldn’t open the bundled development plan.", "plan", "open_failed");
                return;
            }
        }

        ShowNotice("The bundled development plan is missing.", "plan", "not_found");
    }

    internal void ShowNotice(string message, NoticeSeverity severity) =>
        ShowNoticeCore(message, severity, action: null, status: "");

    private void ShowNotice(string message, string? action = null, string status = "")
    {
        var severity = InferNoticeSeverity(message, action, status);
        ShowNoticeCore(message, severity, action, status);
    }

    private static NoticeSeverity InferNoticeSeverity(string message, string? action, string status)
    {
        if (action is not null)
        {
            if (status is "ok" or "saved" or "added" or "removed" or "account_removed" or "refreshed")
                return NoticeSeverity.Info;

            if (status is "blocked_before_send" or "quota_exhausted" or "session_inactive" or "limit" or "project_required" or "not_configured")
                return NoticeSeverity.Warning;

            return NoticeSeverity.Error;
        }

        if (message.StartsWith("Exported ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Reply copied", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Diagnostics saved", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Connection removed", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Relinked ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Removed ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Pinned ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Saved ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Refreshed ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Copied ", StringComparison.OrdinalIgnoreCase))
        {
            return NoticeSeverity.Info;
        }

        if (message.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("couldn’t", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("missing", StringComparison.OrdinalIgnoreCase))
        {
            return NoticeSeverity.Error;
        }

        return NoticeSeverity.Warning;
    }

    private void ShowNoticeCore(string message, NoticeSeverity severity, string? action, string status)
    {
        _noticeTimer.Stop();
        if (action is not null)
            RecordDiagnostic(action, status);

        _activeNoticeSeverity = severity;
        var liveSetting = severity == NoticeSeverity.Error
            ? AutomationLiveSetting.Assertive
            : AutomationLiveSetting.Polite;

        if (Notice is not null)
        {
            Notice.Text = message;
            AutomationProperties.SetLiveSetting(Notice, liveSetting);
        }

        if (NoticePanel is not null)
        {
            NoticePanel.Background = Palette(severity == NoticeSeverity.Info ? "Sidebar" : "Blush");
            NoticePanel.BorderBrush = Palette(severity == NoticeSeverity.Error ? "AccentRose" : "Rule");
            AutomationProperties.SetLiveSetting(NoticePanel, liveSetting);
            NoticePanel.IsVisible = true;
        }

        if (severity == NoticeSeverity.Info && !_closing)
        {
            _noticeTimer.Interval = _noticeAutoDismissDelay;
            _noticeTimer.Start();
        }
    }

    private void ClearNotice()
    {
        _noticeTimer.Stop();
        if (Notice is not null)
            Notice.Text = null;
        if (NoticePanel is not null)
            NoticePanel.IsVisible = false;
    }

    private void RecordDiagnostic(string action, string status)
    {
        if (_diagnostics.Count == 30)
            _diagnostics.RemoveAt(0);
        _diagnostics.Add(new DiagnosticEvent(DateTimeOffset.UtcNow, action, status));
    }

    private void ExportDiagnostics(object? sender, RoutedEventArgs e)
    {
        ThreadOverflowFlyout?.Hide();
        StartAction(async () =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export diagnostics",
                SuggestedFileName = "kittex-diagnostics.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("JSON file") { Patterns = ["*.json"] }],
            });
            if (file is null)
                return;

            try
            {
                await using var output = await file.OpenWriteAsync();
                output.SetLength(0);
                await JsonSerializer.SerializeAsync(output, new
                {
                    Version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                              ?.Split('+')[0],
                    Events = _diagnostics.ToArray(),
                });
                ShowNotice("Diagnostics saved.");
            }
            catch (Exception)
            {
                ShowNotice("Kittex couldn’t save the diagnostic file.", "diagnostics", "write_failed");
            }
        });
    }

    private async void CloseRequested(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved)
            return;

        e.Cancel = true;
        if (_closing)
            return;

        _closing = true;
        RefreshControls();
        _searchTimer.Stop();
        _noticeTimer.Stop();
        _explorerFilterTimer.Stop();
        _explorerFilterCts?.Cancel();
        _explorerPageLoadCts?.Cancel();
        _ftsSearchCts?.Cancel();
        StopAutomationMirrorTimer();
        _stream?.Cancel.Cancel();
        _activeWorkOp?.TryCancel();
        try
        {
            await _phase2HydrationTask;
        }
        catch (Exception)
        {
        }
        await _action;
        await StopStreamAsync();

        if (!await FlushDraftAsync())
        {
            var dialog = new ChatDialog("Draft couldn’t be saved");
            dialog.AddText("Your draft is still in the message editor.");
            dialog.AddCancel("Keep editing");
            var discard = dialog.AddButton("Close without saving");
            discard.Click += (_, _) => dialog.Close(true);
            if (!await dialog.ShowDialog<bool>(this))
            {
                _closing = false;
                RefreshControls();
                return;
            }
        }

        ClearDocumentPreviewPane();
        await DisposeDocumentPreviewSubsystemAsync();
        await StopAndDisposeWorkSubsystemAsync();
        await DisposeConnectorSubsystemAsync();
        await DisposeRemoteControlSubsystemAsync();
        if (_consumedPrewarmTask is { } unusedPrewarm)
        {
            _consumedPrewarmTask = null;
            await DisposePrewarmTaskResultAsync(unusedPrewarm);
        }

        if (_networkChangeSubscribed)
        {
            _networkChangeSubscribed = false;
            NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
        }
        ClearPreviewPane();
        await InStorageAsync(() =>
        {
            _workspaceStore?.Dispose();
            _workspaceStore = null;
            _store?.Dispose();
            _store = null;
        });
        _http.Dispose();
        _closeApproved = true;
        Close();
    }

    private sealed class ReplyStream(string id)
    {
        public string Id { get; } = id;
        public CancellationTokenSource Cancel { get; } = new();
        public Task Work { get; set; } = Task.CompletedTask;
    }

    private sealed record DiagnosticEvent(DateTimeOffset Timestamp, string Action, string Status);

    internal static IBrush Palette(string resource) =>
        App.ResolveBrush(resource);
}
