using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Rendering;

namespace JsonInsight.Views;

/// <summary>
/// Paints every find match in the editor pane, with the current one stronger than the rest.
///
/// <para>
/// A background renderer inside AvalonEdit's own text view, so the marks are drawn under the glyphs
/// and move with scrolling, wrapping and folding without this knowing about any of them. A match
/// inside a collapsed section simply has no visual line to be drawn on; stepping to it unfolds the
/// section first (see <c>JsonEditorView.Reveal</c>).
/// </para>
///
/// <para>
/// This replaces the separate layer that sat behind the old TextBox. A TextBox could not colour part
/// of its own content, so the marks lived in a second element that had to be kept in register with
/// it. AvalonEdit can draw backgrounds itself, so that arrangement is gone.
/// </para>
/// </summary>
internal sealed class FindMatchRenderer : IBackgroundRenderer
{
    private readonly FrameworkElement _resources;
    private IReadOnlyList<int> _matches = [];
    private int _length;
    private int _current = -1;

    /// <param name="resources">Where the theme brushes are looked up, at draw time, so a theme switch repaints in the new colours.</param>
    public FindMatchRenderer(FrameworkElement resources) => _resources = resources;

    public KnownLayer Layer => KnownLayer.Background;

    public void Show(IReadOnlyList<int> matches, int length, int current)
    {
        _matches = matches;
        _length = length;
        _current = current;
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (_length == 0 || _matches.Count == 0 || !textView.VisualLinesValid)
        {
            return;
        }

        var visible = textView.VisualLines;
        if (visible.Count == 0)
        {
            return;
        }

        var first = visible[0].FirstDocumentLine.Offset;
        var last = visible[^1].LastDocumentLine.EndOffset;
        var textLength = textView.Document.TextLength;

        var soft = _resources.TryFindResource("Brush.FindSoft") as Brush ?? Brushes.Khaki;
        var strong = _resources.TryFindResource("Brush.Find") as Brush ?? Brushes.Gold;

        for (var i = 0; i < _matches.Count; i++)
        {
            var start = _matches[i];
            if (start + _length < first || start > last)
            {
                continue;
            }

            if (start + _length > textLength)
            {
                // The text moved under a stale list; the next update brings the right one.
                break;
            }

            var builder = new BackgroundGeometryBuilder { CornerRadius = 2, AlignToWholePixels = true };
            builder.AddSegment(textView, new ICSharpCode.AvalonEdit.Document.TextSegment
            {
                StartOffset = start,
                Length = _length,
            });

            if (builder.CreateGeometry() is { } geometry)
            {
                drawingContext.DrawGeometry(i == _current ? strong : soft, null, geometry);
            }
        }
    }
}
