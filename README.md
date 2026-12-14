<p align="center">
  <img src="docs/images/exchangepay-logo.svg" alt="ExchangePay logo" width="96">
</p>

# ExchangePay

ExchangePay is a plugin for BTCPay Server. A store that uses it takes crypto payments straight into
the merchant's own accounts at centralized exchanges.

The merchant connects an exchange account with an API key. The plugin uses the key to read the
account, its deposit addresses and its deposits, and for nothing else. At the checkout the payer
picks an asset (for example USDT) and a network, and pays to a deposit address of one of the
connected accounts. The plugin finds the payment among the deposits of that account and records it
on the invoice. For these assets the server needs no wallet and no node.

The plugin only reads. It never trades, transfers or withdraws. It does not convert what was
received, it does not move funds from one account to another, and it does not pay refunds or
payouts through an exchange. The funds stay in the exchange account they arrived in.

**The plugin is experimental.** Nothing in it has been run against a real exchange account yet.
Read [Status and limits](#status-and-limits) before you use it, and test with small amounts.

Contents: [Supported exchanges](#supported-exchanges) ·
[Requirements](#requirements) ·
[Installing](#installing) ·
[Setting up a store](#setting-up-a-store) ·
[The two modes](#the-two-modes) ·
[How a payment is found](#how-a-payment-is-found) ·
[Rates](#rates) ·
[Security](#security) ·
[Status and limits](#status-and-limits) ·
[Checking a download](#checking-a-download) ·
[Development](#development) ·
[Licence](#licence)

## Supported exchanges

Binance, OKX, Bybit, Gate, KuCoin, Kraken, Coinbase, Crypto.com Exchange, WhiteBIT, Bitstamp
(experimental) and Bitget.

Some exchanges run separate sites for some countries, and a key only works on the site it was made
on. The account form has a field "Region" for these: OKX (OKX.com, OKX Europe, OKX US and
Australia, OKX TR), Bybit (Bybit.com with its two hosts, EU, Turkey, Kazakhstan, Georgia, UAE,
Indonesia, Japan, Hong Kong), Gate (Gate.com, Gate TR, Gate EU), KuCoin (KuCoin.com, KuCoin
Australia, KuCoin TR) and WhiteBIT (WhiteBIT.com, EU, TR, Georgia).

## Requirements

- BTCPay Server 2.5.0 or later. This is the condition the plugin declares. It is built and tested
  against version 2.5.0.
- PostgreSQL as the server's database. The plugin keeps its accounts, its reservations and the
  deposits it read in tables of its own, in the schema `BTCPayServer.Plugins.ExchangePay`, and
  these tables use features of PostgreSQL.
- An account at one of the exchanges above, and an API key of that account.

## Installing

ExchangePay is installed like every BTCPay Server plugin, on the server's plugin page ("Manage
Plugins"). Once the plugin is listed in BTCPay Server's plugin directory, it can be chosen from the
list there. A package file `BTCPayServer.Plugins.ExchangePay.btcpay` can be uploaded on the same
page ("Upload Plugin"); [docs/releasing.md](docs/releasing.md) has the commands that build one.
The server has to be restarted after either way.

## Setting up a store

After the installation the navigation of a store has an entry "ExchangePay", for the people who may
change the store's settings. It leads to five pages: Overview, Accounts, Assets, Deposits and
Settings. The Overview says what still keeps the store from being paid and links to the page that
mends it.

### 1. Connect an exchange account

Open Accounts, press "Add account" and choose the exchange. The form asks for:

- **Label**: your own name for the account. Payers do not see it.
- **Region**, where the exchange has more than one site.
- **API key** and **API secret**, and the **Passphrase** of the key at OKX, KuCoin and Bitget.
- **Enabled**: a disabled account gets no new invoices. Payments for invoices it already has are
  still found.

"Test key" asks the exchange what the key may do and saves nothing. It answers four questions with
yes, no or "the exchange does not say": whether the key can read the account and its deposits,
trade, withdraw, and whether it is only usable from fixed IP addresses. Saving a new account makes
the same test, and an account whose key failed it is not saved. After saving, the server reads
which assets and networks the account offers. It reads them again by itself about every half
hour, and "Refresh" does it at once.

A store can have up to 50 accounts, also several at one exchange. Their order on the Accounts page
matters: by default an invoice is given the first free account from the top. Change the order by
dragging a row or with the arrows.

#### What the key needs

Give the key what the table names and nothing else. Leave trading and withdrawal switched off. The
key test refuses a key that can withdraw and is not restricted to an IP address, and it warns about
a key that can trade or withdraw. It can only do that where the exchange reports what a key may
do, and not every exchange does. Restrict the key to your server's IP address wherever the
exchange lets you.

| Exchange | What the key needs for receiving payments | Push |
| --- | --- | --- |
| Binance | A system generated (HMAC) key with "Enable Reading". Keep the deposit wallet on Spot, which is the default. | yes |
| OKX | A key made on the OKX site the account is on, with its passphrase and the "Read" permission. The API cannot create deposit addresses, so open each deposit address once on OKX's deposit page. | yes, not on OKX TR |
| Bybit | A system-generated (HMAC) key that is read-only, made on the account itself and not on a sub-account. Bind it to your server's IP address: Bybit disables a key without one after 90 days. Keep the deposit wallet on Funding, which is the default. Bybit EU gives API access only through applications of its API brokers, so an account there may not be able to make a key of its own. | no |
| Gate | An API v4 key with read-only "Wallet". It has no passphrase. Add read-only "Spot" for the push connection. Bind the key to your server's IP address: Gate lets a key without an IP whitelist expire after 90 days. | yes, not on Gate TR |
| KuCoin | A key for "API-based trading" with a passphrase and the "General" permission. Use the account itself: KuCoin sub-accounts cannot receive deposits. | yes |
| Kraken | A Spot API key that only this plugin uses, because the requests of one key must arrive in order. It needs "Query Funds" and "Deposit Funds". Add "Access WebSocket API" for the push connection. Do not let the key add withdrawal addresses, and set no two-factor method on the key. | yes |
| Coinbase | A secret API key from the Coinbase Developer Platform with the ECDSA (ES256) signature. Ed25519 keys do not work. The API key is the key name `organizations/.../apiKeys/...`, the API secret is the whole private key. It needs "View" and "Receive" and has to be made for the default portfolio. Leave "Trade" and "Transfer" switched off. | no |
| Crypto.com Exchange | A key made on the Exchange, not in the Crypto.com App, and on the master account: sub-accounts cannot receive deposits. "Can Read" finds payments. Crypto.com shows deposit addresses only to a key with "Enable Withdrawal", and allows that only on a key restricted to your server's IP address. The API cannot create deposit addresses, so open the asset and network once on the Exchange's wallet page. | yes |
| WhiteBIT | A key made on the WhiteBIT site the account is on, with two endpoints enabled: `/api/v4/main-account/history` and `/api/v4/main-account/address`. Restrict it to your server's IP address. WhiteBIT switches off a key that made no request for 14 days. | webhook |
| Bitstamp | "View your transactions" and the permission that covers deposit addresses. Limit the key with its IP address filter. Bitstamp holds a crypto deposit until it knows the sender (travel rule); such a payment waits until you give the details in your Bitstamp account. | no |
| Bitget | A system-generated (HMAC) key with its passphrase and read-only permission. Keep the deposit account on Spot, which is the default. Only classic accounts work: an account upgraded to the unified trading account uses another API. | yes |

The account form shows these hints for the exchange you chose. They were written from the
exchanges' documentation, and an exchange may have changed a name since.

Crypto.com is the one exchange where, by these hints, receiving needs a key that can withdraw. The
plugin does not withdraw, but such a key could. Decide for yourself whether you accept that.

### 2. Accept assets and networks

The Assets page lists the assets that your accounts reported. Tick "Accept" for the assets payers
may use and press "Save". Each accepted asset is a payment method of BTCPay Server with the id
`<ASSET>-EXCHANGEPAY`, for example `USDT-EXCHANGEPAY`, and new invoices offer it.

An asset is offered on every network your accounts take it on. To limit that, open the asset and
choose "Only the networks ticked below". The asset's page also shows, per network, which accounts
take it, the smallest deposit the exchange credits, and whether payers have to add a memo or tag.

Unticking an asset stops offering it on new invoices; an invoice that already offers it can still
be paid with it. "Remove" deletes the asset's settings from the store.

Kraken has to be asked about each asset on its own. Its list therefore holds its most used assets
and the ones the store has settings for. "An asset that is not on the list" asks Kraken about one
more asset and accepts it when the account takes it.

The plugin knows a fixed list of assets (`src/ExchangePay.Core/Catalog/AssetCatalog.cs`). More can
be added when the server starts, with the setting `exchangepay-assets` (environment variable
`BTCPAY_EXCHANGEPAY_ASSETS`). Its value is a list such as `ARKM,PENDLE:8:2,MYCOIN:6:1:My Coin`:
the code, then optionally the decimals, the decimals of an exact amount, and a name.

### 3. Settings

The Settings page ("ExchangePay settings") decides how the store's invoices share its accounts.

| Setting | What it does | Default |
| --- | --- | --- |
| Telling payments apart | The mode. See [The two modes](#the-two-modes). | One invoice per account |
| What one invoice holds | "The asset on every network" works with every exchange. "The asset on one network" lets two invoices wait on one account for the same asset on different networks. That is only done at exchanges that say on which network every deposit arrived, which today is Binance alone. | The asset on every network |
| Which account a new invoice gets | "The first free account in my order" or "The account that was unused the longest". | The first free account in my order |
| Keep the account after an invoice expired | Minutes, 0 to 1440. See below. | 10 |
| Keep the account after an invoice was paid | Minutes, 0 to 1440. See below. | 2 |
| Accounts one invoice may hold | 1 to 20. A payer who picks another asset after an address was shown gets a new address, and the one shown before stays held as well. | 3 |
| Invoices per account and asset, when payments are told apart by the amount | 1 to 1000. Only used in the second mode. | 50 |
| Time between two reads of an account while an invoice waits | Seconds, 5 to 600. | 15 |

A change applies to addresses that are handed out after you save. Invoices that hold an account at
that moment keep the address and the amount they were given.

## The two modes

An exchange gives an account one deposit address per asset and network. So the address alone does
not say which invoice a deposit was meant for. The setting "Telling payments apart" chooses how
the server knows.

**One invoice per account (recommended).** This is the default. An invoice holds an account for
the asset its payer chose. Whatever arrives there for that asset in that time is counted for the
invoice, so partial payments and overpayments work, and BTCPay Server's own rules decide when the
invoice is paid. The store can take as many invoices at the same time as it has accounts that
offer the asset.

**Many invoices per account, told apart by the amount.** Invoices that wait on the same account
at the same time are each asked for a slightly different amount. The first payer is asked for the
plain amount, the next for one step more, and so on up to the limit in the settings. A step is the
smallest unit the amount is shown in, which is 0.01 for USDT. A deposit belongs to the invoice
whose amount it carries. The payer has to send exactly the amount shown, and the checkout says so.
A deposit with another amount is credited to no invoice by itself and waits on the Deposits page.
A deposit that is short by no more than the store's payment tolerance still counts. An invoice
without a fixed amount cannot be paid in this mode.

**When every account is held.** In the first mode this happens when all accounts that offer the
asset are held by other invoices, in the second mode when the steps are used up. The payer then
gets no address. Where the asset is offered on several networks, the payer picks one and reads:
"All accounts are busy for USDT right now. Please try again in a moment or pick another asset."
Where it is offered on one network only, the checkout shows no address for the asset and says
nothing more; the reason is in the invoice's log. The Overview page shows how many accounts are in
use and which of the two a payer meets.

**How long an account is held.** An account is not free the moment its invoice ends, because a
payment may still be on its way.

- "Keep the account after an invoice expired": the account stays held this long after the invoice
  expired or was marked invalid, and what arrives in that time is counted for the invoice.
- "Keep the account after an invoice was paid": for this long after an invoice was paid in full,
  what arrives on the account is still counted for that invoice and not for the next one.

A longer time means the account is free for the next invoice later. A payment can also arrive
after the account was given back, while BTCPay Server still watches the invoice. If no other
invoice holds the account then, it goes to the invoice that held the account last and is marked
"Arrived late".

## How a payment is found

1. The payer picks the asset in the checkout and is asked "Which network will you send USDT on?".
   After the pick the checkout shows the address, the amount and, where the network needs one, the
   memo or tag. The payer can change the network until a payment was received.
2. While an invoice waits on an account, the server reads the account's deposit history with the
   account's key. It does so every 15 seconds unless the setting says otherwise, and never more
   often than the plugin allows for that exchange.
3. Where the table above says "yes" under Push, the server also keeps a push connection to the
   exchange open while an invoice waits on the account. A push message credits nothing. It only
   makes the server read the deposit history at once. With a working connection the timed read
   runs once a minute as a check. Bybit, Coinbase and Bitstamp have no push, so a payment there is
   found at the next timed read.
4. Only a deposit that the exchange's deposit history returns is credited, and only one the server
   first saw after the address was given to the invoice.

**WhiteBIT's webhook.** WhiteBIT can call the server about a deposit. The account's page has the
section "Messages from the exchange" with the steps and the field "Webhook secret", and it makes
the webhook address. The complete address is shown once. "Make a new address" replaces it, and the
old one stops working at once. A call has to carry a valid signature, and like a push message it
only makes the server read the account sooner. WhiteBIT calls HTTPS addresses on port 443 only.

**What the invoice shows.** The payment is recorded on the invoice as soon as the exchange reports
the deposit. It counts as settled only when the exchange calls the deposit final.

| The exchange says | The payment on the invoice |
| --- | --- |
| Not credited by the exchange yet | Recorded, not settled |
| Credited, not final yet | Recorded, not settled |
| Held by the exchange | Recorded, not settled. The invoice's log gets a note that the exchange holds the deposit until the account's owner acts, for example with a travel-rule form. Sign in at the exchange and do what it asks. |
| Final | Settled |
| Rejected or returned | Does not count |

The server keeps asking about a deposit of an invoice that the exchange has not finished: with
every read for an invoice on that account, and afterwards about every 10 minutes during the 14
days after it first read the deposit. After that, "Ask the exchange again" on the deposit's page
does it on request.

### The Deposits page

A deposit that the rules could not match to one invoice waits on the Deposits page under "To
decide". Open it and choose:

- **Credit it to an invoice.** This works only for a deposit the exchange counts as final. The
  page offers the store's invoices that asked for the asset in the seven days before the deposit,
  and any other invoice by its id. The whole deposit goes to that one invoice at the invoice's own
  rate. It cannot be taken back.
- **Not a payment.** This sets the deposit aside, for money you moved into the account yourself,
  for instance. It can be put back.

The server reads an account only while an invoice waits there, for as long as BTCPay Server keeps
watching that invoice afterwards, and while it follows an unfinished deposit. A payment that
arrived at another time is not known until the account is read for that time. "Read the account"
on the Deposits page does that for one account, one asset and the last 24 hours, 3, 7 or 30 days.

The page has four more lists: "Set aside", "With an invoice", "Waiting for their payment" and
"Waiting for the exchange".

## Rates

BTCPay Server prices an invoice with the store's rate rules, and it fixes the rate of each asset
when the invoice is created. The plugin does not change that rate later.

The plugin adds rate sources that read the exchanges' public price lists. No API key is used for
that.

- One source per exchange: `cexbinance`, `cexokx`, `cexbybit`, `cexgate`, `cexkucoin`,
  `cexkraken`, `cexcoinbase`, `cexcryptocom`, `cexwhitebit`, `cexbitstamp` and `cexbitget`.
- The source `cex`: the median bid and the median ask of the exchanges that list a market. An
  exchange that does not answer is left out.

The plugin registers default rate rules only for assets that had no default rule before. Such an
asset is priced through its USDT market, `A_X = A_USDT * USDT_X` with `A_USDT = cex(A_USDT)`.
Where USDT itself had no rule, one USDT counts as one US dollar. An asset that BTCPay Server or
another plugin already prices keeps that rule.

**Pinning a rate to one exchange.** A store can name one of the sources in its own rate rules
("Advanced rate rule scripting" in the store's rate settings), for example
`ETH_USDT = cexkraken(ETH_USDT);`. BTCPay Server then uses the store's script alone, and the
default rules above are not used. The script therefore needs a rule for every asset the store
accepts that leads to the currency of its invoices.

An invoice cannot be paid with an asset that has no rate. The Overview page shows the rules that
were registered for the accepted assets, and "Check the rates now" asks for the rate of each one
the way a new invoice does.

## Security

- API key, secret and passphrase are stored encrypted with the server's data protection keys. A
  saved key is never shown again. To replace it, type the new key completely.
- Give a key read permissions only, as the table above says. A key that can only read cannot move
  your money if it leaks.
- Limit the key to your server's IP address where the exchange can do that.
- **The webhook address is a secret.** Its last part is a random token. The plugin writes the
  address into no log. But a reverse proxy in front of the server usually writes every address
  that is called into its access log, and so do the web framework's log lines at the Information
  level.
  Treat these logs as secret, or keep the webhook's calls out of them. If the address may be
  known to somebody else, make a new one on the account's page.
- Never put a key, a secret or a webhook address into an issue or a report.

To report a security problem, see [SECURITY.md](SECURITY.md).

## Status and limits

- **Not tested against a real exchange.** The exchange adapters were written from the exchanges'
  public API documentation. They are tested with faked responses only. The authors have not run
  anything against a real exchange account yet. Make one small test payment at each exchange you
  connect before you rely on it, and expect that an adapter can be wrong.
- **Bitstamp is experimental in a further sense.** Bitstamp's own API reference could not be read
  when its adapter was written, so the adapter rests on other descriptions of that API.
- **The plugin receives and nothing else.** There is no conversion, no transfer between accounts,
  no withdrawal, and no refund or payout through an exchange.
- **One invoice per account and asset** in the default mode. The number of invoices that can wait
  for an asset at the same time is the number of accounts that offer it. A payer who comes while
  all are held gets no address (see [The two modes](#the-two-modes)).
- **The amount mode needs exact amounts.** The payer has to send the amount shown, to the last
  digit. If the sending service takes its fee out of the amount, the deposit matches no invoice
  and waits on the Deposits page. Invoices without a fixed amount cannot be paid in this mode.
- **No push at Bybit, Coinbase and Bitstamp**, on OKX TR and on Gate TR. Payments there are found
  by the timed read. WhiteBIT has a webhook that has to be set up at WhiteBIT.
- **Memo or tag.** Networks that need a memo or tag are offered, and the checkout warns that a
  transfer without it is not credited and can be lost. The QR code holds the address only.
- **Smallest deposit.** An exchange does not credit a deposit below its smallest deposit. The
  checkout names that amount where the exchange reports one.
- **Deposit addresses at OKX and Crypto.com** cannot be created through the API. Open them once on
  the exchange's site.
- **A rate is needed.** An asset without a rate rule cannot be used to pay.
- **An account is read only while something waits on it.** Deposits at other times are found with
  "Read the account" on the Deposits page.
- **The list of assets and networks can be up to about half an hour old.** A network that the
  exchange switched off can still be offered until the next read.
- **An account that an invoice holds cannot be deleted.** Disable it, and delete it once no
  invoice holds it.

## Checking a download

The release workflow signs the files of a download with a key that is used for nothing else. Its
fingerprint is:

```
77A1952CFD8664DDE39F51940634BB28E3E87129
```

A download holds five files: `BTCPayServer.Plugins.ExchangePay.btcpay`,
`BTCPayServer.Plugins.ExchangePay.btcpay.json`, `SHA256SUMS`, `SHA256SUMS.asc` and
`exchangepay-release-key.asc`. Put them into one folder and run there:

```
gpg --import exchangepay-release-key.asc
gpg --verify SHA256SUMS.asc SHA256SUMS
sha256sum --check SHA256SUMS
```

`gpg --verify` has to report a good signature, and the fingerprint it prints has to be the one
above. Compare it with this page, because the key file comes from the same download. `sha256sum`
has to answer OK for each file.

## Development

The repository holds the exchange library (`src/ExchangePay.Core`, without any dependency on
BTCPay Server and compiled into the plugin), the plugin (`src/BTCPayServer.Plugins.ExchangePay`),
one test project for each under `tests/`, and BTCPay Server 2.5.0 as a submodule. The .NET SDK 10
is needed (`global.json`).

```
git submodule update --init --recursive
dotnet build submodules/btcpayserver/BTCPayServer/BTCPayServer.csproj -c Debug
dotnet build ExchangePay.slnx
(cd tests/ExchangePay.Core.Tests && dotnet test --no-build)
(cd tests/BTCPayServer.Plugins.ExchangePay.Tests && dotnet test --no-build)
```

The plugin's tests need a PostgreSQL 16 server. They take its connection string from the
environment variable `EXCHANGEPAY_TEST_POSTGRES`; without it they use
`Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres`. They create and drop their own
databases. No test contacts an exchange.

**Running the plugin inside BTCPay Server.** A Debug build of BTCPay Server loads a plugin
straight from its build output. Set `BTCPAY_DEBUG_PLUGINS` to the full path of
`src/BTCPayServer.Plugins.ExchangePay/bin/Debug/net10.0/BTCPayServer.Plugins.ExchangePay.dll`, add
BTCPay Server's own settings (for example `BTCPAY_NETWORK=regtest`, `BTCPAY_BIND`,
`BTCPAY_CHAINS=btc`, `BTCPAY_POSTGRES` and `BTCPAY_EXPLORERPOSTGRES` with two empty databases,
`BTCPAY_DATADIR`), and start `dotnet bin/Debug/net10.0/BTCPayServer.dll` in
`submodules/btcpayserver/BTCPayServer`.

**A stand-in exchange.** `tools/ExchangePay.StandIn` is a small server that stands in for an
exchange, so that a whole payment can be run without any exchange account. It answers the calls
the plugin's Bitstamp client makes, holds made-up accounts and deposits in memory, listens on
`https://127.0.0.1` only, and is told through control calls that a deposit arrives or changes. The
top of its `Program.cs` has the details. It is not Bitstamp and proves nothing about Bitstamp.
Only a Debug build of the plugin can be pointed at it, with the setting `exchangepay-standin`
(environment variable `BTCPAY_EXCHANGEPAY_STANDIN`, as in
`bitstamp=https://127.0.0.1:23443/api/v2/`). The address has to be https and on the machine
itself. Every account of that exchange then talks to the stand-in and has no push connection;
accounts of other exchanges and the price sources still talk to the real exchanges. A value that
cannot be used keeps every account from being used in that run. A Release build has none of this.

[docs/releasing.md](docs/releasing.md) and [docs/plugin-directory.md](docs/plugin-directory.md)
are for the maintainer.

## Licence

MIT. See [LICENSE](LICENSE).
