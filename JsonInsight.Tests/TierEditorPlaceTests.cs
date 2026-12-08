using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using JsonInsight.Promote;
using JsonInsight.ViewModels;
using JsonInsight.Views;

namespace JsonInsight.Tests;

/// <summary>
/// The Tier editor keeps its tier and node through Pending changes and a push, with the real WPF
/// view attached. The tier picker is a ComboBox: when publishing edits swapped the selected tier's
/// document for its refreshed copy, it wrote null back into <see cref="JsonEditorVm.Tier"/>. The tree
/// emptied, the Pending changes window opened on the first edited tier instead of this one, and the
/// rebuild after a push had nowhere to go back to. Only a hosted view shows it: without a ComboBox
/// nothing writes the null.
/// </summary>
public sealed class TierEditorPlaceTests
{
    private static readonly SampleFiles Fixtures = new();

    private const string Path = "Redis:Database";

    [Fact]
    public void Opening_pending_changes_and_pushing_keep_the_tier_and_node()
    {
        RunOnStaThread(() =>
        {
            EnsureApplication();

            var main = new MainVm(vaultAtStartup: false);
            main.Seed(Fixtures.Documents);

            var view = new JsonEditorView();
            view.SetBinding(FrameworkElement.DataContextProperty, new Binding(nameof(MainVm.JsonEditor)));
            var window = new Window
            {
                Content = view, DataContext = main, Width = 1500, Height = 900,
                Left = -20000, Top = -20000, WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            };
            window.Show();
            Pump();

            try
            {
                // dev edited first, then stage, and the editor left on stage.
                Edit(main, "dev", "41");
                Edit(main, "stage", "42");

                var changes = WriteFlows.Changes(main).Value!;
                Pump();

                Assert.Equal("stage", changes.Tier!.Id);
                Assert.Equal("stage", main.JsonEditor!.Tier!.Id);
                Assert.Equal(Path, main.JsonEditor.SelectedNode!.Path);

                // What a successful push does to the tier: its edits dropped, the written copy adopted.
                var written = main.Documents.First(d => d.Id == "stage").AsWritten(99);
                main.Store.Drop("stage");
                main.AdoptDocument(written);
                Pump();

                var editor = main.JsonEditor!;
                Assert.Equal("stage", editor.Tier!.Id);
                Assert.Equal(99, editor.Tier.VaultVersion);
                Assert.Equal(Path, editor.SelectedNode!.Path);
                Assert.Equal("42", editor.EditorText);

                // And another node still loads into the pane.
                editor.SelectedNode = editor.Nodes.First(n => n.Path == "ConnectionStrings");
                Pump();
                Assert.NotNull(editor.Editor);
                Assert.NotEmpty(editor.EditorText);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void A_written_copy_holds_the_edit_as_its_baseline()
    {
        var main = new MainVm(vaultAtStartup: false);
        main.Seed(Fixtures.Documents);
        var editor = main.JsonEditor!;
        editor.Tier = editor.Tiers.First(t => t.Id == "dev");
        editor.SelectedNode = editor.Nodes.First(n => n.Path == Path);
        editor.EditorText = "41";
        editor.ApplyCommand.Execute(null);
        main.PublishEdits();

        var written = main.Documents.First(d => d.Id == "dev").AsWritten(7);

        Assert.False(written.IsEdited);
        Assert.Equal(7, written.VaultVersion);
        Assert.Equal("41", JsonNavigator.Find(written.Root, Path)!.ToJsonString());
    }

    private static void Edit(MainVm main, string tier, string value)
    {
        var editor = main.JsonEditor!;
        editor.Tier = editor.Tiers.First(t => t.Id == tier);
        Pump();
        editor.SelectedNode = editor.Nodes.First(n => n.Path == Path);
        Pump();
        editor.EditorText = value;
        editor.ApplyCommand.Execute(null);
        Pump();
        Assert.Null(editor.Error);
    }

    private static void Pump()
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        }
    }

    private static void EnsureApplication()
    {
        if (Application.Current is not null)
        {
            return;
        }

        _ = new Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown,
            Resources = new ResourceDictionary
            {
                MergedDictionaries =
                {
                    new ResourceDictionary { Source = new Uri("pack://application:,,,/JsonInsight;component/Themes/Dark.xaml") },
                    new ResourceDictionary { Source = new Uri("pack://application:,,,/JsonInsight;component/Themes/Controls.xaml") },
                },
            },
        };
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }
}
