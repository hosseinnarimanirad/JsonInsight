namespace JsonInsight.Diff;

/// <summary>
/// Splitting and joining canonical configuration paths.
///
/// Segments are separated by ':', except inside the '[Name=…]' identity suffix a keyed array
/// element carries - splitting naively there would tear 'WriteTo[Name=Seq]' apart if an identity
/// value ever contained a colon.
///
/// <para>
/// A key's own name can hold any of the characters a path gives meaning to — <c>Logging:Level</c> is
/// a legal JSON key, and so is <c>a[0]</c>. Such a name is written into a path escaped, with a
/// backslash in front of each <c>:</c>, <c>[</c>, <c>]</c> and <c>\</c>, so the path still splits
/// back into exactly the keys it was built from. Without that, the flat key <c>"Logging:Level"</c>
/// and the nested <c>Logging → Level</c> were one path: only one of the two values was ever shown,
/// and an edit to the flat key created a nested twin beside it and left the original untouched —
/// which then went out in a push that every check passed. A name with none of those characters is
/// its own escaped form, so every ordinary path reads exactly as it always has.
/// </para>
///
/// <para>
/// The rule for everything else: a raw key becomes a segment through <see cref="Child"/> or
/// <see cref="Escape"/>, and a segment becomes a key again through
/// <c>JsonNavigator.ParseSegment</c>, which unescapes. A path is never built by gluing a key on with
/// a colon.
/// </para>
/// </summary>
public static class ConfigPath
{
    private const char EscapeChar = '\\';

    /// <summary>A key's name as it is written in a path.</summary>
    public static string Escape(string key)
    {
        if (key.AsSpan().IndexOfAny(":[]\\") < 0)
        {
            return key;
        }

        var escaped = new System.Text.StringBuilder(key.Length + 4);
        foreach (var c in key)
        {
            if (c is ':' or '[' or ']' or EscapeChar)
            {
                escaped.Append(EscapeChar);
            }

            escaped.Append(c);
        }

        return escaped.ToString();
    }

    /// <summary>The name a path segment stands for: <see cref="Escape"/>, undone.</summary>
    public static string Unescape(string text)
    {
        if (!text.Contains(EscapeChar))
        {
            return text;
        }

        var plain = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == EscapeChar && i + 1 < text.Length)
            {
                i++;
            }

            plain.Append(text[i]);
        }

        return plain.ToString();
    }

    /// <summary>The path of the key <paramref name="key"/> directly under <paramref name="parent"/>.</summary>
    public static string Child(string parent, string key) =>
        parent.Length == 0 ? Escape(key) : parent + ":" + Escape(key);

    /// <summary>
    /// The path of the array element under <paramref name="array"/> whose identity field holds
    /// <paramref name="value"/> — <c>Serilog:WriteTo[Name=Seq]</c>.
    /// </summary>
    public static string Element(string array, string identityField, string value) =>
        $"{array}[{identityField}={Escape(value)}]";

    /// <summary>
    /// Where <paramref name="c"/> first occurs unescaped at or after <paramref name="from"/>, or -1.
    /// </summary>
    internal static int IndexOfUnescaped(string text, char c, int from = 0)
    {
        for (var i = from; i < text.Length; i++)
        {
            if (text[i] == EscapeChar)
            {
                i++;
            }
            else if (text[i] == c)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Whether the character at <paramref name="index"/> is escaped by the one before it.</summary>
    internal static bool IsEscaped(string text, int index)
    {
        var slashes = 0;
        for (var i = index - 1; i >= 0 && text[i] == EscapeChar; i--)
        {
            slashes++;
        }

        return slashes % 2 == 1;
    }

    public static string[] Split(string path)
    {
        var segments = new List<string>();
        var start = 0;
        var depth = 0;

        for (var i = 0; i < path.Length; i++)
        {
            switch (path[i])
            {
                case EscapeChar:
                    // The next character is part of a name, whatever it is.
                    i++;
                    break;
                case '[':
                    depth++;
                    break;
                case ']':
                    if (depth > 0)
                    {
                        depth--;
                    }

                    break;
                case ':' when depth == 0:
                    segments.Add(path[start..i]);
                    start = i + 1;
                    break;
            }
        }

        segments.Add(path[start..]);
        return segments.ToArray();
    }

    public static string Join(IEnumerable<string> segments) => string.Join(':', segments);

    public static string Parent(string path)
    {
        var segments = Split(path);
        return segments.Length <= 1 ? string.Empty : Join(segments[..^1]);
    }

    public static string Last(string path) => Split(path)[^1];

    /// <summary>
    /// All ancestor paths, outermost first, excluding the path itself.
    ///
    /// <para>
    /// An array element's ancestors include the array. That needs saying because an element carries
    /// its index or identity <em>inside</em> one segment — <c>banners[0]</c>, <c>WriteTo[Name=Seq]</c>
    /// — so a naive prefix walk steps straight from <c>configuration</c> to
    /// <c>configuration:banners[0]</c> and never names <c>configuration:banners</c>, which is the row
    /// the tree actually draws for the array.
    /// </para>
    ///
    /// <para>
    /// Leaving it out was a real fault rather than a tidiness point: the Tier editor's filter keeps a
    /// matching path plus its ancestors, so searching for anything inside an array of objects dropped
    /// the array's own row — and with it every element underneath, because the tree only recurses into
    /// a row it has emitted. The search found the keys and then showed none of them.
    /// </para>
    /// </summary>
    public static IEnumerable<string> Ancestors(string path)
    {
        var segments = Split(path);

        for (var i = 1; i < segments.Length; i++)
        {
            var segment = segments[i - 1];
            var bracket = IndexOfUnescaped(segment, '[');

            // Before the indexed form, so the sequence stays outermost-first - OutermostRemoved takes
            // the first hit and would otherwise report the element as the top of a deleted subtree.
            if (bracket > 0)
            {
                var array = segments[..i];
                array[i - 1] = segment[..bracket];
                yield return Join(array);
            }

            yield return Join(segments[..i]);
        }
    }
}
