using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace JsonInsight.Views;

/// <summary>What a stretch of JSON text is, as far as colouring it goes.</summary>
internal enum JsonTokenKind
{
    Key,
    String,
    Number,
    Keyword,
    Punctuation,
}

/// <summary>One coloured stretch of a line: where it starts, where it ends (exclusive), and what it is.</summary>
internal readonly record struct JsonToken(int Start, int End, JsonTokenKind Kind);

/// <summary>
/// Splits one line of JSON into the stretches worth colouring.
///
/// <para>
/// A line at a time, with nothing carried between lines: a JSON string cannot hold a raw line break,
/// so no token spans two lines and each line can be read on its own — which is what lets the editor
/// colour only the lines on screen. It never fails. The pane holds text that is being typed, so a
/// string still missing its closing quote is coloured as a string to the end of the line, and
/// anything it does not recognise is simply left in the pane's own text colour.
/// </para>
/// </summary>
internal static class JsonTokenizer
{
    public static IEnumerable<JsonToken> Scan(string line)
    {
        var i = 0;

        while (i < line.Length)
        {
            var c = line[i];

            if (c == '"')
            {
                var end = EndOfString(line, i);

                // A string followed by a colon is a key. Looked for past any spaces, since compact
                // JSON has none and hand-typed JSON may have several.
                var after = end;
                while (after < line.Length && char.IsWhiteSpace(line[after]))
                {
                    after++;
                }

                yield return new JsonToken(i, end,
                    after < line.Length && line[after] == ':' ? JsonTokenKind.Key : JsonTokenKind.String);

                i = end;
            }
            else if (c == '-' || char.IsAsciiDigit(c))
            {
                var end = i + 1;
                while (end < line.Length && (char.IsAsciiDigit(line[end]) || line[end] is '.' or 'e' or 'E' or '+' or '-'))
                {
                    end++;
                }

                yield return new JsonToken(i, end, JsonTokenKind.Number);
                i = end;
            }
            else if (char.IsAsciiLetter(c))
            {
                var end = i + 1;
                while (end < line.Length && char.IsAsciiLetter(line[end]))
                {
                    end++;
                }

                if (line.AsSpan(i, end - i) is "true" or "false" or "null")
                {
                    yield return new JsonToken(i, end, JsonTokenKind.Keyword);
                }

                i = end;
            }
            else
            {
                if (c is '{' or '}' or '[' or ']' or ',' or ':')
                {
                    yield return new JsonToken(i, i + 1, JsonTokenKind.Punctuation);
                }

                i++;
            }
        }
    }

    /// <summary>The offset just past the closing quote, or the end of the line when there is none yet.</summary>
    private static int EndOfString(string line, int open)
    {
        for (var i = open + 1; i < line.Length; i++)
        {
            if (line[i] == '\\')
            {
                i++;
            }
            else if (line[i] == '"')
            {
                return i + 1;
            }
        }

        return line.Length;
    }
}

/// <summary>
/// Colours the JSON in the Tier editor's pane: keys, strings, numbers, the three literals and the
/// punctuation each in their own theme brush.
///
/// <para>
/// The brushes are looked up as each line is drawn rather than held, so a theme switch needs nothing
/// from this class: the editor redraws when its own foreground changes, and the redraw finds the new
/// theme's colours. The same five tokens colour the Photino pane (see <c>jsonColours</c> in
/// editor.js), under the same names.
/// </para>
/// </summary>
internal sealed class JsonColorizer : DocumentColorizingTransformer
{
    protected override void ColorizeLine(DocumentLine line)
    {
        if (line.Length == 0)
        {
            return;
        }

        var text = CurrentContext.Document.GetText(line);

        foreach (var token in JsonTokenizer.Scan(text))
        {
            if (BrushFor(token.Kind) is not { } brush)
            {
                continue;
            }

            ChangeLinePart(
                line.Offset + token.Start,
                line.Offset + token.End,
                element => element.TextRunProperties.SetForegroundBrush(brush));
        }
    }

    private static Brush? BrushFor(JsonTokenKind kind) =>
        Application.Current?.TryFindResource(kind switch
        {
            JsonTokenKind.Key => "Brush.JsonKey",
            JsonTokenKind.String => "Brush.JsonString",
            JsonTokenKind.Number => "Brush.JsonNumber",
            JsonTokenKind.Keyword => "Brush.JsonKeyword",
            _ => "Brush.JsonPunctuation",
        }) as Brush;
}
