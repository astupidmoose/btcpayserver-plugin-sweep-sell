#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.SweepSell.Exchanges.Kraken;

/// <summary>
/// Kraken over its REST API (https://docs.kraken.com/api/). Read balances, get deposit addresses, sell at market.
/// It never withdraws; fiat payout has its own class and key (<see cref="KrakenWithdrawals"/>), and reuses the request code here.
/// </summary>
public class KrakenConnector(HttpClient http, TimeProvider? clock = null) : IExchangeConnector
{
    public const string HttpClientName = "SweepSell.Kraken";

    /// <summary>
    /// Longest wait for one Kraken answer: past the order deadline, so a sell's answer normally arrives, and well under
    /// HttpClient's 100-second default. No answer in time is an unknown outcome, which is looked up, never retried blindly.
    /// </summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Registers the HTTP client the connector keeps for the server's lifetime. Its pooled connections are renewed every few
    /// minutes, so a change of Kraken's addresses (DNS) is picked up without a restart.
    /// </summary>
    public static IHttpClientBuilder AddHttpClient(IServiceCollection services) =>
        services.AddHttpClient(HttpClientName, client => client.Timeout = RequestTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
    static readonly Uri BaseUri = new("https://api.kraken.com");

    // Kraken's legacy asset names (X/Z prefixed) and its own tickers for BTC and DOGE.
    static readonly Dictionary<string, string> FromKraken = new(StringComparer.OrdinalIgnoreCase)
    {
        ["XXBT"] = "BTC", ["XBT"] = "BTC", ["XXDG"] = "DOGE", ["XDG"] = "DOGE",
        ["XLTC"] = "LTC", ["XXMR"] = "XMR", ["XETH"] = "ETH", ["XXRP"] = "XRP", ["XXLM"] = "XLM",
        ["XETC"] = "ETC", ["XZEC"] = "ZEC", ["XMLN"] = "MLN", ["XREP"] = "REP",
        ["ZCAD"] = "CAD", ["ZUSD"] = "USD", ["ZEUR"] = "EUR", ["ZGBP"] = "GBP", ["ZJPY"] = "JPY", ["ZAUD"] = "AUD", ["ZCHF"] = "CHF"
    };

    /// <summary>
    /// How long Kraken's matching engine may still accept an order after it was sent (its <c>deadline</c>, which it
    /// allows up to 60 seconds ahead). Well inside the time a caller waits before treating an unlisted order as never placed.
    /// </summary>
    public static readonly TimeSpan OrderDeadline = TimeSpan.FromSeconds(30);

    static long _lastNonce;
    // Kraken rejects a nonce lower than one it has already seen for the key, so private calls with the same
    // key run one at a time, from taking the nonce until the response arrives; otherwise a later nonce can
    // overtake an earlier one on the wire and fail it with "EAPI:Invalid nonce".
    static readonly ConcurrentDictionary<string, SemaphoreSlim> KeyLocks = new();

    public string Id => "kraken";
    public string Name => "Kraken";

    // Every name Kraken has for an asset (USD, ZUSD; BTC, XBT, XXBT) gives the same key, as the balances are read.
    public string AssetKey(string asset) => ToKraken(Ticker(asset));
    public string TickerOf(string asset) => Ticker(asset);

    /// <summary>
    /// The ticker for any name Kraken has for an asset (XBT and XXBT are BTC, ZUSD is USD), as balances and listed
    /// withdrawals and destinations are read, so an asset entered under another name still matches them.
    /// </summary>
    public static string Ticker(string asset) => FromKrakenAsset(asset) ?? asset.ToUpperInvariant();

    public string KeyPermissionsHelp =>
        "In Kraken: Settings > API > Create key. Tick only Query Funds, Deposit Funds, Query Open Orders & Trades, " +
        "Query Closed Orders & Trades and Create & Modify Orders. Never tick Withdraw Funds: this key never withdraws " +
        "(fiat payout, if you use it, has a separate withdraw-only key).";

    /// <summary>Our ticker as Kraken's REST API takes it.</summary>
    public static string ToKraken(string asset) => asset.ToUpperInvariant() switch
    {
        "BTC" => "XBT",
        "DOGE" => "XDG",
        var other => other
    };

    /// <summary>
    /// Kraken's asset name as our ticker. Kraken Rewards balances (".F") are spendable through the base asset, so they
    /// count as it; other suffixed balances (staked ".S", ".M", ".B", ".P"...) are locked and give null.
    /// </summary>
    public static string? FromKrakenAsset(string asset)
    {
        var dot = asset.IndexOf('.');
        if (dot >= 0)
        {
            if (!asset[dot..].Equals(".F", StringComparison.OrdinalIgnoreCase))
                return null;
            asset = asset[..dot];
        }
        return FromKraken.TryGetValue(asset, out var mapped) ? mapped : asset.ToUpperInvariant();
    }

    /// <summary>
    /// Whether Kraken's asset name is <paramref name="asset"/> (our ticker or Kraken's). A locked suffixed balance (staked
    /// ".S", ".M", ".B"...) is never the asset itself.
    /// </summary>
    internal static bool IsAsset(string krakenAsset, string asset) =>
        FromKrakenAsset(krakenAsset) is { } ticker && string.Equals(ticker, Ticker(asset), StringComparison.OrdinalIgnoreCase);

    // The deposit method of each coin's own on-chain network, by Kraken's method name. Sweeps send on-chain,
    // so a Lightning or other-network method of the same asset must never be picked.
    static readonly Dictionary<string, string> OnChainMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BTC"] = "Bitcoin", ["LTC"] = "Litecoin", ["DOGE"] = "Dogecoin", ["XMR"] = "Monero"
    };

    public static string Pair(string baseAsset, string quoteAsset) => ToKraken(baseAsset) + ToKraken(quoteAsset);

    public async Task<IReadOnlyDictionary<string, decimal>> GetAvailableBalancesAsync(ExchangeCredentials credentials, CancellationToken cancellationToken)
    {
        var result = Expect<JObject>(await PrivateAsync(credentials, "BalanceEx", [], cancellationToken), "BalanceEx");
        var balances = new Dictionary<string, decimal>();
        foreach (var (asset, value) in result)
        {
            // Locked suffixes (staked, bonded) map to no ticker and are skipped on purpose.
            if (FromKrakenAsset(asset) is not { } ticker)
                continue;
            if (value is not JObject entry)
                throw new ExchangeException($"Kraken sent an unexpected {asset} balance entry.");
            // hold_trade is only sent when something is held; the balance itself is required.
            var available = RequiredDecimal(entry["balance"], $"{asset} balance") - OptionalDecimal(entry["hold_trade"]);
            if (available > 0)
                balances[ticker] = balances.GetValueOrDefault(ticker) + available;
        }
        return balances;
    }

    public async Task<DepositDestination> GetDepositAddressAsync(ExchangeCredentials credentials, string asset, bool fresh, CancellationToken cancellationToken)
    {
        var method = await DepositMethodAsync(credentials, asset, cancellationToken);
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("asset", ToKraken(asset)),
            new("method", Text(method["method"])!)
        };
        // Kraken refuses "new" for methods that can't generate addresses; reuse the existing one there.
        if (fresh && IsTrue(method["gen-address"]))
            parameters.Add(new("new", "true"));
        var result = Expect<JArray>(await PrivateAsync(credentials, "DepositAddresses", parameters, cancellationToken), "DepositAddresses");
        var usable = result.OfType<JObject>()
            .Where(a => !string.IsNullOrEmpty(Text(a["address"])))
            // Only addresses that never expire (expiretm 0): Kraken doesn't guarantee credit to one marked to expire, and a
            // sweep may confirm well after it is built. An entry without an expiry is not trusted either.
            .Where(a => long.TryParse(Text(a["expiretm"]), NumberStyles.None, CultureInfo.InvariantCulture, out var expires) && expires == 0)
            .ToList();
        var entry = parameters.Any(p => p.Key == "new")
            ? usable.FirstOrDefault(a => IsTrue(a["new"]))
              ?? throw new ExchangeException($"Kraken did not return the new {asset} deposit address it was asked for.")
            : usable.FirstOrDefault()
              ?? throw new ExchangeException($"Kraken returned no {asset} deposit address that never expires. Create one in Kraken first.");
        // Kraken returns a destination tag (XRP) or memo (e.g. XLM) beside the address when the asset needs one.
        var tag = new[] { Text(entry["tag"]), Text(entry["memo"]) }.FirstOrDefault(t => !string.IsNullOrEmpty(t));
        return new DepositDestination(Text(entry["address"])!, tag);
    }

    /// <summary>Most pages of deposits read to find one (newest first), so a busy account can't make a lookup run forever.</summary>
    public const int MaxDepositPages = 20;

    public async Task<DepositStatus?> FindDepositAsync(ExchangeCredentials credentials, string asset, string txid, DateTimeOffset since,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(txid))
            throw new ArgumentException("A transaction ID is needed.", nameof(txid));
        return (await FindDepositsAsync(credentials, asset, [txid], since, cancellationToken)).GetValueOrDefault(txid);
    }

    /// <summary>
    /// One page of a paged Kraken list (DepositStatus, WithdrawStatus): its entries and the cursor of the next page, if any.
    /// The first page (<paramref name="cursor"/> null) sends <paramref name="filters"/> and asks for pages. A later page sends
    /// only its cursor, which already carries the filters: Kraken refuses a cursor sent with them ("EGeneral:Invalid
    /// arguments:invalid cursor request"). Should Kraken refuse a bare cursor instead, the page is asked once more with the
    /// filters. The entries are the single array beside next_cursor, whatever Kraken names it ("deposits", "withdrawals").
    /// </summary>
    internal async Task<(JArray Entries, string? Next)> PageAsync(ExchangeCredentials credentials, string method,
        IReadOnlyList<KeyValuePair<string, string>> filters, string? cursor, CancellationToken cancellationToken)
    {
        JToken result;
        if (cursor is null)
            result = await PrivateAsync(credentials, method, [.. filters, new("cursor", "true")], cancellationToken);
        else
        {
            try
            {
                result = await PrivateAsync(credentials, method, [new("cursor", cursor)], cancellationToken);
            }
            catch (ExchangeException e) when (e.Message.Contains("EGeneral:Invalid arguments", StringComparison.Ordinal))
            {
                result = await PrivateAsync(credentials, method, [.. filters, new("cursor", cursor)], cancellationToken);
            }
        }
        return result switch
        {
            JArray list => (list, null),
            JObject paged when paged.Properties().Select(p => p.Value).OfType<JArray>().ToList() is [var list] => (list, Text(paged["next_cursor"])),
            _ => throw new ExchangeException($"Kraken sent an unexpected {method} response.")
        };
    }

    public async Task<IReadOnlyDictionary<string, DepositStatus>> FindDepositsAsync(ExchangeCredentials credentials, string asset,
        IReadOnlyCollection<string> txids, DateTimeOffset since, CancellationToken cancellationToken)
    {
        if (txids.Count == 0 || txids.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Transaction IDs are needed.", nameof(txids));
        var wanted = new HashSet<string>(txids, StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, DepositStatus>(StringComparer.OrdinalIgnoreCase);
        var method = Text((await DepositMethodAsync(credentials, asset, cancellationToken))["method"])!;
        // Kraken lists deposits newest first, a page at a time: follow the pages back to when the earliest sweep was sent,
        // reading each page once for every deposit looked for. An hour of slack covers a difference between our clock and Kraken's.
        var start = since.AddHours(-1).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        string? cursor = null;
        for (var page = 0; page < MaxDepositPages; page++)
        {
            var (deposits, next) = await PageAsync(credentials, "DepositStatus",
                [new("asset", ToKraken(asset)), new("method", method), new("start", start)], cursor, cancellationToken);
            // Every entry is checked: one that can't be read could be a deposit looked for, so it is never taken as "not there".
            if (deposits.Any(d => d is not JObject o || o["txid"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(Text(o["txid"]))))
                throw new ExchangeException("Kraken sent a deposit without a usable transaction ID.");
            foreach (var entry in deposits.Cast<JObject>())
            {
                // Kraken filtered by asset and method already; an entry of another one, or of a locked (staked) asset, is not counted.
                if (Text(entry["asset"]) is { } entryAsset && !IsAsset(entryAsset, asset) ||
                    Text(entry["method"]) is { } entryMethod && !string.Equals(entryMethod, method, StringComparison.OrdinalIgnoreCase))
                    continue;
                // A deposit Kraken credits through its own sweeping transaction lists the sender's transaction under
                // "originators", with Kraken's transaction as its txid: either one finds it.
                var ids = (entry["originators"] as JArray)?.Where(o => o.Type == JTokenType.String).Select(o => Text(o)!) ?? [];
                foreach (var txid in ids.Prepend(Text(entry["txid"])!))
                {
                    if (wanted.Contains(txid) && !found.ContainsKey(txid))
                        found[txid] = Deposit(entry, asset);
                }
            }
            if (found.Count == wanted.Count || deposits.Count == 0 || string.IsNullOrEmpty(next) || next == cursor)
                break;
            cursor = next;
        }
        return found;
    }

    static DepositStatus Deposit(JObject entry, string asset)
    {
        var amount = RequiredDecimal(entry["amount"], $"{asset} deposit amount");
        var prop = Text(entry["status-prop"]);
        // Only a plain "Success" is credited. "Failure", or a deposit Kraken is sending back ("return"), won't be; on hold
        // or any other status property isn't credited yet.
        var state = (Text(entry["status"]), prop) switch
        {
            ("Failure", _) => DepositState.Failed,
            (_, "return") => DepositState.Failed,
            ("Success", null or "") => DepositState.Credited,
            _ => DepositState.Pending
        };
        // A credit of nothing can't be right: reported as an error, so the deposit stays watched instead of counting as credited.
        if (state == DepositState.Credited && amount <= 0)
            throw new ExchangeException($"Kraken reports the {asset} deposit as credited with an amount of {amount.ToString(CultureInfo.InvariantCulture)}, which can't be right.");
        return new DepositStatus(state, amount);
    }

    public async Task<decimal> GetMinimumDepositAsync(ExchangeCredentials credentials, string asset, CancellationToken cancellationToken)
    {
        // Always asked for: a sweep is only sent above the minimum Kraken credits now, never one it had half an hour ago.
        var method = await DepositMethodAsync(credentials, asset, fresh: true, cancellationToken);
        return RequiredDecimal(method["minimum"], $"{asset} minimum deposit");
    }

    public async Task<MarketPrice> GetPriceAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken)
    {
        var result = Expect<JObject>(await PublicAsync("Ticker", Pair(baseAsset, quoteAsset), cancellationToken), "Ticker");
        var ticker = result.Properties().Select(p => p.Value).OfType<JObject>().FirstOrDefault()
                     ?? throw new ExchangeException($"Kraken has no {baseAsset}/{quoteAsset} market.");
        var market = $"{baseAsset}/{quoteAsset}";
        // c: [last price, volume]; b: [best bid, ...]; p: [average today, average last 24 hours].
        var last = RequiredDecimal(Element(ticker["c"], 0), $"{market} last price");
        var bid = RequiredDecimal(Element(ticker["b"], 0), $"{market} best bid");
        var average = RequiredDecimal(Element(ticker["p"], 1), $"{market} 24-hour average price");
        if (last <= 0 || average <= 0)
            throw new ExchangeException($"Kraken returned no price for {market}.");
        return new MarketPrice(last, bid, average);
    }

    static JToken? Element(JToken? token, int index) => token is JArray array && array.Count > index ? array[index] : null;

    public async Task<MarketRules> GetMarketRulesAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken)
    {
        var result = Expect<JObject>(await PublicAsync("AssetPairs", Pair(baseAsset, quoteAsset), cancellationToken), "AssetPairs");
        var pair = result.Properties().Select(p => p.Value).OfType<JObject>().FirstOrDefault()
                   ?? throw new ExchangeException($"Kraken has no {baseAsset}/{quoteAsset} market.");
        var market = $"{baseAsset}/{quoteAsset}";
        if (pair["lot_decimals"] is not JValue { Type: JTokenType.Integer } lot)
            throw new ExchangeException($"Kraken sent no amount precision for {market}.");
        // Json.NET keeps integers too large for a long as BigInteger, so check the range before converting.
        if (lot.Value is not long decimals || decimals is < 0 or > MarketRules.MaxAmountDecimals)
            throw new ExchangeException($"Kraken sent an unsupported amount precision ({lot}) for {market}.");
        if (pair["pair_decimals"] is not JValue { Type: JTokenType.Integer } pricePrecision)
            throw new ExchangeException($"Kraken sent no price precision for {market}.");
        if (pricePrecision.Value is not long priceDecimals || priceDecimals is < 0 or > MarketRules.MaxAmountDecimals)
            throw new ExchangeException($"Kraken sent an unsupported price precision ({pricePrecision}) for {market}.");
        return new MarketRules(baseAsset.ToUpperInvariant(), quoteAsset.ToUpperInvariant(),
            RequiredDecimal(pair["ordermin"], $"{market} minimum order"),
            RequiredDecimal(pair["costmin"], $"{market} minimum order cost"),
            (int)decimals,
            (int)priceDecimals);
    }

    public async Task<OrderResult> SellAsync(ExchangeCredentials credentials, string baseAsset, string quoteAsset, decimal amount,
        decimal limitPrice, Guid clientOrderId, bool validateOnly, CancellationToken cancellationToken)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "The amount to sell must be positive.");
        if (limitPrice <= 0)
            throw new ArgumentOutOfRangeException(nameof(limitPrice), "The limit price must be positive.");
        List<KeyValuePair<string, string>> Parameters()
        {
            var parameters = new List<KeyValuePair<string, string>>
            {
                // Immediate-or-cancel limit: fills now at the limit or better, and cancels the rest instead of selling lower.
                new("ordertype", "limit"),
                new("type", "sell"),
                new("pair", Pair(baseAsset, quoteAsset)),
                new("volume", amount.ToString(CultureInfo.InvariantCulture)),
                new("price", limitPrice.ToString(CultureInfo.InvariantCulture)),
                new("timeinforce", "IOC"),
                // Kraken's client order ID (UUID form): the order can be looked up by it if the response is lost.
                new("cl_ord_id", clientOrderId.ToString("D")),
                // A request delayed in transit or a queue is rejected after this instead of executing later, so an order that
                // isn't listed after a caller's grace period can never still go through. Set when the request is sent, after
                // any wait for the key or Kraken's call counter, so waiting can't use it up.
                new("deadline", Clock.GetUtcNow().Add(OrderDeadline).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
            };
            if (validateOnly)
                parameters.Add(new("validate", "true"));
            return parameters;
        }
        var result = Expect<JObject>(await PrivateAsync(credentials, "AddOrder", Parameters, cancellationToken), "AddOrder");
        var ids = result["txid"] switch
        {
            null => [],
            // Kraken order IDs are strings; anything else in the list means the response can't be trusted.
            JArray txids when txids.All(t => t is JValue { Type: JTokenType.String } v && !string.IsNullOrEmpty((string?)v)) =>
                txids.Select(t => (string)t!).ToList(),
            _ => throw new ExchangeException($"Kraken sent malformed order IDs for the {baseAsset}/{quoteAsset} sell (client order {clientOrderId:D}). Check the order in Kraken before retrying.")
        };
        if (!validateOnly && ids.Count == 0)
            throw new ExchangeException($"Kraken accepted the {baseAsset}/{quoteAsset} sell (client order {clientOrderId:D}) but returned no order ID. Check the order in Kraken before retrying.");
        var description = (result["descr"] is JObject descr ? Text(descr["order"]) : null) ?? $"sell {amount} {baseAsset} for {quoteAsset} @ limit {limitPrice} (immediate or cancel)";
        return new OrderResult(!validateOnly, ids, description);
    }

    public async Task<OrderLookup?> FindOrderAsync(ExchangeCredentials credentials, Guid clientOrderId, CancellationToken cancellationToken)
    {
        // Kraken filters both lists by client order ID; open first, since a closed lookup can't see a resting order.
        var id = clientOrderId.ToString("D");
        var open = Expect<JObject>(await PrivateAsync(credentials, "OpenOrders", [new("cl_ord_id", id)], cancellationToken), "OpenOrders");
        var closed = Expect<JObject>(await PrivateAsync(credentials, "ClosedOrders", [new("cl_ord_id", id)], cancellationToken), "ClosedOrders");
        // An order that closed between the two requests shows up in both; the later closed snapshot wins.
        var byId = new Dictionary<string, (string Id, JObject Order, bool Open)>();
        foreach (var (orderId, order) in Orders(open, "open", id))
            byId[orderId] = (orderId, order, true);
        foreach (var (orderId, order) in Orders(closed, "closed", id))
            byId[orderId] = (orderId, order, false);
        var orders = byId.Values.ToList();
        if (orders.Count == 0)
            return null;
        return new OrderLookup(orders.Select(o => o.Id).ToList(), orders.Any(o => o.Open),
            orders.Sum(o => RequiredDecimal(o.Order["vol_exec"], $"executed amount of order {o.Id}")));
    }

    static IEnumerable<(string Id, JObject Order)> Orders(JObject result, string list, string clientOrderId)
    {
        if (result[list] is not JObject orders)
            throw new ExchangeException($"Kraken sent an unexpected {list} orders list.");
        foreach (var (id, value) in orders)
        {
            if (value is not JObject order)
                throw new ExchangeException($"Kraken sent an unexpected entry for order {id}.");
            // Kraken already filtered by client order ID; an entry that names another one is not ours.
            if (Text(order["cl_ord_id"]) is { } other && !string.Equals(other, clientOrderId, StringComparison.OrdinalIgnoreCase))
                continue;
            yield return (id, order);
        }
    }

    public async Task<CredentialsCheck> TestCredentialsAsync(ExchangeCredentials credentials, CancellationToken cancellationToken)
    {
        var checks = new List<PermissionCheck>
        {
            await CheckAsync("Query Funds", () => PrivateAsync(credentials, "BalanceEx", [], cancellationToken), orderCheck: false, cancellationToken),
            await CheckAsync("Deposit Funds", () => PrivateAsync(credentials, "DepositMethods", [new("asset", "XBT")], cancellationToken), orderCheck: false, cancellationToken),
            // Both are used to look an order up by its client order ID after a lost response.
            await CheckAsync("Query Open Orders & Trades", () => PrivateAsync(credentials, "OpenOrders", [], cancellationToken), orderCheck: false, cancellationToken),
            await CheckAsync("Query Closed Orders & Trades", () => PrivateAsync(credentials, "ClosedOrders", [], cancellationToken), orderCheck: false, cancellationToken)
        };
        checks.Add(await CheckAsync("Create & Modify Orders", () => ValidateTestOrderAsync(credentials, cancellationToken), orderCheck: true, cancellationToken));
        // This key trades, so it must not be able to move funds off the exchange as well.
        checks.Add(await LacksPermissionAsync("No Withdraw Funds",
            () => PrivateAsync(credentials, "WithdrawMethods", [new("asset", "XBT")], cancellationToken),
            "This key can withdraw. Create a key without Withdraw Funds for trading.", cancellationToken));
        // Payout withdraws to a destination by its name, so no other key may be able to change where a name sends funds.
        checks.Add(await NoDestinationPermissionsCheckAsync(credentials, cancellationToken));
        return new CredentialsCheck(checks);
    }

    /// <summary>The permissions that let a key add or change withdrawal destinations, with why each is refused.</summary>
    internal static readonly Dictionary<string, string> DestinationPermissions = new()
    {
        ["add-withdraw-address"] = "This key can add withdrawal addresses, so a stolen copy could send funds anywhere.",
        ["update-withdraw-address"] = "This key can update withdrawal addresses, so a stolen copy could redirect funds."
    };

    /// <summary>The key's permissions, from Kraken's own record of the key.</summary>
    internal async Task<IReadOnlyList<string>> GetPermissionsAsync(ExchangeCredentials credentials, CancellationToken cancellationToken) =>
        (await GetKeyInfoAsync(credentials, cancellationToken)).Permissions;

    /// <summary>
    /// Kraken's record of the key: its permissions, and whether it may query only part of the account's history (a query
    /// start or end date is set).
    /// </summary>
    internal async Task<(IReadOnlyList<string> Permissions, bool QueryLimited)> GetKeyInfoAsync(ExchangeCredentials credentials,
        CancellationToken cancellationToken)
    {
        var info = Expect<JObject>(await PrivateAsync(credentials, "GetApiKeyInfo", [], cancellationToken), "GetApiKeyInfo");
        if (info["permissions"] is not JArray permissions || permissions.Any(p => p.Type != JTokenType.String))
            throw new ExchangeException("Kraken sent no permission list for the key.");
        // "0" (or absent) means no limit; anything else, or a value that can't be read, is taken as a limit.
        var limited = new[] { "query_from", "query_to" }.Any(f => Text(info[f]) is { } v && v != "0");
        return (permissions.Select(p => (string)p!).Distinct().ToList(), limited);
    }

    /// <summary>The account's internal IBAN (IIBAN) from Kraken's record of the key, the same for every key of the account.</summary>
    internal async Task<string?> GetAccountIdAsync(ExchangeCredentials credentials, CancellationToken cancellationToken)
    {
        var info = Expect<JObject>(await PrivateAsync(credentials, "GetApiKeyInfo", [], cancellationToken), "GetApiKeyInfo");
        return info["iban"] is JValue { Type: JTokenType.String } iban && (string)iban! is { Length: > 0 } id ? id : null;
    }

    /// <summary>Why the key can add or change withdrawal destinations, read from Kraken's record of its permissions. Empty when it can't.</summary>
    internal async Task<IReadOnlyList<string>> GetDestinationPermissionProblemsAsync(ExchangeCredentials credentials, CancellationToken cancellationToken) =>
        (await GetPermissionsAsync(credentials, cancellationToken)).Where(DestinationPermissions.ContainsKey).Select(p => DestinationPermissions[p]).ToList();

    async Task<PermissionCheck> NoDestinationPermissionsCheckAsync(ExchangeCredentials credentials, CancellationToken cancellationToken)
    {
        const string check = "No Withdrawal Address Changes";
        try
        {
            var problems = await GetDestinationPermissionProblemsAsync(credentials, cancellationToken);
            return problems.Count == 0
                ? new PermissionCheck(check, true, null)
                : new PermissionCheck(check, false, string.Join(" ", problems) + " Create a trading key without Add or Update Withdrawal Addresses.");
        }
        catch (ExchangeException e)
        {
            return new PermissionCheck(check, false, $"Could not read the key's permissions: {e.Message}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new PermissionCheck(check, false, $"Could not reach Kraken ({e.GetType().Name}). Try again.");
        }
    }

    /// <summary>
    /// A validate-only order: checks the trading permission without trading. It is also priced at twice the market and
    /// immediate-or-cancel, so it could never fill even if it were placed. Twice the minimum amount leaves room for the
    /// price to move between the ticker and the order.
    /// </summary>
    internal async Task<JToken> ValidateTestOrderAsync(ExchangeCredentials credentials, CancellationToken cancellationToken)
    {
        var rules = await GetMarketRulesAsync("BTC", "USD", cancellationToken);
        var last = (await GetPriceAsync("BTC", "USD", cancellationToken)).Last;
        var volume = rules.MinimumSellAmount(last) * 2;
        return await PrivateAsync(credentials, "AddOrder",
        [
            new("ordertype", "limit"), new("type", "sell"), new("pair", Pair("BTC", "USD")),
            new("volume", volume.ToString(CultureInfo.InvariantCulture)),
            new("price", rules.LimitPriceAtLeast(last * 2).ToString(CultureInfo.InvariantCulture)),
            new("timeinforce", "IOC"),
            new("validate", "true")
        ], cancellationToken);
    }

    /// <summary>
    /// Checks that a key does NOT have a permission: OK only when Kraken refuses <paramref name="call"/> for lack of it.
    /// An order check Kraken judges on its merits (an <c>EOrder:</c> error) means the key may trade.
    /// </summary>
    internal static async Task<PermissionCheck> LacksPermissionAsync(string check, Func<Task<JToken>> call, string granted,
        CancellationToken cancellationToken)
    {
        try
        {
            await call();
            return new PermissionCheck(check, false, granted);
        }
        catch (ExchangeException e) when (e.Message.Contains("EGeneral:Permission denied", StringComparison.Ordinal))
        {
            return new PermissionCheck(check, true, null);
        }
        catch (ExchangeException e) when (e.Message.Contains("EOrder:", StringComparison.Ordinal))
        {
            return new PermissionCheck(check, false, granted);
        }
        catch (ExchangeException e)
        {
            return new PermissionCheck(check, false, $"Could not confirm it: {e.Message}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new PermissionCheck(check, false, $"Could not reach Kraken ({e.GetType().Name}). Try again.");
        }
    }

    internal static async Task<PermissionCheck> CheckAsync(string permission, Func<Task<JToken>> call, bool orderCheck, CancellationToken cancellationToken)
    {
        try
        {
            await call();
            return new PermissionCheck(permission, true, null);
        }
        catch (ExchangeException e) when (orderCheck && e.Message.Contains("EOrder:", StringComparison.Ordinal))
        {
            // Kraken only judges the order itself (funds, size, price) once the key is allowed to trade.
            return new PermissionCheck(permission, true, null);
        }
        catch (ExchangeException e)
        {
            return new PermissionCheck(permission, false, e.Message);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Network failure or timeout: the permission is unknown, not missing.
            return new PermissionCheck(permission, false, $"Could not reach Kraken ({e.GetType().Name}). Try again.");
        }
    }

    /// <summary>How long a coin's deposit method is reused before Kraken is asked again; it rarely changes.</summary>
    public static readonly TimeSpan DepositMethodLifetime = TimeSpan.FromMinutes(30);

    readonly ConcurrentDictionary<string, (JObject Method, DateTimeOffset At, long Request)> _depositMethods = new();
    long _depositMethodRequests;
    readonly ConcurrentDictionary<string, SemaphoreSlim> _depositMethodLocks = new();

    /// <summary>
    /// The coin's deposit method. Every deposit lookup and address needs it, so it is kept a while instead of costing a request
    /// each time; <paramref name="fresh"/> asks Kraken again. Stores asking at once share one request.
    /// </summary>
    async Task<JObject> DepositMethodAsync(ExchangeCredentials credentials, string asset, bool fresh, CancellationToken cancellationToken)
    {
        var key = $"{KeyFingerprint(credentials.ApiKey)}:{asset.ToUpperInvariant()}";
        var asked = Interlocked.Read(ref _depositMethodRequests);
        var gate = _depositMethodLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Read after the lock: a request that finished while this one waited counts, even for a fresh one, if it was sent
            // after this was asked for.
            if (_depositMethods.TryGetValue(key, out var cached) &&
                (fresh ? cached.Request > asked : Clock.GetUtcNow() - cached.At < DepositMethodLifetime))
                return cached.Method;
            var request = Interlocked.Increment(ref _depositMethodRequests);
            var sent = Clock.GetUtcNow();
            var method = await FetchDepositMethodAsync(credentials, asset, cancellationToken);
            _depositMethods[key] = (method, sent, request);
            return method;
        }
        finally
        {
            gate.Release();
        }
    }

    Task<JObject> DepositMethodAsync(ExchangeCredentials credentials, string asset, CancellationToken cancellationToken) =>
        DepositMethodAsync(credentials, asset, fresh: false, cancellationToken);

    async Task<JObject> FetchDepositMethodAsync(ExchangeCredentials credentials, string asset, CancellationToken cancellationToken)
    {
        var methods = Expect<JArray>(await PrivateAsync(credentials, "DepositMethods", [new("asset", ToKraken(asset))], cancellationToken), "DepositMethods")
            .OfType<JObject>().ToList();
        if (OnChainMethods.TryGetValue(asset, out var name))
            return methods.FirstOrDefault(m => string.Equals(Text(m["method"]), name, StringComparison.OrdinalIgnoreCase))
                   ?? throw new ExchangeException($"Kraken offers no {name} (on-chain) deposit method for {asset}.");
        // A coin we don't know the network of is only safe when Kraken offers exactly one way to deposit it.
        return methods.Count == 1
            ? methods[0]
            : throw new ExchangeException(methods.Count == 0
                ? $"Kraken offers no way to deposit {asset}."
                : $"Kraken offers several deposit networks for {asset}; Sweep & Sell doesn't know which one to use yet.");
    }

    Task<JToken> PublicAsync(string method, string pair, CancellationToken cancellationToken) =>
        PublicAsync(method, "pair", pair, cancellationToken);

    internal async Task<JToken> PublicAsync(string method, string parameter, string value, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(BaseUri, $"/0/public/{method}?{Uri.EscapeDataString(parameter)}={Uri.EscapeDataString(value)}"));
        return await SendAsync(request, cancellationToken);
    }

    internal Task<JToken> PrivateAsync(ExchangeCredentials credentials, string method, IEnumerable<KeyValuePair<string, string>> parameters,
        CancellationToken cancellationToken) =>
        PrivateAsync(credentials, method, () => parameters, cancellationToken);

    /// <summary>A private call whose parameters are made when it is sent, after waiting for the key and Kraken's call counter.</summary>
    internal async Task<JToken> PrivateAsync(ExchangeCredentials credentials, string method, Func<IEnumerable<KeyValuePair<string, string>>> parameters,
        CancellationToken cancellationToken)
    {
        var fingerprint = KeyFingerprint(credentials.ApiKey);
        var keyLock = KeyLocks.GetOrAdd(fingerprint, _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(cancellationToken);
        try
        {
            var counter = RateLimit is null ? null : _counters.GetOrAdd(fingerprint, _ => new CallCounter());
            if (counter is not null)
                await WaitForRoomAsync(counter, RateLimit!, CallCost(method), cancellationToken);
            try
            {
                return await PrivateLockedAsync(credentials, method, parameters(), cancellationToken);
            }
            catch (ExchangeException e) when (e.RateLimited && counter is not null)
            {
                // Something else is using the key too, or Kraken counts differently: taken as full, so the next call waits.
                counter.Value = RateLimit!.Maximum;
                counter.At = Clock.GetUtcNow();
                throw;
            }
        }
        finally
        {
            keyLock.Release();
        }
    }

    /// <summary>
    /// Kraken's REST call counter for a key (https://docs.kraken.com/api/docs/guides/spot-rest-ratelimits): each call adds to it,
    /// it goes down at a steady rate, and calls past its maximum are refused with "EAPI:Rate limit exceeded". Calls wait here
    /// while the counter is above <see cref="KrakenRateLimit.Ceiling"/> instead of being refused. Null sends calls without waiting.
    /// </summary>
    public KrakenRateLimit? RateLimit { get; init; } = KrakenRateLimit.Starter;

    sealed class CallCounter
    {
        public double Value;
        public DateTimeOffset At;
    }

    readonly ConcurrentDictionary<string, CallCounter> _counters = new();

    TimeProvider Clock => clock ?? TimeProvider.System;

    // Called under the key's lock, so one counter is never changed by two calls at once.
    async Task WaitForRoomAsync(CallCounter counter, KrakenRateLimit limit, double cost, CancellationToken cancellationToken)
    {
        double Current() => Math.Max(0, counter.Value - (Clock.GetUtcNow() - counter.At).TotalSeconds * limit.DecayPerSecond);
        var value = Current();
        if (value + cost > limit.Ceiling)
        {
            await Task.Delay(TimeSpan.FromSeconds((value + cost - limit.Ceiling) / limit.DecayPerSecond), Clock, cancellationToken);
            value = Current();
        }
        counter.Value = value + cost;
        counter.At = Clock.GetUtcNow();
    }

    // Placing and cancelling orders have their own limit; history and ledger queries cost two.
    static double CallCost(string method) => method switch
    {
        "AddOrder" or "AddOrderBatch" or "CancelOrder" or "EditOrder" => 0,
        "Ledgers" or "QueryLedgers" or "TradesHistory" or "QueryTrades" => 2,
        _ => 1
    };

    async Task<JToken> PrivateLockedAsync(ExchangeCredentials credentials, string method, IEnumerable<KeyValuePair<string, string>> parameters,
        CancellationToken cancellationToken)
    {
        var path = $"/0/private/{method}";
        var nonce = NextNonce().ToString(CultureInfo.InvariantCulture);
        var fields = new List<KeyValuePair<string, string>> { new("nonce", nonce) };
        fields.AddRange(parameters);
        using var content = new FormUrlEncodedContent(fields);
        var body = await content.ReadAsStringAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, path))
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded")
        };
        request.Headers.Add("API-Key", credentials.ApiKey);
        request.Headers.Add("API-Sign", KrakenSigner.Sign(credentials.ApiSecret, path, nonce, body));
        return await SendAsync(request, cancellationToken);
    }

    async Task<JToken> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await http.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        JObject json;
        try
        {
            // Amounts may come as JSON numbers; read them as decimals so they never pass through double.
            using var reader = new Newtonsoft.Json.JsonTextReader(new System.IO.StringReader(text))
            {
                FloatParseHandling = Newtonsoft.Json.FloatParseHandling.Decimal,
                DateParseHandling = Newtonsoft.Json.DateParseHandling.None
            };
            json = JObject.Load(reader);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            throw new ExchangeException($"Kraken answered HTTP {(int)response.StatusCode} without JSON.");
        }
        if (json["error"] is not JArray errors)
            throw new ExchangeException($"Kraken answered HTTP {(int)response.StatusCode} without an error list.");
        if (errors.Count > 0)
        {
            var texts = errors.Select(e => e.ToString()).ToList();
            // A rate-limit refusal was turned away before Kraken acted on the request, also when it comes with HTTP 429.
            var rateLimited = texts.Any(IsRateLimit) && (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.TooManyRequests) &&
                              texts.All(t => IsRateLimit(t) || IsRejection(t));
            throw new ExchangeException("Kraken: " + string.Join("; ", texts),
                rejected: rateLimited || (response.IsSuccessStatusCode && texts.All(IsRejection)), rateLimited: rateLimited);
        }
        return json["result"] ?? throw new ExchangeException($"Kraken answered HTTP {(int)response.StatusCode} without a result.");
    }

    // Errors Kraken returns when it refused a request without acting on it. EService errors and EGeneral:Internal error
    // can come after an order was accepted, and anything unlisted is unknown, so those never count as refusals.
    // EFunding errors refuse a withdrawal request (unknown destination, fee above max_fee, too little balance).
    static readonly string[] RejectionPrefixes = ["EOrder:", "EAPI:", "EQuery:", "EFunding:", "EGeneral:Invalid arguments", "EGeneral:Permission denied"];

    static bool IsRateLimit(string error) =>
        error.StartsWith("EAPI:Rate limit exceeded", StringComparison.Ordinal) ||
        error.StartsWith("EService:Throttled", StringComparison.Ordinal) ||
        error.StartsWith("EGeneral:Too many requests", StringComparison.Ordinal);

    static bool IsRejection(string error) =>
        RejectionPrefixes.Any(p => error.StartsWith(p, StringComparison.Ordinal)) &&
        // A duplicate means an order with that ID already exists.
        !error.Contains("duplicate", StringComparison.OrdinalIgnoreCase);

    /// <summary>Kraken wants every nonce of a key larger than the last; microseconds, never repeated in this process.</summary>
    static long NextNonce()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
        while (true)
        {
            var last = Interlocked.Read(ref _lastNonce);
            var next = Math.Max(now, last + 1);
            if (Interlocked.CompareExchange(ref _lastNonce, next, last) == last)
                return next;
        }
    }

    /// <summary>Identifies a key for locking without keeping the key itself in memory.</summary>
    static string KeyFingerprint(string apiKey) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(apiKey)));

    /// <summary>The result of a call in the shape the code expects; anything else fails as an exchange error, not a crash.</summary>
    internal static T Expect<T>(JToken result, string method) where T : JToken =>
        result as T ?? throw new ExchangeException($"Kraken sent an unexpected {method} response.");

    /// <summary>A text or number field as text; null when missing or of another shape.</summary>
    internal static string? Text(JToken? token) =>
        token is JValue { Type: JTokenType.String or JTokenType.Integer or JTokenType.Float } value
            ? Convert.ToString(value.Value, CultureInfo.InvariantCulture)
            : null;

    internal static bool IsTrue(JToken? token) => token is JValue { Type: JTokenType.Boolean, Value: true };

    /// <summary>A number Kraken must send; missing or malformed fails loudly instead of reading as zero.</summary>
    internal static decimal RequiredDecimal(JToken? token, string what)
    {
        if (token is null || token.Type == JTokenType.Null ||
            !decimal.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0)
            throw new ExchangeException($"Kraken sent no valid {what}.");
        return value;
    }

    /// <summary>A number Kraken may leave out when it is zero.</summary>
    internal static decimal OptionalDecimal(JToken? token) =>
        token is null || token.Type == JTokenType.Null ? 0 : RequiredDecimal(token, "amount");
}

/// <summary>
/// Kraken's REST call counter for one tier: its <see cref="Maximum"/>, how fast it goes down, and the <see cref="Ceiling"/>
/// Sweep &amp; Sell keeps it under, below the maximum so other software using the same key still has room.
/// </summary>
public sealed record KrakenRateLimit(double Maximum, double DecayPerSecond, double Ceiling)
{
    /// <summary>Kraken's lowest tier (a maximum of 15, down 0.33 a second): safe for every account.</summary>
    public static readonly KrakenRateLimit Starter = new(15, 0.33, 10);
}
