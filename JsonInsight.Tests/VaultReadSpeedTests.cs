using System.Collections.Specialized;
using JsonInsight.Loading;
using JsonInsight.Model;
using JsonInsight.Sources;
using JsonInsight.Vault;
using JsonInsight.ViewModels;

namespace JsonInsight.Tests;

/// <summary>
/// Pins the changes that made a pull fast: tiers read at once and reported in order, timeouts told
/// apart from a cancel, and a grid rebuild raised as one change rather than one per row.
/// </summary>
public sealed class VaultReadSpeedTests
{
    [Fact]
    public async Task Tiers_are_read_at_the_same_time_and_reported_in_tier_order()
    {
        // "first" will not finish until "second" has started. Read one after another, that never
        // happens and the gate times out; read together, both finish.
        var provider = new GatedProvider(waiter: "first", waitsFor: "second");
        var tiers = new TiersConfig { Tiers = [Tier("first"), Tier("second")] };

        var report = await new TierRefresher([provider]).RefreshAsync(tiers, new VaultSettings());

        Assert.Equal(["first", "second"], report.Lines.Select(l => l.TierId));
        Assert.All(report.Lines, l => Assert.Contains("read failed on purpose", l.Message));
    }

    [Fact]
    public void A_timeout_is_described_with_both_limits()
    {
        var timeout = new TaskCanceledException("elapsed", new TimeoutException());

        var text = VaultClient.DescribeTimeout(timeout, CancellationToken.None);

        Assert.Equal($"timed out ({VaultClient.TimeoutLimits})", text);
    }

    [Fact]
    public void A_cancel_the_caller_asked_for_is_not_called_a_timeout()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Null(VaultClient.DescribeTimeout(new OperationCanceledException(), cancellation.Token));
    }

    [Fact]
    public void Any_other_failure_is_not_called_a_timeout()
    {
        Assert.Null(VaultClient.DescribeTimeout(new InvalidOperationException("403"), CancellationToken.None));
    }

    [Fact]
    public void Replacing_every_item_raises_one_reset()
    {
        var collection = new BulkObservableCollection<int> { 1, 2 };
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => events.Add(e.Action);

        collection.ReplaceAll(Enumerable.Range(10, 500));

        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Equal(500, collection.Count);
        Assert.Equal(10, collection[0]);
    }

    private static TierDefinition Tier(string id) => new() { Id = id, Label = id };

    /// <summary>A provider whose <paramref name="waiter"/> tier only finishes once <paramref name="waitsFor"/> has started.</summary>
    private sealed class GatedProvider(string waiter, string waitsFor) : ISourceProvider
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SourceKind Kind => SourceKind.Vault;

        public async Task<SourceLoadResult> LoadAsync(
            TierDefinition definition,
            VaultSettings settings,
            CancellationToken cancellationToken = default)
        {
            if (definition.Id == waitsFor)
            {
                _started.TrySetResult();
            }

            if (definition.Id == waiter)
            {
                await _started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }

            await Task.Yield();
            return new SourceLoadResult(definition.Id, null, "read failed on purpose");
        }

        public string? Blocked(TierDocument? document, VaultSettings settings) => null;

        public Task<PushPreflight> PreflightSaveAsync(
            TierDocument document,
            System.Text.Json.Nodes.JsonNode updated,
            string what,
            VaultSettings settings,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PushResult> SaveAsync(
            TierDocument document,
            PushPlan plan,
            VaultSettings settings,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
