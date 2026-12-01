using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using JsonInsight.ViewModels;
using JsonInsight.Views;

namespace JsonInsight;

public partial class MainWindow : Window
{
    private readonly MainVm _vm = new();

    /// <summary>
    /// Asks before closing over unsaved edits. They are held in memory and nowhere else, so this is
    /// the last point at which they can still be pushed. No is the default button: the answer that
    /// loses work should take a deliberate press.
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_vm.CloseWarning is { } warning &&
            MessageBox.Show(this, warning, "Unsaved changes", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
        }

        base.OnClosing(e);
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        Tiers.PromoteRequested += OnPromoteRequested;

        // The grid's History opens the Tier editor's panel; which tab shows is the window's call.
        // The Tier editor is the first tab.
        _vm.EditorRequested += (_, _) => MainTabs.SelectedIndex = 0;
        Tiers.EditRequested += OnEditRequested;
        Tiers.ReviewChangesRequested += OnReviewChangesRequested;

        // Neither tab pushes on its own any more. The title bar's button is the single way in: it
        // opens the review of everything unwritten, which is where the tier is chosen and where a
        // batch spanning several tiers goes out one tier at a time.
        Sources.RestartConfigRequested += OnRestartConfigRequested;
        Sources.RestartRequested += OnRestartRequested;
    }

    /// <summary>
    /// Publishes in-memory edits when the tab changes, so a value changed on the Tier editor is what
    /// the All tiers grid and the Text diff show when you get there.
    ///
    /// <para>
    /// Guarded on the sender because a TabControl's SelectionChanged also fires for selection changes
    /// inside the tabs — a ComboBox on the Sources tab bubbles one up here — and republishing on
    /// every one of those would undo the point of deferring the work.
    /// </para>
    /// </summary>
    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
        {
            _vm.PublishEdits();
        }
    }

    /// <summary>
    /// Where a source's restart endpoint is set. The dialog edits the row directly, and closing it
    /// over a change writes the settings then and there rather than after the Sources tab's usual
    /// pause — an endpoint configured and then lost is the endpoint most likely to be needed in a
    /// hurry. Compared rather than assumed: opening the dialog to read what is configured is not an
    /// edit.
    /// </summary>
    private void OnRestartConfigRequested(object? sender, VaultConnectionVm row)
    {
        var opened = (row.RestartUrl, row.RestartBody, row.RestartAllowInsecureTls);

        new RestartConfigDialog(row) { Owner = this }.ShowDialog();

        if (opened != (row.RestartUrl, row.RestartBody, row.RestartAllowInsecureTls))
        {
            _vm.Vault?.SaveRestartConfig();
        }
    }

    /// <summary>Calling it. See <see cref="WriteFlows.Restart"/> for why it can be refused.</summary>
    private void OnRestartRequested(object? sender, VaultConnectionVm row) =>
        Open(WriteFlows.Restart(row), "Restart", vm => new RestartCallDialog(vm));

    private void OnPromoteRequested(object? sender, TierRowVm row) =>
        Open(WriteFlows.Promote(_vm, row), "Promote", vm => new PromoteDialog(vm));

    /// <summary>
    /// The queued-edit marks on the grid rows are derived from the change set, so the grid is told
    /// after each of these two returns — but only when something actually opened, since a refusal
    /// cannot have changed anything.
    /// </summary>
    private void OnEditRequested(object? sender, IReadOnlyList<string> paths)
    {
        if (Open(WriteFlows.Edit(_vm, paths), "Edit", vm => new EditDialog(vm)))
        {
            _vm.Tiers?.NotifyEditsChanged();
        }
    }

    /// <summary>
    /// The top bar's push button, and the only way one starts: the review of everything held in
    /// memory and not yet written, from wherever it was edited. A push is per tier, and this is where
    /// you pick which one goes first — the review stays open between them, so a batch across four
    /// tiers is four presses rather than four trips back to a tab.
    /// </summary>
    private void OnPushAllClick(object sender, RoutedEventArgs e) => OnReviewChangesRequested(sender, e);

    private void OnReviewChangesRequested(object? sender, EventArgs e)
    {
        if (Open(WriteFlows.Changes(_vm), "Review changes", vm => new ChangesDialog(vm)))
        {
            _vm.Tiers?.NotifyEditsChanged();
        }
    }

    /// <summary>
    /// Shows the dialog the guard allowed, or says why there isn't one. The guards themselves are
    /// <see cref="WriteFlows"/>, shared with the Blazor host — this half is only how a refusal looks
    /// here, which is the one part of it that is genuinely per-app.
    /// </summary>
    /// <returns>True when a dialog was shown, so the caller can tell a refusal from a return.</returns>
    private bool Open<T>(Guarded<T> guarded, string caption, Func<T, Window> dialog) where T : class
    {
        if (guarded.Refusal is { } why)
        {
            MessageBox.Show(this, why, caption, MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (guarded.Value is not { } vm)
        {
            return false;
        }

        var window = dialog(vm);
        window.Owner = this;
        window.ShowDialog();
        return true;
    }
}
