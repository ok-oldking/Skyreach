using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Controls;

/// <summary>One selection across the native text controls in a conversation.</summary>
public sealed class ChatTranscript : StackPanel
{
    private readonly record struct Position(int Block, int Offset);
    private sealed record Part(SelectableTextBlock Block, string Text);

    private Part[] _parts = [];
    private Position _anchor, _end;
    private IPointer? _pointer;
    private ReplyView.LinkRun? _pressedLink;
    private ScrollViewer? _scroller;
    private Point _mouse;
    private readonly DispatcherTimer _scroll = new() { Interval = TimeSpan.FromMilliseconds(30) };

    public bool IsSelecting => _pointer != null || _anchor != _end;

    public ChatTranscript()
    {
        Focusable = true;
        Background = Brushes.Transparent;
        // Allow drags to start in the empty space at the end of a line.
        Styles.Add(new Style(s => s.OfType<SelectableTextBlock>())
        {
            Setters =
            {
                new Setter(TextBlock.BackgroundProperty, Brushes.Transparent),
                new Setter(FocusableProperty, false),
            },
        });
        _scroll.Tick += (_, _) => ScrollWhileDragging();
        AddHandler(PointerPressedEvent, BeginSelection, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);

        var copy = new MenuItem { Header = T("Copy"), InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) };
        var plain = new MenuItem { Header = T("Copy as plain text"), InputGesture = new KeyGesture(Key.C, KeyModifiers.Control | KeyModifiers.Shift) };
        var all = new MenuItem { Header = T("Select all"), InputGesture = new KeyGesture(Key.A, KeyModifiers.Control) };
        copy.Click += async (_, _) => await CopyAsync(false);
        plain.Click += async (_, _) => await CopyAsync(true);
        all.Click += (_, _) => SelectAll();
        ContextMenu = new ContextMenu { Items = { copy, plain, new Separator(), all } };
        ContextMenu.Opening += (_, _) => copy.IsEnabled = plain.IsEnabled = _anchor != _end;
    }

    private void ReadBlocks()
    {
        _parts = this.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Where(b => b.IsEffectivelyVisible)
            .Select(b => new Part(b, b.Text ?? b.Inlines?.Text ?? ""))
            .ToArray();
    }

    // Streaming replaces the controls in the last reply. Keep the original endpoints,
    // so text appended after a selection isn't silently included on the clipboard.
    internal void RefreshSelection()
    {
        if (!IsSelecting) return;
        // Wait for the templates of nested scroll viewers (code and tables).
        LayoutUpdated -= RestoreAfterLayout;
        LayoutUpdated += RestoreAfterLayout;
    }

    private void RestoreAfterLayout(object? sender, EventArgs e)
    {
        LayoutUpdated -= RestoreAfterLayout;
        if (_parts.Length == 0) return;
        ReadBlocks();
        if (_anchor.Block >= _parts.Length || _end.Block >= _parts.Length) ClearSelection();
        else Highlight();
    }

    public void ClearSelection()
    {
        if (_pointer != null) _pointer.Capture(null);
        foreach (var part in _parts) part.Block.SelectionStart = part.Block.SelectionEnd = 0;
        _parts = [];
        _anchor = _end = default;
    }

    private void SelectAll()
    {
        Focus();
        ReadBlocks();
        if (_parts.Length == 0) return;
        _anchor = default;
        _end = new Position(_parts.Length - 1, _parts[^1].Text.Length);
        Highlight();
    }

    private void Highlight(int from = 0, int through = int.MaxValue)
    {
        var (first, last) = _anchor.Block <= _end.Block ? (_anchor, _end) : (_end, _anchor);
        for (var i = from; i <= through && i < _parts.Length; i++)
        {
            var (block, text) = _parts[i];
            block.SelectionStart = i == first.Block ? Math.Min(first.Offset, text.Length) : 0;
            block.SelectionEnd = i == last.Block ? Math.Min(last.Offset, text.Length)
                : i >= first.Block && i < last.Block ? text.Length : 0;
        }
    }

    private void BeginSelection(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Mouse) return;
        var left = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
        if (e.Source is not SelectableTextBlock block)
        {
            if (left) ClearSelection();
            return;
        }

        // The theme installs a single-block flyout when text is highlighted.
        // Use the transcript menu even when right-clicking a selected run.
        block.ContextFlyout = null;
        if (!left) return;

        Focus();
        var extend = e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _parts.Length != 0;
        ReadBlocks();
        var index = Array.FindIndex(_parts, p => p.Block == block);
        if (index < 0) return;
        var point = e.GetPosition(block);
        var hit = block.TextLayout.HitTestPoint(point - new Point(block.Padding.Left, block.Padding.Top));
        _end = new Position(index, Math.Min(hit.TextPosition, _parts[index].Text.Length));
        if (!extend || _anchor.Block >= _parts.Length) _anchor = _end;
        if (e.ClickCount >= 3)
        {
            _anchor = new Position(index, 0);
            _end = new Position(index, _parts[index].Text.Length);
        }
        else if (e.ClickCount == 2)
        {
            var words = new WordBreakEnumerator(_parts[index].Text);
            while (words.MoveNext(out var word))
            {
                if (word.Offset + word.Length <= hit.CharacterHit.FirstCharacterIndex) continue;
                _anchor = new Position(index, word.Offset);
                _end = new Position(index, word.Offset + word.Length);
                break;
            }
        }

        Highlight();
        _pressedLink = !extend && e.ClickCount == 1 ? ReplyView.LinkAt(block, point) : null;
        _pointer = e.Pointer;
        _pointer.Capture(this);
        _scroller = this.FindAncestorOfType<ScrollViewer>();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer != _pointer) return;
        ExtendTo(e.GetPosition(this));
        if (_scroller != null)
        {
            _mouse = e.GetPosition(_scroller);
            if (ScrollDelta() != 0) _scroll.Start();
            else _scroll.Stop();
        }
        e.Handled = true;
    }

    private double ScrollDelta()
    {
        var height = _scroller!.Bounds.Height;
        return Math.Clamp(_mouse.Y - Math.Clamp(_mouse.Y, 12, Math.Max(12, height - 12)), -30, 30);
    }

    private void ScrollWhileDragging()
    {
        if (_scroller == null) return;
        var offset = _scroller.Offset;
        _scroller.Offset = offset.WithY(offset.Y + ScrollDelta());
        if (_scroller.TranslatePoint(_mouse, this) is { } point) ExtendTo(point);
    }

    private void ExtendTo(Point point)
    {
        // Try the current block first. Most drag events stay in the same
        // paragraph, even in conversations with hundreds of messages.
        // Between blocks use the nearest row, then the nearest cell.
        var best = (double.MaxValue, double.MaxValue);
        var next = _end;
        for (var step = 0; step < _parts.Length; step++)
        {
            var i = (_end.Block + step) % _parts.Length;
            var (block, text) = _parts[i];
            if (this.TranslatePoint(point, block) is not { } p) continue;
            var distance = (Math.Abs(p.Y - Math.Clamp(p.Y, 0, block.Bounds.Height)),
                            Math.Abs(p.X - Math.Clamp(p.X, 0, block.Bounds.Width)));
            if (distance.CompareTo(best) >= 0) continue;
            best = distance;
            var offset = p.Y < 0 ? 0 : p.Y >= block.Bounds.Height ? text.Length :
                block.TextLayout.HitTestPoint(p - new Point(block.Padding.Left, block.Padding.Top)).TextPosition;
            next = new Position(i, Math.Min(offset, text.Length));
            if (best == (0, 0)) break;
        }
        if (next == _end) return;
        _pressedLink = null;
        var old = _end.Block;
        _end = next;
        Highlight(Math.Min(old, next.Block), Math.Max(old, next.Block));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer != _pointer) return;
        var block = _parts[_anchor.Block].Block;
        var link = _pressedLink;
        e.Pointer.Capture(null);
        if (link != null && link == ReplyView.LinkAt(block, e.GetPosition(block)))
            block.FindAncestorOfType<ReplyView>()?.RaiseEvent(new LinkClickedEventArgs(ReplyView.LinkClickedEvent, link.Url));
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer != _pointer) return;
        _scroll.Stop();
        _pointer = null;
        _pressedLink = null;
        _scroller = null;
    }

    private async void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsSelecting) ClearSelection();
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.A) SelectAll();
        else if ((e.KeyModifiers == KeyModifiers.Control && e.Key is Key.C or Key.Insert) ||
                 (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.C))
        {
            e.Handled = true;
            await CopyAsync(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            return;
        }
        else return;
        e.Handled = true;
    }

    private async Task CopyAsync(bool plain)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var selection = ChatClipboard.Create(_parts.Select(p => p.Block), plain);
        if (selection != null) await clipboard.SetDataAsync(selection);
    }
}
