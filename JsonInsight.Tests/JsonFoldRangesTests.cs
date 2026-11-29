using JsonInsight.Editing;

namespace JsonInsight.Tests;

/// <summary>Where the WPF pane's fold margin puts its ▸/▾: every multi-line object and array.</summary>
public sealed class JsonFoldRangesTests
{
    [Fact]
    public void Every_multi_line_object_and_array_folds_in_opening_order()
    {
        var text = "{\n  \"a\": {\n    \"b\": 1\n  },\n  \"c\": [\n    1\n  ]\n}";

        var ranges = JsonFoldRanges.Find(text);

        Assert.Equal(3, ranges.Count);
        Assert.Equal(new JsonFoldRange(0, text.Length, true), ranges[0]);
        Assert.Equal("{\n    \"b\": 1\n  }", text[ranges[1].Start..ranges[1].End]);
        Assert.False(ranges[2].IsObject);
        Assert.Equal("[\n    1\n  ]", text[ranges[2].Start..ranges[2].End]);
    }

    [Fact]
    public void A_section_on_one_line_does_not_fold()
    {
        var ranges = JsonFoldRanges.Find("{\n  \"a\": { \"b\": [1, 2] }\n}");

        Assert.Single(ranges);
    }

    [Fact]
    public void Braces_inside_strings_are_not_sections()
    {
        var text = "{\n  \"a\": \"{ not \\\" a [ brace\",\n  \"b\": 1\n}";

        var ranges = JsonFoldRanges.Find(text);

        Assert.Equal([new JsonFoldRange(0, text.Length, true)], ranges);
    }

    [Fact]
    public void Half_typed_json_still_folds_what_is_closed()
    {
        // The outer object is not closed yet, and a stray ] does not match anything.
        var text = "{\n  \"a\": {\n    \"b\": 1\n  }\n  ]\n";

        var ranges = JsonFoldRanges.Find(text);

        Assert.Single(ranges);
        Assert.Equal("{\n    \"b\": 1\n  }", text[ranges[0].Start..ranges[0].End]);
    }
}
