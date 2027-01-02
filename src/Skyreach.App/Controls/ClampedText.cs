using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Controls;

/// <summary>The first two lines of a text. When there is more, a button beside them says so and shows all of it, so nothing is cut without a word.</summary>
public sealed class ClampedText : Panel
{
    private const int Lines = 2;
    private const double Size12 = 12, Line = 17, Gap = 6;

    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<ClampedText, string?>(nameof(Text));
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextBlock.ForegroundProperty.AddOwner<ClampedText>();
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    private readonly SelectableTextBlock _text = new() { FontSize = Size12, LineHeight = Line, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _more = new() { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom };
    private bool _cut;

    /// <summary>All of the text is shown.</summary>
    public bool IsOpen { get; private set; }
    /// <summary>It is longer than what the card shows of it.</summary>
    public bool HasMore => _cut;

    static ClampedText() => AffectsMeasure<ClampedText>(TextProperty);

    public ClampedText()
    {
        _more.Click += (_, _) =>
        {
            IsOpen = !IsOpen;
            Fill();
            InvalidateMeasure();
        };
        Children.AddRange([_text, _more]);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty) Fill();
        else if (change.Property == ForegroundProperty) _text.Foreground = Foreground;
    }

    private void Fill()
    {
        var text = IsOpen ? Text ?? "" : Short(Text ?? "");
        if (_text.Text != text) _text.Text = text;
        var label = T(IsOpen ? "Less" : "More");
        if (_more.Content as string != label) _more.Content = label;
    }

    /// <summary>The points of a list one after the other, so that two lines tell more than its first two.</summary>
    internal static string Short(string text) => string.Join(" · ", text.Split('\n').Select(l => l.Trim().TrimStart('-', '•', '*').Trim()).Where(l => l.Length > 0));

    private int Count(double width)
    {
        using var layout = new TextLayout(_text.Text, new Typeface(_text.FontFamily, _text.FontStyle, _text.FontWeight, _text.FontStretch), Size12, null, textWrapping: TextWrapping.Wrap, maxWidth: width, lineHeight: Line);
        return layout.TextLines.Count;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Fill();
        var width = availableSize.Width;
        _cut = IsOpen || Count(width) > Lines;
        // The button keeps its place in the tree, so that the next measure can bring it back.
        (_more.Opacity, _more.IsHitTestVisible, _more.Focusable) = (_cut ? 1 : 0, _cut, _cut);
        _more.Measure(availableSize);
        if (_cut) width = Math.Max(0, width - _more.DesiredSize.Width - Gap);
        var lines = IsOpen ? 0 : Lines;
        if (_text.MaxLines != lines) _text.MaxLines = lines;
        _text.Measure(availableSize.WithWidth(width));
        return new Size(double.IsInfinity(availableSize.Width) ? _text.DesiredSize.Width : availableSize.Width, _text.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _text.Arrange(new Rect(0, 0, Math.Max(0, finalSize.Width - (_cut ? _more.DesiredSize.Width + Gap : 0)), finalSize.Height));
        var height = Math.Min(finalSize.Height, _more.DesiredSize.Height);
        _more.Arrange(new Rect(Math.Max(0, finalSize.Width - _more.DesiredSize.Width), finalSize.Height - height, _more.DesiredSize.Width, height));
        return finalSize;
    }
}
