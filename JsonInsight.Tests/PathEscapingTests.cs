using System.Text.Json.Nodes;
using JsonInsight.Diff;
using JsonInsight.Editing;
using JsonInsight.Model;
using JsonInsight.Promote;

namespace JsonInsight.Tests;

/// <summary>
/// A key whose own name holds a character a path gives meaning to — <c>"Logging:Level"</c>,
/// <c>"a[0]"</c>.
///
/// <para>
/// Unescaped, the flat key <c>"Logging:Level"</c> and the nested <c>Logging → Level</c> were one
/// path. Only one of the two values was ever shown, and an edit to the flat key created a nested twin
/// and left the original as it was — in a document every push check then passed.
/// </para>
/// </summary>
public sealed class PathEscapingTests
{
    private static readonly SampleFiles Fixtures = new();

    private static string Compact(JsonNode node) => OrdinalJsonWriter.SerializeCompactToText(node);

    [Theory]
    [InlineData("Plain", "Plain")]
    [InlineData("Logging:Level", @"Logging\:Level")]
    [InlineData("a[0]", @"a\[0\]")]
    [InlineData(@"back\slash", @"back\\slash")]
    [InlineData("x=y", "x=y")]
    public void A_name_round_trips_through_its_escaped_form(string key, string escaped)
    {
        Assert.Equal(escaped, ConfigPath.Escape(key));
        Assert.Equal(key, ConfigPath.Unescape(escaped));
        Assert.Equal(key, JsonNavigator.ParseSegment(escaped).Name);
        Assert.Equal([escaped], ConfigPath.Split(escaped));
    }

    [Fact]
    public void A_path_splits_back_into_the_keys_it_was_built_from()
    {
        var path = ConfigPath.Child(ConfigPath.Child("Section", "a:b"), "c[1]");

        Assert.Equal(@"Section:a\:b:c\[1\]", path);
        Assert.Equal(["Section", @"a\:b", @"c\[1\]"], ConfigPath.Split(path));
        Assert.Equal(@"Section:a\:b", ConfigPath.Parent(path));
        Assert.Equal("c[1]", JsonNavigator.KeyOf(path));
        Assert.False(JsonNavigator.EndsInElement(path));
        Assert.True(JsonNavigator.EndsInElement("Section:List[1]"));
    }

    /// <summary>The two used to be one path, so one of the two values was never on any screen.</summary>
    [Fact]
    public void A_flat_key_with_a_colon_and_the_nested_key_it_resembles_are_two_leaves()
    {
        var flat = Fixtures.Flattener.Flatten("dev", JsonNode.Parse("""{"A":{"B":1},"A:B":2}""")!);

        Assert.Equal("1", flat.Find("A:B")!.Value);
        Assert.Equal("2", flat.Find(@"A\:B")!.Value);
        Assert.Equal(2, flat.Count);
        Assert.Equal(["A", @"A\:B"], flat.Sections);
    }

    [Fact]
    public void Every_leaf_path_resolves_back_to_its_own_value()
    {
        var root = JsonNode.Parse("""{"Logging:Level":"Info","S":{"k[0]":true,"x\\y":{"z:w":5}}}""")!;
        var flat = Fixtures.Flattener.Flatten("dev", root);

        Assert.Equal("Info", JsonNavigator.Find(root, @"Logging\:Level")!.GetValue<string>());
        Assert.True(JsonNavigator.Find(root, @"S:k\[0\]")!.GetValue<bool>());
        Assert.Equal(5, JsonNavigator.Find(root, @"S:x\\y:z\:w")!.GetValue<int>());

        Assert.All(flat.Leaves.Keys, path => Assert.NotNull(JsonNavigator.Find(root, path)));
    }

    /// <summary>The fault itself: the edit landed on an invented nested key and the flat one kept its value.</summary>
    [Fact]
    public void Editing_a_key_with_a_colon_changes_that_key_and_invents_nothing()
    {
        var root = JsonNode.Parse("""{"Logging:Level":"Info"}""")!;

        var updated = EditApplier.Apply(root,
        [
            new PendingEdit
            {
                TierId = "dev",
                Path = @"Logging\:Level",
                Kind = EditKind.Update,
                NewValue = "Debug",
            },
        ]);

        Assert.Equal("""{"Logging:Level":"Debug"}""", Compact(updated));
    }

    [Fact]
    public void The_document_editor_replaces_reverts_and_removes_such_a_key()
    {
        var editor = new DocumentEditor(Fixtures.AsTier("dev", 1, """{"A:B":1,"A":{"B":2}}"""));

        editor.Replace(@"A\:B", "9");
        Assert.Equal("""{"A":{"B":2},"A:B":9}""", Compact(editor.Working));
        Assert.Equal(["", @"A\:B"], editor.ChangedPaths().Order(StringComparer.Ordinal));

        editor.RevertNode(@"A\:B");
        Assert.False(editor.IsModified);

        editor.Remove(@"A\:B");
        Assert.Equal("""{"A":{"B":2}}""", Compact(editor.Working));
        Assert.True(editor.IsRemovedSinceOpened(@"A\:B"));
        Assert.False(editor.IsRemovedSinceOpened("A:B"));
    }

    /// <summary>An identity value is escaped too, so a bracket or a colon in it cannot break the path.</summary>
    [Fact]
    public void A_keyed_element_whose_identity_holds_brackets_still_resolves()
    {
        var root = JsonNode.Parse("""{"L":[{"Name":"a]:b","v":1},{"Name":"x[y","v":2}]}""")!;

        var first = ConfigPath.Child(ConfigPath.Element("L", "Name", "a]:b"), "v");
        var second = ConfigPath.Child(ConfigPath.Element("L", "Name", "x[y"), "v");

        Assert.Equal(1, JsonNavigator.Find(root, first)!.GetValue<int>());
        Assert.Equal(2, JsonNavigator.Find(root, second)!.GetValue<int>());
        Assert.Equal(["L", @"L[Name=a\]\:b]"], ConfigPath.Ancestors(first));
    }
}
