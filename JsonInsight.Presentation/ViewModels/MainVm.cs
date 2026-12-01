using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JsonInsight.Classify;
using JsonInsight.Diff;
using JsonInsight.Editing;
using JsonInsight.Loading;
using JsonInsight.Model;
using JsonInsight.Sources;
using JsonInsight.Platform;
using JsonInsight.Vault;

namespace JsonInsight.ViewModels;

/// <summary>
/// What <see cref="MainVm.AdoptSavedSourcesAsync"/> did, or why it stopped.
/// </summary>
/// <param name="Adopted">True when the tabs were rebuilt around the saved sources.</param>
/// <param name="Message">One sentence for the Sources tab's status line. Empty when there is nothing to say.</param>
/// <param name="AtRisk">
/// The tiers holding unsaved changes that the rebuild would discard. Non-empty only when it stopped to
/// ask — a second call with <c>discardEdits: true</c> goes ahead.
/// </param>
public sealed record SourcesAdopted(bool Adopted, string Message, IReadOnlyList<string> AtRisk);

public sealed partial class MainVm : ObservableObject
{
    /// <summary>
    /// Set false by the test harness. Startup must not depend on a network, a token, or a Vault that
    /// happens to be up, and a test that quietly reached production Vault would be worse than one
    /// that failed. Null means "whatever appsettings.json says", which is what the app itself passes.
    /// </summary>
    private readonly bool? _vaultAtStartup;

    /// <summary>Problems from the file-load stage, kept so a Vault refresh can rebuild the list without losing them.</summary>
    private readonly List<string> _loadProblems = [];

    /// <summary>
    /// Always the root now, and kept only because <see cref="DocumentTiers"/> still takes one.
    ///
    /// <para>
    /// A tier used to be an environment root plus one app-wide document appended to it, and this was
    /// that document. Each source now names its own whole path — see
    /// <see cref="VaultConnection.SecretPath"/> — so there is nothing left to append and nothing to
    /// switch between. <see cref="DocumentTiers.For"/> returns the catalog untouched for the root,
    /// which is what makes leaving the call in place cost nothing.
    /// </para>
    /// </summary>
    private static readonly ConfigDocument Document = ConfigDocument.Root;

    /// <summary>
    /// Everything the app has said, kept rather than overwritten. See <see cref="LogVm"/> for why
    /// this is a tab and not the banner it replaced.
    /// </summary>
    public LogVm Log { get; } = new();

    [ObservableProperty]
    private string _status = "Loading…";

    /// <summary>
    /// True while any Vault read is in flight — the startup one included.
    ///
    /// <para>
    /// It lives here rather than on the All tiers tab because both reads have to raise it. The
    /// startup read went through this class directly and never touched the tab's own flag, so the
    /// one read nobody asked for was also the only one that gave no sign it was happening.
    /// </para>
    /// </summary>
    [ObservableProperty]
    private bool _vaultBusy;

    /// <summary>
    /// Where the tiers on screen came from, in one line, said whether or not anything went wrong.
    ///
    /// <para>
    /// Only failures used to be reported, which left "it worked" and "nothing happened yet" looking
    /// identical — and made the only visible Vault message a red one, at startup, about a read the
    /// user had not asked for.
    /// </para>
    /// </summary>
    [ObservableProperty]
    private string _vaultNote = string.Empty;

    [ObservableProperty]
    private bool _vaultNoteIsGood = true;

    [ObservableProperty]
    private TiersVm? _tiers;

    [ObservableProperty]
    private RawDiffVm? _rawDiff;

    [ObservableProperty]
    private JsonCompareVm? _jsonCompare;

    [ObservableProperty]
    private JsonEditorVm? _jsonEditor;

    /// <summary>
    /// Something asked for the Tier editor to be shown — the All tiers grid's History, so far. Which
    /// tab is showing belongs to the host, so the host listens and switches.
    /// </summary>
    public event EventHandler? EditorRequested;

    /// <summary>
    /// Opens the history of one key on one tier in the Tier editor, and asks the host to show it.
    /// A read-only Vault query, made now because it was asked for.
    /// </summary>
    public void ShowHistory(string tierId, string path)
    {
        if (JsonEditor is not { } editor)
        {
            return;
        }

        editor.ShowHistoryAt(tierId, path);
        EditorRequested?.Invoke(this, EventArgs.Empty);
    }

    [ObservableProperty]
    private VaultVm? _vault;

    /// <summary>
    /// Which project is open, or empty when the projects screen is showing instead of the tabs.
    ///
    /// <para>
    /// It is a name rather than an object because that is what everything else needs it for: the
    /// Sources tab saves <em>into</em> it, and the workspace is keyed by it. The project's contents
    /// reach the app the same way they always did — through
    /// <see cref="VaultSettingsStore.Load"/>, which now hands back whichever one this names.
    /// </para>
    /// </summary>
    [ObservableProperty]
    private string _activeProject = string.Empty;

    /// <summary>The projects screen. Always present; whether it is what you see is <see cref="HasProjectOpen"/>.</summary>
    [ObservableProperty]
    private ProjectsVm? _projects;

    public bool HasProjectOpen => !string.IsNullOrWhiteSpace(ActiveProject);

    /// <summary>
    /// True while the projects list is being looked at rather than a project worked in. Separate from
    /// <see cref="HasProjectOpen"/> so that going to the list and coming back is free: the tiers, the
    /// queued edits and the tab you were on are all still there, because nothing was closed. Only
    /// opening a <em>different</em> project throws that away, and it has to.
    /// </summary>
    [ObservableProperty]
    private bool _showingProjects;

    /// <summary>Whether the projects screen is what fills the window, rather than the tabs.</summary>
    public bool ShowingProjectList => ShowingProjects || !HasProjectOpen;

    partial void OnActiveProjectChanged(string value)
    {
        OnPropertyChanged(nameof(HasProjectOpen));
        OnPropertyChanged(nameof(ShowingProjectList));
        OnPropertyChanged(nameof(ProjectChip));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(DocumentCaption));
    }

    partial void OnShowingProjectsChanged(bool value) => OnPropertyChanged(nameof(ShowingProjectList));

    public ObservableCollection<string> Problems { get; } = [];

    public ObservableCollection<TierDocument> Documents { get; } = [];

    /// <summary>
    /// Which of the loaded sources the All tiers grid compares — the ones ticked <b>ON</b>, capped at
    /// four. Empty means "all of them", which is the case before an active set has ever been saved
    /// and the case a seeded test runs in.
    ///
    /// <para>
    /// With an active set saved, this and <see cref="Documents"/> name the same sources: only what is
    /// ticked is read — see <see cref="SourceCatalog.Build"/>. They can differ for a seeded test, and
    /// for a source loaded from its row before Apply has rebuilt the tabs.
    /// </para>
    /// </summary>
    public IReadOnlyList<string> Compared { get; private set; } = [];

    /// <summary>
    /// Why Pull is off, or null when it may be pressed. See <see cref="SourceCatalog.Incomplete"/> —
    /// the one arrangement that blocks it is an environment ticked ON with nothing behind it.
    /// </summary>
    [ObservableProperty]
    private string? _pullBlocked;

    /// <summary>Whether a read may be attempted at all — what the Pull button binds to.</summary>
    public bool CanPull => !VaultBusy && PullBlocked is null && HasProjectOpen;

    partial void OnPullBlockedChanged(string? value) => OnPropertyChanged(nameof(CanPull));

    partial void OnVaultBusyChanged(bool value) => OnPropertyChanged(nameof(CanPull));

    /// <summary>
    /// Re-reads the settings to work out whether a read may be attempted. Called on load and again
    /// whenever the Sources tab saves, so ticking the last unconfigured environment off turns Pull
    /// back on without a full reload.
    /// </summary>
    public void RefreshPullState()
    {
        if (!HasProjectOpen)
        {
            PullBlocked = null;
            return;
        }

        var (settings, _) = VaultSettingsStore.Load();
        PullBlocked = SourceCatalog.Incomplete(settings);
    }

    /// <summary>
    /// The tiers Vault could not serve. They keep their column and say so rather than dropping out
    /// of the comparison: "I could not read beta" and "there is no beta" are different sentences,
    /// and the second one is a lie told at exactly the moment it matters.
    /// </summary>
    public ObservableCollection<TierUnavailable> Unavailable { get; } = [];

    // The batched change set used to live here: a queue of key edits that existed nowhere else until
    // they were pushed, so the grid went on showing the old values and the Tier editor never saw them
    // at all. Edits land in the tier's own in-memory document now — see Store.

    /// <summary>
    /// The app's in-memory documents — one editor per tier, shared by every tab.
    ///
    /// <para>
    /// Held here rather than on the Tier editor because it is not that tab's private state: an edit
    /// made there is what the All tiers grid, the Text diff and a push all read afterwards. It also
    /// has to outlive <see cref="BuildTabs"/>, which replaces the Tier editor view model on every
    /// pull and every per-source load — that used to take the only copy of an in-progress edit with
    /// it, without saying so.
    /// </para>
    /// </summary>
    public DocumentStore Store { get; private set; } = null!;

    /// <summary>Whether anything is held in memory that no source has been told about yet.</summary>
    public bool HasUnsavedChanges => Store.ModifiedTiers.Count > 0;

    /// <summary>What the top bar's push button says it would write, or why it is off.</summary>
    public string UnsavedSummary
    {
        get
        {
            var tiers = Store.ModifiedTiers;

            if (tiers.Count == 0)
            {
                return "Nothing has been changed yet. Edits made here are held in memory until you push them.";
            }

            var undecided = tiers.Where(Store.HasConflicts).ToList();

            return $"Review and write the unsaved changes on {string.Join(", ", tiers)}. " +
                   "Each tier is confirmed against what its source holds at that moment." +
                   (undecided.Count == 0
                       ? string.Empty
                       : $" {string.Join(", ", undecided)} {(undecided.Count == 1 ? "has" : "have")} keys " +
                         "changed both here and at the source, waiting for a choice.");
        }
    }

    /// <summary>
    /// What to ask before the window closes, or null when it may simply close.
    ///
    /// <para>
    /// Nothing is kept on disk, by design, so closing the window is the one act that loses an edit
    /// for good — and both windows used to do it without a word. Both hosts ask this and show it in
    /// their own message box; the wording is here so they cannot drift apart.
    /// </para>
    /// </summary>
    public string? CloseWarning
    {
        get
        {
            var tiers = Store?.ModifiedTiers ?? [];

            return tiers.Count == 0
                ? null
                : $"{string.Join(", ", tiers)} {(tiers.Count == 1 ? "has" : "have")} changes that have not " +
                  "been pushed. They exist only in this window and are lost when it closes.\n\nClose anyway?";
        }
    }

    /// <summary>
    /// Re-asks whether anything is unsaved. Called by whatever touches the store, so the top bar's
    /// push button lights up as an edit is made rather than at the next tab switch.
    /// </summary>
    public void NoteUnsavedChanged()
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(UnsavedSummary));
    }

    public string ContentRoot { get; private set; } = string.Empty;

    private Flattener? _flattener;
    private AliasSet? _aliases;
    private Classifier? _classifier;
    private TiersConfig? _tiersConfig;
    private TierLoader? _loader;

    public MainVm(bool? vaultAtStartup = null)
    {
        _vaultAtStartup = vaultAtStartup;

        var (workspace, _) = VaultSettingsStore.LoadWorkspace();
        Projects = new ProjectsVm(this);

        // Before either branch: opening a project clears the document store, and the store does not
        // exist until the engine does. With "Always open the last project" ticked this ran after
        // that branch, so the app threw on a null store before its window ever appeared — and in the
        // Photino app, where this object is built by the service container, the box could not be
        // unticked again because every attempt to build it threw the same way.
        InitializeEngine();

        // Opening on the list is the default, and it is the reason nothing is read from Vault until a
        // project is picked: the app used to fire a read on launch that nobody asked for, and with
        // more than one project that read would also have been against whichever secrets happened to
        // be last. "Always open the last project" is the opt-out for people who only have one.
        if (workspace.AlwaysOpenLastProject && workspace.Projects.ContainsKey(workspace.ActiveProject))
        {
            OpenProject(workspace.ActiveProject);
            return;
        }

        // The empty tabs exist either way, so the window is whole the moment it opens and picking a
        // project is a load rather than a construction.
        BuildTabs([]);
        Status = workspace.Projects.Count == 0
            ? "No projects yet. Create one to choose where its dev, stage, beta and prod come from."
            : "Choose a project.";
    }

    /// <summary>
    /// Opens a project: it becomes the active one, its document becomes the one on screen, and every
    /// tab is rebuilt around its sources. Stamped as recently opened, which is the order the projects
    /// screen lists them in.
    /// </summary>
    public void OpenProject(string name)
    {
        var (workspace, _) = VaultSettingsStore.LoadWorkspace();

        if (!workspace.Projects.TryGetValue(name, out var project))
        {
            Status = $"There is no project called '{name}'.";
            return;
        }

        // Already in it and merely looking at the list: go back to it rather than reloading. A reload
        // would drop the queued edits and the tab you were on to arrive exactly where you started.
        if (ShowingProjects && name.Equals(ActiveProject, StringComparison.OrdinalIgnoreCase))
        {
            ShowingProjects = false;
            return;
        }

        // A different project is a different set of secrets, so nothing that belongs to this one may
        // survive the move — least of all edits made against tiers that are about to be replaced.
        Store.Clear();

        workspace.ActiveProject = name;
        project.LastOpenedUtc = DateTimeOffset.UtcNow;

        try
        {
            VaultSettingsStore.SaveWorkspace(workspace);
        }
        catch (Exception ex)
        {
            // Not fatal: what this write records is which project was last open and when. Refusing to
            // open it because that could not be noted down would be the wrong way round.
            _loadProblems.Add($"Could not record '{name}' as the open project: {ex.Message}");
        }

        ActiveProject = name;
        ShowingProjects = false;
        Comparing = project.Describe();
        Reload();
    }

    /// <summary>
    /// Shows the projects list over the top of whatever is open. Nothing is closed and nothing is
    /// discarded — see <see cref="ShowingProjects"/> — so this is safe to press to go and look.
    /// </summary>
    [RelayCommand]
    public void ShowProjectList()
    {
        Projects?.Refresh();
        ShowingProjects = true;
    }

    /// <summary>Back to the project that is still open behind the list.</summary>
    [RelayCommand]
    public void BackToProject() => ShowingProjects = false;

    /// <summary>
    /// Closes the open project without opening another — what happens when the one you were in is
    /// deleted, so the window is not left showing tiers that no longer belong to anything.
    /// </summary>
    public void CloseProject()
    {
        ActiveProject = string.Empty;
        ShowingProjects = false;
        Store.Clear();
        Compared = [];
        PullBlocked = null;

        Documents.Clear();
        Unavailable.Clear();
        _loadProblems.Clear();
        Problems.Clear();

        BuildTabs([]);
        Projects?.Refresh();

        VaultNote = string.Empty;
        Status = "Choose a project.";
    }

    private string _comparing = string.Empty;

    /// <summary>
    /// What the open project compares, in as few words as it can be said — usually the file name every
    /// active source ends in. Derived from the sources rather than stored, because with each row
    /// naming its own whole path there is no single document to store.
    ///
    /// <para>
    /// Nothing binds this: what the views show is <see cref="DocumentCaption"/>, which reads it. So it
    /// is a plain property rather than an observable one, and the setter raises the caption's
    /// notification itself — that is the notification that has to survive, not one for this.
    /// </para>
    /// </summary>
    public string Comparing
    {
        get => _comparing;
        set
        {
            if (string.Equals(_comparing, value, StringComparison.Ordinal))
            {
                return;
            }

            _comparing = value;
            OnPropertyChanged(nameof(DocumentCaption));
        }
    }

    /// <summary>
    /// The open project's name, shown as a chip <em>beside</em> the app's name rather than in place of
    /// it.
    ///
    /// <para>
    /// Both belong there. Which project is open decides which secrets every tab reads — and on the
    /// Sources tab, where the rows look much the same from one project to the next, it is the only
    /// thing that says which set of them you are editing. But a project here is often named after a
    /// file (<c>config.json</c>, <c>content.json</c>), so putting it where the title goes reads as the
    /// app having been renamed to a file. The app is JsonInsight; the chip says what it is open on.
    /// </para>
    /// </summary>
    public string ProjectChip => ActiveProject;

    /// <summary>
    /// The build, beside the app's name in both headers. Constant for the life of the process, and
    /// surfaced here rather than read from the views so the two front ends cannot drift into showing
    /// it two different ways. <see cref="JsonInsight.Platform.AppVersion"/> says where the number
    /// comes from.
    ///
    /// <para>
    /// It earns its place on a screen this dense because of what this app does: it pushes
    /// configuration to Vault. When somebody reports that a promote wrote the wrong thing, the first
    /// question is which build did it, and "the one in the screenshot" is only an answer if the
    /// screenshot says.
    /// </para>
    /// </summary>
    public string AppVersionLabel => JsonInsight.Platform.AppVersion.Display;

    /// <inheritdoc cref="JsonInsight.Platform.AppVersion.Tooltip"/>
    public string AppVersionTooltip => JsonInsight.Platform.AppVersion.Tooltip;

    /// <summary>What the window is called, so the project is legible in the taskbar too.</summary>
    public string WindowTitle => HasProjectOpen ? $"{ActiveProject} — JsonInsight" : "JsonInsight";

    /// <summary>Under it: what this project compares, and how many tiers of it loaded.</summary>
    public string DocumentCaption
    {
        get
        {
            if (!HasProjectOpen)
            {
                return "no project open";
            }

            var what = Comparing.Length == 0 ? "JsonInsight" : Comparing;

            return Documents.Count switch
            {
                0 => $"{what} — nothing loaded yet",
                1 => $"{what} — 1 tier",
                var count => $"{what} — {count} tiers compared",
            };
        }
    }

    public Flattener Flattener => _flattener ??= new Flattener(ArrayStrategies.Load(), Classifier.Load());

    public Classifier Classifier => _classifier ??= Classifier.Load();

    /// <summary>
    /// Reads every tier from disk and builds the tabs, then — unless it is switched off — replaces
    /// the Vault-backed tiers with what Vault holds right now.
    ///
    /// <para>
    /// The local read stays synchronous and happens first on purpose. The window is usable the
    /// instant it opens, works with no network at all, and never blocks on a Vault that is slow to
    /// answer; the live values arrive a moment later and swap themselves in.
    /// </para>
    /// </summary>
    public void Reload() => Load(resetVaultTab: true);

    /// <param name="resetVaultTab">
    /// False when the load was triggered from the Sources tab itself. Rebuilding that tab under the
    /// hands of whoever just pressed a button on it would discard the address or token they had
    /// typed but not saved.
    /// </param>
    private void Load(bool resetVaultTab)
    {
        _loadProblems.Clear();
        Problems.Clear();
        Documents.Clear();
        Unavailable.Clear();

        // A reload is a deliberate "start again", so the tabs that hold their own state are dropped
        // and rebuilt. A Vault refresh, by contrast, keeps them — see BuildTabs.
        Tiers = null;
        JsonCompare = null;

        if (resetVaultTab)
        {
            Vault = null;
        }

        try
        {
            InitializeEngine();

            // No project, nothing to build a comparison out of. Stopping here rather than after the
            // catalog matters: the workspace still names whichever project was open last, so going on
            // would put that project's problems in the banner over the list of every project — a
            // complaint about something nobody has opened.
            if (!HasProjectOpen)
            {
                Compared = [];
                PullBlocked = null;
                BuildTabs([]);
                return;
            }

            // tiers.json describes the root document; every other one is the same environments read
            // from a path beneath the same secrets. Saved settings rather than the Sources tab's
            // current fields: what is compared should not depend on an edit nobody has committed.
            //
            // SourceCatalog.Build only overrides tiers.json once the Sources tab's active-set picker
            // has actually been used and saved — until then this is exactly TiersConfig.Load(), as it
            // has always been.
            var (settings, _) = VaultSettingsStore.Load();
            var (catalog, catalogProblems) = SourceCatalog.Build(settings, TiersConfig.Load());
            var (tiers, documentProblems) = DocumentTiers.For(catalog, settings, Document);
            _tiersConfig = tiers;
            Compared = SourceCatalog.Compared(settings, tiers);
            _loadProblems.AddRange(catalogProblems);
            _loadProblems.AddRange(documentProblems);

            PullBlocked = SourceCatalog.Incomplete(settings);

            // The tabs are built empty first so the window is usable immediately and the read has
            // somewhere to land. There is nothing on disk to fill them with: a tier is a Vault
            // secret, and until Vault answers, the honest thing to show is nothing.
            BuildTabs([]);

            // Nothing is read while a ticked environment names no source. The startup read follows
            // the same rule the Pull button does — one of them going ahead while the other refused
            // would mean the app quietly produced, unasked, exactly the comparison it will not
            // produce when asked.
            if (PullBlocked is { } blocked)
            {
                Status = "Nothing was read — a ticked environment has no source.";
                SetNote(false, blocked);
                return;
            }

            if (!ShouldReadVault())
            {
                Status = "Reading at startup is switched off, so no tier has been loaded.";
                SetNote(false,
                    "\"LoadTiersAtStartup\" is false, so nothing has been read. Press Pull from Vault or " +
                    "disk — nothing is cached, by design.");
                return;
            }

            Status = $"{ActiveProject} — reading from Vault or disk…";
            _ = RefreshFromVaultAsync(announce: true, atStartup: true);
        }
        catch (Exception ex)
        {
            Status = $"Load failed: {ex.Message}";
            _loadProblems.Add(ex.ToString());
            RepublishProblems();
        }
    }

    /// <summary>
    /// The parts that do not depend on a project: the config folder's rules and the objects built from
    /// them. Cheap, local, and needed before any project is open, since the tabs exist — empty —
    /// while the projects screen is showing.
    /// </summary>
    private void InitializeEngine()
    {
        ContentRoot = AppPaths.ContentRoot;
        OnPropertyChanged(nameof(ContentRoot));

        var arrays = ArrayStrategies.Load();
        _classifier = Classifier.Load();
        _aliases = AliasSet.Load();
        _loader = new TierLoader(arrays, _classifier);
        _flattener = new Flattener(arrays, _classifier);

        // A reload is "start again", so any editor still holding an edit against the documents being
        // replaced goes with them — and nothing has been read yet, which is what a null _readWith
        // means to the next save.
        Store = new DocumentStore(_flattener);
        _readWith = null;
    }

    /// <summary>
    /// Fills the tabs with documents that did not come from Vault.
    ///
    /// <para>
    /// The app never calls this. The test harness does, because a tier is a Vault secret and a test
    /// must not reach one — the same reason the constructor takes a switch for the startup read. It
    /// is the only way to get documents into this object without a network, and it is deliberately
    /// the only one.
    /// </para>
    /// </summary>
    /// <param name="compared">
    /// Which of them the All tiers grid compares, or null for all of them — the arrangement every
    /// test that does not care about the distinction runs in.
    /// </param>
    internal void Seed(
        IReadOnlyList<TierDocument> documents,
        IReadOnlyList<TierUnavailable>? unavailable = null,
        IReadOnlyList<string>? compared = null)
    {
        Compared = compared ?? [];
        BuildTabs(documents, unavailable);
        Status = $"{TierCount(documents.Count)} seeded for testing.";
    }

    private bool ShouldReadVault()
    {
        if (_vaultAtStartup is { } explicitChoice)
        {
            return explicitChoice;
        }

        var (settings, _) = VaultSettingsStore.Load();
        return settings.LoadTiersAtStartup;
    }

    /// <summary>
    /// Reads every tier again. Behind both the read the app performs when it opens and the pull
    /// button — they are the same operation, and the only difference is who asked for it.
    /// </summary>
    /// <param name="atStartup">
    /// Whether this read is the one the app performs when it opens rather than one someone asked
    /// for. It changes nothing about the read and everything about how a failure reads: "cannot
    /// reach Vault" is alarming when you did not press anything, and the answer to "why is it
    /// telling me this?" has to be in the message rather than in this README.
    /// </param>
    public async Task<TierRefreshReport?> RefreshFromVaultAsync(
        bool announce = false,
        bool atStartup = false)
    {
        if (_tiersConfig is null || _flattener is null)
        {
            return null;
        }

        var (settings, settingsProblems) = VaultSettingsStore.Load();

        // Re-asked here rather than trusted from load time: the Sources tab can have been saved since,
        // and this is the last point before anything is read.
        PullBlocked = SourceCatalog.Incomplete(settings);
        if (PullBlocked is { } blocked)
        {
            SetNote(false, blocked);
            return null;
        }

        VaultBusy = true;
        VaultNote = atStartup
            ? "Reading every source, as it does when it opens…"
            : "Reading every source…";
        VaultNoteIsGood = true;

        TierRefreshReport report;
        try
        {
            report = await new TierRefresher(_flattener)
                .RefreshAsync(_tiersConfig, settings)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Status = $"Refresh failed: {ex.Message}";
            _loadProblems.Add($"{Preamble(atStartup)}{ex.Message}");
            RepublishProblems();
            SetNote(false, $"The sources could not be read: {ex.Message}");
            return null;
        }
        finally
        {
            VaultBusy = false;
        }

        // A tier that has just been read again is a tier whose in-memory edits were made against a
        // document that no longer exists. They are carried over to the one that does — see
        // DocumentStore.Rebase — rather than dropped, which is what a pull used to cost.
        var carried = CarryEditsOver(report.Documents);

        // A tier that could not be read this time, and holds unsaved edits, keeps the document those
        // edits were made on. Replacing it with an UNAVAILABLE column would leave the edits in the
        // store with nothing on screen to show or push them, for as long as the source stayed down.
        var documents = report.Documents.ToList();
        var unavailable = report.Unavailable.ToList();

        foreach (var missing in report.Unavailable.Where(u => Store.IsModified(u.Id)))
        {
            if (Documents.FirstOrDefault(d => d.Id.Equals(missing.Id, StringComparison.OrdinalIgnoreCase)) is not { } held)
            {
                continue;
            }

            documents.Add(held);
            unavailable.Remove(missing);
            carried.Add($"{missing.Id} could not be read again, so it still shows {held.SourceBadge} " +
                        "with its unsaved changes.");
        }

        // Everything on screen now describes these settings, which is what the next save compares
        // against to work out which sources actually moved. See AdoptSavedSourcesAsync.
        _readWith = settings;

        BuildTabs(InCatalogOrder(Published(documents)), unavailable);

        Announce(carried);

        foreach (var problem in settingsProblems)
        {
            Problems.Add($"vault settings: {problem}");
        }

        // A tier that could not be read has no values at all — there is nothing to fall back on and
        // nothing to compare. That is a finding rather than a log line, so it goes in the banner.
        foreach (var failure in report.Failures)
        {
            Problems.Add($"{Preamble(atStartup)}{failure.TierId} could not be read, so it is not being " +
                         $"compared — {failure.Message}");
        }

        if (announce)
        {
            Status = $"{TierCount(report.Documents.Count)} — {report.Summary}";
        }

        // "Nothing was configured to read" is not a success, so it does not get the green tick — it
        // is the state where the answer to "is this live?" is no.
        SetNote(report.UnavailableCount == 0 && report.Lines.Count > 0, Describe(report, atStartup));

        return report;
    }

    /// <summary>
    /// The settings the documents on screen were read with, so the next save can tell which sources
    /// actually moved. Null before anything has been read, which makes every configured source new.
    /// </summary>
    private VaultSettings? _readWith;

    /// <summary>
    /// Takes up the sources as they have just been saved: rebuilds what is read and what is compared,
    /// reads whatever is new or has been repointed, and drops whatever is no longer configured.
    ///
    /// <para>
    /// What the Sources tab's <b>Apply</b> calls. Saving used to change the file and nothing else —
    /// the tabs went on comparing the set they were built from, and the only ways to catch them up
    /// were to restart the app or open another project and come back. Ticking a source is a statement
    /// about what you want to see, and the screen that shows it has to follow.
    /// </para>
    ///
    /// <para>
    /// Deliberately not a re-read of everything. A source nobody touched keeps the document it already
    /// had, unsaved edits included: unticking prod costs no request at all — it leaves every tab —
    /// and adding one local file reads exactly that file. Only a source that is new to the catalog, or that now points somewhere
    /// else, is read again — and it is those, plus any source that has left the catalog entirely,
    /// whose in-memory edits cannot survive, which is what <paramref name="discardEdits"/> is about.
    /// </para>
    /// </summary>
    /// <param name="discardEdits">
    /// False asks first: when the change would throw away unsaved edits, nothing is adopted and the
    /// tiers at risk come back in <see cref="SourcesAdopted.AtRisk"/>. True goes ahead — the second
    /// press, the same way Pull and Delete ask.
    /// </param>
    public async Task<SourcesAdopted> AdoptSavedSourcesAsync(bool discardEdits = false)
    {
        if (_flattener is null || !HasProjectOpen)
        {
            return new SourcesAdopted(false, string.Empty, []);
        }

        // Anything edited on a tab and not yet published belongs in the documents that are about to be
        // kept, or it would be re-flattened out of existence by the rebuild below.
        PublishEdits();

        var (settings, _) = VaultSettingsStore.Load();

        // The same rule the startup read and the Pull button follow: a source ticked ON with nothing
        // behind it would produce a comparison one column short of the one that was asked for, and
        // that arrives looking exactly like a successful one. So nothing is rebuilt until it is fixed
        // or unticked — but Pull goes off now, since this is the screen where it gets fixed.
        PullBlocked = SourceCatalog.Incomplete(settings);
        if (PullBlocked is { } blocked)
        {
            return new SourcesAdopted(false, $"{blocked} The other tabs are unchanged until that is settled.", []);
        }

        var (catalog, catalogProblems) = SourceCatalog.Build(settings, TiersConfig.Load());
        var (tiers, documentProblems) = DocumentTiers.For(catalog, settings, Document);

        var configured = tiers.Tiers.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = Documents.Select(d => d.Id)
            .Concat(Unavailable.Select(u => u.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Read again only where a read would answer differently: a source the app has never read, or
        // one whose connection has moved since it did.
        var stale = tiers.Tiers
            .Where(t => !known.Contains(t.Id) || !SameSource(_readWith?.Resolve(t.Id), settings.Resolve(t.Id)))
            .ToList();

        var dropped = Documents
            .Select(d => d.Id)
            .Concat(Unavailable.Select(u => u.Id))
            .Where(id => !configured.Contains(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var compared = SourceCatalog.Compared(settings, tiers);

        if (stale.Count == 0 && dropped.Count == 0 &&
            compared.SequenceEqual(Compared, StringComparer.OrdinalIgnoreCase))
        {
            // Nothing that is read or compared has moved — a restart endpoint was set, or a save was
            // pressed twice. Rebuilding the tabs anyway would cost the Tier editor its tree state and
            // the grid its expand/collapse for no change at all.
            _readWith = settings;
            _tiersConfig = tiers;
            return new SourcesAdopted(true, string.Empty, []);
        }

        var atRisk = dropped
            .Concat(stale.Select(t => t.Id))
            .Where(Store.IsModified)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (atRisk.Count > 0 && !discardEdits)
        {
            // Nothing has been changed yet — the catalog is still the one on screen — so this is a
            // question rather than a half-applied save.
            return new SourcesAdopted(
                false,
                $"{string.Join(", ", atRisk)} {(atRisk.Count == 1 ? "has" : "have")} unsaved changes against a " +
                "source that has just moved or gone, so the other tabs have not been rebuilt yet. " +
                "Push those first to keep them, or press Apply again to rebuild and throw them away.",
                atRisk);
        }

        _readWith = settings;
        _tiersConfig = tiers;
        Compared = compared;

        _loadProblems.Clear();
        _loadProblems.AddRange(catalogProblems);
        _loadProblems.AddRange(documentProblems);

        foreach (var id in dropped.Concat(stale.Select(t => t.Id)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // An edit against a source this project no longer reads, or no longer reads from the same
            // place, describes nothing that can be pushed. It goes with the document it was made on.
            Store.Drop(id);
        }

        var kept = Documents
            .Where(d => configured.Contains(d.Id) && stale.All(t => !t.Id.Equals(d.Id, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var keptUnavailable = Unavailable
            .Where(u => configured.Contains(u.Id) && stale.All(t => !t.Id.Equals(u.Id, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var read = string.Empty;
        if (stale.Count > 0)
        {
            VaultBusy = true;
            try
            {
                var report = await new TierRefresher(_flattener)
                    .RefreshAsync(new TiersConfig { Tiers = stale }, settings)
                    .ConfigureAwait(true);

                kept.AddRange(report.Documents);
                keptUnavailable.AddRange(report.Unavailable);
                read = report.Summary;

                // Into the load problems rather than straight onto the banner: BuildTabs republishes
                // that list from these, and anything added to it directly would be wiped a line later.
                _loadProblems.AddRange(report.Failures.Select(f =>
                    $"{f.TierId} could not be read, so it is not being compared — {f.Message}"));
            }
            catch (Exception ex)
            {
                _loadProblems.Add($"The changed sources could not be read: {ex.Message}");
                read = $"could not be read — {ex.Message}";
            }
            finally
            {
                VaultBusy = false;
            }
        }

        // Catalog order rather than "kept first, then read", so the columns stay dev, test/qa, stage,
        // beta, prod however the set was arrived at.
        var order = tiers.Tiers
            .Select((tier, index) => (tier.Id, index))
            .ToDictionary(pair => pair.Id, pair => pair.index, StringComparer.OrdinalIgnoreCase);

        BuildTabs(
            [.. kept.OrderBy(d => order.TryGetValue(d.Id, out var at) ? at : int.MaxValue)],
            [.. keptUnavailable.OrderBy(u => order.TryGetValue(u.Id, out var at) ? at : int.MaxValue)]);

        var message = Describe(stale, dropped, atRisk, read);
        Log.Info(message);
        return new SourcesAdopted(true, message, []);
    }

    /// <summary>What the rebuild did, for the Sources tab's status line.</summary>
    private string Describe(
        IReadOnlyList<TierDefinition> stale,
        IReadOnlyList<string> dropped,
        IReadOnlyList<string> discarded,
        string read)
    {
        var parts = new List<string>();

        if (stale.Count > 0)
        {
            parts.Add($"{string.Join(", ", stale.Select(t => t.Id))} read just now — {read}");
        }

        if (dropped.Count > 0)
        {
            parts.Add($"{string.Join(", ", dropped)} dropped — no source configured for " +
                      $"{(dropped.Count == 1 ? "it" : "them")} any more");
        }

        if (discarded.Count > 0)
        {
            parts.Add($"unsaved changes on {string.Join(", ", discarded)} discarded with the source they were made against");
        }

        var comparing = Compared.Count == 0
            ? "every configured source"
            : string.Join(", ", Compared);

        var head = $"The other tabs are comparing {comparing}.";
        return parts.Count == 0 ? head : $"{head} {string.Join("; ", parts)}.";
    }

    /// <summary>
    /// Whether two connections would read the same thing. Everything a read depends on is compared and
    /// nothing else: the restart endpoint is not part of it, which is what keeps closing the restart
    /// dialog from re-reading four secrets. A null left side is "never read", which makes it different
    /// from anything.
    /// </summary>
    private static bool SameSource(VaultConnection? before, VaultConnection now) =>
        before is not null &&
        before.Kind == now.Kind &&
        before.AllowInsecureTls == now.AllowInsecureTls &&
        string.Equals(before.SecretPath, now.SecretPath, StringComparison.Ordinal) &&
        string.Equals(before.LocalFilePath, now.LocalFilePath, StringComparison.Ordinal) &&
        string.Equals(before.Address, now.Address, StringComparison.Ordinal) &&
        string.Equals(before.Namespace, now.Namespace, StringComparison.Ordinal) &&
        string.Equals(before.Token, now.Token, StringComparison.Ordinal);

    /// <summary>
    /// What a failure line opens with. At startup it has to answer the question nobody asked out
    /// loud: why is this app telling me it could not reach a server I never asked it to contact.
    /// </summary>
    private static string Preamble(bool atStartup) => atStartup
        ? "JsonInsight reads every source when it opens, and could not this time — set \"LoadTiersAtStartup\": false in appsettings.json to stop it trying. "
        : string.Empty;

    private string Describe(TierRefreshReport report, bool atStartup)
    {
        var when = atStartup ? "on opening" : "just now";

        if (report.Lines.Count == 0)
        {
            return "No tier has a source configured, so nothing was read.";
        }

        if (report.UnavailableCount == 0)
        {
            return $"All {report.RefreshedCount} tiers read {when}. These values are live — they are what " +
                   "their sources hold right now, and nothing here is a copy.";
        }

        return $"{report.RefreshedCount} of {report.Lines.Count} tiers read {when}. " +
               $"{report.UnavailableCount} could not be read and {(report.UnavailableCount == 1 ? "is" : "are")} " +
               "not being compared — see below.";
    }

    private void SetNote(bool good, string note)
    {
        VaultNoteIsGood = good;
        VaultNote = note;
        Log.Add(good ? LogLevel.Info : LogLevel.Warning, note);
    }

    /// <summary>
    /// Every status line also lands in the log. The status bar holds one line and is overwritten by
    /// the next thing that happens, which is fine while you are watching it and useless afterwards —
    /// "what did it say before I pressed that?" is exactly the question the Logs tab exists to answer.
    /// </summary>
    partial void OnStatusChanged(string value) => Log.Info(value);

    private static string TierCount(int count) => count == 1 ? "1 tier" : $"{count} tiers";

    /// <summary>
    /// Rebuilds the tabs around a document set. The All tiers tab is refreshed in place rather than
    /// replaced, so a filter, a chosen section and the expand/collapse state all survive a Vault
    /// refresh — losing them on every pull would make the pull button annoying enough not to press.
    /// </summary>
    /// <summary>
    /// Puts one freshly-read source into the comparison and leaves every other document as it was.
    ///
    /// <para>
    /// What the per-row <b>Load</b> on the Sources tab calls. Pull reads everything, which is the
    /// wrong size of act when one row's path was just corrected and the other three are fine — and on
    /// four Vault servers it is also three network round trips nobody asked for.
    /// </para>
    ///
    /// <para>
    /// The document is merged in the catalog's order rather than appended, so loading dev after prod
    /// does not put dev in the last column. Like Pull, this rebuilds the Tier editor around the new
    /// document set. Unsaved edits on the adopted tier are carried over to the new copy.
    /// </para>
    /// </summary>
    /// <returns>What happened to that tier's unsaved edits, or null when it had none.</returns>
    public RebaseOutcome? AdoptDocument(TierDocument document)
    {
        // Freshly read, so anything edited against the copy it replaces is carried over to this one.
        var outcome = Store.Rebase(document);

        var merged = Documents.ToList();
        var at = merged.FindIndex(d => d.Id.Equals(document.Id, StringComparison.OrdinalIgnoreCase));

        if (at >= 0)
        {
            merged[at] = document;
        }
        else
        {
            merged.Add(document);
        }

        // It loaded, so whatever it was previously unavailable for no longer applies.
        var unavailable = Unavailable
            .Where(u => !u.Id.Equals(document.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        BuildTabs(InCatalogOrder(Published(merged)), unavailable);

        if (outcome is not null)
        {
            Announce([outcome.Summary]);
        }

        return outcome;
    }

    /// <summary>
    /// What the last fresh read did with unsaved edits, one line per tier that had any. Empty when
    /// nothing was unsaved. The Pull report shows it under the per-tier lines.
    /// </summary>
    public IReadOnlyList<string> CarriedOver { get; private set; } = [];

    /// <summary>Re-applies each tier's unsaved edits onto its freshly read copy, and says what came of it.</summary>
    private List<string> CarryEditsOver(IEnumerable<TierDocument> fresh) =>
        fresh.Select(Store.Rebase)
            .Where(outcome => outcome is not null)
            .Select(outcome => outcome!.Summary)
            .ToList();

    /// <summary>
    /// The documents with whatever the store holds for them published in: a tier whose edits were
    /// just carried over has to arrive on the tabs already showing them, or the grid would show the
    /// source's values beside a Push button that says there is something to push.
    /// </summary>
    private IReadOnlyList<TierDocument> Published(IReadOnlyList<TierDocument> documents) =>
        Store.Materialize(documents) ?? documents;

    /// <summary>Sources-tab order, so a document merged in does not land in the last column.</summary>
    private IReadOnlyList<TierDocument> InCatalogOrder(IReadOnlyList<TierDocument> documents)
    {
        if (_tiersConfig is null)
        {
            return documents;
        }

        var order = _tiersConfig.Tiers
            .Select((tier, index) => (tier.Id, index))
            .ToDictionary(pair => pair.Id, pair => pair.index, StringComparer.OrdinalIgnoreCase);

        return documents
            .OrderBy(d => order.TryGetValue(d.Id, out var index) ? index : int.MaxValue)
            .ToList();
    }

    /// <summary>Records what was carried over, and logs it: it is the one outcome of a read that is about the user's own work.</summary>
    private void Announce(IReadOnlyList<string> carried)
    {
        CarriedOver = carried;

        foreach (var line in carried)
        {
            Log.Info(line);
        }
    }

    /// <summary>
    /// Publishes whatever has been edited in memory into the documents every other tab reads, and
    /// rebuilds the comparison around them. Cheap and idempotent when nothing has moved.
    ///
    /// <para>
    /// Called when the tab being looked at changes, which is what makes an edit on one tab visible on
    /// the next. Deferred to that point rather than done per edit because the Tier editor commits a
    /// scalar as it is typed, and re-flattening a document plus rebuilding a four-column comparison
    /// on every keystroke is work for a tab that is not on screen.
    /// </para>
    ///
    /// <para>
    /// The Tier editor is deliberately <em>not</em> rebuilt here, unlike in <see cref="BuildTabs"/>:
    /// this runs while its edit is in flight, and replacing it would throw away the tree state,
    /// selection and undo history of the person who just made that edit.
    /// </para>
    /// </summary>
    /// <returns>True when something was published, for a caller that wants to say so.</returns>
    public bool PublishEdits()
    {
        if (Store.Materialize(Documents.ToList(), out var refreshed) is not { } updated)
        {
            return false;
        }

        Documents.Clear();
        foreach (var document in updated)
        {
            Documents.Add(document);
        }

        Tiers?.Refresh(updated, Unavailable);
        RawDiff = new RawDiffVm(updated, new SettingsHistoryReader(Flattener));

        // The Tier editor is kept rather than rebuilt, so it has to be told: a key changed on the All
        // tiers tab lands in the same document it is showing, and without this it would go on
        // displaying the tree it built before that happened.
        JsonEditor?.AdoptRefreshedDocuments(updated, refreshed);

        OnPropertyChanged(nameof(DocumentCaption));
        NoteUnsavedChanged();
        RepublishProblems();
        return true;
    }

    private void BuildTabs(
        IReadOnlyList<TierDocument> documents,
        IReadOnlyList<TierUnavailable>? unavailable = null)
    {
        Documents.Clear();
        foreach (var document in documents)
        {
            Documents.Add(document);
        }

        Unavailable.Clear();
        foreach (var tier in unavailable ?? [])
        {
            Unavailable.Add(tier);
        }

        OnPropertyChanged(nameof(DocumentCaption));
        RepublishProblems();

        if (Tiers is null)
        {
            Tiers = new TiersVm(this, documents, Unavailable, _aliases!, _flattener!);
        }
        else
        {
            Tiers.Refresh(documents, Unavailable);
        }

        RawDiff = new RawDiffVm(documents, new SettingsHistoryReader(Flattener));

        // Rebuilt rather than refreshed: its whole state is an in-memory edit of a specific document,
        // and carrying that across a reload would mean editing one tree while showing another.
        //
        // Where it was is carried over, though. A pull re-reads the same tiers, and putting someone
        // back at the top of a different tier's tree afterwards is the pull button undoing their
        // navigation — a section found six levels down is worth more than the read that replaced it.
        // Nothing is carried when the previous editor had nowhere to be, which is what a reload and a
        // project switch both arrange by building the tabs empty first.
        JsonEditor = new JsonEditorVm(this, JsonEditor?.Place);

        if (Vault is null)
        {
            Vault = new VaultVm(this, _flattener!);
            foreach (var problem in Vault.Problems)
            {
                Problems.Add($"vault settings: {problem}");
            }
        }

        // Opens on nothing: there are no snapshot files to preselect any more, and this tab is for
        // whatever two JSON files you have — a payload someone sent you, an export, a backup.
        JsonCompare ??= new JsonCompareVm(_loader!, _aliases!);

        // Every way in here can change what is unsaved without going through PublishEdits: a push
        // drops its tier's edits and adopts the read-back, a pull or a single-source load drops the
        // edits made against what it replaced. Without this the top bar's push button stayed lit
        // after a successful push, offering to write changes that had already been written.
        NoteUnsavedChanged();
    }

    /// <summary>
    /// Recomputes the current findings: the load-stage problems plus whatever the documents warn
    /// about. Anything that was not in the previous set is logged.
    ///
    /// <para>
    /// Only the difference is logged, not the whole set. This runs on every pull, every reload and
    /// every single-source load, and a warning that is still true is not a new event — re-logging it
    /// each time would bury the one line that did change under four copies of the three that did not.
    /// </para>
    /// </summary>
    private void RepublishProblems()
    {
        var previous = Problems.ToHashSet(StringComparer.Ordinal);

        Problems.Clear();

        foreach (var problem in _loadProblems)
        {
            Problems.Add(problem);
        }

        // Grouped by the warning itself rather than listed per tier. These documents are four copies
        // of one shape, so a warning about it is almost always true of all four — and "dev: …",
        // "stage: …", "beta: …", "prod: …" is the same sentence four times with the interesting word
        // at the front. Naming the tiers once puts the finding first and still says where it applies.
        foreach (var group in Documents
                     .SelectMany(d => d.Warnings.Select(w => (Tier: d.Id, Warning: w)))
                     .GroupBy(p => p.Warning, StringComparer.Ordinal))
        {
            var tiers = group.Select(p => p.Tier).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            Problems.Add(tiers.Length == Documents.Count && Documents.Count > 1
                ? $"every source: {group.Key}"
                : $"{string.Join(", ", tiers)}: {group.Key}");
        }

        foreach (var problem in Problems.Where(p => !previous.Contains(p)))
        {
            Log.Warn(problem);
        }
    }

    /// <summary>
    /// Recolours the whole window in place. Nothing is reloaded, so a half-filled promote dialog or
    /// an unsaved Vault address survives the switch.
    /// </summary>
    [RelayCommand]
    private void ToggleTheme()
    {
        JsonInsight.Platform.Platform.Theme.Toggle();
        OnPropertyChanged(nameof(ThemeGlyph));
        OnPropertyChanged(nameof(ThemeTooltip));
    }

    /// <summary>Shows the theme you would get by clicking, not the one you are in.</summary>
    public string ThemeGlyph => JsonInsight.Platform.Platform.Theme.Current == AppTheme.Dark
        ? BrightnessGlyph
        : QuietHoursGlyph;

    // Segoe Fluent Icons code points, written as escapes so the source stays plain ASCII.
    private const string BrightnessGlyph = "\uE706";
    private const string QuietHoursGlyph = "\uE708";

    public string ThemeTooltip => JsonInsight.Platform.Platform.Theme.Current == AppTheme.Dark
        ? "Switch to the light theme (Ctrl+D)"
        : "Switch to the dark theme (Ctrl+D)";
}
