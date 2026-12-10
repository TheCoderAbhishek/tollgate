using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Tollgate.Admission;
using Tollgate.Core.Gateway;
using Tollgate.Core.Keys;

namespace Tollgate.UnitTests;

/// <summary>What the demonstration environment relies on: stable keys for the traffic generator, and budgets that are
/// right again after the nightly reset without a restart.</summary>
public class DeploymentSupportTests
{
    [Fact]
    public void A_derived_secret_is_stable_well_formed_and_specific_to_its_material_and_label()
    {
        byte[] material = [1, 2, 3, 4], other = [4, 3, 2, 1];
        var a = VirtualKeySecret.Derive(material, "app-1");
        Assert.Equal(a, VirtualKeySecret.Derive(material, "app-1"));
        Assert.True(VirtualKeySecret.IsWellFormed(a.Secret));
        Assert.Equal(a.Secret[..VirtualKeySecret.PrefixLength], a.Prefix);
        Assert.Equal(VirtualKeySecret.Hash(a.Secret), a.Hash);
        Assert.NotEqual(a.Secret, VirtualKeySecret.Derive(material, "app-2").Secret);
        Assert.NotEqual(a.Secret, VirtualKeySecret.Derive(other, "app-1").Secret);
    }

    private sealed class FixedSpend(SpendTotals totals) : ISpendSource
    {
        public int Loads { get; private set; }
        public Task<SpendTotals> LoadAsync(DateTimeOffset periodStart, CancellationToken ct) { Loads++; return Task.FromResult(totals); }
    }

    [Fact]
    public async Task Budgets_of_new_teams_and_applications_get_their_spend_from_the_ledger_and_kept_totals_stay()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 10, 4, 0, 0, TimeSpan.Zero));
        Guid oldApp = Guid.NewGuid(), newApp = Guid.NewGuid(), newTeam = Guid.NewGuid();
        // the ledger after the nightly reset: the new application has spent 501, and the old one shows less than the
        // tracker counted in memory, because its last second of rows has not been flushed yet
        var source = new FixedSpend(new SpendTotals(
            new Dictionary<Guid, decimal> { [newTeam] = 700m },
            new Dictionary<Guid, decimal> { [newApp] = 501m, [oldApp] = 10m },
            new HashSet<(Guid, int)>()));
        var services = new ServiceCollection().AddSingleton<ISpendSource>(source).BuildServiceProvider();
        var tracker = new BudgetTracker(services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<BudgetTracker>.Instance);
        tracker.Load(new SpendTotals(new Dictionary<Guid, decimal>(), new Dictionary<Guid, decimal> { [oldApp] = 12m }, new HashSet<(Guid, int)>()),
            BillingPeriod.StartOf(clock.GetUtcNow()));

        await tracker.TrackAsync([(BudgetScope.Application, oldApp)], default);
        Assert.Equal(0, source.Loads); // a budget whose spend is already counted is only recorded
        Assert.Equal((12m, 0m), tracker.Current(BudgetScope.Application, oldApp));

        await tracker.TrackAsync([(BudgetScope.Application, oldApp), (BudgetScope.Application, newApp), (BudgetScope.Team, newTeam)], default);
        Assert.Equal(1, source.Loads);
        Assert.Equal((501m, 0m), tracker.Current(BudgetScope.Application, newApp));
        Assert.Equal((700m, 0m), tracker.Current(BudgetScope.Team, newTeam));
        Assert.Equal((12m, 0m), tracker.Current(BudgetScope.Application, oldApp)); // kept: memory is ahead of the ledger

        await tracker.TrackAsync([(BudgetScope.Application, newApp)], default);
        Assert.Equal(1, source.Loads); // nothing new, no query
    }
}
