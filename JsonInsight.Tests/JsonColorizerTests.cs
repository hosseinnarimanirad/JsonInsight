using JsonInsight.Views;

namespace JsonInsight.Tests;

/// <summary>
/// The tokens the Tier editor's pane colours. One line at a time, and never a failure: the pane
/// holds text that is being typed, so half a value is the ordinary case rather than an error.
/// </summary>
public sealed class JsonColorizerTests
{
    private static (string Text, JsonTokenKind Kind)[] Tokens(string line) =>
        JsonTokenizer.Scan(line).Select(t => (line[t.Start..t.End], t.Kind)).ToArray();

    [Fact]
    public void A_key_and_each_kind_of_value_get_their_own_colour()
    {
        Assert.Equal(
            [
                ("\"Name\"", JsonTokenKind.Key),
                (":", JsonTokenKind.Punctuation),
                ("\"Seq\"", JsonTokenKind.String),
                (",", JsonTokenKind.Punctuation),
            ],
            Tokens("""    "Name": "Seq","""));

        Assert.Equal(JsonTokenKind.Number, Tokens("""  "Port": -8200.5e+3""")[^1].Kind);
        Assert.Equal(("true", JsonTokenKind.Keyword), Tokens("""  "On": true""")[^1]);
        Assert.Equal(("null", JsonTokenKind.Keyword), Tokens("""  "Off": null""")[^1]);
    }

    /// <summary>"5000" and 5000 are different things here, and must not look alike.</summary>
    [Fact]
    public void A_quoted_number_is_a_string()
    {
        Assert.Equal(("\"5000\"", JsonTokenKind.String), Tokens("""  "Timeout": "5000" """)[^1]);
    }

    [Fact]
    public void An_escaped_quote_does_not_end_the_string_and_a_colon_inside_one_is_not_a_key()
    {
        var tokens = Tokens("""  "Url": "http://x/\"a\": b" """);

        Assert.Equal(("\"Url\"", JsonTokenKind.Key), tokens[0]);
        Assert.Equal(("\"http://x/\\\"a\\\": b\"", JsonTokenKind.String), tokens[^1]);
        Assert.Equal(3, tokens.Length);
    }

    [Fact]
    public void Compact_json_on_one_line_is_coloured_the_same_way()
    {
        var kinds = Tokens("""{"a":[1,"b",false],"c":{}}""").Select(t => t.Kind).ToArray();

        Assert.Equal(2, kinds.Count(k => k == JsonTokenKind.Key));
        Assert.Equal(1, kinds.Count(k => k == JsonTokenKind.String));
        Assert.Equal(1, kinds.Count(k => k == JsonTokenKind.Number));
        Assert.Equal(1, kinds.Count(k => k == JsonTokenKind.Keyword));
    }

    /// <summary>Half-typed text is the ordinary case in an editor, not an error.</summary>
    [Fact]
    public void Text_that_is_not_json_yet_never_throws()
    {
        Assert.Equal(("\"unterminated", JsonTokenKind.String), Assert.Single(Tokens("\"unterminated")));
        Assert.Equal(("\"ends in a backslash\\", JsonTokenKind.String), Assert.Single(Tokens("\"ends in a backslash\\")));
        Assert.Empty(Tokens("tru nul @@ ~"));
        Assert.Empty(Tokens(string.Empty));
    }
}
