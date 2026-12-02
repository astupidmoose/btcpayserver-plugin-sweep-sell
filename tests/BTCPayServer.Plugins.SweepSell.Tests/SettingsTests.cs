using BTCPayServer.Plugins.SweepSell.Conversion;
using BTCPayServer.Plugins.SweepSell.Controllers;
using BTCPayServer.Plugins.SweepSell.Exchanges;
using BTCPayServer.Plugins.SweepSell.Exchanges.Kraken;
using BTCPayServer.Plugins.SweepSell.Hedging;
using BTCPayServer.Plugins.SweepSell.Settings;
using BTCPayServer.Plugins.SweepSell.Sweeping;
using Microsoft.AspNetCore.DataProtection;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.SweepSell.Tests;

public class SettingsTests
{
    static readonly SecretProtector Protector = new(new EphemeralDataProtectionProvider());

    static SweepSellSettings Saved() => new()
    {
        ExchangeId = "kraken",
        ProtectedApiKey = Protector.Protect("old-key"),
        ProtectedApiSecret = Protector.Protect("old-secret")
    };

    [Theory]
    [InlineData(false, true, null)]
    [InlineData(false, false, "Sweep to the exchange is off")]
    [InlineData(true, true, "Pause everything is on")]
    [InlineData(true, false, "Pause everything is on")]
    public void TheSettingsPageSaysWhyAFeatureDoesntRun(bool paused, bool enabled, string? why)
    {
        var note = SweepSellSettingsViewModel.NotRunning(paused, enabled, "Sweep to the exchange");
        if (why is null)
            Assert.Null(note);
        else
            Assert.StartsWith(why, note);
    }

    [Fact]
    public void SavedSettingsNeverContainThePlainKey()
    {
        var settings = UISweepSellController.Apply(new SweepSellSettings(),
            new SweepSellSettingsViewModel { ExchangeId = "kraken", ApiKey = "my-key", ApiSecret = "my-secret" }, Protector);
        var json = JsonConvert.SerializeObject(settings);
        Assert.DoesNotContain("my-key", json);
        Assert.DoesNotContain("my-secret", json);
        var credentials = Protector.Credentials(settings)!;
        Assert.Equal("my-key", credentials.ApiKey);
        Assert.Equal("my-secret", credentials.ApiSecret);
    }

    [Fact]
    public void EmptyFieldsKeepTheSavedKey()
    {
        var settings = UISweepSellController.Apply(Saved(), new SweepSellSettingsViewModel { ExchangeId = "kraken", Paused = true }, Protector);
        Assert.True(settings.Paused);
        Assert.Equal("old-key", Protector.Credentials(settings)!.ApiKey);
    }

    [Fact]
    public void RemoveClearsTheKey()
    {
        var settings = UISweepSellController.Apply(Saved(), new SweepSellSettingsViewModel { ExchangeId = "kraken", ClearCredentials = true }, Protector);
        Assert.False(settings.HasCredentials);
        Assert.Null(Protector.Credentials(settings));
    }

    [Fact]
    public void RemoveWinsOverAutofilledKeyFields()
    {
        var settings = UISweepSellController.Apply(Saved(),
            new SweepSellSettingsViewModel { ExchangeId = "kraken", ClearCredentials = true, ApiKey = "autofilled", ApiSecret = "autofilled" }, Protector);
        Assert.False(settings.HasCredentials);
    }

    [Fact]
    public void SwitchingExchangeForgetsTheKey()
    {
        var settings = UISweepSellController.Apply(Saved(), new SweepSellSettingsViewModel { ExchangeId = "other" }, Protector);
        Assert.False(settings.HasCredentials);
    }

    static readonly ExchangeRegistry Exchanges = new([new KrakenConnector(new HttpClient())]);

    [Fact]
    public void RemoveWorksWhenOnlyOneKeyFieldWasAutofilled()
    {
        Assert.Empty(UISweepSellController.Validate(
            new SweepSellSettingsViewModel { ExchangeId = "kraken", ClearCredentials = true, ApiKey = "autofilled" }, Exchanges));
        Assert.Single(UISweepSellController.Validate(new SweepSellSettingsViewModel { ExchangeId = "kraken", ApiKey = "only-one" }, Exchanges));
    }

    [Fact]
    public void KeyNeedsAnExchange()
    {
        var errors = UISweepSellController.Validate(new SweepSellSettingsViewModel { ApiKey = "my-key", ApiSecret = "my-secret" }, Exchanges);
        Assert.Equal(nameof(SweepSellSettingsViewModel.ExchangeId), Assert.Single(errors).Field);
    }

    [Fact]
    public void ConvertSettingsAreParsedAndSaved()
    {
        var settings = UISweepSellController.Apply(Saved(), new SweepSellSettingsViewModel
        {
            ExchangeId = "kraken", ConvertEnabled = true, ConvertDryRun = false, ConvertAssets = "doge, LTC  doge;xmr", ConvertTarget = " btc ",
            ConvertIntervalMinutes = 30
        }, Protector);
        Assert.True(settings.Convert.Enabled);
        Assert.False(settings.Convert.DryRun);
        Assert.Equal(["DOGE", "LTC", "XMR"], settings.Convert.Assets);
        Assert.Equal("BTC", settings.Convert.TargetAsset);
        Assert.Equal(30, settings.Convert.IntervalMinutes);
        Assert.Equal("old-key", Protector.Credentials(settings)!.ApiKey); // the key is kept
    }

    [Theory]
    [InlineData("DOGE", "BTC", 15, true, null)]
    [InlineData("DO GE!", "BTC", 15, false, nameof(SweepSellSettingsViewModel.ConvertAssets))]
    [InlineData("DOGE, BTC", "BTC", 15, false, nameof(SweepSellSettingsViewModel.ConvertAssets))]
    [InlineData("DOGE", "", 15, false, nameof(SweepSellSettingsViewModel.ConvertTarget))]
    [InlineData("DOGE", "BTC", 1, false, nameof(SweepSellSettingsViewModel.ConvertIntervalMinutes))]
    [InlineData("", "BTC", 15, true, nameof(SweepSellSettingsViewModel.ConvertAssets))] // enabled with nothing to convert
    // Kraken's other names for a coin: balances are keyed by our ticker, so XDG would never find any DOGE to sell.
    [InlineData("XDG", "BTC", 15, false, nameof(SweepSellSettingsViewModel.ConvertAssets))]
    [InlineData("DOGE, xbt", "USD", 15, false, nameof(SweepSellSettingsViewModel.ConvertAssets))]
    [InlineData("DOGE", "XBT", 15, false, nameof(SweepSellSettingsViewModel.ConvertTarget))]
    [InlineData("XMR, ETH, ZEC", "BTC", 15, true, null)]
    public void ConvertSettingsAreValidated(string assets, string target, int interval, bool enabled, string? errorField)
    {
        var errors = UISweepSellController.Validate(new SweepSellSettingsViewModel
        {
            ExchangeId = "kraken", ConvertEnabled = enabled, ConvertAssets = assets, ConvertTarget = target, ConvertIntervalMinutes = interval
        }, Exchanges).ToList();
        if (errorField is null)
            Assert.Empty(errors);
        else
            Assert.Contains(errors, e => e.Field == errorField);
    }

    static PendingOrder PendingWith(string exchangeId, string apiKey) => new()
    {
        ClientOrderId = Guid.NewGuid(),
        ExchangeId = exchangeId,
        KeyFingerprint = new ExchangeCredentials(apiKey, "unused").Fingerprint(),
        Asset = "DOGE",
        TargetAsset = "BTC",
        Amount = 300m
    };

    [Theory]
    [InlineData(false, "kraken", "new-key", false)] // nothing pending: anything goes
    [InlineData(true, "kraken", null, false)] // settings saved with the same key
    [InlineData(true, "kraken", "old-key", false)] // the original key typed again, e.g. after removing it
    [InlineData(true, "kraken", "new-key", true)] // another key can't look the order up
    [InlineData(true, "other", "old-key", true)] // nor can the same key name on another exchange
    public void PendingOrdersAllowOnlyTheirOwnKey(bool pending, string exchangeId, string? apiKey, bool blocked)
    {
        var updated = UISweepSellController.Apply(Saved(), new SweepSellSettingsViewModel
        {
            ExchangeId = exchangeId, ApiKey = apiKey, ApiSecret = apiKey is null ? null : "a-secret"
        }, Protector);
        PendingOrder[] orders = pending ? [PendingWith("kraken", "old-key")] : [];
        Assert.Equal(blocked, UISweepSellController.PendingConflict(updated, orders, Protector) is not null);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SavesWithoutAKeyAreNeverBlockedByPendingOrders(bool clear, bool switchExchange)
    {
        // Removing the key, or switching exchange (which forgets it), leaves nothing to look orders up with.
        var updated = UISweepSellController.Apply(Saved(), new SweepSellSettingsViewModel
        {
            ExchangeId = switchExchange ? "other" : "kraken", ClearCredentials = clear
        }, Protector);
        Assert.False(UISweepSellController.KeyChanges(Saved(), updated));
        Assert.Null(UISweepSellController.PendingConflict(updated, [PendingWith("kraken", "old-key")], Protector));
    }

    [Theory]
    [InlineData(null, false)] // pausing or other settings
    [InlineData("old-key", true)] // retyped: checked again, and allowed
    [InlineData("new-key", true)]
    public void KeyChangesAreDetected(string? apiKey, bool changes)
    {
        var saved = Saved();
        var updated = UISweepSellController.Apply(saved, new SweepSellSettingsViewModel
        {
            ExchangeId = "kraken", Paused = true, ApiKey = apiKey, ApiSecret = apiKey is null ? null : "a-secret"
        }, Protector);
        Assert.Equal(changes, UISweepSellController.KeyChanges(saved, updated));
    }

    [Theory]
    [InlineData("2", "0", true)]
    [InlineData("0.05", "0", false)] // too tight to ever fill
    [InlineData("25", "0", false)] // too loose
    [InlineData("2", "-1", false)]
    public void PriceFloorAndCapAreValidated(string slippage, string cap, bool valid)
    {
        var errors = UISweepSellController.Validate(new SweepSellSettingsViewModel
        {
            ExchangeId = "kraken", ConvertAssets = "DOGE", ConvertTarget = "BTC",
            ConvertMaxSlippagePercent = decimal.Parse(slippage, System.Globalization.CultureInfo.InvariantCulture),
            ConvertDailyCap = decimal.Parse(cap, System.Globalization.CultureInfo.InvariantCulture)
        }, Exchanges);
        Assert.Equal(valid, !errors.Any());
    }

    [Fact]
    public void ConvertNeedsAnExchange()
    {
        var errors = UISweepSellController.Validate(new SweepSellSettingsViewModel { ConvertEnabled = true, ConvertAssets = "DOGE" }, Exchanges);
        Assert.Contains(errors, e => e.Field == nameof(SweepSellSettingsViewModel.ConvertEnabled));
    }

    [Fact]
    public void KeyWithoutAnExchangeIsNotSaved()
    {
        var settings = UISweepSellController.Apply(new SweepSellSettings(),
            new SweepSellSettingsViewModel { ApiKey = "my-key", ApiSecret = "my-secret" }, Protector);
        Assert.False(settings.HasCredentials);
    }

    [Fact]
    public void NewPairReplacesTheKey()
    {
        var settings = UISweepSellController.Apply(Saved(),
            new SweepSellSettingsViewModel { ExchangeId = "kraken", ApiKey = " new-key ", ApiSecret = "new-secret" }, Protector);
        Assert.Equal("new-key", Protector.Credentials(settings)!.ApiKey);
    }

    [Fact]
    public void KeyFromAnotherKeyRingReadsAsMissing()
    {
        var other = new SecretProtector(new EphemeralDataProtectionProvider());
        Assert.Null(other.Credentials(Saved()));
    }

    [Fact]
    public void SweepSettingsAreParsedAndSaved()
    {
        var settings = UISweepSellController.Apply(Saved(), new SweepSellSettingsViewModel
        {
            ExchangeId = "kraken",
            SweepEnabled = true,
            SweepDryRun = false,
            SweepIntervalMinutes = 30,
            SweepFeeTargetBlocks = 3,
            SweepRules =
            [
                new SweepRuleViewModel
                {
                    CryptoCode = " btc ", Enabled = true, MinimumBalance = 0.01m, ColdPercent = 25, ColdDestination = " xpub-cold ",
                    ColdStartIndex = 4, DailyCap = 0.5m, IncludeUnconfirmed = true, MinimumFeeRate = 3, WalletStatus = "Hot wallet"
                },
                new SweepRuleViewModel { CryptoCode = "LTC", ColdDestination = " " }
            ]
        }, Protector);
        Assert.Equal((true, false, 30, 3), (settings.Sweep.Enabled, settings.Sweep.DryRun, settings.Sweep.IntervalMinutes, settings.Sweep.FeeTargetBlocks));
        var btc = settings.Sweep.Rules[0];
        Assert.Equal(("BTC", true, 0.01m, 25m, "xpub-cold", 4, 0.5m, true),
            (btc.CryptoCode, btc.Enabled, btc.MinimumBalance, btc.ColdPercent, btc.ColdDestination, btc.ColdStartIndex, btc.DailyCap, btc.IncludeUnconfirmed));
        Assert.Equal(3m, btc.MinimumFeeRate);
        Assert.Equal(0m, settings.Sweep.Rules[1].MinimumFeeRate);
        Assert.Equal(("LTC", false, null), (settings.Sweep.Rules[1].CryptoCode, settings.Sweep.Rules[1].Enabled, settings.Sweep.Rules[1].ColdDestination));
    }

    [Fact]
    public void SweepIsOffAndDryRunByDefault()
    {
        var sweep = new SweepSellSettings().Sweep;
        Assert.False(sweep.Enabled);
        Assert.True(sweep.DryRun);
        Assert.True(new SweepSellSettingsViewModel().SweepDryRun);
        Assert.False(new SweepRule().IncludeUnconfirmed);
    }

    static SweepSellSettingsViewModel SweepForm(Action<SweepRuleViewModel>? rule = null, Action<SweepSellSettingsViewModel>? form = null)
    {
        var btc = new SweepRuleViewModel { CryptoCode = "BTC", Enabled = true, MinimumBalance = 0.01m };
        rule?.Invoke(btc);
        var vm = new SweepSellSettingsViewModel { ExchangeId = "kraken", SweepEnabled = true, SweepRules = [btc] };
        form?.Invoke(vm);
        return vm;
    }

    static List<string> SweepErrors(SweepSellSettingsViewModel vm) =>
        UISweepSellController.ValidateSweep(vm, new FakeWallets()).Select(e => e.Field).ToList();

    [Fact]
    public void ValidSweepFormHasNoErrors() => Assert.Empty(SweepErrors(SweepForm()));

    [Theory]
    [InlineData("0", true)]
    [InlineData("3", true)]
    [InlineData("0.5", true)]
    [InlineData("2000", true)]
    [InlineData("-1", false)]
    [InlineData("2000.01", false)]
    public void LowestFeeRateIsValidated(string rate, bool valid)
    {
        var errors = SweepErrors(SweepForm(r => r.MinimumFeeRate = decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture)));
        if (valid)
            Assert.Empty(errors);
        else
            Assert.Equal("SweepRules[0].MinimumFeeRate", Assert.Single(errors));
    }

    [Theory]
    [InlineData("min", "SweepRules[0].MinimumBalance")]
    [InlineData("cap", "SweepRules[0].DailyCap")]
    [InlineData("cold100", "SweepRules[0].ColdPercent")]
    [InlineData("coldNegative", "SweepRules[0].ColdPercent")]
    [InlineData("coldNoDestination", "SweepRules[0].ColdDestination")]
    [InlineData("badCold", "SweepRules[0].ColdDestination")]
    [InlineData("index", "SweepRules[0].ColdStartIndex")]
    [InlineData("code", "SweepRules[0].CryptoCode")]
    public void SweepRulesAreValidated(string problem, string field)
    {
        var vm = SweepForm(r =>
        {
            switch (problem)
            {
                case "min": r.MinimumBalance = -1; break;
                case "cap": r.DailyCap = -1; break;
                case "cold100": r.ColdPercent = 100; r.ColdDestination = "cold-address"; break;
                case "coldNegative": r.ColdPercent = -1; break;
                case "coldNoDestination": r.ColdPercent = 10; break;
                case "badCold": r.ColdPercent = 10; r.ColdDestination = "bad-address"; break;
                case "index": r.ColdStartIndex = -1; break;
                default: r.CryptoCode = "B T C"; break;
            }
        });
        Assert.Equal([field], SweepErrors(vm));
    }

    [Theory]
    [InlineData("interval", "SweepIntervalMinutes")]
    [InlineData("fee", "SweepFeeTargetBlocks")]
    [InlineData("exchange", "SweepEnabled")]
    [InlineData("noCoin", "SweepEnabled")]
    [InlineData("duplicate", "SweepRules[1].CryptoCode")]
    public void SweepOptionsAreValidated(string problem, string field)
    {
        var vm = SweepForm(form: f =>
        {
            switch (problem)
            {
                case "interval": f.SweepIntervalMinutes = 1; break;
                case "fee": f.SweepFeeTargetBlocks = 0; break;
                case "exchange": f.ExchangeId = null; break;
                case "noCoin": f.SweepRules[0].Enabled = false; break;
                default: f.SweepRules.Add(new SweepRuleViewModel { CryptoCode = "btc" }); break;
            }
        });
        Assert.Equal([field], SweepErrors(vm));
    }

    [Fact]
    public void SweepOffNeedsNoCoinOrExchange() =>
        Assert.Empty(SweepErrors(SweepForm(r => r.Enabled = false, f =>
        {
            f.SweepEnabled = false;
            f.ExchangeId = null;
        })));

    static SweepSellSettings Sweeping(bool enabled = true) => new()
    {
        ExchangeId = "kraken",
        ProtectedApiKey = Protector.Protect("old-key"),
        ProtectedApiSecret = Protector.Protect("old-secret"),
        Sweep = new SweepSettings { Enabled = enabled, Rules = [new SweepRule { CryptoCode = "BTC", Enabled = true, MinimumBalance = 0.01m }] }
    };

    [Fact]
    public void ListingAnotherWalletsCoinIsNotASweepChange()
    {
        var saved = Sweeping();
        var updated = Sweeping();
        updated.Sweep.Rules[0].MinimumBalance = 0.010m;
        updated.Sweep.Rules.Add(new SweepRule { CryptoCode = "LTC" });
        updated.Paused = true;
        updated.ProtectedApiKey = saved.ProtectedApiKey;
        updated.ProtectedApiSecret = saved.ProtectedApiSecret;
        Assert.False(UISweepSellController.ChangesSweeps(saved, updated));
    }

    [Theory]
    [InlineData("rule")]
    [InlineData("cold")]
    [InlineData("dry run")]
    [InlineData("new rule")]
    [InlineData("key")]
    [InlineData("exchange")]
    public void SweepChangesAreDetected(string change)
    {
        var saved = Sweeping();
        var updated = Sweeping();
        updated.ProtectedApiKey = saved.ProtectedApiKey;
        updated.ProtectedApiSecret = saved.ProtectedApiSecret;
        switch (change)
        {
            case "rule": updated.Sweep.Rules[0].MinimumBalance = 0.02m; break;
            case "cold": updated.Sweep.Rules[0].ColdPercent = 10; updated.Sweep.Rules[0].ColdDestination = "cold-address"; break;
            case "dry run": updated.Sweep.DryRun = false; break;
            case "new rule": updated.Sweep.Rules.Add(new SweepRule { CryptoCode = "LTC", Enabled = true }); break;
            case "key": updated.ProtectedApiSecret = Protector.Protect("new-secret"); break;
            default: updated.ExchangeId = "other"; break;
        }
        Assert.True(UISweepSellController.ChangesSweeps(saved, updated));
    }

    [Fact]
    public void ResumingWhileSweepingIsOnIsASweepChange()
    {
        var saved = Sweeping();
        saved.Paused = true;
        var resumed = Sweeping();
        (resumed.ProtectedApiKey, resumed.ProtectedApiSecret) = (saved.ProtectedApiKey, saved.ProtectedApiSecret);
        Assert.True(UISweepSellController.ChangesSweeps(saved, resumed));
        // Pausing never needs wallet permissions, and resuming with sweeping off doesn't let anything be swept.
        Assert.False(UISweepSellController.ChangesSweeps(resumed, saved));
        var off = Sweeping(enabled: false);
        off.Paused = true;
        var offResumed = Sweeping(enabled: false);
        (offResumed.ProtectedApiKey, offResumed.ProtectedApiSecret) = (off.ProtectedApiKey, off.ProtectedApiSecret);
        Assert.False(UISweepSellController.ChangesSweeps(off, offResumed));
    }

    [Fact]
    public void KeyChangesWhileSweepingIsOffAreNotSweepChanges()
    {
        var saved = Sweeping(enabled: false);
        var updated = Sweeping(enabled: false);
        Assert.True(UISweepSellController.KeyChanges(saved, updated)); // a new key, but nothing is swept to it
        Assert.False(UISweepSellController.ChangesSweeps(saved, updated));
        Assert.False(UISweepSellController.ChangesSweeps(saved, new SweepSellSettings { Sweep = saved.Sweep })); // removing the key
    }

    static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HedgeSettingsAreParsedAndSaved()
    {
        var settings = UISweepSellController.Apply(Saved(), new SweepSellSettingsViewModel
        {
            ExchangeId = "kraken",
            HedgeEnabled = true,
            HedgeDryRun = false,
            HedgeTrigger = HedgeTrigger.Processing,
            HedgeAmount = HedgeAmount.InvoiceValue,
            HedgeMarkets = "gbp=cad; EUR = CAD",
            HedgeDefaultMarket = " usd ",
            HedgeMaxSlippagePercent = 1.5m,
            HedgeDailyCap = 0.5m
        }, Protector, Now);
        var hedge = settings.Hedge;
        Assert.Equal((true, false, HedgeTrigger.Processing, HedgeAmount.InvoiceValue, "USD", 1.5m, 0.5m, Now),
            (hedge.Enabled, hedge.DryRun, hedge.Trigger, hedge.Amount, hedge.DefaultMarket, hedge.MaxSlippagePercent, hedge.DailyCap, hedge.EnabledSince!.Value));
        Assert.Equal(new Dictionary<string, string> { ["GBP"] = "CAD", ["EUR"] = "CAD" }, hedge.Markets);
        Assert.Equal("CAD", hedge.MarketFor("gbp"));
        Assert.Equal("USD", hedge.MarketFor("AUD"));
    }

    [Fact]
    public void HedgeIsOffDryRunAndOnSettledByDefault()
    {
        var hedge = new SweepSellSettings().Hedge;
        Assert.Equal((false, true, HedgeTrigger.Settled, HedgeAmount.BtcPaid), (hedge.Enabled, hedge.DryRun, hedge.Trigger, hedge.Amount));
        Assert.Equal("CAD", hedge.MarketFor("cad")); // the invoice currency itself
        Assert.True(new SweepSellSettingsViewModel().HedgeDryRun);
    }

    [Fact]
    public void HedgeStartsFromWhenItIsTurnedOn()
    {
        var on = new SweepSellSettingsViewModel { ExchangeId = "kraken", HedgeEnabled = true };
        var first = UISweepSellController.Apply(Saved(), on, Protector, Now);
        Assert.Equal(Now, first.Hedge.EnabledSince);
        var kept = UISweepSellController.Apply(first, on, Protector, Now.AddDays(1));
        Assert.Equal(Now, kept.Hedge.EnabledSince);
        var off = UISweepSellController.Apply(kept, new SweepSellSettingsViewModel { ExchangeId = "kraken" }, Protector, Now.AddDays(2));
        Assert.Null(off.Hedge.EnabledSince);
        Assert.Equal(Now.AddDays(3), UISweepSellController.Apply(off, on, Protector, Now.AddDays(3)).Hedge.EnabledSince);
    }

    static List<string> HedgeErrors(Action<SweepSellSettingsViewModel> form)
    {
        var vm = new SweepSellSettingsViewModel { ExchangeId = "kraken", HedgeEnabled = true };
        form(vm);
        return UISweepSellController.ValidateHedge(vm).Select(e => e.Field).ToList();
    }

    [Fact]
    public void ValidHedgeFormHasNoErrors() => Assert.Empty(HedgeErrors(f => f.HedgeMarkets = "GBP=CAD, EUR=CAD"));

    [Theory]
    [InlineData("markets", "HedgeMarkets")]
    [InlineData("marketBtc", "HedgeMarkets")]
    [InlineData("default", "HedgeDefaultMarket")]
    [InlineData("defaultBtc", "HedgeDefaultMarket")]
    [InlineData("slippage", "HedgeMaxSlippagePercent")]
    [InlineData("cap", "HedgeDailyCap")]
    [InlineData("exchange", "HedgeEnabled")]
    [InlineData("convertBtc", "ConvertAssets")]
    public void HedgeOptionsAreValidated(string problem, string field) =>
        Assert.Equal([field], HedgeErrors(f =>
        {
            switch (problem)
            {
                case "markets": f.HedgeMarkets = "GBP CAD"; break;
                case "marketBtc": f.HedgeMarkets = "GBP=BTC"; break;
                case "default": f.HedgeDefaultMarket = "U S D"; break;
                case "defaultBtc": f.HedgeDefaultMarket = "btc"; break;
                case "slippage": f.HedgeMaxSlippagePercent = 50; break;
                case "cap": f.HedgeDailyCap = -1; break;
                case "exchange": f.ExchangeId = null; break;
                default:
                    f.ConvertEnabled = true;
                    f.ConvertAssets = "LTC, btc";
                    break;
            }
        }));
}
