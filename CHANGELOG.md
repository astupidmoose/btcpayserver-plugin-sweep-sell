# Changelog

## 0.1.12 (beta)

Fixes from an independent code audit. Where funds go, how amounts are calculated and how sends are confirmed are unchanged; the first point changes what is remembered as sent.

- **A sweep, sale or hedge that couldn't be recorded is no longer kept as sent.** Before broadcasting a sweep or placing an order, the plugin saves it as pending, so a lost answer is found again. If that save failed (a database error), the run stopped without sending, but the save at the end of the run still kept the entry: the next run would broadcast that sweep after all, and a sale or hedge stopped selling for a few minutes while it looked for an order that was never placed. It is now dropped, as payout already did.
- **Run now and Bump fee finish even if the browser leaves.** Closing the tab, reloading, or a proxy timing out while a run was sending cancelled the exchange or node call midway. The answer (transaction ID, order or withdrawal reference) was lost and the entry left to be looked up later; after a fee bump, the new transaction wasn't recorded. These now run to the end like scheduled runs; only stopping the server cancels them.
- **Payout no longer stops on a withdrawal time with a fraction.** One withdrawal listed with a time such as `1700000000.5` made the whole history unreadable ("no valid time"), which stops every payout. The fraction is now dropped.
- **Locked (staked) balances are never taken for the asset itself** in Kraken's deposit and withdrawal history. An entry named e.g. `XBT.S` was counted as BTC.
- **Convert refuses Kraken's other names for a coin.** Balances are read under the plugin's names, so a coin entered as XBT or XDG was never found and never sold, and XBT slipped past the check that keeps BTC out of Convert while hedging. Save now asks for BTC or DOGE instead.
- Kraken calls give up after 45 seconds instead of 100, and its connections are renewed every few minutes, so a change of Kraken's server addresses is picked up without a restart.
- The Bump fee form is shown only to users who may spend from the store's wallet (others were already refused).

## 0.1.11 (beta)

- **Remove a sweep from "Waiting for the exchange" by hand.** A sweep that never reached the exchange (for example, its coins were spent by another transaction, which the plugin can take for a fee bump) stayed listed until its watch ran out and then stopped the coin. The wallet can't prove where a sweep's coins went, so only the owner can say it never arrived: each waiting sweep now has a Remove button. It is then no longer watched, which the activity log records; a stopped coin stays stopped until resumed, and today's cap isn't given back. Remove one only after checking on the exchange.

## 0.1.10 (beta)

- **Fix: deposit checks failed with "EGeneral:Invalid arguments:invalid cursor request".** Once 0.1.9 could read Kraken's first page of deposits, asking for the next page failed: Kraken refuses a page cursor sent together with the first page's filters (asset, method, start), as its newer Funding API documents. A later page now sends only its cursor; should Kraken refuse that instead, the page is asked once more with the filters. Withdrawal history for payout pages the same way, so payout doesn't fail like this once there is more than one page of withdrawals.
- A deposit Kraken lists under another asset or deposit method is never counted as a sweep's.

## 0.1.9 (beta)

- **Fix: sweeps stayed under "Waiting for the exchange" forever, and were never converted on credit.** Kraken's paged deposit list names its entries `deposits`, while its documentation (which the plugin followed) says `deposit`. Every deposit check failed with "Kraken sent an unexpected DepositStatus response", so no sweep was ever marked credited, and a failed check never gives a deposit up. The list is now read whatever Kraken names it, as withdrawals already were. On the first run after updating, every waiting sweep Kraken shows as credited leaves the list and the convert runs.
- A deposit Kraken credits through its own sweeping transaction is found by the sending transaction it lists (`originators`) as well as by its own transaction ID.

## 0.1.8 (beta)

- **Payout fix: withdrawals in progress no longer block payouts on Kraken.** Payout took every withdrawal Kraken still
  listed as in progress off the available balance, but Kraken takes a withdrawal off the balance as soon as it accepts it.
  Each bank wire was counted twice for as long as it stayed in progress (days), so payout waited although the money was
  there (e.g. "0 CAD can be withdrawn (2,000 available, 0 kept, 3,000 in withdrawals still in progress)"). On Kraken, listed
  withdrawals are no longer taken off again, in the plan, the check right before withdrawing, and the reserve check.
  A withdrawal sent but not listed yet still holds payout back, and other exchanges keep the old, cautious behaviour.

## 0.1.7 (beta)

- **Payout reserve:** payout can wait while the exchange holds less than a set amount of another asset, e.g. no
  USD paid out while the USDC balance is under 10,000. Set the asset and the amount on the payout page (empty for no
  check). The reserve's spendable balance is read with the payout key every run and again right before a withdrawal;
  if it can't be read, nothing is withdrawn. This store's own withdrawals of the reserve asset still in progress are
  left out of it, no store's sale of the reserve asset can land between the last reserve read and the withdrawal, and a
  store won't pay out an asset another store on the same exchange account keeps as its reserve.
- **Payout:** two names for one asset on an exchange (BTC and XBT, USD and ZUSD on Kraken) now share one daily cap
  and one list of withdrawals in progress.

## 0.1.6 (beta)

- **Lowest fee rate per coin:** a sweep never pays less than the rate you set, even when the estimate is lower. BTCPay's
  estimate falls back to the node's own when it can't reach its fee source, and that can be far below the going rate
  now that nodes relay down to 0.1 sat/vB. The activity says when the lowest rate was used and what the estimate was.
- **Never below 1 sat/vB:** whatever the estimate and the setting, a sweep pays at least 1 per vB, the lowest rate every
  node relays. Cheaper sweeps were dropped by many nodes and wallets, so they could sit unconfirmed and unseen.
- **Bump fee:** a sent sweep stuck unconfirmed can have its fee raised from the settings page, under Waiting for the
  exchange. It is replaced (RBF) by the same transaction at the rate you enter, the extra fee coming out of what the
  exchange gets; the cold wallet's share is unchanged, and the deposit is followed to the new transaction. BTCPay's own
  wallet can't bump a sweep split between the exchange and a cold wallet, since neither output is the hot wallet's.
  Refused while the store is paused or sweeping is off or in dry run, and when the exchange's share would fall below its
  minimum deposit.
- **Unconfirmed sweeps aren't given up on:** a sweep still unconfirmed after 24 hours hasn't reached the exchange yet, so
  it stays watched (and can be bumped) instead of the coin being stopped. The activity says so once. A confirmed sweep
  not credited within 24 hours gets another 24 hours from when it is first seen confirmed, since it may have only just
  reached the exchange.

## 0.1.5 (beta)

- **Sweeps signal replace-by-fee** (BIP 125), so a sweep stuck below the going fee can be bumped from the wallet.
- **Bumped sweeps are followed:** when a sent sweep the exchange hasn't credited (pending, failed or not seen) was replaced (e.g. by a fee bump), its
  deposit is looked for by the new transaction instead, with a fresh 24-hour watch; a credit for any transaction it
  replaced still counts, in case a miner confirms one anyway, and one the exchange reports failed stops sweeping the coin. The wallet is asked about replacements every 10 minutes per deposit, and
  straight away when the exchange reports a deposit failed or its watch is ending. If the wallet can't say whether a
  sweep was replaced, the activity shows it once and the deposit is never given up on while that check fails.

## 0.1.4 (beta)

- **Kraken rate limits:** waiting sweep deposits are looked up together, one request per coin each minute instead
  of one or more per deposit, and each coin's deposit method is reused for 30 minutes (the minimum deposit is still
  read fresh before each sweep). Calls with the same Kraken key
  now wait their turn under Kraken's lowest rate limit instead of being refused with "EAPI:Rate limit exceeded", which
  also left convert and hedge unable to read balances.
- **Sweep activity:** a deposit check refused for too many requests is one entry instead of one per deposit, and
  stops that minute's checks; a failed check of several deposits of a coin is one entry for the coin.

## 0.1.3 (beta)

- **Sweep fees:** a new store's sweeps aim for confirmation within 3 blocks (about half an hour for Bitcoin, a
  medium priority fee) instead of 6. Stores already set up keep their setting; change "Network fee: confirm within (blocks)" on the
  settings page to use the new target.
- **Sweep activity:** each sweep now shows the fee rate it pays (sat/vB for Bitcoin) and the confirmation target it aimed for,
  so it can be compared with the network's fee estimates.

## 0.1.2 (beta)

- **Payout:** stores can now pay out different assets of the same exchange account, for example USD from one
  store and CAD from another, each to its own saved destination. Before, a payout from one store blocked every
  other store's payout from that account. Two stores still can't pay out the same asset of one account.

## 0.1.1 (beta)

Fixes from testing the first beta. Install it over 0.1.0; settings and activity are kept.

- **Sweep:** a sweep at a fee below 1 sat/vB, which the node accepts, no longer fails with "Fee too low". The
  plugin now uses the node's own minimum relay fee, and never pays less than it.
- **Copy to other stores:** a new section on the settings page copies the sweep, hedge and convert settings
  (and, if you tick it, the exchange key) to other stores you manage. Every copied feature lands in dry run,
  each store keeps its own pause switch and payout settings, and sweep rules are copied only for coins that
  store has a wallet for.
- **Convert:** a run with nothing to sell now says so in the activity log, instead of leaving it empty.
- **Settings page:** says above each feature's activity when it doesn't run because it is off or the store
  is paused, and notes under each dry run switch that dry runs only happen while the feature is on.

## 0.1.0 (beta)

First release, for testing. Every feature starts in dry run and stays there until you turn it off, so
install it, set it up and watch the activity log before letting it move money.

- **Settings:** a Sweep & Sell page for each store, with the exchange key stored encrypted on the server,
  a key test that checks each permission without trading, a pause switch for the store and an activity
  log for each feature.
- **Kraken:** the first exchange. The trading key must not be able to withdraw or change withdrawal
  addresses.
- **Sweep to the exchange:** sends a hot wallet's balance to the exchange's deposit address as soon as it
  passes the minimum you set, with an optional share to a cold wallet (fixed address or extended public
  key), an optional daily cap and the exchange's minimum deposit respected. New transactions and blocks
  trigger a check straight away, and a regular check catches anything missed.
- **Convert at the exchange:** sells chosen coins into a target asset once the balance clears the
  market's minimum order, as immediate-or-cancel orders at a price floor below the 24-hour average.
  Runs on a schedule and as soon as a swept deposit is credited.
- **Hedge on payment:** sells the BTC each paid or settled invoice brought in, once per invoice, from
  BTC already on the exchange, with the same price floor and an optional daily cap.
- **Payout:** withdraws one asset to a destination already saved and verified in your exchange account,
  with its own withdraw-only key, a required daily cap, a minimum, an amount to keep and a highest fee.
  It can't add or change withdrawal destinations, and a withdrawal whose response was lost is looked up
  in the exchange's history rather than sent again.

Needs BTCPay Server 2.4.5 or later. Known limits are listed in `docs/threat-model.md` in the repository.
