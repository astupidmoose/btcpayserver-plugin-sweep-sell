using BTCPayServer.Plugins.SweepSell.Controllers;
using BTCPayServer.Events;
using BTCPayServer.Plugins.SweepSell.Conversion;
using BTCPayServer.Plugins.SweepSell.Exchanges;
using BTCPayServer.Plugins.SweepSell.Hedging;
using BTCPayServer.Plugins.SweepSell.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BTCPayServer.Plugins.SweepSell.Tests;

public class HedgeServiceTests
{
    // Each test uses its own store ID: run locks are static, like the plugin's single instance.
    readonly string _storeId = "hedge-store-" + Guid.NewGuid().ToString("N");
    static readonly SecretProtector Protector = new(new EphemeralDataProtectionProvider());
    static readonly DateTimeOffset Start = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

    readonly MemoryRepository _repository = new();
    readonly FakeExchange _exchange = new() { Price = new MarketPrice(100_000m, 100_000m, 100_000m) };
    readonly FakeInvoices _invoices = new();
    readonly ManualClock _clock = new(Start);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    HedgeService Service() => new(_repository, Protector, new ExchangeRegistry([_exchange]), _invoices, _clock, NullLogger<HedgeService>.Instance);

    HedgeSettings Configure(bool dryRun = false, Action<HedgeSettings>? hedge = null)
    {
        var settings = new HedgeSettings { Enabled = true, DryRun = dryRun, EnabledSince = Start.AddDays(-1) };
        hedge?.Invoke(settings);
        _repository.Settings[_storeId] = new SweepSellSettings
        {
            ExchangeId = FakeExchange.ExchangeId,
            ProtectedApiKey = Protector.Protect("test-api-key"),
            ProtectedApiSecret = Protector.Protect("test-api-secret"),
            Hedge = settings
        };
        _exchange.Balances["BTC"] = 10m;
        return settings;
    }

    HedgeState State => _repository.HedgeStates[_storeId];

    HedgeInvoice Invoice(string id, decimal btcPaid, HedgeInvoiceStatus status = HedgeInvoiceStatus.Settled, string currency = "CAD",
        DateTimeOffset? created = null, decimal? btcValue = null)
    {
        var invoice = new HedgeInvoice(id, _storeId, status, currency, created ?? Start.AddHours(-1), btcPaid, btcValue);
        _invoices.Invoices[id] = invoice;
        return invoice;
    }

    [Fact]
    public async Task PaidInvoiceSellsItsBtcStraightAway()
    {
        Configure();
        Invoice("inv-1", 0.123456789m);
        await Service().OnInvoiceAsync("inv-1", Ct);

        var sale = Assert.Single(_exchange.Orders);
        Assert.Equal(("BTC", "CAD", 0.12345678m, false, 98_000m), (sale.Base, sale.Quote, sale.Amount, sale.ValidateOnly, sale.Limit));
        Assert.Equal(0m, State.Invoices["inv-1"].Remaining);
        Assert.Equal(0.12345678m, State.Sold.On(_clock.GetUtcNow(), "BTC"));
        Assert.Equal(ActivityOutcome.Sold, State.Activity[0].Outcome);
        Assert.Empty(State.Pending);
    }

    [Fact]
    public async Task AnOrderThatCouldntBeSavedAsPendingIsNeitherSentNorKept()
    {
        Configure();
        Invoice("inv-1", 0.1m);
        _repository.FailNextPendingSave = true;
        await Service().OnInvoiceAsync("inv-1", Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Empty(State.Pending); // the save after the run doesn't keep it
        Assert.Contains(State.Activity, a => a.Message.Contains("unexpected error"));
    }

    [Fact]
    public async Task AHedgeRunByHandFinishesWhenTheBrowserLeaves()
    {
        Configure();
        Invoice("inv-1", 0.1m);
        var controller = ManualRuns.BrowserGone(new UISweepSellController(_repository, null!, Protector, new ExchangeRegistry([_exchange]),
            null!, null!, null!, Service(), new ManualRuns.AllowAll(), _clock, null!, NullLogger<UISweepSellController>.Instance, new ManualRuns.Lifetime()));
        await controller.RunHedge(_storeId);
        Assert.False(Assert.Single(_exchange.Orders).ValidateOnly);
        Assert.Empty(State.Pending);
    }

    [Fact]
    public async Task EachInvoiceIsHedgedOnce()
    {
        Configure();
        Invoice("inv-1", 0.1m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        await service.OnInvoiceAsync("inv-1", Ct);
        _clock.Advance(HedgeService.ScanInterval);
        await service.RunDueAsync(Ct); // the rescan finds it again
        Assert.Single(_exchange.Orders);
    }

    [Theory]
    [InlineData(HedgeTrigger.Processing, HedgeInvoiceStatus.Processing, true)]
    [InlineData(HedgeTrigger.Processing, HedgeInvoiceStatus.Settled, true)]
    [InlineData(HedgeTrigger.Settled, HedgeInvoiceStatus.Processing, false)]
    [InlineData(HedgeTrigger.Settled, HedgeInvoiceStatus.Settled, true)]
    [InlineData(HedgeTrigger.Processing, HedgeInvoiceStatus.Other, false)]
    public async Task TheTriggerStatusDecides(HedgeTrigger trigger, HedgeInvoiceStatus status, bool hedged)
    {
        Configure(hedge: h => h.Trigger = trigger);
        Invoice("inv-1", 0.1m, status);
        await Service().OnInvoiceAsync("inv-1", Ct);
        Assert.Equal(hedged, _exchange.Orders.Count == 1);
    }

    [Fact]
    public async Task ProcessingInvoiceIsHedgedOnceItSettles()
    {
        Configure();
        Invoice("inv-1", 0.1m, HedgeInvoiceStatus.Processing);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        Assert.Empty(_exchange.Orders);
        Invoice("inv-1", 0.1m);
        await service.OnInvoiceAsync("inv-1", Ct);
        Assert.Single(_exchange.Orders);
    }

    [Fact]
    public async Task OldInvoicesAreNeverHedged()
    {
        Configure(hedge: h => h.EnabledSince = Start.AddDays(-60));
        Invoice("before-enabling", 0.1m, created: Start.AddDays(-61));
        Invoice("too-old", 0.1m, created: Start - HedgeService.MaxInvoiceAge - TimeSpan.FromMinutes(1));
        var service = Service();
        await service.OnInvoiceAsync("before-enabling", Ct);
        await service.OnInvoiceAsync("too-old", Ct);
        Assert.Empty(_exchange.Orders);

        Configure(hedge: h => h.EnabledSince = Start);
        Invoice("created-before-turning-on", 0.1m, created: Start.AddMinutes(-1));
        await service.OnInvoiceAsync("created-before-turning-on", Ct);
        Assert.Empty(_exchange.Orders);
    }

    [Fact]
    public async Task SmallInvoicesAddUpToTheMinimumOrder()
    {
        Configure();
        Invoice("inv-1", 0.03m);
        Invoice("inv-2", 0.03m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Contains("below Fake Exchange's minimum order of 0.05 BTC", State.Activity[0].Message);

        await service.OnInvoiceAsync("inv-2", Ct);
        Assert.Equal(0.06m, Assert.Single(_exchange.Orders).Amount);
        Assert.All(State.Invoices.Values, i => Assert.Equal(0m, i.Remaining));
    }

    [Fact]
    public async Task HedgesNeverSellMoreBtcThanTheExchangeHolds()
    {
        Configure();
        _exchange.Balances["BTC"] = 0.07m;
        Invoice("inv-1", 0.06m);
        Invoice("inv-2", 0.06m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        _exchange.Balances["BTC"] = 0.01m; // what the first sell left
        await service.OnInvoiceAsync("inv-2", Ct);
        Assert.Equal([0.06m], _exchange.Orders.Select(o => o.Amount));
        Assert.Equal(0.06m, State.Invoices["inv-2"].Remaining);
        Assert.Contains("only has 0.01 BTC available", State.Activity[0].Message);
        Assert.Contains("never borrow", State.Activity[0].Message);

        _exchange.Balances["BTC"] = 0.08m; // e.g. a sweep arrived; still less than everything queued is fine
        await service.RunDueAsync(Ct);
        Assert.Equal([0.06m, 0.06m], _exchange.Orders.Select(o => o.Amount));
    }

    [Fact]
    public async Task PartOfTheQueueSellsWhenTheExchangeHoldsLess()
    {
        Configure();
        _exchange.Balances["BTC"] = 0.07m;
        Invoice("inv-1", 0.06m, created: Start.AddHours(-2));
        Invoice("inv-2", 0.06m, created: Start.AddHours(-1));
        await Service().RunAsync(_storeId, Ct);
        Assert.Equal(0.07m, Assert.Single(_exchange.Orders).Amount);
        Assert.Equal(0.05m, State.Invoices.Values.Sum(i => i.Remaining));
    }

    [Fact]
    public async Task InvoiceCurrenciesSellIntoTheirMarkets()
    {
        Configure(hedge: h =>
        {
            h.Markets["GBP"] = "CAD";
            h.DefaultMarket = "USD";
        });
        Invoice("gbp", 0.1m, currency: "GBP");
        Invoice("eur", 0.1m, currency: "EUR");
        var service = Service();
        await service.OnInvoiceAsync("gbp", Ct);
        await service.OnInvoiceAsync("eur", Ct);
        Assert.Equal(["CAD", "USD"], _exchange.Orders.Select(o => o.Quote));
    }

    [Fact]
    public async Task QueuedInvoicesFollowAChangedMarket()
    {
        var hedge = Configure(hedge: h => h.Markets["GBP"] = "EUR");
        _exchange.Balances["BTC"] = 0m;
        Invoice("gbp", 0.1m, currency: "GBP");
        Invoice("usd", 0.1m, currency: "USD");
        var service = Service();
        await service.OnInvoiceAsync("gbp", Ct); // waits for BTC on the exchange
        await service.OnInvoiceAsync("usd", Ct);
        Assert.Equal("EUR", State.Invoices["gbp"].Market);

        hedge.Markets["GBP"] = "CAD"; // the owner corrects the mapping before BTC arrives
        hedge.Markets["USD"] = "BTC"; // and leaves USD invoices without a market
        _exchange.Balances["BTC"] = 1m;
        await service.RunAsync(_storeId, Ct);
        Assert.Equal("CAD", Assert.Single(_exchange.Orders).Quote);
        Assert.Equal(0m, State.Invoices["gbp"].Remaining);
        Assert.Equal(0m, State.Invoices["usd"].Remaining);
        Assert.Contains(State.Activity, a => a.Message.Contains("now sells for CAD instead of EUR"));
        Assert.Contains(State.Activity, a => a.Message.Contains("USD invoices have no market now"));
    }

    [Fact]
    public async Task AnEarlierOrdersFillIsCountedBeforeTheInvoiceChangesMarket()
    {
        var hedge = Configure(hedge: h => h.Markets["GBP"] = "EUR");
        Invoice("gbp", 0.1m, currency: "GBP");
        _exchange.FillUnknown = true;
        _exchange.OnSell = () => throw new HttpRequestException("timeout");
        var service = Service();
        await service.OnInvoiceAsync("gbp", Ct);
        var pending = Assert.Single(State.Pending);

        // The order filled, and the owner changes the market before the next run finds out.
        _exchange.OnSell = null;
        _exchange.FillUnknown = false;
        _exchange.Found[pending.ClientOrderId] = new OrderLookup(["OAAAAA-BBBBB-CCCCCC"], Open: false, ExecutedAmount: 0.1m);
        hedge.Markets["GBP"] = "CAD";
        await service.RunAsync(_storeId, Ct);
        Assert.Equal("EUR", Assert.Single(_exchange.Orders).Quote); // never sold again for CAD
        Assert.Equal(0m, State.Invoices["gbp"].Remaining);
        Assert.Empty(State.Pending);
    }

    [Fact]
    public async Task ConfirmedOrderIdsAreSavedBeforeTheFillIsLookedUp()
    {
        Configure();
        Invoice("inv-1", 0.1m);
        IReadOnlyList<string>? saved = null;
        _exchange.OnFind = _ => saved = _repository.HedgeStates[_storeId].Pending.Single().OrderIds;
        await Service().OnInvoiceAsync("inv-1", Ct);
        Assert.Equal(["OAAAAA-BBBBB-CCCCCC"], saved); // a restart here would still know the order exists
    }

    [Fact]
    public async Task BtcInvoicesNeedAMarket()
    {
        Configure();
        Invoice("btc", 0.1m, currency: "BTC");
        var service = Service();
        await service.OnInvoiceAsync("btc", Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Contains("priced in BTC and no market is set", State.Activity[0].Message);
        Assert.Equal(0m, State.Invoices["btc"].Remaining); // decided once: never sold later
    }

    [Fact]
    public async Task InvoiceValueModeUsesTheInvoiceRate()
    {
        Configure(hedge: h => h.Amount = HedgeAmount.InvoiceValue);
        Invoice("paid-in-ltc", 0m, btcValue: 0.08m);
        Invoice("no-rate", 0.1m, btcValue: null);
        var service = Service();
        await service.OnInvoiceAsync("paid-in-ltc", Ct);
        await service.OnInvoiceAsync("no-rate", Ct);
        Assert.Equal(0.08m, Assert.Single(_exchange.Orders).Amount);
        Assert.Contains("has no BTC rate", State.Activity[0].Message);
    }

    [Fact]
    public async Task InvoicesPaidInOtherCoinsAreNotHedgedByDefault()
    {
        Configure();
        Invoice("paid-in-ltc", 0m, btcValue: 0.08m);
        await Service().OnInvoiceAsync("paid-in-ltc", Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Equal(0m, State.Invoices["paid-in-ltc"].Amount);
    }

    [Fact]
    public async Task PartialFillsLeaveTheRestQueuedOldestFirst()
    {
        Configure();
        _exchange.FillRatio = 0.5m;
        Invoice("inv-1", 0.06m, created: Start.AddHours(-2));
        Invoice("inv-2", 0.06m, created: Start.AddHours(-1));
        _clock.Advance(TimeSpan.Zero);
        await Service().RunAsync(_storeId, Ct); // the scan takes both
        Assert.Equal(0.12m, Assert.Single(_exchange.Orders).Amount);
        Assert.Equal(0m, State.Invoices["inv-1"].Remaining); // the older invoice is hedged first
        Assert.Equal(0.06m, State.Invoices["inv-2"].Remaining);
        Assert.Equal(0.06m, State.Sold.On(_clock.GetUtcNow(), "BTC"));
    }

    [Fact]
    public async Task LostResponseIsLookedUpBeforeSellingAgain()
    {
        Configure();
        _exchange.OnSell = () => throw new HttpRequestException("connection reset");
        Invoice("inv-1", 0.1m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        var pending = Assert.Single(State.Pending);
        Assert.Equal(0.1m, State.Invoices["inv-1"].Remaining);

        _exchange.OnSell = null;
        _exchange.Found[pending.ClientOrderId] = new OrderLookup(["OAAAAA-BBBBB-CCCCCC"], Open: false, ExecutedAmount: 0.1m);
        Invoice("inv-2", 0.1m);
        await service.OnInvoiceAsync("inv-2", Ct);
        Assert.Empty(State.Pending);
        Assert.Equal(0m, State.Invoices["inv-1"].Remaining);
        Assert.Equal(2, _exchange.Orders.Count); // the lost one, then inv-2 only
        Assert.Equal(0.1m, _exchange.Orders[1].Amount);
    }

    [Fact]
    public async Task DryRunChecksButNeverSellsLater()
    {
        Configure(dryRun: true);
        Invoice("inv-1", 0.1m);
        Invoice("small", 0.01m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        Assert.True(Assert.Single(_exchange.Orders).ValidateOnly);
        Assert.Equal(ActivityOutcome.DryRun, State.Activity[0].Outcome);
        await service.OnInvoiceAsync("small", Ct); // below the minimum: waits, still in dry run
        Assert.Equal(0.01m, State.Invoices["small"].Remaining);

        Configure(dryRun: false);
        await service.RunAsync(_storeId, Ct);
        Assert.DoesNotContain(_exchange.Orders, o => !o.ValidateOnly);
        Assert.Equal(0m, State.Invoices["small"].Remaining);
        Assert.Contains("taken while hedging was in dry run", State.Activity[0].Message);
        Assert.Equal(0m, State.Sold.On(_clock.GetUtcNow(), "BTC"));
    }

    [Fact]
    public async Task OlderInvoicesAreHedgedFirstWhateverOrderTheyArriveIn()
    {
        Configure();
        _exchange.FillRatio = 0.5m;
        Invoice("newer", 0.06m, created: Start.AddMinutes(-10));
        Invoice("older", 0.06m, created: Start.AddMinutes(-20));
        var service = Service();
        _exchange.Balances["BTC"] = 0.01m; // both wait for BTC
        await service.OnInvoiceAsync("newer", Ct);
        await service.OnInvoiceAsync("older", Ct);
        _exchange.Balances["BTC"] = 1m;
        await service.RunAsync(_storeId, Ct);
        Assert.Equal(0m, State.Invoices["older"].Remaining);
        Assert.Equal(0.06m, State.Invoices["newer"].Remaining);
    }

    [Fact]
    public async Task TurningHedgingOffAndOnDropsWhatWasLeft()
    {
        var hedge = Configure();
        _exchange.Balances["BTC"] = 0m;
        Invoice("inv-1", 0.1m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        Assert.Equal(0.1m, State.Invoices["inv-1"].Remaining);

        hedge.EnabledSince = Start; // turned off and on again
        _exchange.Balances["BTC"] = 1m;
        await service.RunAsync(_storeId, Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Equal(0m, State.Invoices["inv-1"].Remaining);
        Assert.Contains("before hedging was last turned on", State.Activity[0].Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderSentBeforeTurningHedgingOffAndOnNeverHedgesNewInvoices(bool removedByHand)
    {
        var hedge = Configure();
        _exchange.OnSell = () => throw new HttpRequestException("connection reset");
        Invoice("inv-1", 0.1m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        var pending = Assert.Single(State.Pending);
        Assert.Equal(hedge.EnabledSince, pending.HedgeEnabledSince);

        hedge.EnabledSince = Start; // turned off and on again while the order was unresolved
        _exchange.OnSell = null;
        _clock.Advance(TimeSpan.FromHours(1));
        Invoice("inv-2", 0.1m, created: Start.AddMinutes(30));
        if (removedByHand)
            Assert.True(await service.RemovePendingAsync(_storeId, pending.ClientOrderId, Ct));
        else
            _exchange.Found[pending.ClientOrderId] = new OrderLookup(["OAAAAA-BBBBB-CCCCCC"], Open: false, ExecutedAmount: 0.1m);
        await service.OnInvoiceAsync("inv-2", Ct);

        Assert.Empty(State.Pending);
        Assert.Equal(0.1m, _exchange.Orders[^1].Amount); // inv-2 is sold for itself
        Assert.Equal(0m, State.Invoices["inv-2"].Remaining);
        Assert.Equal(0.2m, State.Sold.On(_clock.GetUtcNow(), "BTC")); // the old fill still counts against the cap
    }

    [Fact]
    public async Task ImpossibleFillsAreNeverCounted()
    {
        Configure();
        _exchange.FillRatio = 2m; // reports more sold than ordered
        Invoice("inv-1", 0.1m);
        Invoice("inv-2", 0.1m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        var pending = Assert.Single(State.Pending);
        Assert.Equal(0.1m, State.Invoices["inv-1"].Remaining);
        Assert.Contains("can't be right", State.Activity[0].Message);

        // Looked up again on the next run: still impossible, still pending, and nothing more is sold.
        await service.OnInvoiceAsync("inv-2", Ct);
        Assert.Single(_exchange.Orders);
        Assert.Equal(pending.ClientOrderId, Assert.Single(State.Pending).ClientOrderId);
        Assert.Equal(0m, State.Sold.On(_clock.GetUtcNow(), "BTC"));
    }

    [Fact]
    public async Task DryRunAppliesTheCapAcrossMarkets()
    {
        Configure(dryRun: true, hedge: h =>
        {
            h.DailyCap = 0.1m;
            h.Markets["USD"] = "USD";
        });
        Invoice("cad", 0.1m);
        Invoice("usd", 0.1m, currency: "USD");
        await Service().RunAsync(_storeId, Ct);
        Assert.Equal([("CAD", 0.1m)], _exchange.Orders.Select(o => (o.Quote, o.Amount)));
        Assert.Contains("today's cap", State.Activity[0].Message);
    }

    [Fact]
    public async Task ADryRunThatCrossesMidnightGetsTheNewDaysCap()
    {
        Configure(dryRun: true, hedge: h =>
        {
            h.DailyCap = 0.1m;
            h.Markets["USD"] = "USD";
        });
        Invoice("cad", 0.1m);
        Invoice("usd", 0.1m, currency: "USD");
        _clock.Advance(TimeSpan.FromHours(11) + TimeSpan.FromMinutes(59)); // 23:59 UTC
        var prices = 0;
        _exchange.OnPrice = () =>
        {
            if (++prices == 2)
                _clock.Advance(TimeSpan.FromMinutes(2)); // the second market is checked after midnight
        };
        await Service().RunAsync(_storeId, Ct);
        Assert.Equal([("CAD", 0.1m), ("USD", 0.1m)], _exchange.Orders.Select(o => (o.Quote, o.Amount)));
        Assert.All(_exchange.Orders, o => Assert.True(o.ValidateOnly));
    }

    [Fact]
    public async Task LiveInvoicesWaitingWhenDryRunIsTurnedOnAreNotSoldLater()
    {
        Configure();
        _exchange.Balances["BTC"] = 0m;
        Invoice("inv-1", 0.1m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct); // waits for BTC on the exchange
        Assert.Equal(0.1m, State.Invoices["inv-1"].Remaining);

        Configure(dryRun: true);
        await service.RunAsync(_storeId, Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Equal(0m, State.Invoices["inv-1"].Remaining);
        Assert.Contains("isn't sold now that hedging is in dry run", State.Activity[0].Message);

        Configure();
        await service.RunAsync(_storeId, Ct);
        Assert.Empty(_exchange.Orders);
    }

    [Fact]
    public async Task AProcessingInvoiceWaitsToSettleOnceTheTriggerIsSettled()
    {
        var hedge = Configure(hedge: h => h.Trigger = HedgeTrigger.Processing);
        _exchange.Balances["BTC"] = 0m;
        Invoice("inv-1", 0.1m, status: HedgeInvoiceStatus.Processing);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        Assert.Equal(0.1m, State.Invoices["inv-1"].Remaining);

        hedge.Trigger = HedgeTrigger.Settled;
        _exchange.Balances["BTC"] = 1m;
        await service.RunAsync(_storeId, Ct);
        Assert.Empty(_exchange.Orders);
        Assert.False(State.Invoices.ContainsKey("inv-1"));
        Assert.Contains("isn't sold until it settles", State.Activity[0].Message);

        Invoice("inv-1", 0.1m, status: HedgeInvoiceStatus.Settled);
        await service.OnInvoiceAsync("inv-1", Ct);
        Assert.Equal(0.1m, Assert.Single(_exchange.Orders).Amount);
        Assert.Equal(0m, State.Invoices["inv-1"].Remaining);
    }

    [Fact]
    public void TheInvoiceScanStepsByWholeMicroseconds()
    {
        var at = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero).AddTicks(1230);
        Assert.Equal(at.AddTicks(10), BtcPayStoreInvoices.After(at));
        Assert.Equal(at.AddTicks(10), BtcPayStoreInvoices.After(at.AddTicks(7))); // never rounds back to the same microsecond
    }

    [Fact]
    public async Task QueuedInvoicesAreTakenAgainWhenTheAmountToHedgeChanges()
    {
        var hedge = Configure(hedge: h => h.Amount = HedgeAmount.BtcPaid);
        _exchange.Balances["BTC"] = 0m;
        Invoice("inv-1", 0.1m, btcValue: 0.06m); // 0.1 BTC paid for an invoice worth 0.06 BTC
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        Assert.Equal(0.1m, State.Invoices["inv-1"].Remaining);

        hedge.Amount = HedgeAmount.InvoiceValue;
        _exchange.Balances["BTC"] = 1m;
        await service.RunAsync(_storeId, Ct);
        Assert.Empty(_exchange.Orders); // the 0.1 queued before isn't sold
        Assert.Contains("taken again with the new amount to hedge", State.Activity[0].Message);

        await service.RunDueAsync(Ct); // the next run scans again at once
        Assert.Equal(0.06m, Assert.Single(_exchange.Orders).Amount);
        Assert.Equal(0m, State.Invoices["inv-1"].Remaining);
    }

    [Fact]
    public async Task ARunThatCrossesMidnightKeepsToTheNewDaysCap()
    {
        Configure(hedge: h =>
        {
            h.DailyCap = 0.1m;
            h.Markets["GBP"] = "EUR";
        });
        Invoice("cad", 0.1m);
        Invoice("gbp", 0.1m, currency: "GBP");
        _clock.Advance(TimeSpan.FromHours(11) + TimeSpan.FromMinutes(59)); // 23:59 UTC
        var crossed = false;
        _exchange.OnPrice = () =>
        {
            if (!crossed)
                _clock.Advance(TimeSpan.FromMinutes(2)); // the first market's order goes out after midnight
            crossed = true;
        };
        await Service().RunAsync(_storeId, Ct);
        Assert.Equal("CAD", Assert.Single(_exchange.Orders).Quote);
        Assert.Equal(0.1m, State.Sold.On(_clock.GetUtcNow(), "BTC"));
        Assert.Equal(0.1m, State.Invoices["gbp"].Remaining);
    }

    [Fact]
    public async Task AnOrderThatFillsAfterMidnightCountsOnTheNewDay()
    {
        Configure(hedge: h =>
        {
            h.DailyCap = 0.1m;
            h.Markets["GBP"] = "EUR";
        });
        Invoice("cad", 0.1m);
        Invoice("gbp", 0.1m, currency: "GBP");
        _clock.Advance(TimeSpan.FromHours(11) + TimeSpan.FromMinutes(59)); // 23:59 UTC
        var crossed = false;
        _exchange.OnSell = () =>
        {
            if (!crossed)
                _clock.Advance(TimeSpan.FromMinutes(2)); // sent before midnight, answered after it
            crossed = true;
        };
        await Service().RunAsync(_storeId, Ct);
        Assert.Equal("CAD", Assert.Single(_exchange.Orders).Quote);
        Assert.Equal(0.1m, State.Sold.On(_clock.GetUtcNow(), "BTC"));
        Assert.Equal(0.1m, State.Invoices["gbp"].Remaining);
    }

    [Fact]
    public async Task AFillFoundLaterOfAnOrderSentJustBeforeMidnightCountsOnTheNewDay()
    {
        Configure(hedge: h => h.DailyCap = 0.1m);
        Invoice("inv-1", 0.1m);
        _clock.Advance(TimeSpan.FromHours(12) - TimeSpan.FromSeconds(30)); // 23:59:30 UTC
        _exchange.FillUnknown = true;
        _exchange.OnSell = () => throw new HttpRequestException("timeout");
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        var pending = Assert.Single(State.Pending);

        // It filled, possibly after midnight; the next run finds out on the new day.
        _exchange.OnSell = null;
        _exchange.FillUnknown = false;
        _exchange.Found[pending.ClientOrderId] = new OrderLookup(["OAAAAA-BBBBB-CCCCCC"], Open: false, ExecutedAmount: 0.1m);
        _clock.Advance(TimeSpan.FromMinutes(5));
        Invoice("inv-2", 0.1m);
        await service.OnInvoiceAsync("inv-2", Ct);
        Assert.Single(_exchange.Orders); // today's cap is used by the late fill
        Assert.Equal(0.1m, State.Sold.On(_clock.GetUtcNow(), "BTC"));
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("live")]
    [InlineData("market")]
    public async Task SettingsChangedDuringADryRunStopTheCheck(string change)
    {
        Configure(dryRun: true);
        _exchange.OnPrice = () =>
        {
            var settings = _repository.Settings[_storeId];
            switch (change)
            {
                case "pause": settings.Paused = true; break;
                case "live": settings.Hedge.DryRun = false; break;
                default: settings.Hedge.Markets["CAD"] = "USD"; break;
            }
        };
        Invoice("inv-1", 0.1m);
        await Service().OnInvoiceAsync("inv-1", Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Equal(0.1m, State.Invoices["inv-1"].Remaining);
        Assert.Contains("settings changed during the run", State.Activity[0].Message);
    }

    [Fact]
    public async Task InvoicesOfAnotherStoreAreNotHedgedForThisOne()
    {
        Configure();
        Invoice("inv-1", 0.1m);
        await Service().OnInvoicesAsync("another-store", ["inv-1"], Ct);
        Assert.Empty(_exchange.Orders);
        Assert.False(_repository.HedgeStates.ContainsKey(_storeId));
    }

    [Fact]
    public async Task AnInvoiceThatCantBeReadIsFoundByListingTheStore()
    {
        Configure();
        Invoice("inv-1", 0.1m);
        Invoice("inv-2", 0.1m);
        _invoices.ReadFailures = 1;
        await Service().OnInvoicesAsync(_storeId, ["inv-1", "inv-2"], Ct);
        Assert.Equal(1, _invoices.Scans);
        Assert.Equal([0.2m], _exchange.Orders.Select(o => o.Amount));
    }

    [Fact]
    public async Task AnInvoiceThatCantBeReadOrListedIsRecorded()
    {
        Configure();
        Invoice("inv-1", 0.1m);
        _invoices.ReadFailures = 1;
        _invoices.ScanError = new InvalidOperationException("database unavailable");
        await Service().OnInvoicesAsync(_storeId, ["inv-1"], Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Contains("Could not list the store's paid invoices", State.Activity[0].Message);

        _invoices.ScanError = null;
        _clock.Advance(HedgeService.ScanInterval);
        await Service().RunDueAsync(Ct); // the next scan picks it up
        Assert.Single(_exchange.Orders);
    }

    [Fact]
    public async Task AStoreWaitingOnItsExchangeDoesNotHoldUpAnotherStore()
    {
        Configure();
        var other = "hedge-store-" + Guid.NewGuid().ToString("N");
        _repository.Settings[other] = _repository.Settings[_storeId];
        Invoice("slow", 0.1m);
        _invoices.Invoices["fast"] = new HedgeInvoice("fast", other, HedgeInvoiceStatus.Settled, "CAD", Start.AddHours(-1), 0.1m, null);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var sells = 0;
        _exchange.OnSell = () =>
        {
            if (Interlocked.Increment(ref sells) != 1)
                return;
            entered.SetResult();
            release.Task.Wait(Ct); // the first store's sell hangs
        };
        using var listener = new HedgeInvoiceListener(new EventAggregator(new BTCPayServer.Logging.Logs()), Service(),
            NullLogger<HedgeInvoiceListener>.Instance);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = listener.RunAsync(cts.Token);
        try
        {
            listener.Signal(_storeId, "slow");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            listener.Signal(other, "fast");
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (_exchange.Orders.Count < 2 && DateTime.UtcNow < deadline)
                await Task.Delay(10, Ct);
            Assert.Equal(2, _exchange.Orders.Count); // the other store sold while the first one was still waiting
        }
        finally
        {
            release.TrySetResult();
            await cts.CancelAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task DailyCapHoldsTheRestForTomorrow()
    {
        Configure(hedge: h => h.DailyCap = 0.1m);
        Invoice("inv-1", 0.08m);
        Invoice("inv-2", 0.08m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        await service.OnInvoiceAsync("inv-2", Ct);
        Assert.Equal([0.08m], _exchange.Orders.Select(o => o.Amount)); // 0.02 left today, below the minimum
        Assert.Contains("today's cap of 0.1 BTC", State.Activity[0].Message);

        _clock.Advance(TimeSpan.FromDays(1));
        await service.RunAsync(_storeId, Ct);
        Assert.Equal([0.08m, 0.08m], _exchange.Orders.Select(o => o.Amount));
    }

    [Fact]
    public async Task BidBelowTheFloorWaits()
    {
        Configure();
        _exchange.Price = new MarketPrice(Last: 90_000m, Bid: 97_000m, DailyAverage: 100_000m);
        Invoice("inv-1", 0.1m);
        await Service().OnInvoiceAsync("inv-1", Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Contains("best bid", State.Activity[0].Message);
        Assert.Equal(0.1m, State.Invoices["inv-1"].Remaining);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("dry run")]
    [InlineData("market")]
    [InlineData("key")]
    [InlineData("turned off and on")]
    [InlineData("trigger")]
    [InlineData("amount")]
    public async Task SettingsChangedDuringTheRunStopTheSell(string change)
    {
        Configure();
        _exchange.OnPrice = () =>
        {
            var settings = _repository.Settings[_storeId];
            switch (change)
            {
                case "pause": settings.Paused = true; break;
                case "dry run": settings.Hedge.DryRun = true; break;
                case "market": settings.Hedge.Markets["CAD"] = "USD"; break;
                case "turned off and on": settings.Hedge.EnabledSince = Start; break;
                case "trigger": settings.Hedge.Trigger = settings.Hedge.Trigger == HedgeTrigger.Settled ? HedgeTrigger.Processing : HedgeTrigger.Settled; break;
                case "amount": settings.Hedge.Amount = settings.Hedge.Amount == HedgeAmount.BtcPaid ? HedgeAmount.InvoiceValue : HedgeAmount.BtcPaid; break;
                default: settings.ProtectedApiSecret = Protector.Protect("another-secret"); break;
            }
        };
        Invoice("inv-1", 0.1m);
        await Service().OnInvoiceAsync("inv-1", Ct);
        Assert.Empty(_exchange.Orders);
        Assert.Empty(State.Pending);
        Assert.Contains("settings changed during the run", State.Activity[0].Message);
    }

    [Fact]
    public async Task RemovedPendingOrderCountsAsSold()
    {
        Configure();
        _exchange.OnSell = () => throw new HttpRequestException("timeout");
        Invoice("inv-1", 0.1m);
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        var pending = Assert.Single(State.Pending);
        _clock.Advance(TimeSpan.FromDays(1)); // removed the next day: counts today

        Assert.True(await service.RemovePendingAsync(_storeId, pending.ClientOrderId, Ct));
        Assert.False(await service.RemovePendingAsync(_storeId, pending.ClientOrderId, Ct));
        Assert.Equal(0m, State.Invoices["inv-1"].Remaining);
        Assert.Equal(0.1m, State.Sold.On(_clock.GetUtcNow(), "BTC"));
    }

    [Fact]
    public async Task MissedInvoicesAreFoundByTheScan()
    {
        Configure();
        Invoice("missed", 0.1m);
        var service = Service();
        await service.RunDueAsync(Ct);
        Assert.Single(_exchange.Orders);
        Assert.Equal(1, _invoices.Scans);

        await service.RunDueAsync(Ct); // nothing queued and the scan isn't due: the store isn't run
        Assert.Equal(1, _invoices.Scans);
        _clock.Advance(HedgeService.ScanInterval);
        await service.RunDueAsync(Ct);
        Assert.Equal(2, _invoices.Scans);
    }

    [Fact]
    public async Task HedgeNowAlwaysLooksForPaidInvoices()
    {
        Configure();
        var service = Service();
        await service.RunDueAsync(Ct); // a scan, finding nothing
        Assert.Equal(1, _invoices.Scans);
        Invoice("missed", 0.1m); // its event was missed, and the next scheduled scan isn't due yet
        await service.RunAsync(_storeId, Ct);
        Assert.Equal(2, _invoices.Scans);
        Assert.Single(_exchange.Orders);
    }

    [Fact]
    public async Task ScanFailuresAreReported()
    {
        Configure();
        _invoices.ScanError = new InvalidOperationException("database unavailable");
        await Service().RunAsync(_storeId, Ct);
        Assert.Contains("Could not list the store's paid invoices", State.Activity[0].Message);
        Assert.Null(State.LastScan);
    }

    [Fact]
    public async Task PausedOrDisabledStoresDoNothing()
    {
        Configure();
        Invoice("inv-1", 0.1m);
        _repository.Settings[_storeId].Paused = true;
        var service = Service();
        await service.OnInvoiceAsync("inv-1", Ct);
        Assert.Equal(HedgeRunResult.Paused, await service.RunAsync(_storeId, Ct));
        _repository.Settings[_storeId].Paused = false;
        _repository.Settings[_storeId].Hedge.Enabled = false;
        Assert.Equal(HedgeRunResult.Disabled, await service.RunAsync(_storeId, Ct));
        Assert.Empty(_exchange.Orders);
    }

    [Fact]
    public async Task NoKeyIsReported()
    {
        Configure();
        _repository.Settings[_storeId].ProtectedApiSecret = null;
        Invoice("inv-1", 0.1m);
        await Service().OnInvoiceAsync("inv-1", Ct);
        Assert.Contains("No exchange key", State.Activity[0].Message);
        Assert.Equal(0.1m, State.Invoices["inv-1"].Remaining); // sold once a key is back
    }

    [Fact]
    public void HedgedInvoicesAreForgottenAfterAWhile()
    {
        var state = new HedgeState();
        state.Invoices["done"] = new HedgedInvoice { Amount = 1, Remaining = 0, AddedAt = Start };
        state.Invoices["queued"] = new HedgedInvoice { Amount = 1, Remaining = 1, AddedAt = Start };
        state.Prune(Start.AddDays(1));
        Assert.Equal(["queued"], state.Invoices.Keys);
        Assert.True(HedgeState.KeepHedged > HedgeService.MaxInvoiceAge); // forgotten only once too old to hedge again
    }

    [Theory]
    [InlineData(InvoiceEventCode.PaidInFull, true)]
    [InlineData(InvoiceEventCode.Confirmed, true)]
    [InlineData(InvoiceEventCode.Completed, true)]
    [InlineData(InvoiceEventCode.MarkedCompleted, true)]
    [InlineData(InvoiceEventCode.PaidAfterExpiration, true)]
    [InlineData(InvoiceEventCode.Created, false)]
    [InlineData(InvoiceEventCode.Expired, false)]
    [InlineData(InvoiceEventCode.MarkedInvalid, false)]
    public void InvoiceEventsThatCanTriggerAHedge(InvoiceEventCode code, bool triggers) =>
        Assert.Equal(triggers, HedgeInvoiceListener.Triggers(code));
}
