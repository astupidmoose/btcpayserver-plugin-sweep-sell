using BTCPayServer.Plugins.SweepSell.Conversion;
using BTCPayServer.Plugins.SweepSell.Exchanges;
using BTCPayServer.Plugins.SweepSell.Hedging;
using BTCPayServer.Plugins.SweepSell.Settings;
using BTCPayServer.Plugins.SweepSell.Sweeping;

namespace BTCPayServer.Plugins.SweepSell.Tests;

sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

sealed class MemoryRepository : ISweepSellRepository
{
    public System.Collections.Concurrent.ConcurrentDictionary<string, SweepSellSettings> Settings { get; } = new();
    public System.Collections.Concurrent.ConcurrentDictionary<string, ConvertState> States { get; } = new();

    public Task<SweepSellSettings> GetAsync(string storeId) =>
        Task.FromResult(Settings.TryGetValue(storeId, out var s) ? Copy(s) : new SweepSellSettings());
    public Task SaveAsync(string storeId, SweepSellSettings settings) { Settings[storeId] = settings; return Task.CompletedTask; }
    public Task<IReadOnlyDictionary<string, SweepSellSettings>> GetAllAsync() => Task.FromResult<IReadOnlyDictionary<string, SweepSellSettings>>(Settings);

    // Stored as copies, like a database, so a test sees only what was saved.
    public Task<ConvertState> GetConvertStateAsync(string storeId) =>
        Task.FromResult(States.TryGetValue(storeId, out var s) ? Copy(s) : new ConvertState());

    public Task SaveConvertStateAsync(string storeId, ConvertState state)
    {
        FailIfPending(state.Pending.Count);
        States[storeId] = Copy(state);
        return Task.CompletedTask;
    }

    /// <summary>The next save of a convert, sweep or hedge state holding a pending entry throws, as a database error would.</summary>
    public bool FailNextPendingSave { get; set; }

    void FailIfPending(int pending)
    {
        if (!FailNextPendingSave || pending == 0)
            return;
        FailNextPendingSave = false;
        throw new InvalidOperationException("test database error");
    }

    public System.Collections.Concurrent.ConcurrentDictionary<string, SweepState> SweepStates { get; } = new();

    public Task<SweepState> GetSweepStateAsync(string storeId) =>
        Task.FromResult(SweepStates.TryGetValue(storeId, out var s) ? Copy(s) : new SweepState());

    public Task SaveSweepStateAsync(string storeId, SweepState state)
    {
        FailIfPending(state.Pending.Count);
        SweepStates[storeId] = Copy(state);
        return Task.CompletedTask;
    }

    public System.Collections.Concurrent.ConcurrentDictionary<string, HedgeState> HedgeStates { get; } = new();

    public Task<HedgeState> GetHedgeStateAsync(string storeId) =>
        Task.FromResult(HedgeStates.TryGetValue(storeId, out var s) ? Copy(s) : new HedgeState());

    public Task SaveHedgeStateAsync(string storeId, HedgeState state)
    {
        FailIfPending(state.Pending.Count);
        HedgeStates[storeId] = Copy(state);
        return Task.CompletedTask;
    }

    static T Copy<T>(T s) => Newtonsoft.Json.JsonConvert.DeserializeObject<T>(Newtonsoft.Json.JsonConvert.SerializeObject(s))!;
}

/// <summary>
/// An exchange with invented markets: every X/BTC pair has a 0.05 minimum, 8 amount and 8 price decimals, and trades
/// at 0.001 (last, bid and 24-hour average) unless a test changes <see cref="Price"/>. Live sells fill
/// <see cref="FillRatio"/> of the amount.
/// </summary>
sealed class FakeExchange : IExchangeConnector
{
    public const string ExchangeId = "fake";
    public string Id => ExchangeId;
    public string Name => "Fake Exchange";
    public string KeyPermissionsHelp => "";

    public Dictionary<string, decimal> Balances { get; } = new();
    public Dictionary<Guid, OrderLookup> Found { get; } = new();
    public List<(string Base, string Quote, decimal Amount, bool ValidateOnly, Guid Id, decimal Limit)> Orders { get; } = [];
    public MarketPrice Price { get; set; } = new(0.001m, 0.001m, 0.001m);
    public decimal FillRatio { get; set; } = 1m;
    public bool FillUnknown { get; set; }
    public List<string> Calls { get; } = [];
    public Exception? BalanceError { get; set; }
    public Action? OnSell { get; set; }
    /// <summary>Sells of a coin listed here wait for its task.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, Task> SellGates { get; } = new();
    public Exception? FindError { get; set; }
    public Action? OnPrice { get; set; }
    public Action<Guid>? OnFind { get; set; }

    public Task<IReadOnlyDictionary<string, decimal>> GetAvailableBalancesAsync(ExchangeCredentials credentials, CancellationToken cancellationToken)
    {
        Calls.Add("balances");
        if (BalanceError is not null)
            throw BalanceError;
        return Task.FromResult<IReadOnlyDictionary<string, decimal>>(new Dictionary<string, decimal>(Balances));
    }

    public Task<MarketRules> GetMarketRulesAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken) =>
        Task.FromResult(new MarketRules(baseAsset, quoteAsset, 0.05m, 0m, 8, 8));

    public Task<MarketPrice> GetPriceAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken)
    {
        OnPrice?.Invoke();
        return Task.FromResult(Price);
    }

    public async Task<OrderResult> SellAsync(ExchangeCredentials credentials, string baseAsset, string quoteAsset, decimal amount, decimal limitPrice,
        Guid clientOrderId, bool validateOnly, CancellationToken cancellationToken)
    {
        lock (Orders)
        {
            Calls.Add("sell");
            Orders.Add((baseAsset, quoteAsset, amount, validateOnly, clientOrderId, limitPrice));
        }
        await SellGates.GetValueOrDefault(baseAsset, Task.CompletedTask);
        OnSell?.Invoke();
        if (!validateOnly && !FillUnknown)
            Found[clientOrderId] = new OrderLookup(["OAAAAA-BBBBB-CCCCCC"], Open: false, ExecutedAmount: amount * FillRatio);
        return new OrderResult(!validateOnly, validateOnly ? [] : ["OAAAAA-BBBBB-CCCCCC"], $"sell {amount} {baseAsset}{quoteAsset} @ limit {limitPrice}");
    }

    public Task<OrderLookup?> FindOrderAsync(ExchangeCredentials credentials, Guid clientOrderId, CancellationToken cancellationToken)
    {
        Calls.Add("find");
        OnFind?.Invoke(clientOrderId);
        if (FindError is not null)
            throw FindError;
        return Task.FromResult(Found.GetValueOrDefault(clientOrderId));
    }

    public DepositDestination DepositAddress { get; set; } = new("exchange-deposit-address", null);
    public decimal MinimumDeposit { get; set; } = 0.0001m;
    public Dictionary<string, DepositStatus> Deposits { get; } = new();
    public Exception? DepositError { get; set; }
    public Exception? DepositAddressError { get; set; }

    public Task<DepositDestination> GetDepositAddressAsync(ExchangeCredentials credentials, string asset, bool fresh, CancellationToken cancellationToken)
    {
        Calls.Add("deposit-address");
        if (DepositAddressError is not null)
            throw DepositAddressError;
        return Task.FromResult(DepositAddress);
    }

    public Task<decimal> GetMinimumDepositAsync(ExchangeCredentials credentials, string asset, CancellationToken cancellationToken) =>
        Task.FromResult(MinimumDeposit);

    public List<DateTimeOffset> DepositSearchesSince { get; } = [];
    public Action? OnFindDeposit { get; set; }

    public Task<DepositStatus?> FindDepositAsync(ExchangeCredentials credentials, string asset, string txid, DateTimeOffset since,
        CancellationToken cancellationToken)
    {
        Calls.Add("find-deposit");
        DepositSearchesSince.Add(since);
        OnFindDeposit?.Invoke();
        if (DepositError is not null)
            throw DepositError;
        return Task.FromResult(Deposits.GetValueOrDefault(txid));
    }

    public List<(string Asset, string[] Txids)> DepositLookups { get; } = [];

    // Recorded once per lookup, then answered one deposit at a time as the interface's default does.
    public Task<IReadOnlyDictionary<string, DepositStatus>> FindDepositsAsync(ExchangeCredentials credentials, string asset,
        IReadOnlyCollection<string> txids, DateTimeOffset since, CancellationToken cancellationToken)
    {
        DepositLookups.Add((asset, txids.Order(StringComparer.Ordinal).ToArray()));
        return ((IExchangeConnector)new DefaultLookups(this)).FindDepositsAsync(credentials, asset, txids, since, cancellationToken);
    }

    public Task<CredentialsCheck> TestCredentialsAsync(ExchangeCredentials credentials, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>Only the interface's own <see cref="IExchangeConnector.FindDepositsAsync"/>, over the fake's single lookups.</summary>
    sealed class DefaultLookups(FakeExchange fake) : IExchangeConnector
    {
        public string Id => fake.Id;
        public string Name => fake.Name;
        public string KeyPermissionsHelp => "";
        public Task<IReadOnlyDictionary<string, decimal>> GetAvailableBalancesAsync(ExchangeCredentials c, CancellationToken t) => throw new NotSupportedException();
        public Task<DepositDestination> GetDepositAddressAsync(ExchangeCredentials c, string a, bool f, CancellationToken t) => throw new NotSupportedException();
        public Task<decimal> GetMinimumDepositAsync(ExchangeCredentials c, string a, CancellationToken t) => throw new NotSupportedException();
        public Task<MarketPrice> GetPriceAsync(string b, string q, CancellationToken t) => throw new NotSupportedException();
        public Task<MarketRules> GetMarketRulesAsync(string b, string q, CancellationToken t) => throw new NotSupportedException();
        public Task<OrderResult> SellAsync(ExchangeCredentials c, string b, string q, decimal a, decimal l, Guid id, bool v, CancellationToken t) =>
            throw new NotSupportedException();
        public Task<OrderLookup?> FindOrderAsync(ExchangeCredentials c, Guid id, CancellationToken t) => throw new NotSupportedException();
        public Task<DepositStatus?> FindDepositAsync(ExchangeCredentials c, string asset, string txid, DateTimeOffset since, CancellationToken t) =>
            fake.FindDepositAsync(c, asset, txid, since, t);
        public Task<CredentialsCheck> TestCredentialsAsync(ExchangeCredentials c, CancellationToken t) => throw new NotSupportedException();
    }
}

/// <summary>
/// Store wallets without a node. Every sweep pays <see cref="Fee"/> and, once a broadcast is accepted, leaves the wallet
/// with its change, like a wallet that no longer lists spent coins. Addresses starting with "bad" are invalid, and a cold
/// destination starting with "xpub" derives "{destination}/{index}".
/// </summary>
sealed class FakeWallets : IStoreWallets
{
    public const decimal Fee = 0.0001m;
    public const decimal FeeRate = 2.5m;

    /// <summary>Balances by "{storeId}:{code}"; a store with no entry for a coin has no wallet for it.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, decimal> Balances { get; } = new();

    /// <summary>Wallet keys by "{storeId}:{code}" when it differs from the store's own (a shared wallet).</summary>
    public Dictionary<string, string> Keys { get; } = new();

    public HashSet<string> Cold { get; } = [];
    public List<SweepRequest> Built { get; } = [];
    public List<string> Broadcasts { get; } = [];
    public Dictionary<string, TransactionStatus> Statuses { get; } = new();

    /// <summary>What the next broadcasts do, in order; once empty, every broadcast is accepted.</summary>
    public Queue<Func<BroadcastOutcome>> BroadcastResults { get; } = new();

    public Func<Task>? OnBuild { get; set; }
    readonly Dictionary<string, (string Wallet, decimal Spent)> _signed = new();
    int _txids;

    public Task<IReadOnlyList<string>> GetCryptoCodesAsync(string storeId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(Balances.Keys.Where(k => k.StartsWith(storeId + ":")).Select(k => k[(storeId.Length + 1)..]).Order().ToList());

    public Task<StoreWallet?> GetWalletAsync(string storeId, string cryptoCode, CancellationToken cancellationToken)
    {
        var id = $"{storeId}:{cryptoCode}";
        return Task.FromResult(Balances.ContainsKey(id) ? new StoreWallet(storeId, cryptoCode, Keys.GetValueOrDefault(id, id), !Cold.Contains(id)) : null);
    }

    public Task<decimal> GetBalanceAsync(StoreWallet wallet, bool includeUnconfirmed, CancellationToken cancellationToken) =>
        Task.FromResult(Balances[$"{wallet.StoreId}:{wallet.CryptoCode}"]);

    public string? CheckAddress(string cryptoCode, string address) =>
        address.StartsWith("bad") ? $"\"{address}\" isn't a {cryptoCode} address on this server's network." : null;

    public string? CheckColdDestination(string cryptoCode, string destination) => CheckAddress(cryptoCode, destination);

    public (string Address, bool Derived) GetColdAddress(string cryptoCode, string destination, int index) =>
        destination.StartsWith("xpub") ? ($"{destination}/{index}", true) : (destination, false);

    public async Task<SignedSweep> BuildAsync(StoreWallet wallet, SweepRequest request, CancellationToken cancellationToken)
    {
        if (OnBuild is not null)
            await OnBuild();
        lock (Built)
            Built.Add(request);
        var id = $"{wallet.StoreId}:{wallet.CryptoCode}";
        var swept = Math.Min(request.Amount ?? decimal.MaxValue, Balances[id]);
        var toCold = request.ColdAddress is null ? 0 : Math.Floor(swept * request.ColdPercent / 100m * 100_000_000m) / 100_000_000m;
        var toExchange = swept - toCold - Fee;
        if (toExchange <= 0)
            throw new SweepException("The coins don't cover the outputs and the network fee.");
        var txid = Interlocked.Increment(ref _txids).ToString("x64");
        lock (_signed)
            _signed["signed-" + txid] = (id, swept);
        // Like BTCPay's: the estimate (FeeRate here) unless the rule's lowest fee rate is higher.
        var raised = request.MinimumFeeRate > FeeRate;
        return new SignedSweep(txid, "signed-" + txid, new SweepAmounts(toExchange, toCold, Fee, Balances[id] - swept), Balances[id],
            raised ? request.MinimumFeeRate : FeeRate, raised ? FeeRate : null);
    }

    public List<(string Txid, decimal ToExchange, decimal FeeRate)> Replacing { get; } = [];
    public Exception? ReplaceError { get; set; }

    /// <summary>The exchange address each replacement was asked to find its exchange output by.</summary>
    public List<string?> ReplacingAddresses { get; } = [];

    public Task<SignedSweep> BuildReplacementAsync(StoreWallet wallet, string txid, string? exchangeAddress, decimal toExchange, decimal feeRate,
        CancellationToken cancellationToken)
    {
        Replacing.Add((txid, toExchange, feeRate));
        ReplacingAddresses.Add(exchangeAddress);
        if (ReplaceError is not null)
            throw ReplaceError;
        const decimal extra = 0.0002m;
        var newTxid = "bumped-" + txid;
        return Task.FromResult(new SignedSweep(newTxid, "signed-" + newTxid, new SweepAmounts(toExchange - extra, 0, Fee + extra, 0), 0, feeRate));
    }

    public Task<BroadcastOutcome> BroadcastAsync(string cryptoCode, string hex, CancellationToken cancellationToken)
    {
        Func<BroadcastOutcome>? next;
        lock (Broadcasts)
        {
            Broadcasts.Add(hex);
            BroadcastResults.TryDequeue(out next);
        }
        var outcome = next?.Invoke() ?? new BroadcastOutcome(true, null);
        lock (_signed)
        {
            if (outcome.Accepted && _signed.Remove(hex, out var spend))
                Balances[spend.Wallet] -= spend.Spent;
        }
        return Task.FromResult(outcome);
    }

    public Exception? StatusError { get; set; }

    public Task<TransactionStatus> GetStatusAsync(string cryptoCode, string txid, CancellationToken cancellationToken) =>
        StatusError is not null ? Task.FromException<TransactionStatus>(StatusError) : Task.FromResult(Statuses.GetValueOrDefault(txid, TransactionStatus.Unknown));

    /// <summary>Replaced transaction to the one that replaced it, as the wallet would report it after following every bump.</summary>
    public Dictionary<string, string> Replacements { get; } = new();

    public Exception? ReplacementError { get; set; }

    public int ReplacementChecks { get; private set; }

    public Task<IReadOnlyList<string>> GetReplacementsAsync(string cryptoCode, string txid, CancellationToken cancellationToken)
    {
        ReplacementChecks++;
        if (ReplacementError is not null)
            throw ReplacementError;
        var chain = new List<string>();
        while (Replacements.TryGetValue(chain.LastOrDefault() ?? txid, out var next))
            chain.Add(next);
        return Task.FromResult<IReadOnlyList<string>>(chain);
    }
}

/// <summary>Invoices kept in memory, by ID.</summary>
sealed class FakeInvoices : IStoreInvoices
{
    public Dictionary<string, HedgeInvoice> Invoices { get; } = new();
    public int Scans { get; private set; }
    public Exception? ScanError { get; set; }

    public Task<IReadOnlyList<HedgeInvoice>> GetPaidSinceAsync(string storeId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        Scans++;
        if (ScanError is not null)
            throw ScanError;
        return Task.FromResult<IReadOnlyList<HedgeInvoice>>(Invoices.Values
            .Where(i => i.StoreId == storeId && i.CreatedAt >= since && i.Status != HedgeInvoiceStatus.Other).ToList());
    }

    /// <summary>How many of the next single-invoice reads fail.</summary>
    public int ReadFailures { get; set; }

    public Task<HedgeInvoice?> GetAsync(string invoiceId, CancellationToken cancellationToken)
    {
        if (ReadFailures > 0)
        {
            ReadFailures--;
            throw new InvalidOperationException("database unavailable");
        }
        return Task.FromResult(Invoices.GetValueOrDefault(invoiceId));
    }
}
