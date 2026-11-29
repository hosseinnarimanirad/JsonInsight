using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;
using JsonInsight.Editing;

namespace JsonInsight.Views;

/// <summary>
/// Feeds AvalonEdit's fold margin from <see cref="JsonFoldRanges"/>: every object and array that
/// spans more than one line gets a ▸/▾ in the gutter, and a collapsed one reads <c>{ … }</c> or
/// <c>[ … ]</c>.
/// </summary>
internal static class JsonFoldingStrategy
{
    public static void Update(FoldingManager manager, TextDocument document)
    {
        var foldings = JsonFoldRanges.Find(document.Text)
            .Select(r => new NewFolding(r.Start, r.End) { Name = r.IsObject ? "{ … }" : "[ … ]" });

        // -1: no parse error to report, so AvalonEdit keeps every folding it can still match.
        manager.UpdateFoldings(foldings, -1);
    }
}
