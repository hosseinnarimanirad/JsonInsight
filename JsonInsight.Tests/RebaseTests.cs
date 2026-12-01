using System.Text.Json.Nodes;
using JsonInsight.Editing;
using JsonInsight.Model;
using JsonInsight.Promote;

namespace JsonInsight.Tests;

/// <summary>
/// Carrying unsaved edits over to a newer version of the source, instead of losing them.
///
/// <para>
/// The situation: a tier was read at v1 and edited; somebody uploads v2; the app reads v2 — at the
/// push screen, on a pull, or on a per-source load. It used to answer by dropping the edits. These
/// pin what it does now, key by key: keep what v2 did not touch, notice what v2 already contains, and
/// ask about what both sides changed.
/// </para>
/// </summary>
public sealed class RebaseTests
{
    private static readonly SampleFiles Fixtures = new();

    private static JsonNode Node(string json) => JsonNode.Parse(json)!;

    private static RebaseResult Rebase(string @base, string mine, string theirs) =>
        DocumentRebaser.Rebase(Node(@base), Node(mine), Node(theirs));

    private static string Text(JsonNode node) => OrdinalJsonWriter.SerializeCompactToText(node);

    // ------------------------------------------------------------ the merge

    [Fact]
    public void An_edit_to_a_key_the_newer_version_did_not_touch_is_kept()
    {
        var result = Rebase(
            """{"A":1,"B":{"C":"x","D":"y"}}""",
            """{"A":1,"B":{"C":"mine","D":"y"}}""",
            """{"A":2,"B":{"C":"x","D":"theirs"}}""");

        Assert.Equal(["B:C"], result.Kept);
        Assert.Empty(result.AlreadyThere);
        Assert.Empty(result.Conflicts);
        Assert.Equal("""{"A":2,"B":{"C":"mine","D":"theirs"}}""", Text(result.Merged));
    }

    [Fact]
    public void An_edit_the_newer_version_already_contains_leaves_nothing_to_push()
    {
        var result = Rebase("""{"A":1}""", """{"A":5}""", """{"A":5,"New":true}""");

        Assert.Empty(result.Kept);
        Assert.Equal(["A"], result.AlreadyThere);
        Assert.Empty(result.Conflicts);
        Assert.Equal("""{"A":5,"New":true}""", Text(result.Merged));
    }

    /// <summary>Theirs stands until somebody chooses: an edit never goes over another person's unasked.</summary>
    [Fact]
    public void A_key_changed_on_both_sides_is_a_conflict_and_the_source_side_stands()
    {
        var result = Rebase("""{"A":1,"B":1}""", """{"A":5,"B":9}""", """{"A":7,"B":1}""");

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(new RebaseConflict("A", "1", "5", "7"), conflict);
        Assert.Equal(["B"], result.Kept);
        Assert.Equal("""{"A":7,"B":9}""", Text(result.Merged));
    }

    [Fact]
    public void Added_and_removed_keys_carry_over()
    {
        var result = Rebase(
            """{"Keep":1,"Gone":{"X":1}}""",
            """{"Keep":1,"Added":{"Y":2}}""",
            """{"Keep":1,"Gone":{"X":1},"Theirs":3}""");

        Assert.Equal(["Added", "Gone"], result.Kept.Order(StringComparer.Ordinal));
        Assert.Empty(result.Conflicts);
        Assert.Equal("""{"Added":{"Y":2},"Keep":1,"Theirs":3}""", Text(result.Merged));
    }

    /// <summary>Two people adding the same section are merged inside it, not treated as one clash.</summary>
    [Fact]
    public void A_section_added_on_both_sides_is_merged_key_by_key()
    {
        var result = Rebase(
            """{}""",
            """{"S":{"A":1,"Mine":true}}""",
            """{"S":{"A":2,"Theirs":true}}""");

        Assert.Equal(["S:Mine"], result.Kept);
        Assert.Equal(new RebaseConflict("S:A", null, "1", "2"), Assert.Single(result.Conflicts));
        Assert.Equal("""{"S":{"A":2,"Mine":true,"Theirs":true}}""", Text(result.Merged));
    }

    [Fact]
    public void Removing_a_section_the_newer_version_edited_is_a_conflict_on_the_section()
    {
        var result = Rebase("""{"S":{"A":1}}""", """{}""", """{"S":{"A":2}}""");

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("S", conflict.Path);
        Assert.Null(conflict.Mine);
        Assert.Equal("""{"S":{"A":2}}""", Text(result.Merged));
    }

    [Fact]
    public void Editing_inside_a_section_the_newer_version_removed_is_a_conflict_on_the_section()
    {
        var result = Rebase("""{"S":{"A":1,"B":1}}""", """{"S":{"A":9,"B":1}}""", """{}""");

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("S", conflict.Path);
        Assert.Null(conflict.Theirs);
        Assert.Equal("{}", Text(result.Merged));
    }

    /// <summary>
    /// A key set to JSON null is present. Reading it as absent is how an untouched null key would be
    /// "removed" by a merge that never meant to touch it.
    /// </summary>
    [Fact]
    public void A_null_value_is_a_value_and_not_an_absence()
    {
        var untouched = Rebase("""{"N":null,"A":1}""", """{"N":null,"A":2}""", """{"N":null,"A":1,"T":1}""");
        Assert.Equal("""{"A":2,"N":null,"T":1}""", Text(untouched.Merged));

        var setToNull = Rebase("""{"A":1}""", """{"A":null}""", """{"A":1}""");
        Assert.Equal(["A"], setToNull.Kept);
        Assert.Equal("""{"A":null}""", Text(setToNull.Merged));

        var removedVersusNull = Rebase("""{"A":1}""", """{}""", """{"A":null}""");
        Assert.Equal(new RebaseConflict("A", "1", null, "null"), Assert.Single(removedVersusNull.Conflicts));
    }

    [Fact]
    public void An_array_of_structures_is_merged_position_by_position_while_its_length_holds()
    {
        var result = Rebase(
            """{"L":[{"n":"a","v":1},{"n":"b","v":1}]}""",
            """{"L":[{"n":"a","v":1},{"n":"b","v":9}]}""",
            """{"L":[{"n":"a","v":5},{"n":"b","v":1}]}""");

        Assert.Equal(["L[1]:v"], result.Kept);
        Assert.Empty(result.Conflicts);
        Assert.Equal("""{"L":[{"n":"a","v":5},{"n":"b","v":9}]}""", Text(result.Merged));
    }

    /// <summary>After an insertion, position no longer names an element, so the array is one unit.</summary>
    [Fact]
    public void An_array_whose_length_changed_is_one_unit()
    {
        var result = Rebase(
            """{"L":[{"v":1},{"v":2}]}""",
            """{"L":[{"v":1},{"v":9}]}""",
            """{"L":[{"v":0},{"v":1},{"v":2}]}""");

        Assert.Equal("L", Assert.Single(result.Conflicts).Path);
        Assert.Equal("""{"L":[{"v":0},{"v":1},{"v":2}]}""", Text(result.Merged));

        var scalars = Rebase("""{"S":["a","b"]}""", """{"S":["a","c"]}""", """{"S":["x","b"]}""");
        Assert.Equal("S", Assert.Single(scalars.Conflicts).Path);
    }

    // ------------------------------------------------------------- the store

    private static (DocumentStore Store, TierDocument Dev) Edited(string json, Action<DocumentEditor> edit)
    {
        var store = new DocumentStore(Fixtures.Flattener);
        var dev = Fixtures.AsTier("dev", 1, json);

        edit(store.For(dev));
        store.MarkEdited("dev");

        return (store, dev);
    }

    [Fact]
    public void A_fresh_read_keeps_the_edits_and_measures_them_against_the_new_version()
    {
        var (store, _) = Edited("""{"A":1,"B":1}""", editor => editor.Replace("A", "5"));

        var outcome = store.Rebase(Fixtures.AsTier("dev", 2, """{"A":1,"B":2}"""));

        Assert.NotNull(outcome);
        Assert.Equal(1, outcome!.Kept);
        Assert.Equal(0, outcome.Conflicts);
        Assert.Contains("Vault v01 → Vault v02", outcome.Summary, StringComparison.Ordinal);

        var editor = store.Find("dev")!;
        Assert.True(store.IsModified("dev"));
        Assert.Equal(2, editor.Document.VaultVersion);
        Assert.Equal("""{"A":5,"B":2}""", Text(editor.Working));

        // Against v2, the only change is mine — their B is the baseline now, not an edit.
        Assert.Equal(["", "A"], editor.ChangedPaths().Order(StringComparer.Ordinal));

        // And it lands in the document the tabs read.
        var published = store.Materialize([Fixtures.AsTier("dev", 2, """{"A":1,"B":2}""")])!;
        Assert.True(published[0].IsEdited);
        Assert.Equal("5", published[0].Flat.Find("A")!.Value);
    }

    [Fact]
    public void A_tier_with_nothing_unsaved_is_simply_replaced()
    {
        var store = new DocumentStore(Fixtures.Flattener);
        store.For(Fixtures.AsTier("dev", 1, """{"A":1}"""));

        Assert.Null(store.Rebase(Fixtures.AsTier("dev", 2, """{"A":2}""")));
        Assert.Null(store.Find("dev"));
    }

    [Fact]
    public void Edits_the_new_version_already_holds_leave_the_tier_clean()
    {
        var (store, _) = Edited("""{"A":1}""", editor => editor.Replace("A", "5"));

        var outcome = store.Rebase(Fixtures.AsTier("dev", 2, """{"A":5}"""));

        Assert.Equal(1, outcome!.AlreadyThere);
        Assert.False(store.IsModified("dev"));
        Assert.Empty(store.ModifiedTiers);
    }

    /// <summary>
    /// A tier whose only edit is in conflict matches its source byte for byte, and is still unsaved:
    /// the edit has not been applied, and it has not been given up.
    /// </summary>
    [Fact]
    public void An_open_conflict_keeps_the_tier_unsaved_until_it_is_settled()
    {
        var (store, _) = Edited("""{"A":1}""", editor => editor.Replace("A", "5"));

        store.Rebase(Fixtures.AsTier("dev", 2, """{"A":7}"""));

        Assert.Equal(new RebaseConflict("A", "1", "5", "7"), Assert.Single(store.Conflicts("dev")));
        Assert.False(store.Find("dev")!.IsModified);
        Assert.True(store.IsModified("dev"));
        Assert.Equal(["dev"], store.ModifiedTiers);

        store.Resolve("dev", "A", keepMine: true);

        Assert.Empty(store.Conflicts("dev"));
        Assert.Equal("""{"A":5}""", Text(store.Find("dev")!.Working));
        Assert.True(store.Find("dev")!.CanUndo);
    }

    [Fact]
    public void Keeping_theirs_gives_the_edit_up()
    {
        var (store, _) = Edited("""{"A":1,"S":{"X":1}}""", editor =>
        {
            editor.Replace("A", "5");
            editor.Remove("S");
        });

        store.Rebase(Fixtures.AsTier("dev", 2, """{"A":7,"S":{"X":2}}"""));
        Assert.Equal(["A", "S"], store.Conflicts("dev").Select(c => c.Path));

        store.Resolve("dev", "A", keepMine: false);
        Assert.Equal("""{"A":7,"S":{"X":2}}""", Text(store.Find("dev")!.Working));

        // Keeping mine where mine was a removal removes it.
        store.Resolve("dev", "S", keepMine: true);
        Assert.Equal("""{"A":7}""", Text(store.Find("dev")!.Working));
        Assert.False(store.HasConflicts("dev"));
    }

    /// <summary>
    /// A second fresh read before the first conflict was settled. The working tree holds the source's
    /// side for that key, so a plain merge would read my value as an ordinary edit against v2 and
    /// keep it over v3 — answering, unasked, the one question the conflict was there to ask.
    /// </summary>
    [Fact]
    public void An_undecided_conflict_survives_another_fresh_read_as_a_conflict()
    {
        var (store, _) = Edited("""{"A":1,"B":1}""", editor =>
        {
            editor.Replace("A", "5");
            editor.Replace("B", "6");
        });

        store.Rebase(Fixtures.AsTier("dev", 2, """{"A":7,"B":1}"""));
        Assert.Single(store.Conflicts("dev"));

        var outcome = store.Rebase(Fixtures.AsTier("dev", 3, """{"A":7,"B":1,"C":true}"""));

        Assert.Equal(1, outcome!.Conflicts);
        Assert.Equal(1, outcome.Kept);
        Assert.Equal(new RebaseConflict("A", "7", "5", "7"), Assert.Single(store.Conflicts("dev")));
        Assert.Equal("""{"A":7,"B":6,"C":true}""", Text(store.Find("dev")!.Working));
    }

    [Fact]
    public void Dropping_a_tier_takes_its_conflicts_with_it()
    {
        var (store, _) = Edited("""{"A":1}""", editor => editor.Replace("A", "5"));
        store.Rebase(Fixtures.AsTier("dev", 2, """{"A":7}"""));

        store.Drop("dev");

        Assert.False(store.HasConflicts("dev"));
        Assert.Empty(store.ModifiedTiers);
    }
}
