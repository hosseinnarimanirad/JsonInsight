using System.Text.Json.Nodes;
using JsonInsight.Loading;
using JsonInsight.Model;
using JsonInsight.Promote;

namespace JsonInsight.Editing;

/// <summary>What <see cref="DocumentStore.Rebase"/> did with one tier's unsaved edits.</summary>
/// <param name="From">The copy the edits were made on — <c>Vault v34</c>, or <c>file</c>.</param>
/// <param name="To">The copy they are on now.</param>
public sealed record RebaseOutcome(string TierId, string From, string To, int Kept, int AlreadyThere, int Conflicts)
{
    /// <summary>One sentence for the status line and the log.</summary>
    public string Summary
    {
        get
        {
            var where = From.Equals(To, StringComparison.Ordinal) ? $"re-read ({To})" : $"{From} → {To}";
            var parts = new List<string> { $"{Kept} unsaved change(s) kept" };

            if (AlreadyThere > 0)
            {
                parts.Add($"{AlreadyThere} already there");
            }

            if (Conflicts > 0)
            {
                parts.Add($"{Conflicts} changed on both sides — choose in Pending changes");
            }

            return $"{TierId} {where}: {string.Join(", ", parts)}.";
        }
    }
}

/// <summary>
/// The app's in-memory documents: one <see cref="DocumentEditor"/> per tier, held for as long as the
/// tier is loaded.
///
/// <para>
/// It exists because there used to be no single answer to "what does stage currently say". The Tier
/// editor kept its own editor per tier, privately, in a view model that was rebuilt from scratch on
/// every pull and every per-source load — so an edit there was invisible to the All tiers grid, to
/// the Text diff and to promote, and was silently discarded by events that looked like navigation.
/// Ownership moved here so that every tab reads the same tree, and so that an edit outlives a tab
/// being rebuilt.
/// </para>
///
/// <para>
/// Editors are created on demand rather than for every tier at load: an editor deep-clones the
/// document twice, and most sessions edit one tier out of four.
/// </para>
/// </summary>
public sealed class DocumentStore
{
    private readonly Flattener _flattener;
    private readonly Dictionary<string, DocumentEditor> _editors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Tiers whose editor has moved since the last <see cref="Materialize"/>.
    ///
    /// <para>
    /// Re-flattening is deferred rather than done per edit because the Tier editor commits a scalar
    /// as it is typed: flattening the whole document and rebuilding the comparison on every keystroke
    /// would be work done for a tab nobody is looking at yet.
    /// </para>
    /// </summary>
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per tier, the paths changed both here and at the source that nobody has chosen between yet.
    /// See <see cref="Rebase"/>. A tier with any of these may not be pushed.
    /// </summary>
    private readonly Dictionary<string, List<RebaseConflict>> _conflicts = new(StringComparer.OrdinalIgnoreCase);

    public DocumentStore(Flattener flattener) => _flattener = flattener;

    /// <summary>The editor for this tier, created on first use.</summary>
    public DocumentEditor For(TierDocument document)
    {
        if (_editors.TryGetValue(document.Id, out var existing))
        {
            return existing;
        }

        var editor = new DocumentEditor(document);
        _editors[document.Id] = editor;
        return editor;
    }

    /// <summary>The editor for this tier if one has been opened, without creating one.</summary>
    public DocumentEditor? Find(string tierId) =>
        _editors.TryGetValue(tierId, out var editor) ? editor : null;

    /// <summary>
    /// Whether this tier holds anything unsaved: an edit, or a conflict still waiting for a choice. A
    /// tier never opened for editing holds neither.
    ///
    /// <para>
    /// An open conflict counts even when the working tree matches the source, which is what it does
    /// while every one of this tier's edits is in conflict: the edit is not in the tree, but it has
    /// not been given up either, and a tier that read as clean would let it vanish unasked.
    /// </para>
    /// </summary>
    public bool IsModified(string tierId) => Find(tierId)?.IsModified == true || HasConflicts(tierId);

    /// <summary>Every tier holding unsaved changes, in the order the editors were opened.</summary>
    public IReadOnlyList<string> ModifiedTiers =>
        _editors.Where(pair => pair.Value.IsModified || HasConflicts(pair.Key)).Select(pair => pair.Key).ToList();

    public bool HasUnsavedChanges => ModifiedTiers.Count > 0;

    /// <summary>The conflicts still open on this tier, in path order. Empty for most tiers, always.</summary>
    public IReadOnlyList<RebaseConflict> Conflicts(string tierId) =>
        _conflicts.TryGetValue(tierId, out var open) ? open : [];

    public bool HasConflicts(string tierId) => Conflicts(tierId).Count > 0;

    /// <summary>
    /// Carries this tier's unsaved edits over to a freshly read copy of it, instead of dropping them.
    ///
    /// <para>
    /// A fresh read used to cost every edit made against the copy it replaced — on a pull, on a
    /// per-source load, and above all at the push screen, where finding that somebody had uploaded a
    /// newer version meant pulling, losing the work, and redoing it by hand. The edits are re-applied
    /// key by key now (see <see cref="DocumentRebaser"/>): whatever the newer version did not touch is
    /// kept, and a key changed on both sides becomes a conflict to choose between rather than a
    /// silent win for either.
    /// </para>
    ///
    /// <para>
    /// The undo history does not come across. It described trees built on the old version, and
    /// stepping back into one of those would put the old version's values over the new one's.
    /// </para>
    /// </summary>
    /// <returns>What was carried over, or null when this tier had nothing unsaved.</returns>
    public RebaseOutcome? Rebase(TierDocument fresh)
    {
        if (Find(fresh.Id) is not { } old || !IsModified(fresh.Id))
        {
            Drop(fresh.Id);
            return null;
        }

        // A conflict nobody has decided is still an edit of mine: its value goes back into the tree
        // the merge reads as "mine", and the path is named so the merge keeps asking about it.
        var open = Conflicts(fresh.Id);
        foreach (var conflict in open)
        {
            try
            {
                old.Put(conflict.Path, conflict.Mine);
            }
            catch (InvalidOperationException)
            {
                // The path no longer resolves in the tree it was recorded against. The merge below
                // decides from what is there.
            }
        }

        var result = DocumentRebaser.Rebase(
            old.Original,
            old.Working,
            fresh.Root,
            open.Select(c => c.Path).ToHashSet(StringComparer.Ordinal));

        var outcome = new RebaseOutcome(
            fresh.Id,
            old.Document.SourceBadge,
            fresh.SourceBadge,
            result.Kept.Count,
            result.AlreadyThere.Count,
            result.Conflicts.Count);

        var editor = new DocumentEditor(fresh, result.Merged);

        Drop(fresh.Id);

        if (!editor.IsModified && result.Conflicts.Count == 0)
        {
            // Everything this tier had changed is already in the newer version. Nothing is unsaved.
            return outcome;
        }

        _editors[fresh.Id] = editor;
        _dirty.Add(fresh.Id);

        if (result.Conflicts.Count > 0)
        {
            _conflicts[fresh.Id] = [.. result.Conflicts.OrderBy(c => c.Path, StringComparer.Ordinal)];
        }

        return outcome;
    }

    /// <summary>
    /// Settles one conflict. Keeping mine puts the edit made here over what the source holds, as an
    /// ordinary undoable edit; keeping theirs leaves the tree as it is and gives the edit up.
    /// </summary>
    public void Resolve(string tierId, string path, bool keepMine)
    {
        if (!_conflicts.TryGetValue(tierId, out var open) ||
            open.FirstOrDefault(c => c.Path.Equals(path, StringComparison.Ordinal)) is not { } conflict)
        {
            return;
        }

        if (keepMine && Find(tierId) is { } editor)
        {
            editor.Put(conflict.Path, conflict.Mine);
        }

        open.Remove(conflict);
        if (open.Count == 0)
        {
            _conflicts.Remove(tierId);
        }

        MarkEdited(tierId);
    }

    /// <summary>Gives up every edit still in conflict on this tier — what discarding the tier's changes means for them.</summary>
    public void ClearConflicts(string tierId)
    {
        if (_conflicts.Remove(tierId))
        {
            MarkEdited(tierId);
        }
    }

    /// <summary>Records that a tier's editor has moved, so the next materialize re-flattens it.</summary>
    public void MarkEdited(string tierId) => _dirty.Add(tierId);

    /// <summary>
    /// Lands a change set on a tier here and now, rather than queueing it to be written later.
    ///
    /// <para>
    /// Applied onto the tier's working tree rather than onto the document it was read as, so an edit
    /// made on the All tiers tab stacks onto whatever the Tier editor has already changed instead of
    /// silently reverting it. It arrives as one undo step, which is what makes a six-row batch edit
    /// one press of Undo rather than six.
    /// </para>
    /// </summary>
    public void Apply(TierDocument document, IReadOnlyList<PendingEdit> edits)
    {
        if (edits.Count == 0)
        {
            return;
        }

        var editor = For(document);
        ApplyTree(document, EditApplier.Apply(editor.Working, edits));
    }

    /// <summary>
    /// Replaces a tier's whole working tree — what a promote produces, and what anything else that
    /// computes a document rather than a list of keys hands over.
    /// </summary>
    public void ApplyTree(TierDocument document, JsonNode updated)
    {
        var editor = For(document);
        editor.Replace(string.Empty, OrdinalJsonWriter.SerializeToText(updated));
        MarkEdited(document.Id);
    }

    /// <summary>
    /// Every path changed in memory across every tier, for the marks on a grid whose rows are paths
    /// rather than tiers. Empty when nothing has been touched.
    /// </summary>
    public IReadOnlySet<string> ChangedPaths()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);

        foreach (var editor in _editors.Values.Where(e => e.IsModified))
        {
            paths.UnionWith(editor.ChangedPaths());
        }

        return paths;
    }

    /// <summary>The paths one tier has changed, or nothing when it is untouched.</summary>
    public IReadOnlySet<string> ChangedPaths(string tierId) =>
        Find(tierId) is { IsModified: true } editor
            ? editor.ChangedPaths()
            : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Publishes pending edits into the documents: every dirty tier is re-flattened from its working
    /// tree and returned as a new <see cref="TierDocument"/> carrying both.
    ///
    /// <para>
    /// Returns null when nothing was dirty, so a caller can skip rebuilding a grid that would come
    /// out identical.
    /// </para>
    /// </summary>
    public IReadOnlyList<TierDocument>? Materialize(IReadOnlyList<TierDocument> documents) =>
        Materialize(documents, out _);

    /// <param name="refreshed">
    /// The tiers whose document was replaced, so a tab already showing one can rebuild around it
    /// rather than going on displaying the tree it was holding.
    /// </param>
    public IReadOnlyList<TierDocument>? Materialize(
        IReadOnlyList<TierDocument> documents,
        out IReadOnlyList<string> refreshed)
    {
        refreshed = [];

        if (_dirty.Count == 0)
        {
            return null;
        }

        var updated = new List<TierDocument>(documents.Count);
        var touched = new List<string>();
        var changed = false;

        foreach (var document in documents)
        {
            if (!_dirty.Contains(document.Id) || Find(document.Id) is not { } editor)
            {
                updated.Add(document);
                continue;
            }

            // An editor back at its opened state is not an edit any more — Revert all, and undoing to
            // the start, both land here, and leaving an edited tree on the document would keep
            // claiming otherwise. Either way the flatten comes from the tree being published, never
            // from the document's existing Flat, which may still describe the edit being taken back.
            var live = editor.IsModified ? editor.Working : document.Root;
            var flat = _flattener.Flatten(document.Id, live);

            updated.Add(editor.IsModified
                ? document.WithEdits(live, flat)
                : Unedited(document, flat));

            touched.Add(document.Id);
            changed = true;
        }

        _dirty.Clear();
        refreshed = touched;
        return changed ? updated : null;
    }

    /// <summary>The same tier with no edits on it — what an editor back at its opened state publishes.</summary>
    private static TierDocument Unedited(TierDocument document, FlatConfig flat) => new()
    {
        Definition = document.Definition,
        Root = document.Root,
        EditedRoot = null,
        Flat = flat,
        Origin = document.Origin,
        VaultVersion = document.VaultVersion,
        VaultCreatedTime = document.VaultCreatedTime,
        VaultAddress = document.VaultAddress,
        VaultSecretPath = document.VaultSecretPath,
        FilePath = document.FilePath,
        FileModifiedUtc = document.FileModifiedUtc,
    };

    /// <summary>
    /// Forgets a tier's edits, for when a fresh read has replaced what they were made against.
    /// Keeping them would mean editing one tree while showing another.
    /// </summary>
    public void Drop(string tierId)
    {
        _editors.Remove(tierId);
        _dirty.Remove(tierId);
        _conflicts.Remove(tierId);
    }

    public void Clear()
    {
        _editors.Clear();
        _dirty.Clear();
        _conflicts.Clear();
    }
}
