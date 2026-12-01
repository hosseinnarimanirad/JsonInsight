using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Text.Json.Nodes;
using JsonInsight.Classify;
using JsonInsight.Editing;
using JsonInsight.Model;
using JsonInsight.Promote;
using JsonInsight.Sources;
using JsonInsight.Vault;
using ValueClass = JsonInsight.Model.ValueClass;

namespace JsonInsight.ViewModels;

/// <summary>One path this tier has changed in memory, as shown in the review list.</summary>
public sealed class ChangeRowVm
{
    public required string Path { get; init; }

    public required string TierId { get; init; }

    public required NodeChange Change { get; init; }

    /// <summary>Bound by the Text.ByClass style; the name is what the column shows.</summary>
    public required ValueClass Class { get; init; }

    public required string Before { get; init; }

    public required string After { get; init; }

    public string KindName => Change switch
    {
        NodeChange.Added => "add",
        NodeChange.Removed => "delete",
        _ => "update",
    };

    public string ClassName => Class.ToString().ToLowerInvariant();

    public string BaseDisplay => Change == NodeChange.Added ? "(absent)" : Describe(Before);

    public string NewDisplay => Change == NodeChange.Removed ? "(removed)" : Describe(After);

    /// <summary>Secrets are described, never shown — the same rule the batch editor follows.</summary>
    private string Describe(string value) =>
        Class == ValueClass.Secret ? SecretMasker.Describe(value) : value;
}

/// <summary>
/// One key changed both here and at the source, waiting for somebody to say which side stands. See
/// <see cref="DocumentStore.Rebase"/>.
/// </summary>
public sealed class ConflictRowVm
{
    public required string Path { get; init; }

    public required string TierId { get; init; }

    public required ValueClass Class { get; init; }

    /// <summary>Canonical JSON text on each side, or null where that side does not hold the key.</summary>
    public required string? Base { get; init; }

    public required string? Mine { get; init; }

    public required string? Theirs { get; init; }

    public string BaseDisplay => Describe(Base, "(absent)");

    public string MineDisplay => Describe(Mine, "(removed)");

    public string TheirsDisplay => Describe(Theirs, "(removed)");

    /// <summary>
    /// A secret is described, never shown — and so is a whole section or array, which is said by its
    /// size: it may hold a secret of its own, and its JSON does not fit a cell either way.
    /// </summary>
    private string Describe(string? value, string absent)
    {
        if (value is null)
        {
            return absent;
        }

        try
        {
            switch (JsonNode.Parse(value))
            {
                case JsonObject section:
                    return $"section, {section.Count} key(s)";

                case JsonArray array:
                    return $"array, {array.Count} item(s)";
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Not something this can size, so it is treated as the scalar it was stored as.
        }

        return Class == ValueClass.Secret ? SecretMasker.Describe(value) : value;
    }
}

/// <summary>
/// Reviews what the app is holding but has not written, one tier at a time, and pushes it — the
/// review and the push are one window.
///
/// <para>
/// Per tier rather than all at once, because a push is one secret, one version and one typed
/// confirmation, and a confirmation covering four environments would be worth less than the four it
/// replaced. Within a tier the whole document goes in one version, which is the part that matters:
/// six sequential single-key versions would be six entries in a history describing one change.
/// </para>
///
/// <para>
/// This used to review a queue of edits that existed nowhere else until they were pushed. There is no
/// queue now — an edit lands in the tier's in-memory document the moment it is made, wherever it was
/// made — so what this lists is the difference between what a tier says and what its source last
/// handed over. That also retired the staleness machinery: an edit could go stale against a document
/// that moved underneath it, but a document cannot go stale against itself. The question that
/// genuinely remains — did the <em>source</em> move since it was read — was always the push screen's,
/// and still is.
/// </para>
///
/// <para>
/// Nothing here writes. The push half is a <see cref="PushVm"/> for the selected tier, rebuilt
/// whenever the tier or its changes move, so every fence the push screen had is still the one in
/// front of the button. It used to be a second window opened from this one, which meant reviewing
/// the keys in one window, confirming the diff in another, and closing back to the first for the
/// next tier; the queued changes and the live diff belong on one screen, read top to bottom.
/// </para>
/// </summary>
public sealed partial class ChangesVm : ObservableObject
{
    private readonly MainVm _main;

    /// <summary>The window needs it to build the push screen; nothing here opens a window itself.</summary>
    public MainVm Main => _main;

    [ObservableProperty]
    private TierDocument? _tier;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private string _targetDescription = string.Empty;

    public ObservableCollection<ChangeRowVm> Changes { get; } = [];

    /// <summary>
    /// The selected tier's keys that were changed both here and at the source. The push is off while
    /// there are any: each one is an edit that has neither been applied nor given up, and sending the
    /// tier without it would be giving it up without having been asked.
    /// </summary>
    public ObservableCollection<ConflictRowVm> Conflicts { get; } = [];

    public bool HasConflicts => Conflicts.Count > 0;

    /// <summary>
    /// The push for the selected tier, or null when there is nothing it may push — no tier, no
    /// changes, or a tier marked read-only. Replaced rather than reset, because what it would send
    /// changes whenever a path is discarded, and a plan built against the previous payload must not
    /// survive into the next.
    /// </summary>
    [ObservableProperty]
    private PushVm? _push;

    /// <summary>
    /// What each push made from this window reported, oldest first: the new version, and anything
    /// that went wrong after the write landed. Kept here because the window moves on to the next
    /// tier as soon as one is pushed, and a read-back failure must not vanish with the screen it was
    /// reported on.
    /// </summary>
    public ObservableCollection<string> PushReport { get; } = [];

    public ObservableCollection<string> Warnings { get; } = [];

    public ObservableCollection<TierDocument> Tiers { get; } = [];

    public string Title => "Pending changes";

    /// <summary>
    /// Whether the window performs the live read itself. Off in tests, the same switch
    /// <see cref="PushVm"/> takes: a rendering check that quietly read production Vault would be worse
    /// than one that failed.
    /// </summary>
    public bool ChecksOnOpen { get; }

    /// <summary>
    /// Set once the host has shown the window. Until then a tier change builds the push but does not
    /// read: the constructor selects the first tier, and a network read started from a constructor is
    /// one nobody can await or see fail.
    /// </summary>
    private bool _opened;

    /// <summary>Whether Check again has anything to check, and is not already checking.</summary>
    public bool CanCheck => Push is { Busy: false };

    /// <summary>Names what it reads, because "Check Vault again" over a file on disk would be wrong.</summary>
    public string CheckLabel => Push is { TierIsFile: true } ? "Check file again" : "Check Vault again";

    /// <summary>
    /// Whether the push button may be pressed. Every condition but one is the push's own; the one
    /// that is this window's is that no conflict is still waiting for a choice.
    /// </summary>
    public bool CanPushNow => Push is { CanPush: true } && !HasConflicts;

    /// <summary>
    /// Whether the way out of a refused push is on offer: the source has moved since this tier was
    /// read, so it can be read again with the unsaved changes carried over.
    /// </summary>
    public bool CanUpdate => Push is { IsStale: true, Busy: false } && !Updating;

    public string UpdateLabel => Push is { TierIsFile: true }
        ? "Re-read the file and keep my changes"
        : Push?.LiveVersion is { } version
            ? $"Update to v{version:00} and keep my changes"
            : "Update and keep my changes";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpdate))]
    private bool _updating;

    /// <summary>
    /// Whether this tier can go to the push screen, which is where it is confirmed against what its
    /// source holds at that moment and where the tier's name is typed out.
    /// </summary>
    public bool CanPush => Changes.Count > 0 && Tier is { Writable: true };

    public ChangesVm(MainVm main, bool checksOnOpen = true)
    {
        _main = main;
        ChecksOnOpen = checksOnOpen;

        // Published first: an edit made a moment ago on another tab may not have been flattened into
        // the documents yet, and a review screen that opened saying "nothing to write" would be
        // wrong in the one situation it exists for.
        main.PublishEdits();

        foreach (var document in Unsaved())
        {
            Tiers.Add(document);
        }

        // The tier being worked on, when it is one of them: the window opens on what the Tier editor
        // is showing rather than on whichever tier happened to be edited first.
        var current = main.JsonEditor?.Tier?.Id;

        Tier = Tiers.FirstOrDefault(d => d.Id.Equals(current, StringComparison.OrdinalIgnoreCase))
               ?? Tiers.FirstOrDefault();
    }

    /// <summary>
    /// Every tier holding unsaved changes, in the order the Sources tab lists them — the order every
    /// other picker in the app uses.
    ///
    /// <para>
    /// Read off the documents rather than off <see cref="DocumentStore.ModifiedTiers"/>, which answers
    /// in the order the editors were opened: that made the list read prod, dev after editing prod
    /// first, and the same batch read dev, prod the next day.
    /// </para>
    /// </summary>
    private List<TierDocument> Unsaved() =>
        _main.Documents.Where(d => _main.Store.IsModified(d.Id)).ToList();

    partial void OnTierChanged(TierDocument? value) => BuildChangeList();

    /// <summary>
    /// Called by the host once the window is on screen, and reads the selected tier's source: the
    /// comparison is half of what this window shows, and it has nothing to show until it has one.
    /// </summary>
    public async Task OpenedAsync()
    {
        _opened = true;

        if (ChecksOnOpen && Push is { } push)
        {
            await push.CheckVaultAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Reads the source again and rebuilds the comparison. A read — nothing is sent.</summary>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckAgainAsync() => Push?.CheckVaultAsync() ?? Task.CompletedTask;

    /// <summary>
    /// Builds the push for what this tier now holds, and reads its source once the window is up.
    ///
    /// <para>
    /// Rebuilt after every discard as well as every tier change: the payload is the tier's live
    /// document, so taking one path back changes what would be sent, and the diff on screen has to be
    /// against that rather than the payload it was checked with a moment ago.
    /// </para>
    /// </summary>
    private void RebuildPush()
    {
        if (Push is { } previous)
        {
            previous.PropertyChanged -= OnPushChanged;
        }

        Push = Tier is { Writable: true } tier && Changes.Count > 0
            ? new PushVm(_main, tier, tier.Live, What, checksOnOpen: false)
            : null;

        if (Push is { } push)
        {
            push.PropertyChanged += OnPushChanged;

            if (_opened && ChecksOnOpen)
            {
                // Not awaited: this runs from a property setter. The check reports its own failure as
                // the push's Problem, so nothing is lost by not waiting for it here.
                _ = push.CheckVaultAsync();
            }
        }

        NotifyPushState();
    }

    private void OnPushChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PushVm.Busy) or nameof(PushVm.CanPush))
        {
            NotifyPushState();
        }
    }

    private void NotifyPushState()
    {
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CheckLabel));
        OnPropertyChanged(nameof(CanPushNow));
        OnPropertyChanged(nameof(CanUpdate));
        OnPropertyChanged(nameof(UpdateLabel));
        OnPropertyChanged(nameof(HasConflicts));
        CheckAgainCommand.NotifyCanExecuteChanged();
        UpdateKeepingCommand.NotifyCanExecuteChanged();
    }

    partial void OnUpdatingChanged(bool value) => UpdateKeepingCommand.NotifyCanExecuteChanged();

    /// <summary>
    /// Reads the selected tier's source again and carries the unsaved changes over to what it holds
    /// now — the way forward when the push was refused because somebody uploaded in between.
    ///
    /// <para>
    /// It used to be: save your work somewhere, pull, lose it, and redo it by hand. The changes are
    /// re-applied key by key instead; what the newer version did not touch is kept, and a key both
    /// sides changed is listed above for a choice. Nothing is sent by this — the push still has to be
    /// checked and confirmed against the version just read.
    /// </para>
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUpdate))]
    private async Task UpdateKeepingAsync()
    {
        if (!CanUpdate || Tier is not { } tier)
        {
            return;
        }

        Updating = true;
        try
        {
            var read = await SourceProviders.For(tier, _main.Flattener)
                .LoadAsync(tier.Definition, VaultSettingsStore.Load().Settings)
                .ConfigureAwait(true);

            if (read.Document is not { } fresh)
            {
                Message = $"{tier.Id} could not be read again — {read.Problem} Nothing has changed here.";
                return;
            }

            AdoptFresh(fresh);
        }
        catch (Exception ex)
        {
            Message = $"{tier.Id} could not be read again — {ex.Message} Nothing has changed here.";
        }
        finally
        {
            Updating = false;
        }
    }

    /// <summary>
    /// Puts a freshly read copy of a tier under its unsaved changes and rebuilds the window around
    /// the result. Separate from the read so that it can be exercised without a source to read.
    /// </summary>
    internal void AdoptFresh(TierDocument fresh)
    {
        if (_main.AdoptDocument(fresh) is { } outcome)
        {
            PushReport.Add(outcome.Summary);
        }

        _main.Tiers?.NotifyEditsChanged();
        Refresh();
    }

    /// <summary>Settles one conflict for the edit made here: it goes over what the source holds.</summary>
    [RelayCommand]
    private void KeepMine(ConflictRowVm? row) => Settle(row, keepMine: true);

    /// <summary>Settles one conflict for the source: the edit made here is given up.</summary>
    [RelayCommand]
    private void KeepTheirs(ConflictRowVm? row) => Settle(row, keepMine: false);

    private void Settle(ConflictRowVm? row, bool keepMine)
    {
        if (row is null || Tier is null)
        {
            return;
        }

        try
        {
            _main.Store.Resolve(Tier.Id, row.Path, keepMine);
        }
        catch (Exception ex)
        {
            Message = $"Could not apply {row.Path}: {ex.Message}";
            return;
        }

        AfterDiscard();
    }

    /// <summary>
    /// Pushes the selected tier and, once it has gone through, moves on to the next tier still holding
    /// changes — a batch across four tiers is four confirmations in one window.
    /// </summary>
    [RelayCommand]
    private async Task PushAsync()
    {
        if (!CanPushNow || Push is not { } push)
        {
            return;
        }

        await push.PushCommand.ExecuteAsync(null).ConfigureAwait(true);

        if (push.PushedTier is null)
        {
            // Refused or failed. The push says why, and stays on screen to say it.
            return;
        }

        PushReport.Add(push.Message);
        foreach (var note in push.Notes)
        {
            PushReport.Add(note);
        }

        Pushed(push.PushedTier);
    }

    private void BuildChangeList()
    {
        Changes.Clear();
        Warnings.Clear();
        Conflicts.Clear();

        if (Tier is null || _main.Store.Find(Tier.Id) is not { } editor)
        {
            Message = PushReport.Count > 0 ? "Pushed. Nothing is unsaved now." : "Nothing has been changed.";
            TargetDescription = string.Empty;
            OnPropertyChanged(nameof(CanPush));
            RebuildPush();
            return;
        }

        // Only the paths that actually changed. ChangeKinds also marks every ancestor of a change as
        // Mixed so a collapsed tree can be followed down to it; on a flat list those are not changes,
        // they are the route to one.
        foreach (var (path, change) in editor.ChangeKinds()
                     .Where(pair => pair.Value is NodeChange.Added or NodeChange.Edited or NodeChange.Removed)
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            Changes.Add(new ChangeRowVm
            {
                Path = path,
                TierId = Tier.Id,
                Change = change,
                Class = ClassOf(path),
                Before = editor.OriginalTextOrEmpty(path),
                After = editor.WorkingTextOrEmpty(path),
            });
        }

        foreach (var conflict in _main.Store.Conflicts(Tier.Id))
        {
            Conflicts.Add(new ConflictRowVm
            {
                Path = conflict.Path,
                TierId = Tier.Id,
                Class = ClassOf(conflict.Path),
                Base = conflict.Base,
                Mine = conflict.Mine,
                Theirs = conflict.Theirs,
            });
        }

        TargetDescription = Tier.Definition.Kind == SourceKind.LocalFile
            ? Tier.Definition.LocalFilePath is { Length: > 0 } file
                ? $"{file} — pushing overwrites that file, after backing up what is in it."
                : $"{Tier.Id} names no file, so there is nowhere to push it."
            : Tier.Definition.VaultPath is { Length: > 0 } secret
                ? $"{secret} — pushing creates a new version of that secret. Nothing is written locally."
                : $"{Tier.Id} names neither a Vault secret nor a file, so there is nowhere to push it.";

        Message = Changes.Count == 0
            ? $"{Tier.Id} matches what its source last handed over."
            : $"{Changes.Count} change(s) held in memory for {Tier.Id}, written to no source yet.";

        if (Conflicts.Count > 0)
        {
            Message = $"{Conflicts.Count} key(s) on {Tier.Id} were changed both here and at the source. " +
                      "Choose for each one below — the push stays off until every one is settled. " + Message;
        }

        OnPropertyChanged(nameof(CanPush));
        OnPropertyChanged(nameof(What));
        RebuildPush();
    }

    /// <summary>
    /// How the value at a path is classified, so a secret is described rather than printed. Read from
    /// the live flatten, which is the one that knows about a key that only exists because it was just
    /// added.
    /// </summary>
    private ValueClass ClassOf(string path) =>
        Tier?.Flat.Find(path)?.Class
        ?? _main.Classifier.Classify(path, string.Empty);

    /// <summary>Takes back one path, leaving every other change on this tier alone.</summary>
    [RelayCommand]
    private void Discard(ChangeRowVm? row)
    {
        if (row is null || Tier is null || _main.Store.Find(Tier.Id) is not { } editor)
        {
            return;
        }

        try
        {
            editor.RevertNode(row.Path);
        }
        catch (Exception ex)
        {
            Message = $"Could not take back {row.Path}: {ex.Message}";
            return;
        }

        AfterDiscard();
    }

    /// <summary>Takes this tier back to what its source last handed over.</summary>
    [RelayCommand]
    private void DiscardTier()
    {
        if (Tier is null || _main.Store.Find(Tier.Id) is not { } editor)
        {
            return;
        }

        editor.RevertAll();

        // The edits still in conflict are this tier's changes too, and are given up with the rest.
        _main.Store.ClearConflicts(Tier.Id);
        AfterDiscard();
    }

    private void AfterDiscard()
    {
        if (Tier is { } tier)
        {
            _main.Store.MarkEdited(tier.Id);
        }

        _main.PublishEdits();
        _main.Tiers?.NotifyEditsChanged();

        Refresh();
    }

    /// <summary>
    /// Rebuilds the tier list around what is still unsaved, keeping the tier being looked at if it
    /// still has changes.
    /// </summary>
    private void Refresh()
    {
        var current = Tier?.Id;

        // Where the tier being looked at sits among all the documents, taken before the list is
        // rebuilt: if it has nothing left, the window moves to the next unsaved tier after it rather
        // than back to the top, so a batch goes out in the order it is listed.
        var documents = _main.Documents.ToList();
        var at = documents.FindIndex(d => d.Id.Equals(current, StringComparison.OrdinalIgnoreCase));

        var remaining = Unsaved();

        Tiers.Clear();
        foreach (var document in remaining)
        {
            Tiers.Add(document);
        }

        var next = Tiers.FirstOrDefault(d => d.Id.Equals(current, StringComparison.OrdinalIgnoreCase))
                   ?? documents.Skip(at + 1).FirstOrDefault(d => Tiers.Contains(d))
                   ?? Tiers.FirstOrDefault();

        if (ReferenceEquals(next, Tier))
        {
            // Same instance, so assigning raises nothing and the list has to be rebuilt by hand.
            BuildChangeList();
            return;
        }

        Tier = next;
        if (Tier is null)
        {
            BuildChangeList();
        }
    }

    /// <summary>
    /// The document this tier would send. It is simply what the tier now says — there is nothing left
    /// to apply, because the changes were applied when they were made.
    /// </summary>
    public JsonNode? BuildUpdated() => CanPush ? Tier?.Live : null;

    /// <summary>One phrase naming this batch, shown beside the destination.</summary>
    public string What => Tier is null
        ? string.Empty
        : $"{Changes.Count} in-memory change(s) on {Tier.Id}";

    /// <summary>
    /// After a push has gone through: that tier is now what its source holds, so it has nothing
    /// unsaved left, and the window moves to the next tier that does.
    ///
    /// <para>
    /// Rebuilt from the documents rather than by removing the tier from the picker: the push adopted
    /// the read-back, which replaced the document set, and a picker still holding the instances from
    /// before would hand the next push a tier object nothing else is looking at.
    /// </para>
    /// </summary>
    /// <param name="pushedTier">
    /// The tier the push was for — not whichever one the picker shows by the time it finished, which
    /// can have moved while the write was in flight and would lose that other tier's edits.
    /// </param>
    private void Pushed(string pushedTier)
    {
        _main.Store.Drop(pushedTier);

        _main.Tiers?.NotifyEditsChanged();
        Refresh();
    }
}
