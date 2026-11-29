namespace JsonInsight.Editing;

/// <summary>One foldable section of pane text: an object or array that spans more than one line.</summary>
/// <param name="Start">Offset of the opening brace or bracket.</param>
/// <param name="End">Offset just past the closing one.</param>
/// <param name="IsObject">True for <c>{ }</c>, false for <c>[ ]</c>.</param>
public readonly record struct JsonFoldRange(int Start, int End, bool IsObject);

/// <summary>
/// Where the pane's text can be collapsed: every <c>{ … }</c> and <c>[ … ]</c> that spans more than
/// one line, in order of where it opens.
///
/// <para>
/// A scan of the characters rather than a parse, because the pane holds half-typed JSON for as long
/// as it takes to type it, and folding must keep working while it does not parse. Braces inside
/// strings are skipped, escapes included. An unmatched closer is ignored and an unclosed opener
/// simply has no range, so a typo folds less rather than folding the wrong thing.
/// </para>
///
/// <para>
/// Lives in Core rather than in the WPF view so it can be tested without a window. The web pane
/// does not use it: CodeMirror folds from its own JSON syntax tree.
/// </para>
/// </summary>
public static class JsonFoldRanges
{
    public static IReadOnlyList<JsonFoldRange> Find(string text)
    {
        var ranges = new List<JsonFoldRange>();
        var open = new Stack<(int Offset, char Brace, int Line)>();
        var line = 0;
        var inString = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (c == '\n')
            {
                line++;
                continue;
            }

            if (inString)
            {
                if (c == '\\')
                {
                    // Skips the escaped character, so \" does not end the string. A line break
                    // cannot be escaped in JSON, but stay right about line counts if it is.
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        line++;
                    }

                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;

                case '{' or '[':
                    open.Push((i, c, line));
                    break;

                case '}' or ']':
                    var wanted = c == '}' ? '{' : '[';
                    if (open.Count > 0 && open.Peek().Brace == wanted)
                    {
                        var (start, brace, startLine) = open.Pop();
                        if (startLine != line)
                        {
                            ranges.Add(new JsonFoldRange(start, i + 1, brace == '{'));
                        }
                    }

                    break;
            }
        }

        // Closers come in inner-first order; folding wants them by where they open.
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        return ranges;
    }
}
