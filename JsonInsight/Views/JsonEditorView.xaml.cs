using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;
using JsonInsight.Editing;
using JsonInsight.ViewModels;

namespace JsonInsight.Views;

public partial class JsonEditorView : UserControl
{
    public JsonEditorView()
    {
        InitializeComponent();

        SetUpEditor();

        // Double-click expands or collapses, matching the Tiers grid. Single-click stays selection,
        // because selecting is what loads the node into the editor and it must not also move the tree.
        Tree.MouseDoubleClick += (_, _) =>
        {
            if (DataContext is JsonEditorVm { SelectedNode: { IsContainer: true } node } vm)
            {
                vm.ToggleNodeCommand.Execute(node);
            }
        };

        // The view model is replaced on every reload and every pull, so the match list to paint is a
        // different object each time. Watched here rather than bound, because what the layer needs
        // is a call, not a value.
        DataContextChanged += OnViewModelReplaced;

        // A pull that happened while another tab was up has a place to go back to but nothing to
        // scroll yet. See ScrollTo.
        Tree.IsVisibleChanged += (_, _) =>
        {
            if (Tree.IsVisible && _scrollWhenShown is { } pending)
            {
                ScrollTo(pending);
            }
        };
    }

    private JsonEditorVm? Vm => DataContext as JsonEditorVm;

    private JsonEditorVm? _watched;

    private void OnViewModelReplaced(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_watched is not null)
        {
            _watched.PropertyChanged -= OnViewModelChanged;
        }

        _watched = Vm;

        if (_watched is not null)
        {
            _watched.PropertyChanged += OnViewModelChanged;
        }

        // The new view model has already re-found the node the previous one was on, so anything
        // selected here is a place being restored rather than a click.
        if (_watched?.SelectedNode is { } restored)
        {
            ScrollTo(restored);
        }

        PullText();
        RefreshHighlights();
    }

    // ------------------------------------------------------------------ the code editor

    /// <summary>Folds every multi-line object and array; refreshed as the text changes.</summary>
    private FoldingManager _foldings = null!;

    private FindMatchRenderer _matches = null!;

    /// <summary>
    /// Typing reaches the view model a quarter second after the last key, as the TextBox binding's
    /// <c>Delay=250</c> used to: every change re-parses the pane, and doing that per keystroke on a
    /// 28 KB document is felt. Anything that reads the view model's text first calls
    /// <see cref="PushText"/>, so nothing ever acts on a stale copy.
    /// </summary>
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(250) };

    /// <summary>True while the text is being written from the view model, so that write is not echoed back.</summary>
    private bool _pulling;

    /// <summary>Which node's text the editor holds, so a new node can be told from an edit of the same one.</summary>
    private string? _shownPath;

    private void SetUpEditor()
    {
        _foldings = FoldingManager.Install(Editor.TextArea);
        _matches = new FindMatchRenderer(this);
        Editor.TextArea.TextView.BackgroundRenderers.Add(_matches);

        // Syntax colours: keys, strings, numbers and literals each in their own theme brush.
        Editor.TextArea.TextView.LineTransformers.Add(new JsonColorizer());

        // The pane's undo is the view model's (see the Ctrl+Z handling in OnPaneKeyDown), so the
        // editor keeps none of its own: two stacks over one text would each undo the other's work.
        Editor.Document.UndoStack.SizeLimit = 0;

        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.Options.ConvertTabsToSpaces = true;
        Editor.Options.IndentationSize = 2;

        // Theme brushes, by reference so a theme switch repaints them. The fold-margin ones inherit,
        // so setting them on the editor reaches the margin inside it.
        Editor.SetResourceReference(FoldingMargin.FoldingMarkerBrushProperty, "Brush.TextTertiary");
        Editor.SetResourceReference(FoldingMargin.FoldingMarkerBackgroundBrushProperty, "Brush.Surface");
        Editor.SetResourceReference(FoldingMargin.SelectedFoldingMarkerBrushProperty, "Brush.Text");
        Editor.SetResourceReference(FoldingMargin.SelectedFoldingMarkerBackgroundBrushProperty, "Brush.Hover");
        Editor.TextArea.SetResourceReference(ICSharpCode.AvalonEdit.Editing.TextArea.SelectionBrushProperty, "Brush.Selected");
        Editor.TextArea.SelectionForeground = null;
        Editor.TextArea.SelectionBorder = null;

        Editor.TextChanged += (_, _) =>
        {
            if (_pulling)
            {
                return;
            }

            _typing.Stop();
            _typing.Start();
        };

        _typing.Tick += (_, _) =>
        {
            PushText();
            JsonFoldingStrategy.Update(_foldings, Editor.Document);
        };
    }

    /// <summary>Hands what is typed to the view model now, rather than when the typing pause ends.</summary>
    private void PushText()
    {
        _typing.Stop();

        if (Vm is { } vm && !string.Equals(vm.EditorText, Editor.Text, StringComparison.Ordinal))
        {
            vm.EditorText = Editor.Text;
        }
    }

    /// <summary>
    /// Shows the view model's text: a new node selected, a replace, an undo. A different node opens
    /// with every section unfolded and the caret at the top; a change to the same node's text keeps
    /// whatever is folded where it still can, and keeps the caret where it was.
    /// </summary>
    private void PullText()
    {
        var text = Vm?.EditorText ?? string.Empty;
        var path = Vm?.SelectedPath;
        var newNode = !string.Equals(_shownPath, path, StringComparison.Ordinal);
        _shownPath = path;

        if (string.Equals(text, Editor.Text, StringComparison.Ordinal))
        {
            return;
        }

        _typing.Stop();
        var caret = Editor.CaretOffset;

        _pulling = true;
        try
        {
            Editor.Document.Text = text;
        }
        finally
        {
            _pulling = false;
        }

        if (newNode)
        {
            _foldings.Clear();
            Editor.CaretOffset = 0;
            Editor.ScrollToHome();
        }
        else
        {
            Editor.CaretOffset = Math.Min(caret, text.Length);
        }

        JsonFoldingStrategy.Update(_foldings, Editor.Document);
    }

    /// <summary>
    /// Puts a restored selection back on screen — the view half of what <c>MainVm</c> does when it
    /// rebuilds this tab around freshly read documents.
    ///
    /// <para>
    /// Two things have to happen and neither is automatic. A ListBox scrolls to a selection the user
    /// makes, not to one it is handed, so a rebuilt tree sits at the root with the right row selected
    /// somewhere below the fold — which looks exactly like the lost place this exists to prevent. And
    /// the selection is re-asserted, because replacing a Selector's items clears its selection and the
    /// two-way binding writes that null straight back into the view model; whether it lands before or
    /// after the binding picks up the restored node is a question about binding order, and this does
    /// not need an answer to it. Re-assigning a node that is already selected does nothing.
    /// </para>
    ///
    /// <para>
    /// Held over when the tab is not the one on screen: an unrealised ListBox has no viewport to
    /// scroll. One-shot, so coming back to the tab later never yanks the tree away from wherever it
    /// has since been scrolled to.
    /// </para>
    /// </summary>
    private void ScrollTo(JsonNodeVm node)
    {
        if (!Tree.IsVisible)
        {
            _scrollWhenShown = node;
            return;
        }

        _scrollWhenShown = null;

        // After layout, and above Input, so this settles before a click can be delivered against the
        // tree it is still putting back: the containers for a tree rebuilt on this frame do not exist
        // yet, and ScrollIntoView has nothing to scroll to until they do.
        Dispatcher.BeginInvoke(
            () =>
            {
                if (Vm is not { } vm || !vm.Nodes.Contains(node))
                {
                    return;
                }

                vm.SelectedNode = node;
                Tree.ScrollIntoView(node);
            },
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private JsonNodeVm? _scrollWhenShown;

    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(JsonEditorVm.EditorText))
        {
            PullText();
        }

        if (e.PropertyName is nameof(JsonEditorVm.Matches) or nameof(JsonEditorVm.MatchIndex))
        {
            RefreshHighlights();
        }
    }

    private void OnCopyRowWithKey(object sender, RoutedEventArgs e) => CopyRow(sender, withKey: true);

    private void OnCopyRowValue(object sender, RoutedEventArgs e) => CopyRow(sender, withKey: false);

    /// <summary>The pane header's path copies on click, as the All tiers strip's does.</summary>
    private void OnPathClick(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        Vm?.CopySelectedPathCommand.Execute(null);

    /// <summary>The context menu's History…, for the row right-clicked — see <see cref="CopyRow"/>.</summary>
    private void OnShowRowHistory(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { DataContext: JsonNodeVm node } } }
            && Vm is { } vm)
        {
            vm.ShowHistoryCommand.Execute(node);
        }
    }

    /// <summary>
    /// The row comes through the menu's placement target rather than the MenuItem's DataContext: a
    /// ContextMenu lives in its own visual tree (the same gotcha VaultView's row menu documents), and
    /// the placement target is the one reliable link back to the ListBoxItem that was right-clicked —
    /// which need not be the selected row, so the command takes the node rather than assuming one.
    /// </summary>
    private void CopyRow(object sender, bool withKey)
    {
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { DataContext: JsonNodeVm node } } }
            && Vm is { } vm)
        {
            (withKey ? vm.CopyNodeWithKeyCommand : vm.CopyNodeValueCommand).Execute(node);
        }
    }

    /// <summary>
    /// Find and replace lives in the code-behind because it is entirely about the text box: where the
    /// caret is, what is selected, and what to scroll to. The matching itself is
    /// <see cref="TextFinder"/>, which is testable; none of what is left here is.
    ///
    /// <para>
    /// Handled for the whole tab rather than for the pane alone. Ctrl+F used to be a
    /// <c>KeyDown</c> on the editor, so it only worked once the caret was already in the JSON — which
    /// is precisely where you do not need a shortcut to get to. F3 was the same, and did nothing from
    /// inside the find box, where it is most likely to be pressed.
    /// </para>
    /// </summary>
    private void OnPaneKeyDown(object sender, KeyEventArgs e)
    {
        // Nothing to search while the diff is up, which is also when the Find switch is off.
        if (Vm is not { ShowingComparison: false })
        {
            return;
        }

        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        // Ctrl+Z takes back what was typed into the pane, and only while the pane has the caret: the
        // find and replace boxes are ordinary text boxes and keep their own undo. The view model's
        // stack rather than the editor's, because the view model writes the text too (Replace,
        // Replace all and a scalar committing as you type all do) and the editor keeps none.
        if (control && !shift && e.Key == Key.Z && Editor.TextArea.IsKeyboardFocusWithin)
        {
            PushText();
            Vm?.UndoText();
            e.Handled = true;
            return;
        }

        switch (JsonEditorVm.PaneKey(e.Key.ToString(), shift, control))
        {
            case JsonEditorVm.FindKey.Open:
                OpenFind();
                e.Handled = true;
                break;

            case JsonEditorVm.FindKey.Next:
                Find(forward: true);
                e.Handled = true;
                break;

            case JsonEditorVm.FindKey.Previous:
                Find(forward: false);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// A click in the pane moves the search's idea of "here", so the next Enter continues from where
    /// you are looking rather than from wherever the last step stopped — the same thing a click does
    /// on the Blazor pane.
    ///
    /// <para>
    /// Read after the event rather than during it: the caret has not moved yet while the click is
    /// still being previewed. Handling <c>SelectionChanged</c> instead would have been simpler and
    /// wrong — <see cref="Reveal"/> selects the match it just stepped to, so stepping would re-enter
    /// this and argue with itself about which match is current.
    /// </para>
    /// </summary>
    private void OnEditorClicked(object sender, MouseButtonEventArgs e)
    {
        if (Vm is not { FindOpen: true, HasMatches: true } vm)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            () =>
            {
                PushText();
                vm.SyncMatchToCaret(Editor.CaretOffset);
            },
            System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OnFindBoxKeyDown(object sender, KeyEventArgs e)
    {
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        switch (JsonEditorVm.FindBoxKey(e.Key.ToString(), shift))
        {
            case JsonEditorVm.FindKey.Next:
                Find(forward: true);
                e.Handled = true;
                break;

            case JsonEditorVm.FindKey.Previous:
                Find(forward: false);
                e.Handled = true;
                break;

            case JsonEditorVm.FindKey.Close:
                Vm?.CloseFindCommand.Execute(null);
                Editor.Focus();
                e.Handled = true;
                break;
        }
    }

    /// <summary>Fires when the Find switch goes on, and directly when Ctrl+F opens the bar.</summary>
    private void OnFindToggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { FindOpen: true })
        {
            return;
        }

        // Selected text is almost always what you were about to search for.
        if (Editor.SelectionLength is > 0 and < 200 && !Editor.SelectedText.Contains('\n'))
        {
            Vm.FindText = Editor.SelectedText;
        }

        // The bar is collapsed until this switch flips, so the box does not exist to be focused yet
        // on the frame that opens it.
        Dispatcher.BeginInvoke(() =>
        {
            FindBox.Focus();
            FindBox.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OpenFind()
    {
        if (Vm is not { } vm)
        {
            return;
        }

        vm.FindOpen = true;
        OnFindToggled(this, new RoutedEventArgs());
    }

    private void OnFindNext(object sender, RoutedEventArgs e) => Find(forward: true);

    private void OnFindPrevious(object sender, RoutedEventArgs e) => Find(forward: false);

    /// <summary>
    /// The next or previous match, revealed in the pane.
    ///
    /// <para>
    /// Which match that is comes from <see cref="JsonEditorVm.StepMatch"/> — an index into the shared
    /// match list — rather than from a fresh search starting at the caret. The caret sits <em>at</em>
    /// the current match after a step, and a forward search from there had to be nudged past it by
    /// hand; an index cannot land on the entry it is already on.
    /// </para>
    /// </summary>
    private void Find(bool forward)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        PushText();
        var hit = vm.StepMatch(forward);
        if (hit < 0)
        {
            return;
        }

        Reveal(hit, vm.FindText.Length);
    }

    /// <summary>
    /// Replaces the current match. Which match, and what becomes current afterwards, is
    /// <see cref="JsonEditorVm.ReplaceCurrent"/> — shared with the Blazor pane, and written through the
    /// view model rather than into the text box because the box's binding is delayed (see below).
    /// </summary>
    private void OnReplace(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        PushText();
        var caret = vm.ReplaceCurrent();
        if (caret < 0)
        {
            return;
        }

        Editor.Select(Math.Min(caret, Editor.Text.Length), 0);

        if (vm.MatchAt >= 0)
        {
            Reveal(vm.MatchAt, vm.FindText.Length);
        }
    }

    /// <summary>
    /// Every match in the pane at once. Still only in the pane — a section needs Update node
    /// afterwards, which is what keeps a bulk replace reviewable before it lands.
    ///
    /// <para>
    /// Written through the view model rather than straight into the text box. The box's binding is
    /// delayed by 250&#160;ms, so assigning <c>Editor.Text</c> left the view model — and with it the
    /// match list the highlights are drawn from and the count in the bar — a quarter second behind
    /// what was on screen.
    /// </para>
    /// </summary>
    private void OnReplaceAll(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        PushText();
        var caret = Editor.SelectionStart;

        vm.ReplaceAllInPane();

        Editor.Select(Math.Min(caret, Editor.Text.Length), 0);
    }

    /// <summary>
    /// Puts a match on screen without taking the caret.
    ///
    /// <para>
    /// It used to focus the editor, which moved the caret out of the find box — so the second Enter
    /// went into the JSON as a newline instead of finding the next match. The highlight layer is what
    /// shows the match now, so there is nothing left that needs focus to be visible, and the box
    /// keeps it.
    /// </para>
    /// </summary>
    private void Reveal(int at, int length)
    {
        if (at < 0 || at + length > Editor.Document.TextLength)
        {
            return;
        }

        // A match inside a collapsed section has nowhere to be drawn, so its sections open first.
        foreach (var folding in _foldings.GetFoldingsContaining(at))
        {
            folding.IsFolded = false;
        }

        Editor.Select(at, length);
        Editor.ScrollTo(Editor.Document.GetLineByOffset(at).LineNumber, 1);
    }

    // ------------------------------------------------------------------ highlighting

    /// <summary>
    /// Hands the layer the current match list.
    ///
    /// <para>
    /// The renderer is installed once, inside the editor's text view, so there is nothing to attach
    /// and nothing to retry; this only hands it the list and asks for a repaint.
    /// </para>
    /// </summary>
    private void RefreshHighlights()
    {
        if (Vm is { } vm)
        {
            _matches.Show(vm.Matches, vm.FindText.Length, vm.MatchIndex);
        }
        else
        {
            _matches.Show([], 0, -1);
        }

        Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
    }
}

