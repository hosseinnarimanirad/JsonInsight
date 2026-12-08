using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JsonInsight.Classify;
using JsonInsight.Sources;
using JsonInsight.Diff;
using JsonInsight.Editing;
using JsonInsight.Loading;
using JsonInsight.Model;
using JsonInsight.Promote;
using JsonInsight.Vault;

namespace JsonInsight.ViewModels;

/// <summary>One node of the document hierarchy, flattened into a list with an indent.</summary>
public sealed partial class JsonNodeVm : ObservableObject
{
    [ObservableProperty]
    private bool _isExpanded;

    public required string Name { get; init; }

    /// <summary>Canonical path. Empty for the root, which is how "replace the whole document" is expressed.</summary>
    public required string Path { get; init; }

    public required int Depth { get; init; }

    public required bool IsContainer { get; init; }

    /// <summary>
    /// An array of scalars, which the tree shows as a leaf because there is nothing inside it to
    /// navigate to.
    ///
    /// <para>
    /// Separate from <see cref="IsContainer"/> because the two questions have different answers here
    /// and both are load-bearing. The tree asks "is there anything under this to expand into" and the
    /// answer is no. The pane asks "can this be applied as it is typed" and the answer is also no — an
    /// array is invalid JSON for as long as it takes to type one, so applying on every keystroke would
    /// either fail constantly or destroy the node. Collapsing the two would have made
    /// <c>["a", "b"]</c> commit on every character.
    /// </para>
    /// </summary>
    public bool IsScalarArray { get; init; }

    public required int LeafCount { get; init; }

    /// <summary>Masked for a secret, elided for a container. Never the raw value of a secret.</summary>
    [ObservableProperty]
    private string _preview = string.Empty;

    public required bool ContainsSecret { get; init; }

    /// <summary>
    /// What happened to this node since the tier was opened. A section holding changes is
    /// <see cref="NodeChange.Mixed"/> rather than any one kind, so an edit buried deep in a collapsed
    /// subtree is still findable by following the marks down without the ancestors claiming to be
    /// edits themselves.
    ///
    /// <para>
    /// Settable, and observable, because a scalar edited in the pane updates its own row rather than
    /// rebuilding the tree: a rebuild replaces every row, which reselects, which reloads the pane and
    /// throws the caret back to the start of the line being typed.
    /// </para>
    /// </summary>
    [ObservableProperty]
    private NodeChange _change;

    /// <summary>
    /// True when this node, or anything beneath it, differs from the state the tier was opened in.
    /// </summary>
    public bool IsChanged => Change != NodeChange.None;

    /// <summary>
    /// True for a node that has been deleted but not yet saved. It stays in the tree, struck
    /// through, so the deletion is visible and can be taken back.
    /// </summary>
    public bool IsRemoved => Change == NodeChange.Removed;

    public double Indent => Depth * 14.0;

    public string Glyph => IsContainer ? (IsExpanded ? "▾" : "▸") : string.Empty;

    public string Summary => IsContainer
        ? $"{LeafCount} keys"
        : IsScalarArray
            ? LeafCount == 1 ? "1 item" : $"{LeafCount} items"
            : string.Empty;

    public string ChangedTooltip => Change switch
    {
        NodeChange.Removed => "Removed — not yet saved, so it can still be put back",
        NodeChange.Added => IsContainer
            ? "Added — this whole section is new and not yet saved"
            : "Added — not yet saved",
        NodeChange.Edited => "Edited and not yet saved",
        NodeChange.Mixed => "Something under here has been added, edited or removed, and not yet saved",
        _ => string.Empty,
    };

    partial void OnChangeChanged(NodeChange value)
    {
        OnPropertyChanged(nameof(IsChanged));
        OnPropertyChanged(nameof(IsRemoved));
        OnPropertyChanged(nameof(ChangedTooltip));
    }
}

/// <summary>
/// Where the Tier editor tab was: the tier being edited, and the node selected in it. Either may be
/// null — nothing is open, or nothing is selected — and either may name something the documents
/// being opened do not have, in which case the default is used instead.
/// </summary>
public sealed record EditorPlace(string? TierId, string? Path);

/// <summary>
/// The Tier editor tab: one tier's document, as a hierarchy on the left and replaceable text on the
/// right.
///
/// <para>
/// This is the escape hatch for changes the key-by-key editor cannot express - restructuring a
/// section, pasting a block someone sent you, retyping a subtree wholesale. It edits entirely in
/// memory with a real undo stack, and only the Save button touches disk, through the same writer,
/// guard, backup and typed confirmation as everything else.
/// </para>
/// </summary>
public sealed partial class JsonEditorVm : ObservableObject
{
    private readonly MainVm _main;
    // The editors themselves live on MainVm.Store: an edit made here is what every other tab reads
    // afterwards, and this view model is rebuilt on every pull and every per-source load — which used
    // to take the only copy of an in-progress edit with it.
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);

    /// <summary>Names array elements the way the flattener does, so a tree path and a grid path agree.</summary>
    private readonly ArrayStrategies _arrays = ArrayStrategies.Load();

    private TierDocument? _tier;

    /// <summary>
    /// True while <see cref="AdoptRefreshedDocuments"/> swaps the documents in <see cref="Tiers"/>.
    /// </summary>
    private bool _replacingTiers;

    /// <summary>
    /// The tier this tab is on.
    ///
    /// <para>
    /// Hand-written rather than generated so that one write can be refused: the null a WPF ComboBox
    /// sends back when its selected item is replaced in its ItemsSource. Publishing edits swaps each
    /// edited tier's document for its refreshed copy, and that null used to land here, clearing the
    /// tree, losing the selected node, and making the Pending changes window (which opens on this
    /// tier) fall back to the first edited one. The refreshed copy is put back right after the swap.
    /// </para>
    /// </summary>
    public TierDocument? Tier
    {
        get => _tier;
        set
        {
            if (value is null && _replacingTiers)
            {
                return;
            }

            if (ReferenceEquals(_tier, value))
            {
                return;
            }

            OnPropertyChanging();
            _tier = value;
            OnTierChanged(value);
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private JsonNodeVm? _selectedNode;

    [ObservableProperty]
    private string _filter = string.Empty;

    /// <summary>
    /// Narrows the tree to what has been edited. Ancestors come with it — a bare list of changed
    /// leaves would tell you what moved without telling you where it lives, and the tree is how this
    /// screen navigates.
    /// </summary>
    [ObservableProperty]
    private bool _showChangedOnly;

    /// <summary>The text of the selected node, as edited. Applying it replaces that node.</summary>
    [ObservableProperty]
    private string _editorText = string.Empty;

    /// <summary>
    /// Renders the pane on one line instead of indented. Display only — nothing compact is ever
    /// written to disk, and what Update parses does not care either way.
    /// </summary>
    [ObservableProperty]
    private bool _compactJson;

    /// <summary>
    /// Wraps long lines in the pane instead of scrolling sideways. On by default: some of these
    /// values are tokens and PEM blocks hundreds of characters long, and reading one of those a
    /// screen-width at a time is not reading it. Off is for the case wrapping is bad at — seeing the
    /// indentation of a deep structure without every long value folding the shape out of it.
    /// </summary>
    [ObservableProperty]
    private bool _wordWrap = true;

    private string? _message;

    /// <summary>
    /// What the last action did — "Replaced X. Nothing has been written yet." Kept as the record of
    /// it; on screen it is shown as <see cref="Toast"/>, which goes away by itself. Every set raises
    /// the toast again, even with the same text, so a second identical action is still confirmed.
    /// </summary>
    public string? Message
    {
        get => _message;
        set
        {
            _message = value;
            OnPropertyChanged();

            if (!string.IsNullOrEmpty(value))
            {
                ShowToast(value);
            }
        }
    }

    /// <summary>
    /// The short confirmation over the pane after an action, or null when none is showing — the
    /// same toast the All tiers tab shows for Copy. Errors are not toasts: they stay up as the red
    /// notice until the next action clears them.
    /// </summary>
    [ObservableProperty]
    private string? _toast;

    /// <summary>Longer than the grid's copy toast: these sentences say what was not written yet.</summary>
    public static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(3.5);

    /// <summary>Bumped per toast, so a timer only takes down its own.</summary>
    private int _toastGeneration;

    private void ShowToast(string text)
    {
        var generation = ++_toastGeneration;
        Toast = text;
        _ = HideToastAsync(generation);
    }

    private async Task HideToastAsync(int generation)
    {
        // Back on the caller's context, so the property change is raised where the view binds it.
        await Task.Delay(ToastDuration).ConfigureAwait(true);

        if (generation == _toastGeneration)
        {
            Toast = null;
        }
    }

    [ObservableProperty]
    private string? _error;

    // ------------------------------------------------------------ find/replace

    /// <summary>
    /// Whether the find bar is showing. A bar rather than a dialog because what it searches is one
    /// pane of a screen you are still navigating: a modal would cover the tree the search results are
    /// meant to be read against.
    /// </summary>
    [ObservableProperty]
    private bool _findOpen;

    [ObservableProperty]
    private string _findText = string.Empty;

    [ObservableProperty]
    private string _replaceText = string.Empty;

    /// <summary>
    /// Off by default. These documents distinguish <c>Url</c> from <c>URL</c> — the writer's ordinal
    /// key order treats them as two keys — so it is worth being able to turn on, and worth not
    /// forcing on someone looking for a value.
    /// </summary>
    [ObservableProperty]
    private bool _matchCase;

    /// <summary>"3 of 12", or why there is nothing to show.</summary>
    [ObservableProperty]
    private string _findStatus = string.Empty;

    /// <summary>
    /// Where every match starts, in order — what both panes highlight and what stepping counts
    /// against.
    ///
    /// <para>
    /// Held here rather than worked out in each view, because it is the same list for both and
    /// because the alternative was each front end searching from wherever its own caret happened to
    /// be. That is what made "next" land on the match already showing: the caret sits <em>at</em> the
    /// current match, and a search from there finds it again. An index into this list cannot do that.
    /// </para>
    /// </summary>
    public IReadOnlyList<int> Matches { get; private set; } = [];

    /// <summary>Which entry of <see cref="Matches"/> is the current one, or -1 before anything is stepped to.</summary>
    public int MatchIndex { get; private set; } = -1;

    /// <summary>Where the current match starts, or -1. What a view scrolls to and draws strongest.</summary>
    public int MatchAt => MatchIndex >= 0 && MatchIndex < Matches.Count ? Matches[MatchIndex] : -1;

    /// <summary>Whether there is anything to draw — for a pane that renders no highlight layer at all otherwise.</summary>
    public bool HasMatches => Matches.Count > 0;

    /// <summary>
    /// Whether Replace and Replace all would do anything: something to replace, and a pane that can
    /// be written to.
    ///
    /// <para>
    /// Both conditions rather than just the second, because a lit button that does nothing when
    /// pressed is the one that gets pressed twice and then reported as broken. Asked here rather than
    /// assembled in each view, so the two bars cannot disagree about when replacing is possible.
    /// </para>
    /// </summary>
    public bool CanReplace => HasMatches && !IsEditorReadOnly;

    partial void OnFindTextChanged(string value) => RefreshMatches();

    partial void OnMatchCaseChanged(bool value) => RefreshMatches();

    partial void OnFindOpenChanged(bool value) => RefreshMatches();

    /// <summary>
    /// Re-finds every match and reports how many. Called whenever the term, the flags, the text or
    /// the selected node change — anything that can make the previous list wrong.
    ///
    /// <para>
    /// The current index is kept where it can be: retyping the tail of a term should not throw you
    /// back to the first match in the document. It is clamped rather than reset, and dropped only
    /// when there is nothing left to point at.
    /// </para>
    /// </summary>
    public void RefreshMatches()
    {
        Matches = FindOpen && FindText.Length > 0
            ? TextFinder.All(EditorText, FindText, MatchCase)
            : [];

        // Clamped down, never up: -1 means "nothing stepped to yet", which is a state of its own —
        // the bar reads "12 found" rather than "1 of 12" until Enter has actually gone somewhere, and
        // clamping into range would silently claim it had.
        MatchIndex = Matches.Count == 0 || MatchIndex < 0
            ? -1
            : Math.Min(MatchIndex, Matches.Count - 1);

        FindStatus = FindText.Length == 0
            ? string.Empty
            : Matches.Count == 0
                ? "not found"
                : MatchIndex < 0
                    ? $"{Matches.Count} found"
                    : $"{MatchIndex + 1} of {Matches.Count}";

        NotifyMatches();
    }

    /// <summary>
    /// Moves to the next or previous match and returns where it starts, or -1 when there are none.
    /// Both directions wrap, which is what makes a search over a 28 KB document usable from the
    /// middle of it.
    /// </summary>
    public int StepMatch(bool forward)
    {
        if (Matches.Count == 0)
        {
            FindStatus = FindText.Length == 0 ? string.Empty : "not found";
            NotifyMatches();
            return -1;
        }

        MatchIndex = MatchIndex < 0
            // Nothing stepped to yet: forward opens on the first match, back on the last.
            ? forward ? 0 : Matches.Count - 1
            : (MatchIndex + (forward ? 1 : -1) + Matches.Count) % Matches.Count;

        FindStatus = $"{MatchIndex + 1} of {Matches.Count}";
        NotifyMatches();

        return Matches[MatchIndex];
    }

    /// <summary>
    /// Puts the current match on whichever one covers <paramref name="caret"/>, or the first one
    /// after it. What a click in the pane means: the next Enter continues from where you are looking
    /// rather than from where the search last stopped.
    /// </summary>
    public void SyncMatchToCaret(int caret)
    {
        if (Matches.Count == 0)
        {
            return;
        }

        var at = -1;
        for (var i = 0; i < Matches.Count && Matches[i] <= caret; i++)
        {
            at = i;
        }

        MatchIndex = at;

        FindStatus = MatchIndex < 0 ? $"{Matches.Count} found" : $"{MatchIndex + 1} of {Matches.Count}";
        NotifyMatches();
    }

    /// <summary>
    /// What a key press means to the find bar, given where it was pressed. Both hosts wrote these two
    /// tables out separately, in their own key vocabularies, and the shapes had already diverged.
    ///
    /// <para>
    /// Split in two because <em>where</em> matters: <see cref="FindBoxKey"/> answers Enter, because in
    /// a one-line field Enter can only mean "go", while <see cref="PaneKey"/> deliberately does not —
    /// in a JSON pane Enter types a newline, and a find bar that swallowed it would make the editor
    /// unusable while the bar was open.
    /// </para>
    /// </summary>
    public enum FindKey
    {
        None,
        Next,
        Previous,
        Open,
        Close,
    }

    /// <summary>The find field's own keys. Enter and F3 step, Shift reverses either, Escape closes.</summary>
    public static FindKey FindBoxKey(string key, bool shift) =>
        key switch
        {
            "Enter" or "F3" => shift ? FindKey.Previous : FindKey.Next,
            "Escape" => FindKey.Close,
            _ => FindKey.None,
        };

    /// <summary>
    /// The keys the tab answers wherever the focus is. Ctrl+F opens the bar — it used to be a handler
    /// on the pane alone, so it only worked once the caret was already in the JSON, which is precisely
    /// where a shortcut to get there is not needed.
    /// </summary>
    public static FindKey PaneKey(string key, bool shift, bool control) =>
        control && key.Equals("f", StringComparison.OrdinalIgnoreCase)
            ? FindKey.Open
            : key == "F3"
                ? shift ? FindKey.Previous : FindKey.Next
                : FindKey.None;

    /// <summary>
    /// Replaces the current match — or the first one, when nothing has been stepped to yet, so pressing
    /// Replace without pressing Next first still replaces something — and lands on the match that takes
    /// its place, which is what makes pressing Replace repeatedly walk the document.
    ///
    /// <para>
    /// The text is written through <see cref="EditorText"/> rather than into the pane, and that is the
    /// whole reason this lives here. WPF's copy assigned <c>TextBox.SelectedText</c>, whose binding is
    /// delayed by 250&#160;ms, so the match list was still the pre-replace one when it was consulted a
    /// line later: the wrap-around below could never fire, and the comment claiming the list had been
    /// re-found was true only of the Blazor copy. Assigning here re-finds the matches synchronously, so
    /// both hosts now behave the way both hosts' comments always said they did.
    /// </para>
    /// </summary>
    /// <returns>Where the caret belongs afterwards, or -1 when nothing was replaced.</returns>
    public int ReplaceCurrent()
    {
        if (!CanReplace)
        {
            return -1;
        }

        var at = MatchAt >= 0 ? MatchAt : StepMatch(forward: true);
        if (at < 0)
        {
            return -1;
        }

        var stepped = MatchIndex;

        EditorText = string.Concat(
            EditorText.AsSpan(0, at),
            ReplaceText,
            EditorText.AsSpan(at + FindText.Length));

        var caret = at + ReplaceText.Length;
        SyncMatchToCaret(caret);

        // Replacing the FIRST match leaves the caret before every match that is left, so there is none
        // at or before it for SyncMatchToCaret to make current. Stepping forward puts us on the next
        // one rather than stopping dead. (Both hosts used to explain this as the *last* match, which is
        // backwards: replacing the last one leaves earlier matches behind the caret, and those are
        // exactly the ones "at or before" finds.)
        if (HasMatches && MatchIndex < 0 && stepped >= 0)
        {
            StepMatch(forward: true);
        }

        return caret;
    }

    /// <summary>
    /// Every match in the pane at once. Still only in the pane — for a section, Update node has to
    /// follow, which is what keeps a bulk replace reviewable before it lands.
    ///
    /// <para>
    /// There is no "not found" answer here: <see cref="CanReplace"/> is false unless the match list is
    /// non-empty, and the replacement runs over the same text the list was found in, so the count
    /// cannot come back zero. Both hosts carried that unreachable branch.
    /// </para>
    /// </summary>
    public void ReplaceAllInPane()
    {
        if (!CanReplace)
        {
            return;
        }

        var (replaced, count) = TextFinder.ReplaceAll(EditorText, FindText, ReplaceText, MatchCase);

        // Assigned before the status, not after: this re-finds the matches, which rewrites FindStatus.
        EditorText = replaced;
        FindStatus = $"{count} replaced";
    }

    private void NotifyMatches()
    {
        OnPropertyChanged(nameof(Matches));
        OnPropertyChanged(nameof(MatchIndex));
        OnPropertyChanged(nameof(MatchAt));
        OnPropertyChanged(nameof(HasMatches));
        OnPropertyChanged(nameof(CanReplace));
    }

    [RelayCommand]
    private void CloseFind() => FindOpen = false;

    /// <summary>Opens the find bar, or closes it — what the Find switch on the toolbar flips.</summary>
    [RelayCommand]
    private void ToggleFind() => FindOpen = !FindOpen;

    [ObservableProperty]
    private bool _showingComparison;

    public ObservableCollection<TierDocument> Tiers { get; } = [];

    public ObservableCollection<JsonNodeVm> Nodes { get; } = [];

    public ObservableCollection<DiffLineVm> ComparisonLines { get; } = [];

    /// <param name="openOn">
    /// Where the tab was before this view model replaced the previous one — see
    /// <see cref="EditorPlace"/>. Null, or a place nothing answers to, opens on the default.
    /// </param>
    public JsonEditorVm(MainVm main, EditorPlace? openOn = null)
    {
        _main = main;
        HistoryReader = new SettingsHistoryReader(main.Flattener);

        foreach (var document in main.Documents)
        {
            Tiers.Add(document);
        }

        // Opens on a writable tier: a tier marked read-only in tiers.json would present a screen
        // whose main action is disabled for reasons not yet on show. Unless there is a tier to go
        // back to, which is a pull re-reading the tier already being looked at.
        Tier = TierNamed(openOn?.TierId)
            ?? Tiers.FirstOrDefault(d => d.Writable)
            ?? Tiers.FirstOrDefault();

        // Assigning Tier built the tree, so the path can be looked for in it. A path the freshly
        // read document no longer has simply does not come back — better than selecting its parent,
        // which would silently point the pane at something else.
        if (openOn?.Path is { Length: > 0 } path)
        {
            SelectedNode = Nodes.FirstOrDefault(n => n.Path.Equals(path, StringComparison.Ordinal));
        }
    }

    private TierDocument? TierNamed(string? tierId) => tierId is null
        ? null
        : Tiers.FirstOrDefault(d => d.Id.Equals(tierId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Which tier this tab is on and which node of it is selected — what a rebuild has to put back.
    ///
    /// <para>
    /// Read before <see cref="MainVm"/> replaces this view model and handed to its successor. The
    /// state itself cannot be carried across: it is an in-memory edit of a particular document, and
    /// keeping it over a re-read would mean editing one tree while showing another. Where you were
    /// is not that — a pull re-reads the same tiers, and dropping you at the top of a different one
    /// afterwards is the pull button undoing your navigation.
    /// </para>
    /// </summary>
    internal EditorPlace Place => new(Tier?.Id, SelectedNode?.Path);

    public DocumentEditor? Editor => Tier is null ? null : _main.Store.Find(Tier.Id);

    // ------------------------------------------------------------------ state

    public bool CanEdit => Tier is { Writable: true };

    public string ReadOnlyReason => Tier is null || Tier.Writable
        ? string.Empty
        : $"{Tier.Id} is marked read-only in tiers.json, so this app never writes it. You can read and " +
          "search it here, and compare it against another tier.";

    public bool IsModified => Editor?.IsModified ?? false;

    public bool CanUndo => Editor?.CanUndo ?? false;

    public bool CanRedo => Editor?.CanRedo ?? false;

    /// <summary>
    /// The pane is read-only only for a tier tiers.json marks as such.
    ///
    /// <para>
    /// This screen shows values in clear, secrets included. It has to: a subtree cannot be retyped
    /// without being read, and the tree beside it already carries the fingerprint rendering for
    /// scanning. It is the one place in the app that renders a credential, and it is deliberate.
    /// </para>
    /// </summary>
    public bool IsEditorReadOnly => !CanEdit || SelectedIsRemoved;

    /// <summary>The selected node is a pending removal, shown as it was rather than as it is.</summary>
    public bool SelectedIsRemoved => SelectedNode?.IsRemoved ?? false;

    /// <summary>
    /// True for a single value — a string, number or boolean — as opposed to an object or an array.
    ///
    /// <para>
    /// This is the line between the two ways this pane commits. A scalar is applied as it is typed:
    /// there is no half-typed state worth protecting anyone from, and pressing a button to commit
    /// <c>2</c> is ceremony. A container is not, because a half-typed object is invalid JSON for as
    /// long as it takes to type it, and applying that would either fail constantly or destroy the
    /// node. Those keep the button.
    /// </para>
    /// </summary>
    public bool SelectedIsScalar =>
        SelectedNode is { IsContainer: false, IsScalarArray: false, IsRemoved: false, Path.Length: > 0 };

    /// <summary>How the pane commits, said once where the pane is, so neither behaviour is a surprise.</summary>
    public string CommitHint => (CanEdit, SelectedNode) switch
    {
        (false, _) => string.Empty,
        (_, null) => string.Empty,
        (_, { IsRemoved: true }) => string.Empty,

        // Short, because it sits under the text being typed; the tooltips carry the reasons.
        (_, { IsContainer: true }) when SelectedIsElement =>
            "Press Update node to apply. An array element can be replaced here, not removed.",

        (_, { IsContainer: true }) =>
            "Press Update node to apply. A section is not applied as you type.",

        (_, { IsScalarArray: true }) =>
            "Press Update node to apply. A list of values is changed whole.",

        _ => "Applied as you type. Typing a section here needs Update node.",
    };

    /// <summary>
    /// Removing something twice is not a thing, so the button goes away for a tombstone — and it is
    /// not offered for an array element, which cannot be deleted without shifting its siblings.
    /// </summary>
    public bool CanRemoveNode =>
        CanEdit &&
        SelectedNode is { IsRemoved: false, Path.Length: > 0 } node &&
        !DocumentEditor.IsArrayElement(node.Path);

    /// <summary>True when the selection is one element of an array rather than a key.</summary>
    public bool SelectedIsElement =>
        SelectedNode is { Path.Length: > 0 } node && DocumentEditor.IsArrayElement(node.Path);

    /// <summary>
    /// Whether the pane holds something the document does not already say. Compared after parsing
    /// and re-serializing both sides, so switching the pane between pretty and compact — or
    /// reindenting by hand — is not mistaken for an edit.
    /// </summary>
    private bool _textDiffers;

    /// <summary>
    /// Why the pane does not parse, or empty when it does. This is the whole of what stands between
    /// the pane and Update node.
    ///
    /// <para>
    /// Update used to stay lit on text that does not parse, so that pressing it produced the real
    /// error. That made the button the only way to find out, and made an unpressable state look
    /// exactly like a pressable one: the same button, offering to replace a node with something that
    /// cannot be read. Saying it here instead means the answer is on screen without pressing
    /// anything, and Update is offered only when it would work.
    /// </para>
    ///
    /// <para>
    /// It is not <see cref="Error"/>. Half-typed JSON is a value on its way in, not a failure — the
    /// pane reports it in its own strip, quietly, rather than raising the banner that means something
    /// went wrong.
    /// </para>
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditorProblem))]
    private string _editorProblem = string.Empty;

    /// <summary>Whether there is anything to say about the pane's text — for a line that hides itself.</summary>
    public bool HasEditorProblem => EditorProblem.Length > 0;

    public bool CanApply =>
        CanEdit && SelectedNode is { IsRemoved: false } && _textDiffers && !HasEditorProblem;

    /// <summary>Offered only for a node that actually has changes of its own to throw away.</summary>
    public bool CanRevertNode => CanEdit && SelectedNode is { IsChanged: true };

    /// <summary>
    /// The same action reads differently on a tombstone, so the button says which one it is:
    /// putting a deleted node back is not "undoing changes", it is restoring it.
    /// </summary>
    public string RevertNodeLabel => SelectedIsRemoved ? "Restore node" : "Undo node changes";

    /// <summary>
    /// Whether there is anything at the selected node to compare. With nothing selected the scope is
    /// the whole document, which is also what the root row means.
    /// </summary>
    public bool CanCompare => SelectedNode is { } node ? node.IsChanged : IsModified;

    /// <summary>What the comparison is scoped to — the selected node, or the whole document.</summary>
    private string ComparisonPath => SelectedNode?.Path ?? string.Empty;

    /// <summary>
    /// The right-hand pane's own label. It names the scope while comparing, because a node-scoped
    /// diff that does not say which node it is showing is indistinguishable from a stale one.
    /// </summary>
    /// <summary>
    /// The selected node's full path — <c>AccountSettings:BornaApprovalJob</c> — in the colon form the
    /// configuration binder and the All tiers strip use, or empty for the root and for no selection.
    /// </summary>
    public string SelectedPath => SelectedNode is { Path.Length: > 0 } node ? node.Path : string.Empty;

    /// <summary>
    /// What the pane header names while the pane shows the editable JSON: the node's path, so the
    /// header says <em>which</em> node is in the pane rather than a fixed label. The path keeps its own
    /// casing — this file treats Url and URL as two keys.
    /// </summary>
    public string PathLabel => SelectedNode switch
    {
        null => "No node selected — pick one on the left; the top row is the whole document",
        { Path.Length: 0 } => $"{Tier?.Label ?? "document"} — whole document",
        { } node => node.Path,
    };

    /// <summary>
    /// Copies <see cref="SelectedPath"/> — the path, never the value, as the All tiers strip does:
    /// values here carry live credentials, and a key path is what gets pasted into a report.
    /// </summary>
    [RelayCommand]
    private void CopySelectedPath()
    {
        if (SelectedPath.Length == 0)
        {
            return;
        }

        try
        {
            JsonInsight.Platform.Platform.Clipboard.SetText(SelectedPath);
        }
        catch (Exception ex)
        {
            Error = $"Could not copy: {ex.Message}";
            return;
        }

        Error = null;
        Message = $"Copied {SelectedPath}";
    }

    public string PaneHeader
    {
        get
        {
            if (History is { } history)
            {
                // The history's diff has the pane while the panel is open — the pane is the widest
                // place on the tab, and a two-column diff squeezed into a side panel is unreadable.
                var scope = history.Path.Length == 0 ? "WHOLE DOCUMENT" : history.Path;
                return history.DiffHeading.Length == 0
                    ? $"HISTORY  —  {scope}"
                    : $"{history.DiffHeading}  —  {scope}  ·  {history.DiffSummary}";
            }

            if (!ShowingComparison)
            {
                // Kept short: the toolbar beside it grew a button, and a header that ellipsises
                // mid-warning warns nobody. The full sentence is on the label's tooltip.
                return "SELECTED NODE — REPLACE IT WHOLESALE";
            }

            // The path keeps its own casing while the label around it is upper-cased: this file
            // treats Url and URL as two keys, and a header that flattened the difference would be
            // the one place in the app quietly claiming otherwise.
            var where = ComparisonPath.Length == 0 ? "WHOLE DOCUMENT" : ComparisonPath;
            return $"AS OPENED  |  AS EDITED  —  {where}";
        }
    }

    /// <summary>
    /// Why this tier could not be uploaded, worked out once per tier rather than per binding —
    /// answering it means reading two settings files, and this is bound from a button's tooltip.
    /// </summary>
    private string? _pushBlocked;

    /// <summary>
    /// Push is the only way an edit here leaves this window.
    ///
    /// <para>
    /// There is no Save, because there is nowhere to save to: a tier is a Vault secret and nothing
    /// else. What that removes is the state this app used to be able to get into — an edited file on
    /// disk that was neither what Vault held nor what anyone had decided to upload, sitting there
    /// looking like a tier.
    /// </para>
    /// </summary>
    public bool CanPush => _pushBlocked is null && IsModified;

    public string PushHint => _pushBlocked
                              ?? (IsModified
                                  ? $"Unpushed changes. Push writes them to {PushDestination}, after a diff you confirm."
                                  : "No changes yet.");

    /// <summary>Where the push would land — the tier's secret, or its file.</summary>
    private string PushDestination => Tier?.Definition.Kind == SourceKind.LocalFile
        ? Tier.Definition.LocalFilePath ?? "its file"
        : Tier?.Definition.VaultPath ?? "its secret";

    public string StatusLine
    {
        get
        {
            if (Tier is null)
            {
                return "No tier selected.";
            }

            // The age goes beside the timestamp, not instead of it: which version you are editing is
            // a record, how old it is is the thing you actually react to.
            var age = Tier.SourceAge;
            var head = $"{Tier.Id}: {Tier.SourceLine}" + (age.Length == 0 ? string.Empty : $"  ({age})");

            // This used to warn that the All tiers tab held key changes of its own, kept separately
            // and silently overriding each other at push time. There is one document per tier now, so
            // a change made there is already in the tree below — there is no second set to name.
            return head;
        }
    }

    /// <summary>
    /// Takes the refreshed documents after edits were published, and rebuilds around them when the
    /// tier being looked at is one of them — a key changed on the All tiers tab lands in the same
    /// document this tab is showing.
    ///
    /// <para>
    /// The tier is re-pointed by assigning the backing field rather than the property, so
    /// <see cref="OnTierChanged"/> does not run: that clears the collapsed set, drops the selection
    /// and resets the pane, which is the wrong thing to do to someone who has not changed tier. The
    /// selected path is re-found afterwards instead, the way an edit made here re-finds it.
    /// </para>
    /// </summary>
    internal void AdoptRefreshedDocuments(IReadOnlyList<TierDocument> documents, IReadOnlyList<string> refreshed)
    {
        // Read before the swap: replacing the selected document makes the tier picker drop its
        // selection, and the null it writes back is refused while this runs (see Tier).
        var current = Tier;

        _replacingTiers = true;
        try
        {
            for (var i = 0; i < Tiers.Count; i++)
            {
                if (documents.FirstOrDefault(d => d.Id.Equals(Tiers[i].Id, StringComparison.OrdinalIgnoreCase))
                    is { } replacement && !ReferenceEquals(replacement, Tiers[i]))
                {
                    Tiers[i] = replacement;
                }
            }
        }
        finally
        {
            _replacingTiers = false;
        }

        if (current is null)
        {
            return;
        }

        // The field on purpose, not the property: assigning the property runs OnTierChanged, and
        // this is the same tier, re-pointed at its refreshed document. The notification is raised by
        // hand so bindings (the tier picker among them) select the new copy.
        _tier = Tiers.FirstOrDefault(d => d.Id.Equals(current.Id, StringComparison.OrdinalIgnoreCase)) ?? current;
        OnPropertyChanged(nameof(Tier));

        if (!refreshed.Contains(current.Id, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var selected = SelectedNode?.Path;
        RebuildTree();

        SelectedNode = selected is null
            ? null
            : Nodes.FirstOrDefault(n => n.Path.Equals(selected, StringComparison.Ordinal));

        NotifyState();
    }

    // ----------------------------------------------------------------- events

    private void OnTierChanged(TierDocument? value)
    {
        // A history is one secret's; another tier is another secret.
        CloseHistory();
        Error = null;
        Message = null;
        ShowingComparison = false;
        _collapsed.Clear();
        _collapsedWhileFiltering.Clear();

        // Opens the shared editor for this tier, or picks up the one already holding its edits — from
        // an earlier visit to this tab, or from a change made on the All tiers tab.
        if (value is not null)
        {
            _main.Store.For(value);
        }

        _pushBlocked = SourceProviders.For(value, _main.Flattener)
            .Blocked(value, VaultSettingsStore.Load().Settings);

        RebuildTree();

        // Deliberately nothing selected. The first row is the whole document, and opening onto it
        // would fill the pane with 28 KB of JSON before anyone had asked for anything - the point of
        // the hierarchy is to get to one part of it.
        SelectedNode = null;
        EditorText = string.Empty;

        // What to do next is in the pane header ("No node selected — …"), which stays until a node
        // is picked; a toast would be gone before it was read.
        Message = null;

        NotifyState();
    }

    partial void OnSelectedNodeChanged(JsonNodeVm? value)
    {
        Error = null;

        // Moving the selection ends the run of keystrokes the undo stack was folding into one step.
        // Coming back to the same node later is a second edit, not a continuation of the first.
        _instantPath = null;

        LoadEditorText();

        // The open history follows the tree. Its versions are already in memory, so moving the
        // selection is a recomputation, not another round of Vault reads.
        if (History is not null && value is not null)
        {
            History.NodePath = value.Path;
        }

        OnPropertyChanged(nameof(CanShowHistory));
        OnPropertyChanged(nameof(SelectedPath));
        OnPropertyChanged(nameof(PathLabel));
        OnPropertyChanged(nameof(CanRevertNode));
        OnPropertyChanged(nameof(CanRemoveNode));
        OnPropertyChanged(nameof(SelectedIsRemoved));
        OnPropertyChanged(nameof(SelectedIsScalar));
        OnPropertyChanged(nameof(CommitHint));
        OnPropertyChanged(nameof(RevertNodeLabel));
        OnPropertyChanged(nameof(IsEditorReadOnly));
        OnPropertyChanged(nameof(CanReplace));
        OnPropertyChanged(nameof(CanCompare));
        OnPropertyChanged(nameof(PaneHeader));

        if (!ShowingComparison)
        {
            return;
        }

        // The comparison is scoped to the selection, so moving the selection moves it. Landing on a
        // node with nothing to show drops back to the editor rather than leaving an empty diff up
        // beside a button that is now disabled and could not be pressed to get out of it.
        if (CanCompare)
        {
            RebuildComparison();
        }
        else
        {
            ShowingComparison = false;
        }
    }

    partial void OnEditorTextChanged(string value)
    {
        // Loading a node into the pane is not someone typing into it. The undo trail goes with it:
        // the steps recorded so far describe a different node's text, and replaying one into this
        // pane would paste the previous node's JSON over this one.
        if (_loadingText)
        {
            _textUndo.Clear();
            _previousEditorText = value;
            _run = 0;
            return;
        }

        if (!_undoingText)
        {
            RememberForTextUndo(_previousEditorText, value);
        }

        _previousEditorText = value;

        RecomputeTextDiffers();

        if (_textDiffers && SelectedIsScalar)
        {
            ApplyAsTyped();
        }

        // The text moved, so every offset in the match list did too. Re-found rather than adjusted:
        // a replace can change the length of the document, and an offset list quietly one character
        // out would highlight the wrong runs.
        RefreshMatches();

        OnPropertyChanged(nameof(CanApply));
    }

    /// <summary>True while the pane is being filled from the document, so the write-back is not re-entered.</summary>
    private bool _loadingText;

    // --------------------------------------------------------- pane text undo

    /// <summary>
    /// Ctrl+Z over the pane's text, which is a different undo from <see cref="UndoCommand"/>.
    ///
    /// <para>
    /// The button undoes committed <em>document</em> changes — an applied node, a scalar that landed as
    /// you typed. This undoes what you have <em>typed into the pane</em>, before any of it commits.
    /// They are separate because the pane is an editing surface over a document, and undoing a
    /// half-typed value by reverting the last applied node would throw away work nobody asked to lose.
    /// </para>
    ///
    /// <para>
    /// Kept here rather than left to each host's native text undo. Both hosts write this text
    /// programmatically — Replace and Replace all assign <see cref="EditorText"/>, and a scalar
    /// commits as you type — and every such write is liable to flatten a native undo stack, differently
    /// on WPF and in a webview. One stack in the view model is the same stack on both, and it can be
    /// tested.
    /// </para>
    /// </summary>
    private readonly List<string> _textUndo = [];

    private string _previousEditorText = string.Empty;

    /// <summary>True while <see cref="UndoText"/> is writing, so a replay is not itself recorded.</summary>
    private bool _undoingText;

    /// <summary>
    /// Which direction the current run of single-character edits is going: 1 while typing, -1 while
    /// backspacing, 0 for anything else. Consecutive edits in the same direction coalesce into one
    /// step, so Ctrl+Z takes back the word you just typed rather than one letter of it — the same
    /// grouping <see cref="_instantPath"/> gives the document-level undo.
    /// </summary>
    private int _run;

    /// <summary>How many steps to keep. Long enough to cover a session at the pane, short enough that
    /// a 28 KB document's history cannot quietly grow into tens of megabytes of snapshots.</summary>
    private const int MaximumTextUndoSteps = 100;

    public bool CanUndoText => _textUndo.Count > 0;

    private void RememberForTextUndo(string before, string after)
    {
        if (string.Equals(before, after, StringComparison.Ordinal))
        {
            return;
        }

        var run = after.Length == before.Length + 1 ? 1
            : after.Length == before.Length - 1 ? -1
            : 0;

        // A paste, a replace, or a change of direction starts a new step. A continuing run does not:
        // the step already on the stack is the text from before the run began, which is where Ctrl+Z
        // should land.
        if (run == 0 || run != _run || _textUndo.Count == 0)
        {
            _textUndo.Add(before);

            if (_textUndo.Count > MaximumTextUndoSteps)
            {
                _textUndo.RemoveAt(0);
            }
        }

        _run = run;
    }

    /// <summary>
    /// Takes back the last thing typed into the pane. Returns false when there is nothing left, so a
    /// host can let the key through to whatever else might want it.
    /// </summary>
    public bool UndoText()
    {
        if (_textUndo.Count == 0)
        {
            return false;
        }

        var restored = _textUndo[^1];
        _textUndo.RemoveAt(_textUndo.Count - 1);

        _undoingText = true;
        try
        {
            EditorText = restored;
        }
        finally
        {
            _undoingText = false;
        }

        // The next keystroke starts a fresh run rather than joining the one that was just undone.
        _run = 0;
        OnPropertyChanged(nameof(CanUndoText));

        return true;
    }

    /// <summary>
    /// The node the current run of keystrokes is editing, or null when there is no run in progress.
    /// It is what lets a value typed one character at a time land on the undo stack as one step
    /// rather than as one step per pause in typing.
    /// </summary>
    private string? _instantPath;

    /// <summary>
    /// Commits a scalar the moment it parses, so changing Redis:Database from 0 to 2 is one
    /// keystroke rather than a keystroke and a button.
    ///
    /// <para>
    /// Text that does not parse is not an error here — it is a value halfway through being typed, and
    /// a red banner on every intermediate keystroke would make typing feel broken. It simply does not
    /// commit, and the reason is said quietly under the pane by <see cref="EditorProblem"/>, which is
    /// also what holds Update node off until it clears.
    /// </para>
    ///
    /// <para>
    /// A shape change is deliberately excluded. Typing an object into a scalar's pane is a real
    /// operation, but it is invalid JSON on the way in and it is not what "edit this value" means —
    /// it keeps the button.
    /// </para>
    /// </summary>
    private void ApplyAsTyped()
    {
        if (Editor is null || !CanEdit || SelectedNode is not { } node)
        {
            return;
        }

        JsonNode? parsed;
        try
        {
            parsed = OrdinalJsonWriter.ParseAllowingNull(EditorText);
        }
        catch
        {
            // Said under the pane by EditorProblem, with the reader's own reason for it. Cleared
            // rather than added to: "Redis:Database updated" from the previous keystroke would
            // otherwise sit there claiming this one landed as well.
            Message = null;
            return;
        }

        if (parsed is JsonObject or JsonArray)
        {
            Message = "That turns this value into a section — press Update node to apply a shape change.";
            return;
        }

        try
        {
            Editor.Replace(node.Path, EditorText, coalesce: _instantPath == node.Path);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return;
        }

        _instantPath = node.Path;
        Error = null;
        Message = $"{node.Path} updated. Nothing has been written yet.";

        NoteEdited();

        // The marks are refreshed on the rows that already exist rather than by rebuilding the tree.
        // A rebuild replaces every row, which reselects, which reloads the pane — and throws the
        // caret back to the start of the value being typed.
        RefreshMarksInPlace(node);

        RecomputeTextDiffers();
        NotifyState();
    }

    /// <summary>
    /// Re-marks the rows on screen against the document as it now stands, leaving the rows themselves
    /// in place. Every row is re-asked rather than just the edited one, because an edit changes its
    /// ancestors' marks too — and un-marks them again when a value is typed back to what it was.
    /// </summary>
    private void RefreshMarksInPlace(JsonNodeVm edited)
    {
        if (Editor is null)
        {
            return;
        }

        _kinds = Editor.ChangeKinds();

        foreach (var node in Nodes)
        {
            node.Change = KindOf(node.Path);
        }

        edited.Preview = PreviewOf(edited.Path, Editor.Find(edited.Path));
    }

    /// <summary>
    /// Re-renders whatever is in the pane in the other format, rather than reloading the node.
    /// Switching how JSON is displayed must not throw away an edit in progress.
    /// </summary>
    partial void OnCompactJsonChanged(bool value)
    {
        if (string.IsNullOrWhiteSpace(EditorText))
        {
            return;
        }

        try
        {
            var node = OrdinalJsonWriter.Parse(EditorText);
            EditorText = value
                ? OrdinalJsonWriter.SerializeCompactToText(node)
                : OrdinalJsonWriter.SerializeToText(node);
        }
        catch
        {
            // Half-typed JSON cannot be reformatted, and losing it to a display toggle would be
            // worse than leaving it as it is until it parses again.
        }
    }

    /// <summary>
    /// A changed filter is a different tree, so what was collapsed in the previous one is dropped
    /// rather than carried over. Keeping it would mean a section you closed while searching for one
    /// thing is closed again — and closed for no visible reason — while searching for another.
    /// </summary>
    partial void OnFilterChanged(string value)
    {
        _collapsedWhileFiltering.Clear();
        RebuildTree();
    }

    partial void OnShowChangedOnlyChanged(bool value)
    {
        _collapsedWhileFiltering.Clear();
        RebuildTree();
    }

    /// <summary>
    /// The comparison is a mode rather than an action, so it is driven by the flag the button binds
    /// to: flipping it on is what builds the diff, and everything that changes the document while it
    /// is on refreshes it rather than leaving a stale one on screen.
    /// </summary>
    partial void OnShowingComparisonChanged(bool value)
    {
        // One thing in the pane at a time: the comparison and the history's diff both want it.
        if (value)
        {
            CloseHistory();
        }

        OnPropertyChanged(nameof(ShowingEditorText));

        if (value)
        {
            RebuildComparison();
        }
        else
        {
            // The message on screen is the comparison's own summary, and it names a scope. Leaving
            // it up beside the editor would have it describing a node nobody is looking at.
            ComparisonLines.Clear();
            Message = null;
        }

        OnPropertyChanged(nameof(PaneHeader));
    }

    // --------------------------------------------------------------- commands

    [RelayCommand]
    private void ToggleNode(JsonNodeVm? node)
    {
        if (node is null || !node.IsContainer)
        {
            return;
        }

        // Whichever set the current view is reading. A section collapsed while searching stays
        // collapsed for that search and does not follow you back out of it, because the two trees
        // are not the same tree.
        if (!Collapsed.Remove(node.Path))
        {
            Collapsed.Add(node.Path);
        }

        RebuildTree();
    }

    [RelayCommand]
    private void ExpandAll()
    {
        Collapsed.Clear();
        RebuildTree();
    }

    [RelayCommand]
    private void CollapseAll()
    {
        if (Editor is null)
        {
            return;
        }

        var collapsed = Collapsed;
        foreach (var node in Nodes.Where(n => n is { IsContainer: true, Depth: > 0 }))
        {
            collapsed.Add(node.Path);
        }

        RebuildTree();
    }

    /// <summary>
    /// Copies the pane to the clipboard — what is on screen, edits included, rather than what the
    /// document holds. The pane is the thing being looked at, and copying something subtly different
    /// from it would be the surprise.
    /// </summary>
    [RelayCommand]
    private void CopyNode()
    {
        if (EditorText.Length == 0)
        {
            return;
        }

        try
        {
            // The host's clipboard. On WPF this still sets the copy flag, so the text outlives this
            // process — which is what anyone pasting into an editor afterwards expects.
            JsonInsight.Platform.Platform.Clipboard.SetText(EditorText);
        }
        catch (Exception ex)
        {
            // Another process can hold the clipboard open. That is not this app's fault and not
            // worth an exception dialog, but it does mean nothing was copied, so it has to say so.
            Error = $"Could not copy: {ex.Message}";
            return;
        }

        Error = null;

        var where = SelectedNode is { Path.Length: > 0 } node ? node.Path : "the whole document";
        Message = $"Copied {where} — {EditorText.Length:N0} characters.";
    }

    /// <summary>
    /// Copies one tree row as it would sit inside its parent object — the JSON-encoded key, a colon,
    /// and the node's subtree (<c>"Name": { … }</c>) — so the result pastes straight into another
    /// document. Takes the row rather than assuming the selection, because it is reachable from the
    /// tree itself: the WPF context menu and the web row button both hand over the row that was
    /// clicked, selected or not.
    /// </summary>
    [RelayCommand]
    private void CopyNodeWithKey(JsonNodeVm? node) => CopySubtree(node, withKey: true);

    /// <summary>The value alone, for any row rather than only the one loaded in the pane.</summary>
    [RelayCommand]
    private void CopyNodeValue(JsonNodeVm? node) => CopySubtree(node, withKey: false);

    /// <summary>
    /// The same encoder the document is written with, so the copied key is escaped exactly the way
    /// it appears in the file rather than in the default encoder's <c>\uXXXX</c> form.
    /// </summary>
    private static readonly JsonSerializerOptions KeyOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Saves the whole tier to a file with every value emptied by its type and only the keys left
    /// (see <see cref="KeySkeleton"/>). It reads the document as edited, so the keys match what the
    /// tree shows, unsaved changes included. The values never reach the file, secrets included, so
    /// the result can be handed to someone who needs the shape of a tier but not what it holds.
    /// </summary>
    [RelayCommand]
    private void ExportKeys()
    {
        if (Editor is null || Tier is null)
        {
            return;
        }

        var path = JsonInsight.Platform.Platform.FilePicker.SaveFile(
            $"Export {Tier.Label} keys", ["json"], $"{Tier.Id}.keys.json");
        if (path is null)
        {
            return;
        }

        try
        {
            ExportKeysTo(path);
        }
        catch (Exception ex)
        {
            Error = $"Could not export: {ex.Message}";
            return;
        }

        Error = null;
        Message = Editor.IsModified
            ? $"Exported the keys of {Tier.Label} to {path}, including your unpushed changes."
            : $"Exported the keys of {Tier.Label} to {path}.";
    }

    /// <summary>The file half of <see cref="ExportKeys"/>, apart from the dialog so a test can reach it.</summary>
    internal void ExportKeysTo(string path)
    {
        if (Editor is null)
        {
            throw new InvalidOperationException("No document is open.");
        }

        var skeleton = KeySkeleton.Of(Editor.Working) ?? new JsonObject();
        File.WriteAllBytes(path, OrdinalJsonWriter.Serialize(skeleton));
    }

    private void CopySubtree(JsonNodeVm? node, bool withKey)
    {
        node ??= SelectedNode;
        if (node is null)
        {
            return;
        }

        string text;
        try
        {
            // The selected row is the one the pane shows, so its pane text — edits included — is
            // what gets copied, for the same reason CopyNode copies the pane: copying something
            // subtly different from what is on screen would be the surprise. Any other row has no
            // pane, so it reads from the document.
            text = ReferenceEquals(node, SelectedNode) && EditorText.Length > 0
                ? EditorText
                : DocumentText(node);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return;
        }

        // The root is the document, not a key inside one, so there is no key to prepend.
        var payload = withKey && node.Path.Length > 0
            ? $"{JsonSerializer.Serialize(node.Name, KeyOptions)}: {text}"
            : text;

        try
        {
            JsonInsight.Platform.Platform.Clipboard.SetText(payload);
        }
        catch (Exception ex)
        {
            Error = $"Could not copy: {ex.Message}";
            return;
        }

        Error = null;
        var where = node.Path.Length > 0 ? node.Path : "the whole document";
        var how = withKey && node.Path.Length > 0 ? " with its key" : string.Empty;
        Message = $"Copied {where}{how} — {payload.Length:N0} characters.";
    }

    /// <summary>
    /// Reads the open tier's version history. Settable so tests can stand in for Vault; the app uses
    /// <see cref="SettingsHistoryReader"/>.
    /// </summary>
    public IHistoryReader HistoryReader { get; set; }

    /// <summary>
    /// The history panel, while it is open. Null otherwise — and null is the state that holds no
    /// old versions at all, which is the point of closing it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHistoryOpen))]
    private NodeHistoryVm? _history;

    public bool IsHistoryOpen => History is not null;

    /// <summary>The pane shows the editable JSON — neither the comparison nor the history's diff.</summary>
    public bool ShowingEditorText => !ShowingComparison && !IsHistoryOpen;

    partial void OnHistoryChanged(NodeHistoryVm? oldValue, NodeHistoryVm? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnHistoryPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnHistoryPropertyChanged;
        }

        OnPropertyChanged(nameof(ShowingEditorText));
        OnPropertyChanged(nameof(PaneHeader));
    }

    private void OnHistoryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NodeHistoryVm.DiffHeading) or nameof(NodeHistoryVm.DiffSummary) or nameof(NodeHistoryVm.Path))
        {
            OnPropertyChanged(nameof(PaneHeader));
        }
    }

    /// <summary>Why History is off for this tier, or null when it can be opened.</summary>
    public string? HistoryUnavailable => Tier is null
        ? "Nothing is loaded."
        : HistoryReader.Unavailable(Tier);

    public bool CanShowHistory => Tier is not null && HistoryReader.Unavailable(Tier) is null;

    /// <summary>
    /// Opens the history panel on a node — the selected one, or the row a context menu was opened
    /// on, which becomes the selection so the panel and the pane are about the same thing. A read-only
    /// query, made now because it was asked for.
    /// </summary>
    [RelayCommand]
    private void ShowHistory(JsonNodeVm? node)
    {
        if (node is not null && !ReferenceEquals(node, SelectedNode))
        {
            SelectedNode = node;
        }

        OpenHistory(SelectedNode?.Path ?? string.Empty);
    }

    /// <summary>
    /// Opens the history of <paramref name="path"/> on the tier named <paramref name="tierId"/> — how
    /// the All tiers grid gets here. The path need not be in the tier now: "when did prod lose this
    /// key?" is one of the questions history is for, so a key the tree cannot select still gets its
    /// history, with nothing selected in the tree.
    /// </summary>
    public void ShowHistoryAt(string tierId, string path)
    {
        if (Tiers.FirstOrDefault(t => t.Id.Equals(tierId, StringComparison.OrdinalIgnoreCase)) is not { } tier)
        {
            Error = $"{tierId} is not loaded.";
            return;
        }

        if (!ReferenceEquals(tier, Tier))
        {
            Tier = tier;
        }

        // A filter or a collapsed ancestor would hide the row; clear both so the node can be shown.
        Filter = string.Empty;
        ShowChangedOnly = false;
        foreach (var ancestor in ConfigPath.Ancestors(path))
        {
            _collapsed.Remove(ancestor);
        }

        RebuildTree();

        var node = Nodes.FirstOrDefault(n => n.Path.Equals(path, StringComparison.Ordinal));
        if (node is not null)
        {
            SelectedNode = node;
        }

        OpenHistory(path);

        if (node is null)
        {
            Message = $"{path} is not in {tier.Label} now — its history shows when it was there.";
        }
    }

    private void OpenHistory(string path)
    {
        if (Tier is not { } tier || !CanShowHistory)
        {
            Error = HistoryUnavailable;
            return;
        }

        CloseHistory();

        // The history's diff takes the pane, so the pane's other modes step aside.
        ShowingComparison = false;
        FindOpen = false;

        History = new NodeHistoryVm(
            HistoryReader,
            tier,
            path,
            CanEdit,
            CurrentTextAt,
            RestoreFromHistory);

        _ = History.Load();
    }

    /// <summary>
    /// The toolbar's History button: a mode, like Compare with original beside it, so pressing it
    /// again closes the panel rather than reopening it.
    /// </summary>
    [RelayCommand]
    private void ToggleHistory()
    {
        if (IsHistoryOpen)
        {
            CloseHistory();
        }
        else
        {
            ShowHistory(null);
        }
    }

    /// <summary>Closes the panel and drops every version it read.</summary>
    [RelayCommand]
    private void CloseHistory()
    {
        if (History is { } open)
        {
            History = null;
            open.Dispose();
        }
    }

    /// <summary>The node as the document holds it now — edits included — or null when it is not there.</summary>
    private string? CurrentTextAt(string path) =>
        Editor is { } editor && editor.Holds(path) ? editor.TextAt(path) : null;

    /// <summary>
    /// Puts an old version's value back as an ordinary edit, or removes the node when that version did
    /// not have it. Nothing is written: it lands in memory like Update node and goes out through the
    /// push window, with its version check and typed confirmation. Returns why it failed, or null.
    /// </summary>
    private string? RestoreFromHistory(string path, string? text)
    {
        if (Editor is null || !CanEdit || path.Length == 0)
        {
            return "This tier cannot be edited here.";
        }

        try
        {
            if (text is null)
            {
                Editor.Remove(path);
            }
            else
            {
                Editor.Replace(path, text);
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return ex.Message;
        }

        Error = null;
        Message = text is null
            ? $"Removed {path}, as the chosen version had it. Nothing has been written yet."
            : $"Restored {path} from history. Nothing has been written yet.";

        // The same path either way: a removed node stays in the tree as a tombstone, and the
        // history panel follows the selection — reselecting the parent would move it off the node.
        AfterChange(reselect: path);
        return null;
    }

    /// <summary>
    /// Puts the node's current text back in the pane, discarding whatever was typed.
    ///
    /// <para>
    /// This is not <see cref="RevertNode"/>, and the difference is which of the two things in front
    /// of you it acts on. This one throws away the <em>text</em> and leaves the document exactly as
    /// it is; that one throws away the applied <em>changes</em> and puts the node back the way it was
    /// when the tier was opened. One is "forget what I typed", the other is "forget what I applied".
    /// </para>
    /// </summary>
    [RelayCommand]
    private void ReloadNode()
    {
        LoadEditorText();
        Error = null;
        Message = "Reloaded this node from the document.";
    }

    [RelayCommand]
    private void Apply()
    {
        if (Editor is null || SelectedNode is null)
        {
            return;
        }

        var path = SelectedNode.Path;
        try
        {
            Editor.Replace(path, EditorText);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return;
        }

        Error = null;
        Message = $"Replaced {(path.Length == 0 ? "the whole document" : path)}. " +
                  "Nothing has been written yet.";

        AfterChange(reselect: path);
    }

    [RelayCommand]
    private void RemoveNode()
    {
        if (Editor is null || SelectedNode is not { Path.Length: > 0 } node)
        {
            return;
        }

        try
        {
            Editor.Remove(node.Path);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return;
        }

        Error = null;
        Message = $"Removed {node.Path}. Nothing has been written yet.";
        AfterChange(reselect: ConfigPath.Parent(node.Path));
    }

    /// <summary>
    /// Throws away the changes made to the selected node, leaving every other edit alone. Distinct
    /// from Undo, which walks the history backwards and would take unrelated later edits with it.
    /// </summary>
    [RelayCommand]
    private void RevertNode()
    {
        if (Editor is null || SelectedNode is not { IsChanged: true } node)
        {
            return;
        }

        var wasRemoved = node.IsRemoved;
        var path = wasRemoved ? OutermostRemoved(node.Path) : node.Path;

        try
        {
            Editor.RevertNode(path);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return;
        }

        Error = null;
        Message = (wasRemoved, path.Length) switch
        {
            (true, _) when !path.Equals(node.Path, StringComparison.Ordinal) =>
                $"Put {path} back — {node.Path} was inside it, so the whole removed section was restored.",

            (true, _) => $"Put {path} back. Other edits are untouched.",

            (false, 0) => "Undid every change to this document.",

            _ => $"Undid the changes to {path}. Other edits are untouched.",
        };

        AfterChange(reselect: path);
    }

    [RelayCommand]
    private void Undo()
    {
        if (Editor is not { CanUndo: true } editor)
        {
            return;
        }

        var step = editor.History[^1];
        editor.Undo();

        Error = null;
        Message = $"Undid: {step.Description}.";
        AfterChange(reselect: step.Path);
    }

    [RelayCommand]
    private void Redo()
    {
        if (Editor is not { CanRedo: true } editor)
        {
            return;
        }

        editor.Redo();
        Error = null;
        Message = "Redid the last undone change.";
        AfterChange(reselect: SelectedNode?.Path ?? string.Empty);
    }

    [RelayCommand]
    private void RevertAll()
    {
        if (Editor is not { IsModified: true } editor)
        {
            return;
        }

        editor.RevertAll();
        Error = null;
        Message = "Reverted every change back to the state this tier was opened in.";
        AfterChange(reselect: string.Empty);
    }

    /// <summary>
    /// Flips the right-hand pane between the editor and a line diff against the state this tier was
    /// opened in. A mode, not an action: the button stays lit while it is on, and pressing it again
    /// returns to the editor.
    /// </summary>
    [RelayCommand]
    private void ToggleComparison() => ShowingComparison = !ShowingComparison;

    /// <summary>
    /// Builds the diff for whatever is selected — that node's subtree, or the whole document when the
    /// selection is the root row. Scoped rather than always whole-document because the editor is
    /// navigated one node at a time, and a diff of 28 KB does not answer "what did I just do to
    /// this".
    ///
    /// <para>
    /// Both sides go through the same writer, so what shows up is a real content difference rather
    /// than a formatting artefact. A node that only exists on one side contributes the empty string
    /// on the other, which renders it as a whole-block insertion or deletion.
    /// </para>
    /// </summary>
    private void RebuildComparison()
    {
        ComparisonLines.Clear();

        if (Editor is not { } editor)
        {
            return;
        }

        var path = ComparisonPath;

        // Only the rows that differ: this pane answers "what did I just do to this node", and the
        // unchanged lines around the answer are the part you can already read in the editor.
        var diff = DiffLineVm.Build(
            editor.OriginalTextOrEmpty(path), editor.WorkingTextOrEmpty(path), includeUnchanged: false);

        foreach (var line in diff.Lines)
        {
            ComparisonLines.Add(line);
        }

        var where = path.Length == 0 ? "this document" : path;

        Message = ComparisonLines.Count == 0
            ? $"No differences — {where} matches the state it was opened in."
            : $"{where}, against the state this tier was opened in: {diff.Counts}";
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Tells the store this tier has moved, so the other tabs are re-flattened from it when they are
    /// next shown. Recorded rather than published here: a scalar commits as it is typed, and
    /// re-flattening the document and rebuilding the comparison on every keystroke would be work done
    /// for a tab nobody is looking at.
    /// </summary>
    private void NoteEdited()
    {
        if (Tier is { } tier)
        {
            _main.Store.MarkEdited(tier.Id);
            _main.NoteUnsavedChanged();
        }
    }

    private void AfterChange(string reselect)
    {
        NoteEdited();
        RebuildTree();

        // Assigning the same-valued node does not raise a change notification, and the rebuilt
        // instance carries a fresh IsChanged - so the reload is forced rather than assumed.
        SelectedNode = null;
        SelectedNode = Nodes.FirstOrDefault(n => n.Path.Equals(reselect, StringComparison.Ordinal))
                       ?? Nodes.FirstOrDefault();

        if (ShowingComparison)
        {
            // Reselecting already refreshed it, but a reselect that lands on the same path it left
            // is not a change this can rely on - and a stale diff is worse than a redundant rebuild.
            RebuildComparison();
        }

        NotifyState();
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(ReadOnlyReason));
        OnPropertyChanged(nameof(IsModified));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(CanPush));
        OnPropertyChanged(nameof(PushHint));
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(CanRevertNode));
        OnPropertyChanged(nameof(CanRemoveNode));
        OnPropertyChanged(nameof(CanCompare));
        OnPropertyChanged(nameof(SelectedIsRemoved));
        OnPropertyChanged(nameof(RevertNodeLabel));
        OnPropertyChanged(nameof(PaneHeader));
        OnPropertyChanged(nameof(IsEditorReadOnly));
        OnPropertyChanged(nameof(CanReplace));
        OnPropertyChanged(nameof(StatusLine));
        OnPropertyChanged(nameof(CanShowHistory));

        // An edit, an undo or a restore moves what "current" means in the history's diff.
        History?.CurrentChanged();
    }

    private void LoadEditorText()
    {
        _loadingText = true;
        try
        {
            LoadEditorTextCore();
        }
        finally
        {
            _loadingText = false;
            RecomputeTextDiffers();

            // A different node is a different body of text, so the previous node's match offsets do
            // not describe it. Dropped to the start rather than kept: they pointed into something
            // else.
            MatchIndex = -1;
            RefreshMatches();

            OnPropertyChanged(nameof(CanApply));
        }
    }

    private void LoadEditorTextCore()
    {
        if (Editor is null || SelectedNode is null)
        {
            EditorText = string.Empty;
            return;
        }

        try
        {
            EditorText = DocumentText(SelectedNode);
        }
        catch (Exception ex)
        {
            EditorText = string.Empty;
            Error = ex.Message;
        }
    }

    /// <summary>
    /// Exactly one row's subtree, in the writer's canonical form — so pasting it straight back is a
    /// no-op rather than a reformat. A tombstone has nothing in the edited document, so it shows what
    /// it held when the tier was opened.
    /// </summary>
    private string DocumentText(JsonNodeVm target)
    {
        if (Editor is null)
        {
            throw new InvalidOperationException("No document is open.");
        }

        var path = target.Path;
        var removed = target.IsRemoved;

        if (!(removed ? Editor.HoldsOriginal(path) : Editor.Holds(path)))
        {
            throw new InvalidOperationException($"'{path}' is not in this document.");
        }

        var node = removed ? Editor.FindOriginal(path) : Editor.Find(path);

        // A key whose value is JSON null is present and holds null; the node for it is a null
        // reference, so the literal has to be written rather than serialized.
        return node is null
            ? "null"
            : CompactJson
                ? OrdinalJsonWriter.SerializeCompactToText(node)
                : OrdinalJsonWriter.SerializeToText(node);
    }

    /// <summary>
    /// Decides both of the things Update depends on: whether the pane says anything the document
    /// does not, and whether what it says can be read at all.
    ///
    /// <para>
    /// Both sides are parsed and re-serialized before comparing, so a reformat is not an edit. Text
    /// that does not parse is still a difference — the pane no longer says what the document says —
    /// but it is not one Update can act on, so it lands in <see cref="EditorProblem"/> and the button
    /// waits for it to clear.
    /// </para>
    /// </summary>
    private void RecomputeTextDiffers()
    {
        if (Editor is null || SelectedNode is null || SelectedNode.IsRemoved)
        {
            _textDiffers = false;
            EditorProblem = string.Empty;
            return;
        }

        try
        {
            var current = Editor.TextAt(SelectedNode.Path);
            var parsed = OrdinalJsonWriter.ParseAllowingNull(EditorText);
            var typed = parsed is null ? "null" : OrdinalJsonWriter.SerializeToText(parsed);

            _textDiffers = !typed.Equals(current, StringComparison.Ordinal);
            EditorProblem = string.Empty;
        }
        catch (Exception ex)
        {
            // Still a difference — the pane no longer says what the document says — but not one
            // Update can act on. Both facts are recorded, and CanApply needs both.
            _textDiffers = true;
            EditorProblem = Unparseable(ex);
        }
    }

    /// <summary>
    /// What to put under the pane when it does not parse. The reader's own message names the
    /// character and the position, which is the useful half; the sentence in front of it says what
    /// that means for the button, which is the half a JSON reader has no idea about.
    /// </summary>
    private static string Unparseable(Exception ex) =>
        $"Not valid JSON, so there is nothing to apply — {ex.Message}";

    private void RebuildTree()
    {
        Nodes.Clear();

        if (Editor is null)
        {
            return;
        }

        _kinds = Editor.ChangeKinds();
        _removedPaths.Clear();

        Emit(Editor.Working, string.Empty, Tier!.Id, 0, VisiblePaths());

        OnPropertyChanged(nameof(FilterHint));
    }

    private IReadOnlyDictionary<string, NodeChange> _kinds =
        new Dictionary<string, NodeChange>(StringComparer.Ordinal);

    /// <summary>What happened to a path since the tier was opened; <c>None</c> for anything untouched.</summary>
    private NodeChange KindOf(string path) =>
        _kinds.TryGetValue(path, out var kind) ? kind : NodeChange.None;

    /// <summary>Paths currently shown as tombstones, filled while the tree is built.</summary>
    private readonly HashSet<string> _removedPaths = new(StringComparer.Ordinal);

    /// <summary>
    /// The outermost removed node at or above a path.
    ///
    /// <para>
    /// Un-removing a key from deep inside a deleted section would otherwise recreate its parents
    /// holding nothing but that one key — a partial restore nobody asked for. Restoring the whole
    /// thing that was deleted is the only answer that is not surprising.
    /// </para>
    /// </summary>
    private string OutermostRemoved(string path)
    {
        // Ancestors yields outermost first, so the first hit is the top of the deleted subtree.
        foreach (var ancestor in ConfigPath.Ancestors(path))
        {
            if (_removedPaths.Contains(ancestor))
            {
                return ancestor;
            }
        }

        return path;
    }

    /// <summary>
    /// The paths the tree may show, or null for "everything". The two filters compose: with both on,
    /// you get the changed nodes whose paths also match the search.
    /// </summary>
    private HashSet<string>? VisiblePaths()
    {
        var searched = MatchingPaths();

        if (!ShowChangedOnly)
        {
            return searched;
        }

        // ChangeKinds already carries every ancestor of every change, so this stays a tree.
        var changed = new HashSet<string>(_kinds.Keys, StringComparer.Ordinal);
        if (searched is not null)
        {
            changed.IntersectWith(searched);
        }

        return changed;
    }

    /// <summary>Says why the tree is empty, which is otherwise indistinguishable from a bug.</summary>
    public string FilterHint
    {
        get
        {
            if (ShowChangedOnly && _kinds.Count == 0)
            {
                return "Nothing has been changed yet.";
            }

            return Nodes.Count <= 1 && (Filter.Length > 0 || ShowChangedOnly)
                ? "Nothing matches."
                : string.Empty;
        }
    }

    /// <summary>
    /// The paths the filter admits, plus every ancestor of each. Keeping ancestors is what makes a
    /// filtered tree still a tree - a hit six levels down with its parents stripped away tells you a
    /// key exists but not which section it belongs to, which is the question you were asking.
    ///
    /// <para>
    /// Both trees are searched, not just the edited one. A removed key is not in the edited document
    /// at all, so searching that alone made a filter hide exactly the rows this screen works hardest
    /// to keep visible: a deletion would vanish from the tree instead of showing as a tombstone, and
    /// the one edit you cannot see would also be the one you cannot take back.
    /// </para>
    /// </summary>
    private HashSet<string>? MatchingPaths()
    {
        if (Filter.Length == 0 || Editor is null || Tier is null)
        {
            return null;
        }

        var keep = new HashSet<string>(StringComparer.Ordinal);
        var isGlob = Filter.Contains('*', StringComparison.Ordinal);

        var paths = _main.Flattener.Flatten(Tier.Id, Editor.Working).Paths
            .Union(_main.Flattener.Flatten(Tier.Id, Editor.Original).Paths, StringComparer.Ordinal);

        foreach (var path in paths)
        {
            var hit = isGlob
                ? PathGlob.IsMatch(path, Filter)
                : path.Contains(Filter, StringComparison.OrdinalIgnoreCase);

            if (!hit)
            {
                continue;
            }

            keep.Add(path);
            foreach (var ancestor in ConfigPath.Ancestors(path))
            {
                keep.Add(ancestor);
            }
        }

        return keep;
    }

    private void Emit(JsonNode? node, string path, string tierId, int depth, HashSet<string>? matches)
    {
        // The root row, so "replace the whole document" is reachable from the tree rather than
        // being a separate mode.
        Nodes.Add(new JsonNodeVm
        {
            Name = tierId,
            Path = string.Empty,
            Depth = 0,
            IsContainer = true,
            LeafCount = Tier?.Flat.Count ?? 0,
            Preview = "(whole document)",
            ContainsSecret = true,
            Change = KindOf(string.Empty),
            IsExpanded = !Collapsed.Contains(string.Empty),
        });

        if (Collapsed.Contains(string.Empty))
        {
            return;
        }

        // A document is not always an object. A banner list or a service catalogue is a JSON array
        // at the root, and this used to walk it as an object, find nothing, and render a hierarchy
        // with one row in it - the one shape of document where the tree said nothing at all.
        if (node is JsonArray rootArray)
        {
            EmitElements(rootArray, path, depth + 1, matches, insideRemoved: false);
            return;
        }

        EmitChildren(node, Editor!.Original, path, depth + 1, matches, insideRemoved: false);
    }

    /// <summary>
    /// Which nodes are collapsed, which is a different question while a filter is on.
    ///
    /// <para>
    /// A filtered tree opens expanded, because a match hidden inside a collapsed parent is a filter
    /// that lied about what it found. That used to be done by ignoring collapse state entirely,
    /// which made the expander dead for as long as a search was in the box - and a search that finds
    /// two hundred rows is exactly when collapsing a section is worth doing. So the filtered view
    /// gets its own set instead: empty by default, so it still opens expanded, and emptied again
    /// whenever the filter changes, because it describes a tree that no longer exists.
    /// </para>
    /// </summary>
    private HashSet<string> Collapsed => IsFiltering ? _collapsedWhileFiltering : _collapsed;

    private bool IsFiltering => Filter.Length > 0 || ShowChangedOnly;

    private readonly HashSet<string> _collapsedWhileFiltering = new(StringComparer.Ordinal);

    /// <summary>
    /// Walks the edited tree and the opened one together.
    ///
    /// <para>
    /// A key the opened document has and the edited one does not is not simply gone: it is a pending
    /// removal, and until the file is saved it is still undoable. Dropping it out of the tree would
    /// make the one edit you cannot see also the one you cannot take back, so it stays as a
    /// tombstone — rendered from the opened document, struck through, and restorable.
    /// </para>
    /// </summary>
    private void EmitChildren(
        JsonNode? working,
        JsonNode? original,
        string path,
        int depth,
        HashSet<string>? matches,
        bool insideRemoved)
    {
        var live = working as JsonObject;
        var was = original as JsonObject;

        if (live is null && was is null)
        {
            return;
        }

        var keys = (live?.Select(p => p.Key) ?? [])
            .Union(was?.Select(p => p.Key) ?? [], StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        foreach (var key in keys)
        {
            var childPath = ConfigPath.Child(path, key);

            if (matches is not null && !matches.Contains(childPath))
            {
                continue;
            }

            // TryGetPropertyValue rather than the indexer: a key holding JSON null is present, and
            // reading it as absent would put a tombstone over a live setting.
            var inLive = live is not null && live.TryGetPropertyValue(key, out var liveChild);
            var inWas = was is not null && was.TryGetPropertyValue(key, out var wasChild);

            liveChild = inLive ? live![key] : null;
            wasChild = inWas ? was![key] : null;

            var removed = insideRemoved || (!inLive && inWas);
            var shown = removed ? wasChild : liveChild;

            var isContainer = IsContainer(childPath, shown);
            var expanded = isContainer && !Collapsed.Contains(childPath);

            if (removed)
            {
                _removedPaths.Add(childPath);
            }

            Nodes.Add(new JsonNodeVm
            {
                Name = key,
                Path = childPath,
                Depth = depth,
                IsContainer = isContainer,
                IsScalarArray = !isContainer && shown is JsonArray,
                LeafCount = isContainer ? CountLeaves(shown) : (shown as JsonArray)?.Count ?? 0,
                Preview = removed ? "(removed)" : PreviewOf(childPath, shown),
                ContainsSecret = ContainsSecret(childPath, shown),
                Change = KindOf(childPath),
                IsExpanded = expanded,
            });

            if (expanded && shown is JsonObject)
            {
                EmitChildren(
                    removed ? null : liveChild,
                    wasChild,
                    childPath,
                    depth + 1,
                    matches,
                    removed);
            }
            else if (expanded && shown is JsonArray array)
            {
                EmitElements(array, childPath, depth + 1, matches, removed);
            }
        }
    }

    /// <summary>
    /// Whether a value gets an expander, and children, in the hierarchy.
    ///
    /// <para>
    /// An object always does. An array does only when the flattener splits it into elements — which is
    /// the same question <see cref="ArrayStrategies.IsSingleLeaf"/> answers for the flattener itself,
    /// asked here so the two cannot drift apart. A declared <c>stringSet</c> such as a Couchbase
    /// <c>Scopes</c> list is one leaf everywhere else in the app, so it is one row here too, showing
    /// its members as text rather than expanding into a row per string that no other tab has.
    /// </para>
    ///
    /// <para>
    /// Arrays of objects are untouched: <c>Serilog:WriteTo</c> still expands, because the flattener
    /// still produces a leaf path per sink and the tree still has somewhere to send you.
    /// </para>
    /// </summary>
    private bool IsContainer(string path, JsonNode? value) => value switch
    {
        JsonObject => true,
        JsonArray array => !_arrays.IsSingleLeaf(path, array),
        _ => false,
    };

    /// <summary>
    /// One row per array element.
    ///
    /// <para>
    /// The tree used to stop at an array and show only <c>[12]</c>, which meant the only way to see
    /// what was in one was to select it and read the whole thing as text — for the arrays in these
    /// documents, several hundred lines of it. Everything else in the app already addresses these
    /// elements: the flattener produces a leaf path for each, the grid has a row for each, and
    /// <see cref="JsonNavigator"/> resolves both path forms. The hierarchy was the one place that
    /// did not.
    /// </para>
    ///
    /// <para>
    /// The paths are the flattener's, identity form included, so a row here and a row on the All
    /// tiers tab are the same path rather than two spellings of one.
    /// </para>
    /// </summary>
    private void EmitElements(JsonArray array, string path, int depth, HashSet<string>? matches, bool insideRemoved)
    {
        // Only a changed array can hold a changed element, so an untouched one skips the comparison
        // rather than serializing every element to prove nothing happened.
        var arrayChanged = !insideRemoved && KindOf(path) != NodeChange.None;
        var identityField = _arrays.For(path) is { Kind: ArrayKind.KeyedObjects } keyed ? keyed.IdentityField : null;

        for (var i = 0; i < array.Count; i++)
        {
            var element = array[i];
            var childPath = ElementPath(path, element, i, identityField);

            if (matches is not null && !matches.Contains(childPath))
            {
                continue;
            }

            var isContainer = IsContainer(childPath, element);
            var expanded = isContainer && !Collapsed.Contains(childPath);

            if (insideRemoved)
            {
                _removedPaths.Add(childPath);
            }

            Nodes.Add(new JsonNodeVm
            {
                Name = childPath[path.Length..],
                Path = childPath,
                Depth = depth,
                IsContainer = isContainer,
                IsScalarArray = !isContainer && element is JsonArray,
                LeafCount = isContainer ? CountLeaves(element) : (element as JsonArray)?.Count ?? 0,
                Preview = insideRemoved ? "(removed)" : ElementPreview(childPath, element),
                ContainsSecret = ContainsSecret(childPath, element),
                Change = insideRemoved ? NodeChange.Removed : ElementChange(childPath, arrayChanged, isContainer),
                IsExpanded = expanded,
            });

            if (!expanded)
            {
                continue;
            }

            if (element is JsonObject)
            {
                EmitChildren(element, Editor!.FindOriginal(childPath), childPath, depth + 1, matches, insideRemoved);
            }
            else if (element is JsonArray nested)
            {
                EmitElements(nested, childPath, depth + 1, matches, insideRemoved);
            }
        }
    }

    /// <summary>
    /// The flattener's name for an element: by identity where the array declares one, by position
    /// otherwise. The identity form is what makes a mark survive an insertion above it.
    /// </summary>
    private static string ElementPath(string path, JsonNode? element, int index, string? identityField)
    {
        if (identityField is not null &&
            element is JsonObject item &&
            item[identityField] is JsonValue value &&
            value.TryGetValue<string>(out var id))
        {
            return ConfigPath.Element(path, identityField, id);
        }

        return $"{path}[{index}]";
    }

    /// <summary>
    /// What happened to one element, compared against the document as opened.
    ///
    /// <para>
    /// <see cref="DocumentEditor.ChangeKinds"/> compares an array whole — an array's elements are not
    /// separately addressable there, so "the array changed" is the finest true statement it makes.
    /// The tree can be finer because it has resolved the element already, so this asks the narrower
    /// question directly. Under an index-named array an insertion still marks everything after it,
    /// which is the same thing the grid reports and what a strategy in arrays.json exists to fix.
    /// </para>
    /// </summary>
    private NodeChange ElementChange(string path, bool arrayChanged, bool isContainer)
    {
        if (!arrayChanged || Editor is null)
        {
            return NodeChange.None;
        }

        var was = Editor.FindOriginal(path);
        var now = Editor.Find(path);

        if (was is null)
        {
            return now is null ? NodeChange.None : NodeChange.Added;
        }

        var before = OrdinalJsonWriter.SerializeToText(was);
        var after = now is null ? string.Empty : OrdinalJsonWriter.SerializeToText(now);

        if (before.Equals(after, StringComparison.Ordinal))
        {
            return NodeChange.None;
        }

        // A container that still exists on both sides holds the change rather than being it, which
        // is the same distinction the object walk draws.
        return isContainer ? NodeChange.Mixed : NodeChange.Edited;
    }

    /// <summary>
    /// A one-line hint for an element, since <c>[0]</c> on its own says nothing about which one it
    /// is. The first short string field usually identifies it — <c>code</c>, <c>name</c>, <c>title</c>
    /// — and a scalar element is simply its own value.
    /// </summary>
    private string ElementPreview(string path, JsonNode? element)
    {
        if (element is JsonArray nested)
        {
            return $"[{nested.Count}]";
        }

        if (element is not JsonObject item)
        {
            return PreviewOf(path, element);
        }

        foreach (var (key, value) in item)
        {
            if (value is JsonValue scalar &&
                scalar.TryGetValue<string>(out var text) &&
                text.Length is > 0 and <= 40)
            {
                return _main.Classifier.Classify(ConfigPath.Child(path, key), text) == ValueClass.Secret
                    ? $"{key}: {SecretMasker.Describe(text)}"
                    : $"{key}: {text}";
            }
        }

        return $"{item.Count} keys";
    }

    private static int CountLeaves(JsonNode? node) => node switch
    {
        JsonObject o => o.Sum(p => Math.Max(1, CountLeaves(p.Value))),
        JsonArray a => Math.Max(1, a.Sum(CountLeaves)),
        _ => 1,
    };

    private string PreviewOf(string path, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject:
                return string.Empty;

            // An array of objects is still a structure: its rows are below it, so the preview only
            // has to say how many there are.
            case JsonArray objects when !_arrays.IsSingleLeaf(path, objects):
                return $"[{objects.Count}]";

            case JsonArray scalars:
                return ScalarArrayPreview(path, scalars);
        }

        var value = ScalarText(node);

        return _main.Classifier.Classify(path, value) == ValueClass.Secret
            ? SecretMasker.Describe(value)
            : value;
    }

    /// <summary>
    /// What a collapsed array shows on its row: enough of the list to recognise it, and how much is
    /// left. "[5]" said only that there were five of something, which is the one thing the row's own
    /// item count already says.
    /// </summary>
    private string ScalarArrayPreview(string path, JsonArray array)
    {
        var members = ArrayStrategies.ScalarMembers(array);

        if (members is null || members.Count == 0)
        {
            return "[]";
        }

        // A list of secrets is described, never shown - the same rule a secret scalar gets, and the
        // reason this asks the classifier rather than just joining the members.
        var joined = string.Join(",", members);
        if (_main.Classifier.Classify(path, joined) == ValueClass.Secret)
        {
            return SecretMasker.Describe(joined);
        }

        const int shown = 2;
        const int width = 26;

        var head = members.Take(shown).Select(m => m.Length > width ? m[..width] + "…" : m);
        var rest = members.Count - Math.Min(shown, members.Count);

        return rest == 0
            ? $"[{string.Join(", ", head)}]"
            : $"[{string.Join(", ", head)}, +{rest} more]";
    }

    private bool ContainsSecret(string path, JsonNode? node)
    {
        if (node is JsonObject or JsonArray)
        {
            return Tier is not null &&
                   Tier.Flat.Subtree(path).Any(l => l.Class == ValueClass.Secret);
        }

        return _main.Classifier.Classify(path, ScalarText(node)) == ValueClass.Secret;
    }

    /// <summary>
    /// A scalar's text, the same way the flattener reads it. A JSON null is a genuine null
    /// <see cref="JsonNode"/> rather than a node holding null, so it has to be handled before
    /// anything tries to read a value out of it.
    /// </summary>
    private static string ScalarText(JsonNode? node) =>
        node is null ? "null" : Loading.Flattener.ReadValue(node).Value;
}
