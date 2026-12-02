#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SweepSell.Conversion;
using BTCPayServer.Plugins.SweepSell.Exchanges;
using BTCPayServer.Plugins.SweepSell.Settings;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.SweepSell.Sweeping;

public enum SweepRunResult
{
    /// <summary>The run went through its steps; what happened is in the store's activity.</summary>
    Ran,
    Paused,
    Disabled,
    /// <summary>Another sweep run of the same store was in progress.</summary>
    Busy
}

/// <summary>
/// Sweeps each store's hot wallets to its exchange (and a share to a cold wallet), then converts at the exchange as
/// soon as the deposit is credited. Each signed sweep is saved as pending before it is broadcast, and only that same
/// transaction is ever rebroadcast, so a lost answer or a restart never sends twice.
/// </summary>
public class SweepService(ISweepSellRepository repository, SecretProtector protector, ExchangeRegistry exchanges, IStoreWallets wallets,
    ConvertService convert, TimeProvider clock, ILogger<SweepService> logger)
{
    /// <summary>How many stores sweep at the same time, so one slow wallet or exchange doesn't hold up the others.</summary>
    public const int MaxParallelStores = 4;

    /// <summary>How long a sweep's deposit is watched for on the exchange before the owner is asked to check it.</summary>
    public static readonly TimeSpan DepositWatchLimit = TimeSpan.FromHours(24);

    /// <summary>How often a waiting sweep is checked for a replacement, unless the exchange reports it failed or its watch is ending.</summary>
    public static readonly TimeSpan ReplacementCheckInterval = TimeSpan.FromMinutes(10);

    /// <summary>Most replaced transactions kept per waiting sweep.</summary>
    const int MaxReplacedTxids = 25;

    static readonly ConcurrentDictionary<string, SemaphoreSlim> StoreLocks = new();

    // A wallet can be set up in several stores; only one of them may build and broadcast from it at a time.
    static readonly ConcurrentDictionary<string, SemaphoreSlim> WalletLocks = new();

    /// <summary>Runs every store whose interval has passed.</summary>
    public async Task RunDueAsync(CancellationToken cancellationToken)
    {
        var due = new List<string>();
        foreach (var (storeId, settings) in await repository.GetAllAsync())
        {
            var state = await repository.GetSweepStateAsync(storeId);
            // Paused or off, a store is still run while it has unsettled sweeps: they are looked for, never rebroadcast.
            if ((settings.Paused || !settings.Sweep.Enabled) && state.Pending.Count == 0)
                continue;
            var interval = TimeSpan.FromMinutes(Math.Clamp(settings.Sweep.IntervalMinutes, SweepSettings.MinIntervalMinutes, SweepSettings.MaxIntervalMinutes));
            if (state.LastRun is not { } last || clock.GetUtcNow() - last >= interval)
                due.Add(storeId);
        }
        await ForEachStoreAsync(due, (storeId, token) => RunAsync(storeId, wait: false, token), cancellationToken);
    }

    /// <summary>
    /// A transaction for one of <paramref name="cryptoCode"/>'s wallets was seen or confirmed, or a block was found: sweeps
    /// the stores that sweep that coin straight away, so a balance is swept as soon as it reaches the minimum.
    /// </summary>
    public async Task OnChainActivityAsync(string cryptoCode, CancellationToken cancellationToken)
    {
        var stores = (await repository.GetAllAsync())
            .Where(s => !s.Value.Paused && s.Value.Sweep.Enabled && Rule(s.Value, cryptoCode) is not null)
            .Select(s => s.Key)
            .ToList();
        await ForEachStoreAsync(stores, (storeId, token) => RunAsync(storeId, wait: true, token), cancellationToken);
    }

    async Task ForEachStoreAsync(IReadOnlyList<string> storeIds, Func<string, CancellationToken, Task<SweepRunResult>> run, CancellationToken cancellationToken)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = MaxParallelStores, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(storeIds, options, async (storeId, token) =>
        {
            try
            {
                await run(storeId, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // One store's failure must not stop the others; pending sweeps were saved before broadcasting.
                logger.LogError(e, "Sweep & Sell sweep run of store {StoreId} failed", storeId);
            }
        });
    }

    /// <summary>
    /// Sweeps every enabled coin of the store. Paused or off, it only looks for its unsettled sweeps, never rebroadcasting
    /// them. With <paramref name="wait"/>, waits for a run in progress instead of returning <see cref="SweepRunResult.Busy"/>,
    /// so a new transaction is never missed.
    /// </summary>
    public async Task<SweepRunResult> RunAsync(string storeId, bool wait, CancellationToken cancellationToken)
    {
        var storeLock = StoreLock(storeId);
        if (wait)
            await storeLock.WaitAsync(cancellationToken);
        else if (!await storeLock.WaitAsync(0, cancellationToken))
            return SweepRunResult.Busy;
        try
        {
            var settings = await repository.GetAsync(storeId);
            var result = settings.Paused ? SweepRunResult.Paused : !settings.Sweep.Enabled ? SweepRunResult.Disabled : SweepRunResult.Ran;
            var state = await repository.GetSweepStateAsync(storeId);
            if (result != SweepRunResult.Ran && state.Pending.Count == 0)
                return result;
            state.LastRun = clock.GetUtcNow();
            try
            {
                if (result == SweepRunResult.Ran)
                    await RunAsync(storeId, settings, state, cancellationToken);
                else
                    await SettleAsync(storeId, state, state.Pending.ToList(), cancellationToken); // paused or off: nothing is built or rebroadcast
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                // Anything unexpected still reaches the owner, not only the server log. Pending sweeps were saved before broadcasting.
                logger.LogError(e, "Sweep & Sell sweep run of store {StoreId} stopped on an unexpected error", storeId);
                Record(storeId, state, null, ActivityOutcome.Failed, $"The sweep run stopped on an unexpected error: {e.Message}");
            }
            finally
            {
                await repository.SaveSweepStateAsync(storeId, state);
            }
            return result;
        }
        finally
        {
            storeLock.Release();
        }
    }

    async Task RunAsync(string storeId, SweepSellSettings settings, SweepState state, CancellationToken cancellationToken)
    {
        var exchange = exchanges.Find(settings.ExchangeId);
        var credentials = protector.Credentials(settings);
        if (exchange is null || credentials is null)
        {
            Record(storeId, state, null, ActivityOutcome.Failed, "No exchange key is saved (or it can't be read), so there is nowhere to sweep to. Save one above.");
            // Earlier sweeps are still looked for; without the key they were signed for, none is rebroadcast.
            await SettleAsync(storeId, state, state.Pending.ToList(), cancellationToken);
            return;
        }
        var enabled = settings.Sweep.Rules.Where(r => r.Enabled).ToList();
        foreach (var rule in enabled)
        {
            try
            {
                await SweepAsync(storeId, settings, rule, state, exchange, credentials, cancellationToken);
            }
            catch (Exception e) when (IsRecordedFailure(e, cancellationToken))
            {
                Record(storeId, state, rule.CryptoCode, ActivityOutcome.Failed, $"Could not sweep {rule.CryptoCode}: {e.Message}");
            }
        }
        // A sweep whose broadcast wasn't confirmed is still looked for after its rule is turned off or removed: it may be on the
        // network, with a deposit to watch, and it holds back other stores sharing the wallet. It is never rebroadcast then.
        await SettleAsync(storeId, state,
            state.Pending.Where(p => !enabled.Any(r => string.Equals(r.CryptoCode, p.CryptoCode, StringComparison.OrdinalIgnoreCase))).ToList(), cancellationToken);
    }

    /// <summary>Looks for each of <paramref name="pendings"/> under its wallet's lock, without building anything new.</summary>
    async Task SettleAsync(string storeId, SweepState state, IReadOnlyList<PendingSweep> pendings, CancellationToken cancellationToken)
    {
        foreach (var pending in pendings)
        {
            var walletKey = pending.WalletKey ?? (await wallets.GetWalletAsync(storeId, pending.CryptoCode, cancellationToken))?.Key;
            if (walletKey is null)
                continue;
            var walletLock = WalletLock(pending.CryptoCode, walletKey);
            await walletLock.WaitAsync(cancellationToken);
            try
            {
                await SettlePendingAsync(storeId, state, pending, cancellationToken);
            }
            catch (Exception e) when (IsRecordedFailure(e, cancellationToken))
            {
                Record(storeId, state, pending.CryptoCode, ActivityOutcome.Failed, $"Could not check the earlier {pending.CryptoCode} sweep ({pending.Txid}): {e.Message}");
            }
            finally
            {
                walletLock.Release();
            }
        }
    }

    async Task SweepAsync(string storeId, SweepSellSettings settings, SweepRule rule, SweepState state, IExchangeConnector exchange,
        ExchangeCredentials credentials, CancellationToken cancellationToken)
    {
        var code = rule.CryptoCode;
        var wallet = await wallets.GetWalletAsync(storeId, code, cancellationToken);
        var earlier = state.Pending.FirstOrDefault(p => string.Equals(p.CryptoCode, code, StringComparison.OrdinalIgnoreCase));
        // An earlier sweep is settled under the lock of the wallet it spends from, like a new one is built.
        var walletKey = earlier?.WalletKey ?? wallet?.Key;
        if (walletKey is null)
        {
            Record(storeId, state, code, ActivityOutcome.Failed, $"This store has no {code} on-chain wallet to sweep.");
            return;
        }

        var walletLock = WalletLock(code, walletKey);
        await walletLock.WaitAsync(cancellationToken);
        try
        {
            if (earlier is not null && !await SettlePendingAsync(storeId, state, earlier, cancellationToken))
                return;
            if (state.Stopped.TryGetValue(code.ToUpperInvariant(), out var stopped))
            {
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"Sweeping {code} is stopped since the exchange failed or returned the deposit of {stopped.Txid}. Resume it under Stopped coins once that is sorted out.");
                return;
            }
            if (wallet is null)
            {
                Record(storeId, state, code, ActivityOutcome.Failed, $"This store has no {code} on-chain wallet to sweep.");
                return;
            }
            if (!wallet.IsHot)
            {
                Record(storeId, state, code, ActivityOutcome.Failed,
                    $"The {code} wallet isn't a hot wallet on this server, so it can't be swept automatically.");
                return;
            }
            if (wallet.Key != walletKey)
                return; // the earlier sweep was from a wallet since replaced; the new one is swept on the next run, under its own lock
            // A store sharing this wallet may have a sweep whose broadcast isn't settled; its coins must not be spent again here.
            if (await OtherStorePendingAsync(storeId, wallet) is { } otherStore)
            {
                // The other store is named in the server log only: this store's users may not be allowed to see it.
                logger.LogInformation("Sweep & Sell sweep of store {StoreId} waits for store {OtherStoreId}'s unsettled sweep from the shared {CryptoCode} wallet",
                    storeId, otherStore, code);
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"Another store using this {code} wallet has a sweep that isn't settled yet. Waiting for it.");
                return;
            }
            var balance = await wallets.GetBalanceAsync(wallet, rule.IncludeUnconfirmed, cancellationToken);
            var coins = rule.IncludeUnconfirmed ? "" : " confirmed";
            if (balance <= 0 || balance < rule.MinimumBalance)
            {
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"The wallet holds {Amount(balance)} {code}{coins}, below the minimum of {Amount(rule.MinimumBalance)} {code}. Waiting for more.");
                return;
            }
            var now = clock.GetUtcNow();
            decimal? amount = null;
            if (rule.DailyCap > 0)
            {
                var left = rule.DailyCap - state.Swept.On(now, code);
                if (left <= 0)
                {
                    Record(storeId, state, code, ActivityOutcome.Waiting,
                        $"Today's cap of {Amount(rule.DailyCap)} {code} is reached. Sweeping resumes tomorrow (UTC).");
                    return;
                }
                // Always bounded: the wallet is read again when the sweep is built, and a payment arriving meanwhile must
                // not take the sweep past the cap. An amount above the balance still sweeps everything.
                amount = left;
            }

            var minimumDeposit = await exchange.GetMinimumDepositAsync(credentials, code, cancellationToken);
            var deposit = await exchange.GetDepositAddressAsync(credentials, code, fresh: false, cancellationToken);
            if (deposit.RequiresTag)
            {
                Record(storeId, state, code, ActivityOutcome.Failed,
                    $"{exchange.Name} needs a tag or memo with {code} deposits, which an on-chain sweep can't attach. Nothing was sent.");
                return;
            }
            // Exchange answers are untrusted: the address must be valid for this coin's network before anything is sent to it.
            if (wallets.CheckAddress(code, deposit.Address) is { } badAddress)
            {
                Record(storeId, state, code, ActivityOutcome.Failed, $"{exchange.Name} returned an unusable deposit address. {badAddress} Nothing was sent.");
                return;
            }
            string? coldAddress = null;
            int? coldIndex = null;
            if (rule.ColdPercent > 0 && !string.IsNullOrWhiteSpace(rule.ColdDestination))
            {
                var index = Math.Max(rule.ColdStartIndex, state.NextColdIndex.GetValueOrDefault(ColdKey(rule.ColdDestination)));
                var (address, derived) = wallets.GetColdAddress(code, rule.ColdDestination, index);
                if (derived && index == int.MaxValue)
                {
                    // The last unhardened index: the next one can't be counted, so the address would be reused.
                    Record(storeId, state, code, ActivityOutcome.Failed,
                        $"The cold wallet's extended public key has no unused address left after index {index}. Set a new cold wallet. Nothing was sent.");
                    return;
                }
                coldAddress = address;
                coldIndex = derived ? index : null;
            }
            var feeTarget = Math.Clamp(settings.Sweep.FeeTargetBlocks, SweepSettings.MinFeeTargetBlocks, SweepSettings.MaxFeeTargetBlocks);
            var sweep = await wallets.BuildAsync(wallet,
                new SweepRequest(rule.IncludeUnconfirmed, amount, deposit.Address, coldAddress, coldAddress is null ? 0 : rule.ColdPercent, feeTarget,
                    Math.Clamp(rule.MinimumFeeRate, SweepSettings.LowestFeeRate, SweepSettings.MaxMinimumFeeRate)),
                cancellationToken);
            // The wallet is read again to build the sweep, and something else on the server may have spent from it meanwhile.
            if (sweep.Balance < rule.MinimumBalance)
            {
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"The wallet holds {Amount(sweep.Balance)} {code}{coins}, below the minimum of {Amount(rule.MinimumBalance)} {code}. Waiting for more.");
                return;
            }
            if (sweep.Amounts.ToExchange < minimumDeposit)
            {
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"Sweeping now would send {Amount(sweep.Amounts.ToExchange)} {code} to {exchange.Name}, below its minimum deposit of {Amount(minimumDeposit)} {code}. Waiting for more.");
                return;
            }
            var what = Describe(code, sweep.Amounts.ToExchange, exchange.Name, deposit.Address, sweep.Amounts.ToCold, coldAddress, sweep.Amounts.Fee,
                sweep.FeeRate, feeTarget, sweep.EstimatedFeeRate);
            if (settings.Sweep.DryRun)
            {
                Record(storeId, state, code, ActivityOutcome.DryRun, $"Dry run: would send {what}. The transaction was signed but not broadcast.");
                return;
            }

            // Settings saves take the same lock, so a pause or change saved during the run applies before the broadcast.
            var settingsLock = SettingsGate.For(storeId);
            await settingsLock.WaitAsync(cancellationToken);
            try
            {
                if (!StillApplies(await repository.GetAsync(storeId), settings, rule, exchange, credentials))
                {
                    Record(storeId, state, null, ActivityOutcome.Waiting,
                        "The settings changed during the run (paused, sweeping or its options changed, or another key); nothing was broadcast this run.");
                    return;
                }
                // The store's wallet can be removed or replaced in BTCPay meanwhile: funds only leave the wallet it still uses.
                if (await wallets.GetWalletAsync(storeId, code, cancellationToken) is not { IsHot: true } current || current.Key != wallet.Key)
                {
                    Record(storeId, state, code, ActivityOutcome.Waiting,
                        $"The store's {code} wallet was changed or removed during the run; nothing was broadcast.");
                    return;
                }
                var pending = new PendingSweep
                {
                    CryptoCode = code,
                    WalletKey = wallet.Key,
                    Txid = sweep.Txid,
                    Hex = sweep.Hex,
                    ExchangeId = exchange.Id,
                    KeyFingerprint = credentials.Fingerprint(),
                    Rule = RuleSnapshot(rule),
                    ExchangeAddress = deposit.Address,
                    ToExchange = sweep.Amounts.ToExchange,
                    ColdAddress = coldAddress,
                    ToCold = sweep.Amounts.ToCold,
                    Fee = sweep.Amounts.Fee,
                    FeeRate = sweep.FeeRate,
                    FeeTargetBlocks = feeTarget,
                    EstimatedFeeRate = sweep.EstimatedFeeRate,
                    ColdDestination = coldIndex is null ? null : ColdKey(rule.ColdDestination!),
                    ColdIndex = coldIndex,
                    CreatedAt = now
                };
                // Saved before broadcasting: if the answer is lost or the server stops, the next run finds or rebroadcasts this same transaction.
                state.Pending.Add(pending);
                try
                {
                    await repository.SaveSweepStateAsync(storeId, state);
                }
                catch
                {
                    // Not broadcast, so it must not be saved as pending by the save after the run either.
                    state.Pending.Remove(pending);
                    throw;
                }
                BroadcastOutcome outcome;
                try
                {
                    outcome = await wallets.BroadcastAsync(code, sweep.Hex, cancellationToken);
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    Record(storeId, state, code, ActivityOutcome.Failed,
                        $"Broadcasting the sweep of {Amount(pending.Spent)} {code} ({pending.Txid}) failed or got no answer: {e.Message}. The next run checks for it and rebroadcasts the same transaction.");
                    return;
                }
                if (outcome.Accepted)
                {
                    Sent(storeId, state, pending, what);
                    return;
                }
                // This transaction was never broadcast before, so the node's refusal means nothing was sent.
                state.Pending.Remove(pending);
                Record(storeId, state, code, ActivityOutcome.Failed,
                    $"The node refused the sweep of {Amount(pending.Spent)} {code} ({pending.Txid}): {outcome.Error}. Nothing was sent.");
            }
            finally
            {
                settingsLock.Release();
            }
        }
        finally
        {
            walletLock.Release();
        }
    }

    /// <summary>
    /// Finds or rebroadcasts a sweep whose broadcast wasn't confirmed. True when it is settled and the coin may be swept
    /// again; a sweep the node refuses on rebroadcast stays pending for the owner, since it may still be on the network.
    /// </summary>
    async Task<bool> SettlePendingAsync(string storeId, SweepState state, PendingSweep pending, CancellationToken cancellationToken)
    {
        var code = pending.CryptoCode;
        var what = Describe(code, pending.ToExchange, pending.ExchangeId ?? "the exchange", pending.ExchangeAddress, pending.ToCold, pending.ColdAddress, pending.Fee,
            pending.FeeRate, pending.FeeTargetBlocks, pending.EstimatedFeeRate);
        var status = await wallets.GetStatusAsync(code, pending.Txid, cancellationToken);
        if (status == TransactionStatus.Replaced)
        {
            // Another transaction spent the same coins, so this one won't confirm. Rebroadcasting can't help, and whether the
            // other one paid the same destinations isn't known: the owner checks and removes it.
            Record(storeId, state, code, ActivityOutcome.Failed,
                $"The earlier sweep of {Amount(pending.Spent)} {code} ({pending.Txid}) was replaced by another transaction spending the same coins, so it won't confirm. " +
                "Check the wallet's transactions, then remove it under Pending sweeps. Nothing more is swept until then.");
            return false;
        }
        if (status != TransactionStatus.Unknown)
        {
            Sent(storeId, state, pending, what);
            return true;
        }
        BroadcastOutcome outcome;
        // Rebroadcasting sends funds like a first broadcast: only while the store is live, checked under the settings lock.
        var settingsLock = SettingsGate.For(storeId);
        await settingsLock.WaitAsync(cancellationToken);
        try
        {
            var current = await repository.GetAsync(storeId);
            if (current.Paused || !current.Sweep.Enabled || current.Sweep.DryRun ||
                !current.Sweep.Rules.Any(r => r.Enabled && string.Equals(r.CryptoCode, code, StringComparison.OrdinalIgnoreCase)))
            {
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"The earlier sweep of {Amount(pending.Spent)} {code} ({pending.Txid}) isn't on the network, and sweeping (or its {code} rule) is paused, off or in dry run, so it isn't rebroadcast. " +
                    "Nothing more is swept until it is found or removed under Pending sweeps.");
                return false;
            }
            if (current.Sweep.Rules.FirstOrDefault(r => r.Enabled && string.Equals(r.CryptoCode, code, StringComparison.OrdinalIgnoreCase)) is not { } rule ||
                RuleSnapshot(rule) != pending.Rule)
            {
                // Its outputs and amount follow the rule it was signed under: a new cold wallet, share or cap must not be bypassed.
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"The earlier sweep of {Amount(pending.Spent)} {code} ({pending.Txid}) isn't on the network, and the {code} rule changed since it was signed, so it isn't rebroadcast. " +
                    "Put the rule back, or remove it under Pending sweeps. Nothing more is swept until then.");
                return false;
            }
            // The lowest fee rate isn't part of the snapshot, so raising it doesn't block a rebroadcast by itself; but a sweep
            // signed below it is the underpriced sweep the owner raised it to stop. One signed before the fee rate was recorded
            // has no rate to compare, and is rebroadcast as before.
            var floor = Math.Clamp(rule.MinimumFeeRate, SweepSettings.LowestFeeRate, SweepSettings.MaxMinimumFeeRate);
            if (pending.FeeRate is { } paid && paid < floor)
            {
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"The earlier sweep of {Amount(pending.Spent)} {code} ({pending.Txid}) isn't on the network, and it was signed at {Amount(paid)} {RateUnit(code)}, " +
                    $"below the lowest fee rate now set ({Amount(floor)}), so it isn't rebroadcast. Remove it under Pending sweeps to sweep again at the current rate. " +
                    "Nothing more is swept until then.");
                return false;
            }
            if (current.ExchangeId != pending.ExchangeId || protector.Credentials(current)?.Fingerprint() is not { } key || key != pending.KeyFingerprint)
            {
                // Its deposit address belongs to the account it was signed for, which the deposit watch no longer reads.
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"The earlier sweep of {Amount(pending.Spent)} {code} ({pending.Txid}) isn't on the network, and the exchange key changed since it was signed, so it isn't rebroadcast " +
                    "to the old account's deposit address. Put the key back, or remove it under Pending sweeps. Nothing more is swept until then.");
                return false;
            }
            if (await wallets.GetWalletAsync(storeId, code, cancellationToken) is not { IsHot: true } wallet || wallet.Key != pending.WalletKey)
            {
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"The earlier sweep of {Amount(pending.Spent)} {code} ({pending.Txid}) isn't on the network, and it spends from a wallet this store no longer uses, so it isn't rebroadcast. " +
                    "Nothing more is swept until it is found or removed under Pending sweeps.");
                return false;
            }
            if (state.Stopped.TryGetValue(code.ToUpperInvariant(), out var stopped))
            {
                // Stopped to prevent any further send to the exchange, so a sweep still waiting to go out stays out.
                Record(storeId, state, code, ActivityOutcome.Waiting,
                    $"The earlier sweep of {Amount(pending.Spent)} {code} ({pending.Txid}) isn't on the network, and sweeping {code} is stopped since the exchange failed or returned " +
                    $"the deposit of {stopped.Txid}, so it isn't rebroadcast. Resume {code} under Stopped coins, or remove the sweep under Pending sweeps.");
                return false;
            }
            outcome = await wallets.BroadcastAsync(code, pending.Hex, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            Record(storeId, state, code, ActivityOutcome.Failed,
                $"Could not rebroadcast the earlier sweep of {Amount(pending.Spent)} {code} ({pending.Txid}): {e.Message}. Nothing more is swept until it is found.");
            return false;
        }
        finally
        {
            settingsLock.Release();
        }
        if (outcome.Accepted)
        {
            Sent(storeId, state, pending, what);
            return true;
        }
        Record(storeId, state, code, ActivityOutcome.Failed,
            $"The node refuses the earlier sweep of {Amount(pending.Spent)} {code} ({pending.Txid}): {outcome.Error}. It may still be on the network, so nothing more is swept. " +
            "Check the transaction in a block explorer, then remove it under Pending sweeps.");
        return false;
    }

    void Sent(string storeId, SweepState state, PendingSweep pending, string what)
    {
        var now = clock.GetUtcNow();
        state.Pending.Remove(pending);
        // Counted when known sent, not when signed: a sweep settled a day late still counts against the day it is found.
        state.Swept.Add(now, pending.CryptoCode, pending.Spent);
        UseColdAddress(state, pending);
        Watch(state, pending, now);
        Record(storeId, state, pending.CryptoCode, ActivityOutcome.Sent, $"Sent {what} ({pending.Txid}).");
    }

    /// <summary>Watches the exchange for the deposit of a sweep that was, or may have been, sent.</summary>
    static void Watch(SweepState state, PendingSweep pending, DateTimeOffset now)
    {
        if (pending.ToExchange <= 0)
            return;
        state.Awaiting.Add(new AwaitingDeposit
        {
            Asset = pending.CryptoCode,
            Txid = pending.Txid,
            Amount = pending.ToExchange,
            ExchangeAddress = string.IsNullOrEmpty(pending.ExchangeAddress) ? null : pending.ExchangeAddress,
            ExchangeId = pending.ExchangeId,
            KeyFingerprint = pending.KeyFingerprint,
            // Watched from when it is known sent, so a sweep settled late still gets the full watch, but searched for
            // from when it was signed: a broadcast found late may have been credited long before.
            SentAt = now,
            SignedAt = pending.CreatedAt
        });
    }

    /// <summary>
    /// Stops sweeping a coin whose deposit wasn't credited: funds the exchange sends back would land in the hot wallet and be
    /// swept straight back, again and again. Only the owner resumes it.
    /// </summary>
    static void Stop(SweepState state, AwaitingDeposit deposit, DateTimeOffset now) =>
        state.Stopped[deposit.Asset.ToUpperInvariant()] = new StoppedSweep { Txid = deposit.Txid, At = now };

    static void UseColdAddress(SweepState state, PendingSweep pending)
    {
        if (pending.ColdDestination is { } cold && pending.ColdIndex is { } index)
            state.NextColdIndex[cold] = Math.Max(state.NextColdIndex.GetValueOrDefault(cold), index + 1);
    }

    /// <summary>Another store with an unsettled sweep from <paramref name="wallet"/>, if any. Called under the wallet's lock.</summary>
    async Task<string?> OtherStorePendingAsync(string storeId, StoreWallet wallet)
    {
        foreach (var other in (await repository.GetAllAsync()).Keys.Where(id => id != storeId))
        {
            var state = await repository.GetSweepStateAsync(other);
            if (state.Pending.Any(p => p.WalletKey == wallet.Key && string.Equals(p.CryptoCode, wallet.CryptoCode, StringComparison.OrdinalIgnoreCase)))
                return other;
        }
        return null;
    }

    /// <summary>
    /// The parts of a rule that decide a sweep's outputs and amount. The lowest fee rate is left out: the signed transaction's
    /// fee is fixed, so changing it never makes a rebroadcast differ (and sweeps signed before it existed still match).
    /// </summary>
    static string RuleSnapshot(SweepRule rule)
    {
        var json = Newtonsoft.Json.Linq.JObject.FromObject(rule);
        json.Remove(nameof(SweepRule.MinimumFeeRate));
        return json.ToString(Newtonsoft.Json.Formatting.None);
    }

    static SemaphoreSlim WalletLock(string cryptoCode, string walletKey) =>
        WalletLocks.GetOrAdd($"{cryptoCode.ToUpperInvariant()}:{walletKey}", _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Checks every sweep sent to the exchange. Once one is credited, the store converts straight away instead of waiting
    /// for its schedule. Runs every minute.
    /// </summary>
    public async Task WatchDepositsAsync(CancellationToken cancellationToken)
    {
        var watched = new List<string>();
        foreach (var storeId in (await repository.GetAllAsync()).Keys)
        {
            var state = await repository.GetSweepStateAsync(storeId);
            if (state.Awaiting.Count > 0 || state.ConvertRequested)
                watched.Add(storeId);
        }
        await ForEachStoreAsync(watched, async (storeId, token) =>
        {
            await WatchDepositsAsync(storeId, token);
            return SweepRunResult.Ran;
        }, cancellationToken);
    }

    async Task WatchDepositsAsync(string storeId, CancellationToken cancellationToken)
    {
        var storeLock = StoreLock(storeId);
        if (!await storeLock.WaitAsync(0, cancellationToken))
            return; // a sweep run of the store is in progress; checked again next minute
        try
        {
            var settings = await repository.GetAsync(storeId);
            var state = await repository.GetSweepStateAsync(storeId);
            try
            {
                var exchange = exchanges.Find(settings.ExchangeId);
                var credentials = protector.Credentials(settings);
                var now = clock.GetUtcNow();
                // Each coin's deposits are looked up together, in one go, so a long list doesn't cost a request each.
                var statuses = new Dictionary<AwaitingDeposit, (DepositStatus? Status, string Txid, string? FailedReplaced)>();
                var skipped = new HashSet<AwaitingDeposit>();
                var groups = exchange is null || credentials is null
                    ? []
                    : state.Awaiting.Where(a => a.ExchangeId == exchange.Id)
                        .GroupBy(a => a.Asset.ToUpperInvariant()).ToList();
                string? limited = null;
                foreach (var group in groups)
                {
                    var deposits = group.ToList();
                    if (limited is not null)
                    {
                        skipped.UnionWith(deposits);
                        continue;
                    }
                    try
                    {
                        var txids = deposits.SelectMany(d => d.ReplacedTxids.Prepend(d.Txid)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        var found = await exchange!.FindDepositsAsync(credentials!, deposits[0].Asset, txids,
                            deposits.Min(d => d.SignedAt ?? d.SentAt), cancellationToken);
                        foreach (var deposit in deposits)
                        {
                            // A replaced transaction a miner confirmed anyway is credited like the latest one.
                            var credited = deposit.ReplacedTxids.Prepend(deposit.Txid)
                                .FirstOrDefault(t => found.GetValueOrDefault(t)?.State == DepositState.Credited);
                            // One a miner confirmed and the exchange is returning stops the coin like the latest would.
                            var failedReplaced = deposit.ReplacedTxids.FirstOrDefault(t => found.GetValueOrDefault(t)?.State == DepositState.Failed);
                            statuses[deposit] = credited is not null
                                ? (found[credited], credited, null)
                                : (found.GetValueOrDefault(deposit.Txid), deposit.Txid, failedReplaced);
                        }
                    }
                    catch (Exception e) when (IsRecordedFailure(e, cancellationToken))
                    {
                        // Never expired on a failed check: a deposit may be credited, and is converted once the check works.
                        skipped.UnionWith(deposits);
                        var what = deposits.Count == 1
                            ? $"the {Amount(deposits[0].Amount)} {deposits[0].Asset} deposit ({deposits[0].Txid})"
                            : $"the {deposits.Count} {deposits[0].Asset} deposits waiting";
                        if (e is ExchangeException { RateLimited: true })
                        {
                            // The other coins would only be refused too, and each refusal can keep the limit full for longer.
                            limited = e.Message;
                        }
                        else
                        {
                            Record(storeId, state, deposits[0].Asset, ActivityOutcome.Failed,
                                $"Could not check {what} on {exchange!.Name}: {e.Message}. Trying again in a minute.");
                        }
                    }
                }
                if (limited is not null)
                {
                    // One entry for the lot: one per deposit, every minute, would bury the rest of the activity.
                    var notChecked = skipped.Count == 1 ? "the deposit waiting wasn't checked" : $"{skipped.Count} deposits waiting weren't checked";
                    Record(storeId, state, null, ActivityOutcome.Failed,
                        $"{exchange!.Name} is limiting requests ({limited}), so {notChecked}. Trying again in a minute.");
                }
                // A replaced transaction the exchange reports failed may be one a miner confirmed anyway and the exchange is
                // returning: sweeping stops so it isn't sent straight back, and the latest transaction is still watched.
                void StopForReplaced(AwaitingDeposit awaiting, string txid)
                {
                    var code = awaiting.Asset.ToUpperInvariant();
                    if (state.Stopped.ContainsKey(code))
                        return;
                    state.Stopped[code] = new StoppedSweep { Txid = txid, At = now };
                    Record(storeId, state, awaiting.Asset, ActivityOutcome.Failed,
                        $"{exchange!.Name} reports {txid}, replaced by a later transaction of the {Amount(awaiting.Amount)} {awaiting.Asset} sweep, as failed or being returned. " +
                        $"Sweeping {awaiting.Asset} is stopped so returned funds aren't sent straight back; the sweep's deposit is still watched. " +
                        $"Check it on {exchange.Name}, then resume {awaiting.Asset} under Stopped coins.");
                }
                foreach (var awaiting in state.Awaiting.ToList())
                {
                    if (skipped.Contains(awaiting))
                        continue;
                    var (status, statusTxid, failedReplaced) = statuses.GetValueOrDefault(awaiting);
                    if (failedReplaced is not null)
                        StopForReplaced(awaiting, failedReplaced);
                    // Sweeps signal replace-by-fee: one bumped from the wallet reaches the exchange as another transaction. A deposit
                    // the exchange shows as pending or failed may be the replaced one while the new one is on its way; only a credit settles it.
                    // Checked every few minutes, not every minute for every deposit; always before a failure stops the coin or the watch ends.
                    if (status?.State is not DepositState.Credited &&
                        (status?.State == DepositState.Failed || now - awaiting.SentAt >= DepositWatchLimit ||
                         awaiting.ReplacementCheckedAt is not { } checkedAt || now - checkedAt >= ReplacementCheckInterval))
                    {
                        IReadOnlyList<string> replacements;
                        try
                        {
                            replacements = await wallets.GetReplacementsAsync(awaiting.Asset, awaiting.Txid, cancellationToken);
                        }
                        catch (Exception e) when (IsRecordedFailure(e, cancellationToken))
                        {
                            // Not known either way: never taken as "not replaced", so the deposit isn't given up on because of it.
                            // Shown when it starts failing, not every minute while it keeps failing.
                            if (status?.State == DepositState.Failed && !state.Stopped.ContainsKey(awaiting.Asset.ToUpperInvariant()))
                            {
                                // The exchange may be returning it: sweeping stops at once, so returned funds aren't sent
                                // straight back while it is unknown whether a replacement is on its way.
                                awaiting.ReplacementCheckFailing = true;
                                Stop(state, awaiting, now);
                                Record(storeId, state, awaiting.Asset, ActivityOutcome.Failed,
                                    $"{exchange!.Name} reports the {Amount(awaiting.Amount)} {awaiting.Asset} deposit ({awaiting.Txid}) as failed or being returned, " +
                                    $"and the wallet couldn't say whether the sweep was replaced: {e.Message}. Sweeping {awaiting.Asset} is stopped so returned funds " +
                                    $"aren't sent straight back; the deposit is still watched. Check it on {exchange.Name}, then resume {awaiting.Asset} under Stopped coins.");
                            }
                            else if (!awaiting.ReplacementCheckFailing)
                            {
                                awaiting.ReplacementCheckFailing = true;
                                Record(storeId, state, awaiting.Asset, ActivityOutcome.Failed,
                                    $"Could not check whether the {Amount(awaiting.Amount)} {awaiting.Asset} sweep ({awaiting.Txid}) was replaced: {e.Message}. " +
                                    "Its deposit is still watched, and isn't given up on while this check fails. Trying again every minute.");
                            }
                            continue;
                        }
                        awaiting.ReplacementCheckFailing = false;
                        awaiting.ReplacementCheckedAt = now;
                        if (replacements.Count > 0)
                        {
                            var replacement = replacements[^1];
                            Record(storeId, state, awaiting.Asset, ActivityOutcome.Changed,
                                $"The {Amount(awaiting.Amount)} {awaiting.Asset} sweep ({awaiting.Txid}) was replaced by {replacement}, for example by a fee bump. " +
                                $"Its deposit is now looked for by the new transaction, for another {DepositWatchLimit.TotalHours:0} hours.");
                            if (status?.State == DepositState.Failed)
                                StopForReplaced(awaiting, awaiting.Txid);
                            // Every replaced one is still looked for too, in case a miner confirms it anyway.
                            awaiting.ReplacedTxids.Add(awaiting.Txid);
                            awaiting.ReplacedTxids.AddRange(replacements.Take(replacements.Count - 1));
                            if (awaiting.ReplacedTxids.Count > MaxReplacedTxids)
                                awaiting.ReplacedTxids.RemoveRange(0, awaiting.ReplacedTxids.Count - MaxReplacedTxids);
                            awaiting.Txid = replacement;
                            // The new transaction gets a full watch; the exchange is still searched from when the first was signed.
                            awaiting.SignedAt ??= awaiting.SentAt;
                            awaiting.SentAt = now;
                            awaiting.StillUnconfirmedShown = false;
                            awaiting.StatusCheckFailing = false;
                            awaiting.ConfirmedSeenAt = null;
                            continue;
                        }
                    }
                    switch (status?.State)
                    {
                        case DepositState.Credited:
                            state.Awaiting.Remove(awaiting);
                            state.ConvertRequested = true;
                            Record(storeId, state, awaiting.Asset, ActivityOutcome.Sent,
                                $"{exchange!.Name} credited {Amount(status.Amount)} {awaiting.Asset} from the sweep ({statusTxid}).");
                            break;
                        case DepositState.Failed:
                            state.Awaiting.Remove(awaiting);
                            Stop(state, awaiting, now);
                            Record(storeId, state, awaiting.Asset, ActivityOutcome.Failed,
                                $"{exchange!.Name} reports the {Amount(awaiting.Amount)} {awaiting.Asset} deposit ({awaiting.Txid}) as failed or being returned. " +
                                $"Sweeping {awaiting.Asset} is stopped so returned funds aren't sent straight back. Contact {exchange.Name} about it, then resume {awaiting.Asset} under Stopped coins.");
                            break;
                        default:
                            if (now - awaiting.SentAt >= DepositWatchLimit)
                            {
                                // A sweep still waiting to confirm hasn't reached the exchange yet: it stays watched, so its fee
                                // can still be bumped here, rather than the coin being stopped.
                                TransactionStatus onChain;
                                try
                                {
                                    onChain = await wallets.GetStatusAsync(awaiting.Asset, awaiting.Txid, cancellationToken);
                                }
                                catch (Exception e) when (IsRecordedFailure(e, cancellationToken))
                                {
                                    // Not known: never expired on a failed check. Shown once, until a check succeeds again.
                                    logger.LogWarning(e, "Sweep & Sell store {StoreId}: could not read the status of {Asset} sweep {Txid}", storeId, awaiting.Asset, awaiting.Txid);
                                    if (!awaiting.StatusCheckFailing)
                                    {
                                        awaiting.StatusCheckFailing = true;
                                        Record(storeId, state, awaiting.Asset, ActivityOutcome.Waiting,
                                            $"The {Amount(awaiting.Amount)} {awaiting.Asset} deposit ({awaiting.Txid}) wasn't credited within {DepositWatchLimit.TotalHours:0} hours, and the wallet " +
                                            $"couldn't say whether the sweep has confirmed: {e.Message}. It stays watched and is checked again each minute.");
                                    }
                                    break;
                                }
                                awaiting.StatusCheckFailing = false;
                                if (onChain == TransactionStatus.Unconfirmed)
                                {
                                    awaiting.ConfirmedSeenAt = null; // a block can be reorganized away
                                    if (!awaiting.StillUnconfirmedShown)
                                    {
                                        awaiting.StillUnconfirmedShown = true;
                                        Record(storeId, state, awaiting.Asset, ActivityOutcome.Waiting,
                                            $"The {Amount(awaiting.Amount)} {awaiting.Asset} sweep ({awaiting.Txid}) still isn't confirmed after {DepositWatchLimit.TotalHours:0} hours. " +
                                            "It stays watched until it confirms; to speed it up, bump its fee under Waiting for the exchange.");
                                    }
                                    break;
                                }
                                if (onChain == TransactionStatus.Confirmed && awaiting.ConfirmedSeenAt is null)
                                {
                                    // When it confirmed isn't known: it may have only just reached the exchange. The exchange gets a
                                    // full watch from now, when it is first seen confirmed past the limit, to credit it.
                                    awaiting.ConfirmedSeenAt = now;
                                    awaiting.StillUnconfirmedShown = false;
                                    Record(storeId, state, awaiting.Asset, ActivityOutcome.Waiting,
                                        $"The {Amount(awaiting.Amount)} {awaiting.Asset} sweep ({awaiting.Txid}) has confirmed but isn't credited yet. Its deposit is watched for another " +
                                        $"{DepositWatchLimit.TotalHours:0} hours.");
                                    break;
                                }
                                if (onChain == TransactionStatus.Confirmed && now - awaiting.ConfirmedSeenAt < DepositWatchLimit)
                                    break;
                                state.Awaiting.Remove(awaiting);
                                // No longer watched, so a later return couldn't be seen: stopped like a failed deposit.
                                Stop(state, awaiting, now);
                                Record(storeId, state, awaiting.Asset, ActivityOutcome.Failed,
                                    $"The {Amount(awaiting.Amount)} {awaiting.Asset} deposit ({awaiting.Txid}) wasn't credited within {DepositWatchLimit.TotalHours:0} hours. " +
                                    $"Sweeping {awaiting.Asset} is stopped so funds the exchange may send back aren't sent straight back. Check it on the exchange, then resume {awaiting.Asset} under Stopped coins; " +
                                    "the scheduled convert still sells it if it arrives.");
                            }
                            break;
                    }
                }
                if (state.ConvertRequested && !settings.Paused)
                {
                    if (!settings.Convert.Enabled)
                    {
                        state.ConvertRequested = false;
                    }
                    else
                    {
                        // Convert keeps its own locks; this lock only covers the sweep state.
                        var result = await convert.RunAsync(storeId, cancellationToken);
                        // Busy, or paused since the settings above were read: kept, so it still runs straight away once it can.
                        state.ConvertRequested = result is ConvertRunResult.Busy or ConvertRunResult.Paused;
                    }
                }
            }
            finally
            {
                await repository.SaveSweepStateAsync(storeId, state);
            }
        }
        finally
        {
            storeLock.Release();
        }
    }

    /// <summary>
    /// Drops a pending sweep the owner has checked themselves. Its full amount counts against today's cap, since whether it
    /// went through isn't known here. False when there is no such sweep.
    /// </summary>
    public async Task<bool> RemovePendingAsync(string storeId, string txid, CancellationToken cancellationToken)
    {
        var storeLock = StoreLock(storeId);
        await storeLock.WaitAsync(cancellationToken);
        try
        {
            var state = await repository.GetSweepStateAsync(storeId);
            var pending = state.Pending.FirstOrDefault(p => p.Txid == txid);
            if (pending is null)
                return false;
            state.Pending.Remove(pending);
            // Whether it went through isn't known here, so it is treated as sent: it counts against today's cap, and its
            // cold address isn't used again.
            state.Swept.Add(clock.GetUtcNow(), pending.CryptoCode, pending.Spent);
            UseColdAddress(state, pending);
            // Watched like a sent sweep: if it did go through and the exchange returns it, the coin is stopped.
            Watch(state, pending, clock.GetUtcNow());
            Record(storeId, state, pending.CryptoCode, ActivityOutcome.Failed,
                $"The pending sweep of {Amount(pending.Spent)} {pending.CryptoCode} ({pending.Txid}) was removed by hand. " +
                "It counts against today's cap, since whether it went through isn't known, and its deposit is watched on the exchange in case it did. Sweeping resumes.");
            await repository.SaveSweepStateAsync(storeId, state);
            return true;
        }
        finally
        {
            storeLock.Release();
        }
    }

    /// <summary>
    /// Stops watching a sweep the owner has checked on the exchange and found never arrived (for example, its coins were spent
    /// by another transaction). Only the owner can know that: the wallet can't prove where a sweep's coins went. Nothing else
    /// changes: a stopped coin stays stopped, and today's cap isn't given back. False when no such sweep is waiting.
    /// </summary>
    public async Task<bool> RemoveAwaitingAsync(string storeId, string txid, CancellationToken cancellationToken)
    {
        var storeLock = StoreLock(storeId);
        await storeLock.WaitAsync(cancellationToken);
        try
        {
            var state = await repository.GetSweepStateAsync(storeId);
            var awaiting = state.Awaiting.FirstOrDefault(a => string.Equals(a.Txid, txid, StringComparison.OrdinalIgnoreCase));
            if (awaiting is null)
                return false;
            state.Awaiting.Remove(awaiting);
            var replaced = awaiting.ReplacedTxids.Count > 0 ? $", which replaced {string.Join(", ", awaiting.ReplacedTxids)}" : "";
            Record(storeId, state, awaiting.Asset, ActivityOutcome.Changed,
                $"The {Amount(awaiting.Amount)} {awaiting.Asset} sweep ({awaiting.Txid}{replaced}) was removed from Waiting for the exchange by hand. " +
                $"It is no longer watched: if it does reach the exchange, the scheduled convert still sells it, but a return wouldn't stop {awaiting.Asset}.");
            await repository.SaveSweepStateAsync(storeId, state);
            return true;
        }
        finally
        {
            storeLock.Release();
        }
    }

    /// <summary>
    /// The owner raises the fee of a sent sweep that is stuck unconfirmed: it is replaced (BIP 125) by the same transaction at
    /// <paramref name="feeRate"/> (smallest unit per vB), the extra fee coming out of what the exchange gets, and its deposit is
    /// then watched by the new transaction. Returns what happened, for the page.
    /// </summary>
    public async Task<(bool Done, string Message)> BumpFeeAsync(string storeId, string txid, decimal feeRate, CancellationToken cancellationToken)
    {
        if (feeRate is <= 0 or > SweepSettings.MaxMinimumFeeRate)
            return (false, $"Enter a fee rate above 0 and up to {Amount(SweepSettings.MaxMinimumFeeRate)} per vB.");
        var storeLock = StoreLock(storeId);
        await storeLock.WaitAsync(cancellationToken);
        try
        {
            var state = await repository.GetSweepStateAsync(storeId);
            var awaiting = state.Awaiting.FirstOrDefault(a => string.Equals(a.Txid, txid, StringComparison.OrdinalIgnoreCase));
            if (awaiting is null)
                return (false, "That sweep isn't waiting for the exchange any more.");
            var code = awaiting.Asset.ToUpperInvariant();
            // A bump spends more of the hot wallet's funds (on fees), so it is held to the same switches as a sweep, checked
            // under the settings lock that saves take, held until it is broadcast.
            var settingsLock = SettingsGate.For(storeId);
            await settingsLock.WaitAsync(cancellationToken);
            try
            {
                var settings = await repository.GetAsync(storeId);
                if (settings.Paused || !settings.Sweep.Enabled || settings.Sweep.DryRun)
                    return (false, "Sweeping is paused, off or in dry run, so the fee isn't bumped.");
                // The extra fee comes out of the deposit, which must stay at or above the exchange's minimum to be credited.
                var exchange = exchanges.Find(settings.ExchangeId);
                var credentials = protector.Credentials(settings);
                if (exchange is null || credentials is null || awaiting.ExchangeId is { } sentTo && sentTo != exchange.Id ||
                    awaiting.KeyFingerprint is { } sentWith && sentWith != credentials.Fingerprint())
                    return (false, "The exchange or its key changed since this sweep was sent, so its minimum deposit can't be checked and the fee isn't bumped.");
                var wallet = await wallets.GetWalletAsync(storeId, code, cancellationToken);
                if (wallet is null)
                    return (false, $"The store has no {code} wallet any more.");
                SignedSweep replacement;
                decimal minimumDeposit;
                try
                {
                    minimumDeposit = await exchange.GetMinimumDepositAsync(credentials, code, cancellationToken);
                    replacement = await wallets.BuildReplacementAsync(wallet, awaiting.Txid, awaiting.ExchangeAddress, awaiting.Amount, feeRate, cancellationToken);
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    // Nothing was sent: any failure (the wallet, node or exchange unreachable) is shown, never a server error.
                    if (e is not SweepException)
                        logger.LogWarning(e, "Sweep & Sell fee bump of store {StoreId}, {Code} sweep {Txid}, failed", storeId, code, awaiting.Txid);
                    return (false, $"The fee wasn't bumped: {e.Message}");
                }
                if (replacement.Amounts.ToExchange < minimumDeposit)
                    return (false, $"At that fee rate, {Amount(replacement.Amounts.ToExchange)} {code} would reach {exchange.Name}, below its minimum deposit of " +
                                   $"{Amount(minimumDeposit)} {code}. The fee wasn't bumped.");
                BroadcastOutcome outcome;
                try
                {
                    outcome = await wallets.BroadcastAsync(code, replacement.Hex, cancellationToken);
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    // Not known whether it went out; the deposit watch follows it if it did.
                    logger.LogWarning(e, "Sweep & Sell fee bump of store {StoreId}, {Code} sweep {Txid}: broadcast outcome unknown", storeId, code, awaiting.Txid);
                    return (false, $"The replacement may not have been sent ({e.Message}). If it was, the deposit is followed to it within minutes.");
                }
                if (!outcome.Accepted)
                    return (false, $"The node refused the replacement: {outcome.Error}");
                var now = clock.GetUtcNow();
                Record(storeId, state, code, ActivityOutcome.Changed,
                    $"Fee bumped by hand: the {Amount(awaiting.Amount)} {code} sweep ({awaiting.Txid}) was replaced by {replacement.Txid} at " +
                    $"{Amount(replacement.FeeRate ?? feeRate)} {RateUnit(code)}, fee {Amount(replacement.Amounts.Fee)} {code}. " +
                    $"{Amount(replacement.Amounts.ToExchange)} {code} now goes to the exchange; the other outputs are unchanged.");
                awaiting.ReplacedTxids.Add(awaiting.Txid);
                if (awaiting.ReplacedTxids.Count > MaxReplacedTxids)
                    awaiting.ReplacedTxids.RemoveRange(0, awaiting.ReplacedTxids.Count - MaxReplacedTxids);
                awaiting.Txid = replacement.Txid;
                awaiting.Amount = replacement.Amounts.ToExchange;
                awaiting.SignedAt ??= awaiting.SentAt;
                awaiting.SentAt = now;
                awaiting.ReplacementCheckedAt = now;
                awaiting.ReplacementCheckFailing = false;
                awaiting.StillUnconfirmedShown = false;
                awaiting.StatusCheckFailing = false;
                awaiting.ConfirmedSeenAt = null;
                await repository.SaveSweepStateAsync(storeId, state);
                return (true, $"Fee bumped. The sweep is now {replacement.Txid}, at {Amount(replacement.FeeRate ?? feeRate)} {RateUnit(code)}.");
            }
            finally
            {
                settingsLock.Release();
            }
        }
        finally
        {
            storeLock.Release();
        }
    }

    /// <summary>The owner resumes sweeping a coin stopped by a failed deposit. False when it isn't stopped.</summary>
    public async Task<bool> ResumeCoinAsync(string storeId, string cryptoCode, CancellationToken cancellationToken)
    {
        var storeLock = StoreLock(storeId);
        await storeLock.WaitAsync(cancellationToken);
        try
        {
            var state = await repository.GetSweepStateAsync(storeId);
            if (!state.Stopped.Remove(cryptoCode.ToUpperInvariant()))
                return false;
            Record(storeId, state, cryptoCode.ToUpperInvariant(), ActivityOutcome.Changed, $"Sweeping {cryptoCode.ToUpperInvariant()} was resumed by hand after a failed deposit.");
            await repository.SaveSweepStateAsync(storeId, state);
            return true;
        }
        finally
        {
            storeLock.Release();
        }
    }

    /// <summary>
    /// Writes a change to where sweeps go (cold wallet or its share) to the sweep activity, so a changed destination is
    /// visible to everyone who manages the store, not only to whoever changed it.
    /// </summary>
    public async Task RecordDestinationChangesAsync(string storeId, SweepSettings before, SweepSettings after, CancellationToken cancellationToken)
    {
        // Every coin in either version: a rule left out of the save is removed, and its cold wallet with it.
        static SweepRule? Find(SweepSettings settings, string code) =>
            settings.Rules.FirstOrDefault(r => string.Equals(r.CryptoCode, code, StringComparison.OrdinalIgnoreCase));
        var changes = before.Rules.Concat(after.Rules).Select(r => r.CryptoCode.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal)
            .Select(code => (code, old: Find(before, code), rule: Find(after, code)))
            .Where(c => Destination(c.old) != Destination(c.rule))
            .ToList();
        if (changes.Count == 0)
            return;
        var storeLock = StoreLock(storeId);
        await storeLock.WaitAsync(cancellationToken);
        try
        {
            var state = await repository.GetSweepStateAsync(storeId);
            foreach (var (code, old, rule) in changes)
                Record(storeId, state, code, ActivityOutcome.Changed, $"Cold wallet changed from {Destination(old)} to {Destination(rule)}.");
            await repository.SaveSweepStateAsync(storeId, state);
        }
        finally
        {
            storeLock.Release();
        }
    }

    static string Destination(SweepRule? rule) =>
        rule is null || rule.ColdPercent == 0 || string.IsNullOrWhiteSpace(rule.ColdDestination)
            ? "none"
            : $"{rule.ColdPercent.ToString(CultureInfo.InvariantCulture)}% to {rule.ColdDestination}" +
              (rule.ColdStartIndex > 0 ? $" from address {rule.ColdStartIndex}" : "");

    /// <summary>Whether the settings saved now still allow the broadcast a run planned with <paramref name="planned"/>.</summary>
    bool StillApplies(SweepSellSettings current, SweepSellSettings planned, SweepRule rule, IExchangeConnector exchange, ExchangeCredentials credentials)
    {
        var now = Rule(current, rule.CryptoCode);
        return !current.Paused && current.Sweep.Enabled && !current.Sweep.DryRun && current.ExchangeId == exchange.Id &&
               credentials.Equals(protector.Credentials(current)) && // the whole key: a replaced secret must not be used either
               now is not null && now.ColdPercent == rule.ColdPercent && now.ColdDestination == rule.ColdDestination &&
               now.ColdStartIndex == rule.ColdStartIndex && now.DailyCap == rule.DailyCap && now.IncludeUnconfirmed == rule.IncludeUnconfirmed &&
               now.MinimumBalance == rule.MinimumBalance && now.MinimumFeeRate == rule.MinimumFeeRate &&
               current.Sweep.FeeTargetBlocks == planned.Sweep.FeeTargetBlocks;
    }

    static SweepRule? Rule(SweepSellSettings settings, string cryptoCode) =>
        settings.Sweep.Rules.FirstOrDefault(r => r.Enabled && string.Equals(r.CryptoCode, cryptoCode, StringComparison.OrdinalIgnoreCase));

    static string ColdKey(string destination) => destination.Trim();

    static string Describe(string code, decimal toExchange, string exchangeName, string exchangeAddress, decimal toCold, string? coldAddress, decimal fee,
        decimal? feeRate, int? feeTarget, decimal? estimatedFeeRate = null) =>
        $"{Amount(toExchange)} {code} to {exchangeName} ({exchangeAddress})" +
        (toCold > 0 ? $" and {Amount(toCold)} {code} to the cold wallet ({coldAddress})" : "") +
        $", fee {Amount(fee)} {code}" +
        // The rate and target are shown so the fee can be compared with the network's estimates.
        (feeRate is { } rate && feeTarget is { } target
            ? estimatedFeeRate is { } estimate
                ? $" ({Amount(rate)} {RateUnit(code)}, the lowest fee rate for {code}: the estimate for {Within(target)} was only {Amount(estimate)})"
                : $" ({Amount(rate)} {RateUnit(code)}, aiming for {Within(target)})"
            : "");

    static string Within(int target) => target == 1 ? "the next block" : $"confirmation within {target} blocks";

    /// <summary>Satoshis are Bitcoin's; other coins name their smallest unit differently, so they get a plain description.</summary>
    static string RateUnit(string code) =>
        string.Equals(code, "BTC", StringComparison.OrdinalIgnoreCase) ? "sat/vB" : $"of the smallest {code} unit per vB";

    void Record(string storeId, SweepState state, string? asset, ActivityOutcome outcome, string message)
    {
        // Waiting repeats every run until something changes; keep it out of the default log.
        var level = outcome switch
        {
            ActivityOutcome.Failed or ActivityOutcome.Changed => LogLevel.Warning,
            ActivityOutcome.Waiting => LogLevel.Debug,
            _ => LogLevel.Information
        };
        logger.Log(level, "Sweep & Sell sweep, store {StoreId}, coin {Asset}: {Outcome}: {Message}", storeId, asset ?? "-", outcome, message);
        state.Add(new ActivityEntry { At = clock.GetUtcNow(), Asset = asset, Outcome = outcome, Message = message });
    }

    static SemaphoreSlim StoreLock(string storeId) => StoreLocks.GetOrAdd(storeId, _ => new SemaphoreSlim(1, 1));

    // Arithmetic failures (an absurd balance overflowing a decimal) are recorded per coin like exchange and wallet errors.
    static bool IsRecordedFailure(Exception e, CancellationToken cancellationToken) =>
        e is ExchangeException or SweepException or HttpRequestException or ArithmeticException ||
        e is TaskCanceledException && !cancellationToken.IsCancellationRequested;

    static string Amount(decimal value) => value.ToString("0.########", CultureInfo.InvariantCulture);
}
