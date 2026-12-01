using System.Text.Json.Nodes;
using JsonInsight.Diff;
using JsonInsight.Promote;

namespace JsonInsight.Editing;

/// <summary>
/// One key that was changed both here and at the source, differently, so neither side may be chosen
/// without asking.
/// </summary>
/// <param name="Path">Where, spelled the way <see cref="DocumentEditor.ChangeKinds"/> spells it.</param>
/// <param name="Base">Its canonical text in the version the edit was made on, or null when absent.</param>
/// <param name="Mine">Its text as edited here, or null when the edit removed it.</param>
/// <param name="Theirs">Its text in the version the source holds now, or null when absent there.</param>
public sealed record RebaseConflict(string Path, string? Base, string? Mine, string? Theirs);

/// <summary>What carrying one tier's edits over to a newer version of its source came to.</summary>
/// <param name="Merged">
/// The newer version with every non-conflicting edit re-applied. A conflicting path holds what the
/// source holds — an edit is never put over somebody else's change without being asked.
/// </param>
/// <param name="Kept">Edits re-applied, because the newer version had not touched those paths.</param>
/// <param name="AlreadyThere">Edits the newer version already contains, so there is nothing left to push.</param>
/// <param name="Conflicts">Paths changed on both sides, differently.</param>
public sealed record RebaseResult(
    JsonNode Merged,
    IReadOnlyList<string> Kept,
    IReadOnlyList<string> AlreadyThere,
    IReadOnlyList<RebaseConflict> Conflicts);

/// <summary>
/// Carries the edits made on one version of a document over to a newer version of it — a three-way
/// merge, key by key.
///
/// <para>
/// The three trees are <em>base</em> (the document as it was read, which the edits were made on),
/// <em>mine</em> (base with the edits) and <em>theirs</em> (what the source holds now). For each path:
/// </para>
///
/// <list type="bullet">
/// <item>I did not change it: theirs stands.</item>
/// <item>I changed it and they did not: my change is kept.</item>
/// <item>We both changed it to the same thing: nothing is left to do.</item>
/// <item>We both changed it, differently: a conflict. Theirs stands until somebody chooses.</item>
/// </list>
///
/// <para>
/// This app used to refuse the situation outright — "pull again and redo the change" — on the
/// grounds that it cannot merge two documents. It cannot merge two <em>texts</em>; it can tell, per
/// key, who changed what, because it holds the version the edits were made on. What it still does
/// not do is choose between two changes to the same key.
/// </para>
///
/// <para>
/// It walks as deep as the trees allow, so the unit of a conflict is as small as it can honestly be:
/// objects are merged key by key, and an array of structures position by position while all three
/// sides still have the same number of elements. An array whose length changed, and an array of
/// plain values, is one unit — position no longer identifies an element there. The paths are the
/// ones <see cref="DocumentEditor.ChangeKinds"/> produces, so a kept change here and a row on the
/// Pending changes list are the same path.
/// </para>
/// </summary>
public static class DocumentRebaser
{
    /// <param name="stillOpen">
    /// Paths that were already in conflict before this rebase and have not been decided. They stay
    /// conflicts however this merge would otherwise read them: the working tree holds the source's
    /// side for them, so against a third version they would look like an ordinary edit and be kept
    /// without the question ever having been answered.
    /// </param>
    public static RebaseResult Rebase(
        JsonNode @base,
        JsonNode mine,
        JsonNode theirs,
        IReadOnlySet<string>? stillOpen = null)
    {
        var walk = new Walk(stillOpen ?? new HashSet<string>(StringComparer.Ordinal));

        var merged = walk.Merge(new Slot(true, @base), new Slot(true, mine), new Slot(true, theirs), string.Empty);

        return new RebaseResult(
            OrdinalJsonWriter.SortedClone(merged.Node!),
            walk.Kept,
            walk.AlreadyThere,
            walk.Conflicts);
    }

    /// <summary>
    /// One position in a tree: whether anything is there, and what. Kept apart because a key set to
    /// JSON <c>null</c> is present, and a null <see cref="JsonNode"/> alone cannot say which it is.
    /// </summary>
    private readonly record struct Slot(bool Present, JsonNode? Node)
    {
        public static Slot Absent => new(false, null);

        /// <summary>Canonical text, or null when nothing is there. A present null reads <c>null</c>.</summary>
        public string? Text => !Present
            ? null
            : Node is null ? "null" : OrdinalJsonWriter.SerializeToText(Node);

        public bool Same(Slot other) => string.Equals(Text, other.Text, StringComparison.Ordinal);
    }

    private sealed class Walk(IReadOnlySet<string> stillOpen)
    {
        public List<string> Kept { get; } = [];

        public List<string> AlreadyThere { get; } = [];

        public List<RebaseConflict> Conflicts { get; } = [];

        public Slot Merge(Slot @base, Slot mine, Slot theirs, string path)
        {
            if (stillOpen.Contains(path))
            {
                if (mine.Same(theirs))
                {
                    AlreadyThere.Add(path);
                }
                else
                {
                    Conflicts.Add(new RebaseConflict(path, @base.Text, mine.Text, theirs.Text));
                }

                return theirs;
            }

            if (mine.Same(@base))
            {
                return theirs;
            }

            // Deeper first, wherever both sides can still be matched up: the finer the unit, the fewer
            // edits are caught up in a conflict that is really about a neighbouring key.
            if (mine.Node is JsonObject mineObject && theirs.Node is JsonObject theirsObject)
            {
                return MergeObjects(@base.Node as JsonObject, mineObject, theirsObject, path);
            }

            if (@base.Node is JsonArray baseArray && mine.Node is JsonArray mineArray &&
                theirs.Node is JsonArray theirsArray &&
                baseArray.Count == mineArray.Count && baseArray.Count == theirsArray.Count &&
                !(AllScalars(baseArray) && AllScalars(mineArray) && AllScalars(theirsArray)))
            {
                return MergeArrays(baseArray, mineArray, theirsArray, path);
            }

            if (theirs.Same(@base))
            {
                Kept.Add(path);
                return mine;
            }

            if (mine.Same(theirs))
            {
                AlreadyThere.Add(path);
                return theirs;
            }

            Conflicts.Add(new RebaseConflict(path, @base.Text, mine.Text, theirs.Text));
            return theirs;
        }

        private Slot MergeObjects(JsonObject? @base, JsonObject mine, JsonObject theirs, string path)
        {
            var merged = new JsonObject();

            var keys = mine.Select(p => p.Key)
                .Union(theirs.Select(p => p.Key), StringComparer.Ordinal)
                .Union(@base?.Select(p => p.Key) ?? [], StringComparer.Ordinal);

            foreach (var key in keys)
            {
                var child = Merge(
                    Of(@base, key),
                    Of(mine, key),
                    Of(theirs, key),
                    ConfigPath.Child(path, key));

                if (child.Present)
                {
                    merged[key] = child.Node?.DeepClone();
                }
            }

            return new Slot(true, merged);
        }

        private Slot MergeArrays(JsonArray @base, JsonArray mine, JsonArray theirs, string path)
        {
            var merged = new JsonArray();

            for (var i = 0; i < theirs.Count; i++)
            {
                var element = Merge(
                    new Slot(true, @base[i]),
                    new Slot(true, mine[i]),
                    new Slot(true, theirs[i]),
                    $"{path}[{i}]");

                merged.Add(element.Node?.DeepClone());
            }

            return new Slot(true, merged);
        }

        private static Slot Of(JsonObject? owner, string key) =>
            owner is not null && owner.TryGetPropertyValue(key, out var value)
                ? new Slot(true, value)
                : Slot.Absent;

        private static bool AllScalars(JsonArray array) =>
            array.All(element => element is null or JsonValue);
    }
}
