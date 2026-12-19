<p align="center">
  <img src="docs/images/exchangepay-logo.svg" alt="ExchangePay logo" width="96">
</p>

# ExchangePay

ExchangePay is a plugin for BTCPay Server. A store that uses it takes crypto payments straight into
the merchant's own accounts at centralized exchanges.

The merchant connects an exchange account with an API key. At the checkout the payer picks an asset
(for example USDT) and a network, and pays to a deposit address of one of the connected accounts.
The plugin finds the payment among the deposits of that account and records it on the invoice. For
these assets the server needs no wallet and no node.

Receiving is all the plugin does until a store switches more on. For receiving, the plugin uses
the key to read the account, its deposit addresses and its deposits, and the funds stay in the
exchange account they arrived in. Three more things are there for a store that wants them. Each is
off by default, and each only works from the accounts the merchant allowed it for:

- **Selling.** What the payments brought is sold for one asset, for example USDT, with a market
  order on the exchange that received them.
- **Sending to a main account.** What was received or sold leaves each account by withdrawal to
  one exchange account the merchant chose, and only to an address the plugin read from that
  account with its own key.
- **Payouts.** A payout or a refund of BTCPay Server in one of these assets is paid by a
  withdrawal from an exchange account, when a person presses "Send" for it.

[Settlement](#settlement) describes the first two, [Payouts](#payouts) the third.

**The user guide** explains every page, every setting and every exchange with pictures:
<https://riovent.github.io/btcpayserver-exchangepay-plugin/>. This file is the short version.

**The plugin is experimental.** Nothing in it has been run against a real exchange account yet.
Selling, sending and payouts move money, and they are newer than the rest. Read
[Status and limits](#status-and-limits) before you use it, and test with small amounts.

Contents: [Supported exchanges](#supported-exchanges) ·
[Requirements](#requirements) ·
[Installing](#installing) ·
[Removing](#removing) ·
[Setting up a store](#setting-up-a-store) ·
[The two modes](#the-two-modes) ·
[How a payment is found](#how-a-payment-is-found) ·
[Settlement](#settlement) ·
[Payouts](#payouts) ·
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

## Removing

BTCPay Server's "Uninstall" takes the plugin's files away and leaves its data in the database: its
own tables with the API keys of the exchange accounts, and its names in the stores, the invoices
and the payouts. To remove the data too, use the plugin's page "Remove ExchangePay from this
server" before you uninstall. Who may change the server's settings finds it at the bottom of the
plugin's Settings page. It lists what it will remove and what stays, takes the data away for every
store and then tells BTCPay Server to uninstall the plugin at its next start.

[docs/removing.md](docs/removing.md) has the steps, what stays and why, and a script for a server
from which the plugin is already uninstalled.

## Setting up a store

After the installation the navigation of a store has an entry "ExchangePay", for the people who may
change the store's settings. It leads to eight pages: Overview, Accounts, Assets, Names, Deposits,
Gift cards, Settlement and Settings. The Overview says what still keeps the store from being paid
and links to the page that mends it. The three steps below are all a store needs to be paid; the
Settlement page stays empty until [settlement](#settlement) is switched on. The same people see the
store's exchange accounts in the "Wallets" part of the menu, each with a light that says how it
stands ([The accounts in the menu](#the-accounts-in-the-menu)).

### 1. Connect an exchange account

Open Accounts, press "Add account" and choose the exchange. The form asks for:

- **Label**: your own name for the account. Payers do not see it.
- **Region**, where the exchange has more than one site.
- **API key** and **API secret**, and the **Passphrase** of the key at OKX, KuCoin and Bitget.
- **Enabled**: a disabled account gets no new invoices. Payments for invoices it already has are
  still found.

The form of a saved account has more: the account's role and what the account may do with what it
received. [Settlement](#settlement) and [Payouts](#payouts) describe them. All of it is off for a
new account.

"Test key" asks the exchange what the key may do and saves nothing. It answers four questions with
yes, no or "the exchange does not say": whether the key can read the account and its deposits,
trade, withdraw, and whether it is only usable from fixed IP addresses. Saving a new account makes
the same test, and an account whose key failed it is not saved. After saving, the server reads
which assets and networks the account offers. It reads them again by itself about every half
hour, and "Refresh" does it at once.

"See its assets and networks" on the account's page, and "Assets" in the list of accounts, open
the list of everything the account lists at the exchange: each asset on each network, as it was
last read. A line shows the exchange's own figures where the exchange reports them: whether
deposits and withdrawals are open, the smallest deposit, the confirmations before a deposit is
credited, the withdrawal fee, the smallest withdrawal and its decimals, the contract address, and
whether a memo or tag is needed. For an account payers are sent to, each line also says what the
store does with it: payers can pay on it, or it is not offered and why (the exchange takes no
deposits on it, the store does not accept the asset or accepts it on other networks only, the
account lists the network under a second code). The list can be searched, narrowed to an asset, a
network or a state, ordered by asset or by network, and is shown a page at a time. Opening it asks
the exchange nothing; "Refresh" there reads the account again and comes back to the same list.

A store can have up to 50 accounts, also several at one exchange. Their order on the Accounts page
matters: by default an invoice is given the first free account from the top. Change the order by
dragging a row or with the arrows.

The list can be searched by label or exchange name and narrowed to the main account or the accounts
that receive payments, and to the accounts that are enabled, disabled or whose key the exchange
refused. The number in front of an account is its place among all of them. In a narrowed list an
account changes places with the accounts shown only; the others keep their places.

When an exchange does not carry out a request, the plugin shows what the exchange answered and
puts no words of its own in their place: the exchange's name, its own message, its error code and,
where the answer came with an error status, that status, as in
`OKX: Invalid OK-ACCESS-KEY (code 50111) [HTTP 401]`. Where an exchange spreads its reason over
several fields or lists several errors, all of them are shown. Where it sends a code without a
message, the text says so, and where it answers with a web page instead of data, the words of that
page are shown. The exchange's API documentation explains its codes. No part of an account's key
appears in such a text. The plugin speaks in its own words only where no exchange answered: the
exchange could not be reached or did not answer in time. A payer never sees an exchange's error;
the checkout only says that the network or asset cannot be used right now.

#### The accounts in the menu

BTCPay Server's menu has a part "Wallets", where the store's Bitcoin and Lightning wallets stand
with a small light. The store's exchange accounts stand there too, one line for each account, in
the order of the Accounts page. The line carries the account's label and leads to the account's
page. Its light says how the account stands:

- **Green**: no trouble.
- **Red**: somebody has to look at the account. The exchange refused its key, the last call to the
  exchange failed and none has worked since, the server could not read the account's assets and
  networks the last two times or more, or the exchange takes no deposits now on any network the
  store uses at this account.
- **Grey**: nothing is wrong and nothing is paid there. The account is switched off, its assets
  and networks have not been read yet, or the store accepts nothing the account takes.

Resting the pointer on a line shows the reason in a sentence, and the account's page has the same
light and the same sentence at its top.

A green light does not say that every network is open. So under a green account stand the
networks the store uses there on which the exchange takes no deposits now, as red lines: up to
three, and a line such as "2 more closed" for the rest. While one of the account's pages is open,
all its networks stand under it instead, as lines such as "USDT · Tron (TRC20)": green where
payers can pay, red where the exchange takes no deposits now, grey where the store does not accept
the asset on that network. Up to eight are shown, the ones to look at first, and "Assets and
networks" under them leads to the whole list. A network's line opens that list narrowed to the
asset and the network. A main account only receives transfers, so it has no such lines.

A store with more than eight accounts has eight lines, the open account and the ones in trouble
first, and a line "All exchange accounts" with their number, whose light tells about the accounts
that are not shown. A store without an exchange account has one grey line, "Exchange accounts",
that leads to where one is added.

The menu asks no exchange anything. It shows what the server already noted: the key test, the
reading of the account's assets and networks (every half hour unless the setting says otherwise),
and how the last calls went. So it shows no balance, and a network that an exchange closed shows
as closed after the next reading or after "Refresh". What changes on the plugin's own pages shows
with the next page; what the server notes by itself can take up to fifteen seconds. The lines are
for the people who may change the store's settings.

#### What the key needs

Give the key what the table names and nothing else. For an account that only receives, leave
trading and withdrawal switched off. The key test refuses a key that can withdraw and is not
restricted to an IP address, and it warns about a key that can trade or withdraw. It can only do
that where the exchange reports what a key may do, and not every exchange does. Restrict the key to
your server's IP address wherever the exchange lets you.

An account that sells or withdraws needs a key that can do so.
[What the key needs for selling and withdrawing](#what-the-key-needs-for-selling-and-withdrawing)
has that table.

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
plugin withdraws only from an account whose form says "This account may withdraw", but such a key
could do more. Decide for yourself whether you accept that.

### 2. Accept assets and networks

The Assets page lists the assets that your accounts reported. Tick "Accept" for the assets payers
may use and press "Save". Each accepted asset is a payment method of BTCPay Server with the id
`<ASSET>-EXCHANGEPAY`, for example `USDT-EXCHANGEPAY`, and new invoices offer it.

An asset is offered on every network your accounts take it on. To limit that, open the asset and
choose "Only the networks ticked below". The asset's page also shows, per network, which accounts
take it, the smallest deposit the exchange credits, and whether payers have to add a memo or tag.

Unticking an asset stops offering it on new invoices; an invoice that already offers it can still
be paid with it. "Remove" deletes the asset's settings from the store.

The list shows 50 assets on a page, or 100, 250 or 500. It can be searched by an asset's code or
name and narrowed to the accepted assets, the ones not accepted, and the ones that are accepted
but cannot be paid with right now. "Save" saves the ticks of the assets shown on the page; every
other asset stays as it is, so save before you move to another page or change the filters.

Kraken has to be asked about each asset on its own. Its list therefore holds its most used assets
and the ones the store has settings for. "An asset that is not on the list" asks Kraken about one
more asset and accepts it when the account takes it.

The plugin knows a fixed list of assets (`src/ExchangePay.Core/Catalog/AssetCatalog.cs`). More can
be added when the server starts, with the setting `exchangepay-assets` (environment variable
`BTCPAY_EXCHANGEPAY_ASSETS`). Its value is a list such as `ARKM,PENDLE:8:2,MYCOIN:6:1:My Coin`:
the code, then optionally the decimals, the decimals of an exact amount, and a name. Commas or
semicolons separate the assets, so a name can hold neither.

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
| Time between two reads while the exchange reports deposits by itself | Seconds, 15 to 3600. With a working push connection the account is still read this often as a check. | 60 |
| Time between two reads for late payments | Seconds, 30 to 3600. Used while no invoice waits on an account and a payment for an invoice that ended can still arrive. | 180 |
| Read an account's assets and networks again after | Minutes, 5 to 1440. | 30 |
| Ask the exchange for a deposit address again after | Minutes, 0 to 10080. With 0 the exchange is asked for every new invoice. | 360 |

A change applies to addresses that are handed out after you save. Invoices that hold an account at
that moment keep the address and the amount they were given.

What this page holds is for the whole store. An exchange, and a single account, can have a value of
its own for most of it, and for most of [settlement](#settlement): "Settings per exchange and
account" on the Settings page lists them. An account's value comes first, then its exchange's, then
the store's.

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
use and which of the two a payer meets. Per account it names the first five invoices that wait
there and counts the rest.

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

1. The payer picks the asset in the checkout and is asked, for example, "Which network will you
   send Tether USD (USDT) on?". The question says the name the asset has on the Names page and its
   code, and the code alone where that name is the code again, as in "Which network will you send
   BNB on?". Each network is one large button. With more than six networks the list has a search
   field above it and scrolls within the checkout instead of growing; typing a part of a network's
   name narrows it. After the pick the checkout shows one line with the asset and the network and
   "Change" beside it, then the amount, the QR code, the address and, where the network needs one,
   the memo or tag. A press on a row or on its copy button copies what the row shows, and the row
   says that it was copied. "Show full address" opens the whole address in groups of four
   characters. The payer can change the network until a payment has arrived on an account the
   invoice holds for the asset; a change that needs another account is also refused once the
   invoice has used up what "Accounts one invoice may hold" allows. The network in use is marked,
   and in a long list it stands first. A pick that gets no answer within 30 seconds is
   given up and can be tried again with one press. The layout is the same on a phone, a tablet and
   a desktop: BTCPay Server's payment box is between 256 and 320 pixels wide on all of them.
2. While an invoice waits on an account, the server reads the account's deposit history with the
   account's key. It does so every 15 seconds unless the setting says otherwise, and never more
   often than the plugin allows for that exchange.
3. Where the table above says "yes" under Push, the server also keeps a push connection to the
   exchange open while an invoice waits on the account. A push message credits nothing. It only
   makes the server read the deposit history at once. With a working connection the timed read
   runs once a minute as a check, unless the setting says otherwise. Bybit, Coinbase and Bitstamp
   have no push, so a payment there is found at the next timed read.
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
days after it first read the deposit. After that, "Read this deposit again" on the deposit's page,
under "Ask the exchange again", does it on request.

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

Every list shows 50 deposits on a page, or 100, 250 or 500, the newest first. A list can be
narrowed by account, by asset, by the deposit's state at the exchange and by the days on which the
server first read the deposit; the two days are whole days in your browser's time zone. "Find by
id" finds a deposit by the whole id of its invoice or by the whole id the exchange gave the
deposit, and says which list holds it. A transaction id is not searched for. "With an invoice" and
"Set aside" grow without end, so the page counts them only when you search; without a search it
moves through them page by page.

## Gift cards

**New and experimental, and off until you switch it on.** It has been tested against simulated
exchanges only.

Two of the exchanges redeem a gift card through their API: Binance (a Binance Gift Card) and
WhiteBIT (a WhiteBIT Code). An account at one of them can take such a card as a payment. Switch it
on for each account, on the account's form, with "Payers may pay invoices with a ...". The form
names what the exchange's own terms say about such cards; read them first. Binance's terms for
gift cards say that a card must not be given or received as payment for goods or services without
Binance's written consent. A main account takes no gift cards.

The checkout of the store's invoices then has a step where the payer types what is on the card:
its redemption code and its number at Binance, its code and, where it has one, its passphrase at
WhiteBIT. The plugin redeems the card into the account and writes what it held on the invoice as
one payment.

- **A card is redeemed whole.** A card that holds less than is due leaves the rest to be paid, by
  any payment method of the invoice or by another card. A card that holds more is credited whole,
  and the plugin gives nothing back.
- **The asset has to be one the invoice takes through ExchangePay.** Binance lets a card be read
  by its number before it is redeemed, so a card in another asset is turned down and stays the
  payer's. What a WhiteBIT Code holds is known only after it was applied: a code in another asset
  is in your account all the same, and waits on the Deposits page under "To decide".
- **A code is not kept.** The plugin stores a digest of it and, of a code of eight characters or
  more, its last four. There is one exception: at WhiteBIT, whose list of redeemed codes can be
  asked about a code afterwards, the code is kept encrypted from before it is sent until the
  outcome is known or the entry waits for you.
- **A lost answer is looked up.** When the exchange does not answer, the plugin does not send the
  code again; it looks up what became of the card. When that cannot be found out, the entry waits
  for you.

The page "Gift cards" lists every card payers entered and what became of it, the newest first, and
can be narrowed by state, by account and by invoice. An entry that waits for you is named first.
Look at the account at the exchange and say on the entry's page whether the exchange redeemed the
code. If it did and the plugin knows what the card held, that amount is written on the invoice; if
the plugin does not know it, the entry is closed, no money is written, and you settle the invoice
in BTCPay Server yourself. If it did not, the entry is closed and the code can be entered again.
The store's dashboard shows how many entries wait.

What a redeemed card held also stands among the deposits, where its row says "Gift card". Its
page there leads to the card's entry and does not offer to ask the exchange again: the exchange
reported no deposit for a card, so there is nothing it could be asked about.

## Settlement

Settlement is what the plugin can do with payments after they arrived: sell them for one asset,
send them to one exchange account of yours, or both. All of it is off until you switch it on.

**Settlement is new and moves money.** It has been tested against simulated exchanges only. Start
with small limits and look at the first runs.

### What an account may do

Nothing is sold or sent from an account until the account's own form allows it (Accounts, then the
account).

- **Role.** An account either "Receives payments" or is the "Main account". A main account
  receives nothing from customers: settled funds are sent there. It is never given to an invoice,
  it does not sell and it does not withdraw. Making an account the main account switches its
  selling and withdrawing off.
- **"This account may sell"**, in the section "Selling". What the account received is sold there
  with a market order, within the limits of the store's settings. "Sell for" names the asset this
  account sells for when that is not the store's choice. Coinbase can sell; Bitstamp cannot, and so
  cannot KuCoin TR, Bybit EU, Gate TR and WhiteBIT's EU and TR sites.
- **"This account may withdraw"**, in the section "Sending to the main account". What was settled
  leaves the account by withdrawal, only to an address the plugin read from the main account with
  that account's own key. "Networks for transfers" decides the network. With no choice every
  transfer goes over the network with the lowest fee of all the networks both accounts have, by the
  fees the exchange reports when the transfer is planned, and over no other: when that network does
  not take the amount, the transfer waits and the Settlement page says why. To keep to one network,
  or to your own order, list up to six networks; a transfer then uses the first one both accounts
  have, whatever its fee. Coinbase and Bitstamp accounts cannot withdraw through the plugin, and neither can
  accounts on OKX Europe, KuCoin TR and WhiteBIT's EU and TR sites.

Switching one of the two on asks the exchange again what the key may do. For selling, a key that
cannot trade is refused, and so is a key that can withdraw without being restricted to your
server's IP address. For withdrawing, a key that cannot withdraw or is not restricted to your
server's IP address is refused. Nothing is saved then. A section that cannot be used says why in
one line and shows no switch.

#### What the key needs for selling and withdrawing

The account form shows these hints in the two sections. Like the hints for receiving, they were
written from the exchanges' documentation.

| Exchange | Selling | Withdrawing |
| --- | --- | --- |
| Binance | "Enable Spot & Margin Trading" on the key. | "Enable Withdrawals", which Binance only allows on a key restricted to your server's IP address. |
| OKX | The "Trade" permission. The coin is moved to the trading account, sold there and moved back. The account must be in Spot mode, or in Futures mode with borrowing switched off. | The "Withdraw" permission, and the destination on the account's verified address list: OKX sends API withdrawals nowhere else. Bind the key to your server's IP address. Not on OKX Europe. |
| Bybit | Spot > Trade and Wallet > Account Transfer. The coin is moved to the Unified Trading Account, sold there and moved back. Keep the deposit wallet on Funding. Not on Bybit EU. | A read-write key with Wallet > Withdraw, and the destination saved in Bybit's withdrawal address book. |
| Gate | Read-write "Spot", on a key in classic mode. A key in unified account mode sells nothing. | The "Withdraw" permission. Gate only sends to an address you have withdrawn to by hand at least 24 hours earlier. |
| KuCoin | The "Spot" permission and the permission for transfers between your own accounts ("FlexTransfers"), on a key restricted to your server's IP address. A classic account; a unified trading account uses another API. | The withdrawal permission, which KuCoin only allows on a key restricted to your server's IP address. With the withdrawal address whitelist on, add the destination first. |
| Kraken | "Create & Modify Orders", "Query Open Orders & Trades" and "Query Closed Orders & Trades". Enter the country the account is registered in: Kraken does not let accounts of the European Economic Area trade USDT and some other stablecoins. | "Withdraw Funds", and the destination saved in Kraken as a withdrawal address. Kraken only sends to saved addresses. |
| Coinbase | "Trade", on a key of the default portfolio. Coinbase may ask for a second factor. | Not available. Leave "Transfer" switched off. |
| Crypto.com Exchange | "Enable Trading", which Crypto.com only allows on a key restricted to your server's IP address. | "Enable Withdrawal", and the destination on the account's withdrawal whitelist. |
| WhiteBIT | The endpoints the form lists for transfers, balances, market orders and their history. Not on whitebit.eu and whitebit.tr. | `/api/v4/main-account/balance` and `/api/v4/main-account/withdraw`, and two-factor authentication switched on for the WhiteBIT account. Not on whitebit.eu and whitebit.tr. |
| Bitstamp | Not available. | Not available. |
| Bitget | The spot Trade permission. | The Withdraw permission, which Bitget only accepts on a key bound to your server's IP address, and the destination saved in Bitget's withdrawal address book. |

### The store's settings

The Settings page has a section "Settlement" with a form of its own.

| Setting | What it does | Default |
| --- | --- | --- |
| Settle automatically | The switch for all of it. Off: the plugin only receives payments. | Off |
| Sell received assets for | Sells what was received for the asset chosen here, on the exchange that received it. Only accounts that may sell do it. | Off; USDT |
| When | "As soon as a payment is credited", "Every ... minutes" (5 to 1440), or "Only when I press Settle now on the Settlement page". | As soon as a payment is credited |
| Smallest sale | In the asset you sell for. Less than this waits until more has come in. 0: only the exchange's own minimum applies. | 0 |
| Largest sale | More than this is sold in several sales. | 1000 |
| Largest total in 24 hours | Over all accounts of the store. Once it is reached, sales wait. | 10000 |
| Largest price gap | Percent, 0.1 to 20. A sale is not sent when the exchange's price is lower than the expected price by more than this. A higher price stops nothing. | 2 |
| Send to my main account | Sends what was settled to the main account chosen here, only from accounts that may withdraw. | Off |
| Smallest transfer | Less than this waits until more has come in. 0: only the exchanges' own minimums apply. | 0 |
| Largest fee share | Percent. A transfer waits while the withdrawal fee is more than this share of its amount. | 1 |
| Ask me before each transfer | Each transfer waits on the Settlement page until you approve it. | Off |
| Let me confirm each address first | Off: an address of the main account is used as the plugin read it with the main account's own key. On: nothing is sent to an address until you confirmed it on the Settlement page, and the first transfer to it is a small proof transfer. | Off |
| Also send assets that could not be sold | An asset the account cannot sell, or that you did not let it sell, is sent as it is. Off: it stays on the account. While nothing is sold at all, every asset is sent as it is. | Off |

Switching "Settle automatically" on asks "Start settling from now?". Only payments that are
credited after your yes are settled. What an account held before that moment, and what you move
into it yourself, is never touched: the plugin keeps a ledger of what the store's payments brought
into each account, per asset, and sells and sends from that alone. The exchange's trading fee and
withdrawal fee apply and are the store's.

### The Settlement page

- **"Settle now"** starts the work at once, whatever the setting "When" says. **"Pause"** stops new
  sales and transfers for the store until "Resume".
- **Needs you** lists what waits for a person: a transfer to approve or decline, an address to
  confirm where the store confirms addresses, a transfer that was sent and not seen at the main
  account, and a request whose result the exchange did not tell. The plugin never sends a request a second time by itself. Where it
  cannot learn what became of one, it stops and asks, and the run's page says what to look for at
  the exchange.
- **Pauses** lists what the plugin stopped by itself and why, for example an account whose balance
  is lower than the ledger says or whose key was changed. A pause is lifted on this page.
- **Pools** shows, per account and asset, what the ledger holds: available, reserved for a run,
  and missing.
- **Destinations** lists the main account's deposit addresses. The plugin reads an address from
  the main account's own API and from nowhere else, and nobody can type one. It reads the address
  of a network when a transfer first uses that network, and sends what the pool holds in one
  transfer. While a transfer has not been seen among the main account's deposits, the next one to
  that address waits; one that is not seen within a day is listed under "Needs you". When the
  exchange gives another address later, the plugin reads it again and nothing more is sent to the
  old one. An address that also belongs to an account that receives payments is never used.
  With "Let me confirm each address first" switched on in the settings, every network's address
  is read at once and waits: compare it with the address the exchange's website shows, then press
  "Confirm the address". The first transfer to a confirmed address is a small "Proof transfer" of
  the amount the page names, ordinary transfers follow once it has been seen among the main
  account's deposits, and an address the exchange changed waits for you again.
- **Runs** lists the sales and transfers that are open, the transfers that were sent and whose
  arrival is awaited, and the ones that ended. The ended runs are shown 50 on a page, the newest
  first; "Page Size" also offers 100, 250 and 500, each once the list has that many runs. They
  can be narrowed by account, by kind (sales, or transfers to the main account), by how they ended
  ("Done", "Failed" or "Stopped") and by days, which are whole days in your browser's time zone.
  The pages reach one page beyond the newest 10,000 runs; narrow the list to see older ones.
  Each run has a page with its steps, its figures and what was asked of the exchange.

Only the people who may change the store's settings see these pages and decide there.

## Payouts

BTCPay Server pays pull payments and refunds as payouts. With the plugin, a payout in one of the
store's assets can be paid from an exchange account, by a withdrawal to the recipient's address.

**Payouts are new, and a withdrawal to somebody else cannot be called back.** They have been
tested against simulated exchanges only. Start with small payouts, and send the first payout from
each exchange to an address of your own, to compare what arrives with what was sent.

**Which accounts can pay.** Today payouts are paid from accounts at OKX (not OKX Europe) and at
WhiteBIT (not whitebit.eu and whitebit.tr). Coinbase and Bitstamp accounts cannot withdraw through
the plugin, so they pay no payouts. For the other exchanges it is not yet known how they
take their withdrawal fee, and the plugin does not guess with a recipient's money. The account
form's section "Paying payouts" has the switch "This account may pay payouts" where an account can
pay, and one line that says why where it cannot. The switch needs "This account may withdraw" and
a key that passes the check for withdrawing. At OKX the recipient's address has to be on the
account's verified address list before OKX sends to it.

**The payout method.** Once an account of the store may pay payouts, BTCPay Server offers the
payout method `<ASSET>-EXCHANGEPAY`, for example `USDT-EXCHANGEPAY`, for the assets that account
can withdraw, in pull payments and in the refund dialog. The recipient gives the destination as
`network:address`, for example `tron:T...` or `TRC20:T...`, and adds `?memo=...` where the
receiving side needs a memo or tag. An address and a memo are taken in plain letters, digits and
signs only, a memo also with spaces in it, and the spaces around a memo are dropped. A Tron address
has to pass the check it carries in itself, and so has an address of `0x` and forty hexadecimal
digits that mixes capital and small letters; written in letters of one case, such an address
carries no check. Every other address is checked by the exchange when the withdrawal is requested.

**Paying.** A payout is paid only when a person who may manage the store's payouts selects it on
BTCPay Server's payouts page and presses "Send". Nothing is paid automatically, and there is no
payout processor for these methods. "Send" opens the plugin's page "Send from an exchange
account", for up to 20 payouts at a time. For each payout it shows the amount, the address in
full, and the accounts that can pay it with the fee and what leaves the account, the lowest fee
first. Compare every address with the one you mean to pay, then confirm. The recipient receives
exactly the payout's amount. The exchange's withdrawal fee is the store's and leaves the account
with it.

**Following a payout.** Each withdrawal has a page of its own, linked from the payout in BTCPay
Server, and "Payout withdrawals" lists them all: first the ones that need you, then the ones that
have not ended, then the ended ones, the newest first and 50 on a page. "Page Size" also offers
100, 250 and 500, each once the list has that many withdrawals, and the pages reach one page
beyond the newest 10,000. The ended ones can be narrowed by state, asset and days, and the id of
a payout finds that payout's withdrawals in any state. The Settlement page shows the first ten of
each and links to the full list. The payout is in progress while the withdrawal is
on its way, and completed, with the transaction id, when the exchange reports the withdrawal as
done. When the exchange refuses the withdrawal, the payout is back among those awaiting payment,
and the withdrawal's page has the exchange's sentence. When the exchange
does not tell what became of a withdrawal, the plugin does not send it again and does not call it
failed: the page asks a person to look at the exchange's withdrawal history and say what
happened.

A payout leaves the paying account in the payout's own asset. The plugin sells or buys nothing
to pay one: an account that sold what it received for USDT can pay a refund in USDT, and not in the
asset the customer paid with.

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

An invoice cannot be paid with an asset that has no rate. The Overview page names each accepted
asset that no rate rule can price, and "Check the rates now" asks for the rate of each accepted
asset the way a new invoice does. Where the store's rate rules are a script, the page also shows,
as an example, which default rules the plugin registered for one of the accepted assets.

## Security

- API key, secret and passphrase are stored encrypted with the server's data protection keys, and
  so are an account's webhook secret and the token of its webhook address. A saved key is never
  shown again. To replace it, type the new key completely.
- Give a key what its account needs and nothing else. An account that only receives needs a key
  that can read, as the first table says. A key that can only read cannot move your money if it
  leaks.
- A key that can trade or withdraw can do so for anybody who holds it. Use one only for an account
  that sells or withdraws, and restrict it to your server's IP address. The plugin refuses a key
  that can withdraw and is not restricted to an IP address, where the exchange reports that.
- The plugin withdraws to two kinds of address only: a deposit address of the store's main account
  that it read from that account's own API, and the destination of a payout that a person sent.
  Nobody can type the first kind, so a transfer to the main account goes where the main account's
  key points. Make sure that key is the key of the account you mean; to compare each address with
  the exchange's website before anything is sent to it, switch on "Let me confirm each address
  first". Where the exchange has a withdrawal whitelist or address book, keep it
  switched on: it holds even when a key leaks.
- Who may change the store's settings can switch selling and sending on and change their limits.
  Who may manage the store's payouts can pay them from an exchange account. Give these rights in
  BTCPay Server only to people you would let do that.
- Limit every key to your server's IP address where the exchange can do that.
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
- **Selling, sending to a main account and payouts are new.** They have been tested against
  simulated exchanges only, and a mistake there costs money. They are off by default. Switch them
  on with small limits, look at the first runs, and send the first payout from each exchange to
  an address of your own.
- **Gift cards are new.** Redeeming a Binance Gift Card or a WhiteBIT Code has been tested against
  simulated exchanges only, and nothing was tried at a real exchange. They are off by default. An
  exchange can lock an account out of redeeming after several wrong codes, and anyone at the
  checkout can type wrong codes (see [Gift cards](#gift-cards)).
- **Sales are market orders.** The price is the market's at that moment, within the "Largest price
  gap" of the settings, and the exchange's trading fee applies. Nothing is bought back, no order
  is cancelled, and amounts below the exchange's minimum stay where they are.
- **A request is never sent twice.** When an exchange does not answer a sale or a withdrawal and
  cannot be asked about it afterwards, the plugin stops and waits for a person.
- **Payouts only from OKX and WhiteBIT accounts**, and not on OKX Europe, whitebit.eu and
  whitebit.tr. There is no automatic payout processor, a withdrawal cannot be cancelled, and
  recipients that need travel-rule details cannot be paid.
- **No selling at Bitstamp, no withdrawing at Coinbase and Bitstamp**, and neither on some
  regional sites (see [What an account may do](#what-an-account-may-do)).
- **Binance accounts under a local travel rule cannot send funds on.** Binance's documentation
  names a separate withdrawal request for accounts of some of its local entities, and the plugin
  does not use it. Binance refuses a transfer to the main account from such an account, and the
  run ends as failed.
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
- **The list of assets and networks can be about half an hour old**, or as old as the setting "Read
  an account's assets and networks again after" lets it get. A network that the exchange switched
  off can still be offered until the next read.
- **An account that an invoice holds cannot be deleted.** Disable it, and delete it once no
  invoice holds it.

## Checking a download

The release workflow signs two files with a key that is used for nothing else: `SHA256SUMS`, which
holds the checksums of a download's package and manifest, and the manifest hash that BTCPay
Server's plugin directory asks for. The key's fingerprint is:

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

**Database migrations.** The plugin keeps its tables in a schema of its own and BTCPay Server
brings them up to date when it starts. The migrations are made with the Entity Framework Core
tools and never written by hand. `Data/Configurations` holds one class for each table: its key,
its checks and its indexes. After changing the model there,

```
scripts/migrations.sh add NameOfTheChange
```

compares the model with the snapshot and writes the migration, the model it leads to and the new
snapshot. It is `dotnet ef migrations add` with the three options the tools need here:
`--project src/BTCPayServer.Plugins.ExchangePay --startup-project tools/ExchangePay.Migrations
--context ExchangePayDbContext`. The tools' version is pinned in `dotnet-tools.json`
(`dotnet tool restore`), and none of this needs a database. `scripts/migrations.sh` alone lists
the other commands: `check` fails when the model changed and no migration says so, `script`
prints the SQL, `update` brings a database of your own to any migration and back (it takes the
connection string from the environment variable `EXCHANGEPAY_MIGRATIONS_DATABASE` or asks for it,
and never as an argument, because arguments show in the process list). What the model
cannot describe, such as a trigger, is added to the migration as plain SQL and taken back in its
`Down`. A migration that was released is never changed; a correction is a new migration. The
tests hold every migration to what the tools write for its model, take each one back, and
compare the database the migrations build with the one the model describes.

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
