---
title: Status and limits
nav_order: 14
---

# Status and limits
{: .no_toc }

1. TOC
{:toc}

This page says plainly how far the plugin was tested, what it does not do, and which numbers are
built in. It describes version {{ site.data.version.plugin }}. Read it before you rely on the
plugin for money that matters.

## How far it was tested

{: .warning }
**Not tested against a real exchange.** The parts that talk to the exchanges were written from the
exchanges' public API documentation. They are tested with faked responses only. Nothing was run
against a real exchange account yet. Make one small test payment at each exchange you connect
before you rely on it, and expect that one of these parts can be wrong.

- **Bitstamp is experimental in a further sense.** The form of a Bitstamp account says it: "Bitstamp
  support is experimental: Bitstamp's own API reference could not be read when this adapter was
  written, so it rests on other descriptions of that API. Make a small test payment before you
  rely on it."
- **Selling, sending to a main account and payouts are new.** They have been tested against
  simulated exchanges only, and a mistake there costs money. They are off by default. Switch them
  on with small limits, look at the first runs, and send the first payout from each exchange to an
  address of your own.
- **Gift cards are new.** Redeeming a Binance Gift Card or a WhiteBIT Code has been tested against
  simulated exchanges only, and nothing was tried at a real exchange. They are off by default. An
  exchange can lock an account out of redeeming after several wrong codes, and anyone at the
  checkout can type wrong codes ([Gift cards]({% link payments/gift-cards.md %})).
- **Removing the plugin** was tried with made-up data, not on a real server.
  [Removing the plugin]({% link removing.md %}) lists what was not tried.

The pages of the plugin repeat this where you switch such a part on:

| Where | What it says |
| --- | --- |
| Settings, section Settlement | New: tested against simulated exchanges only. Start with small limits and look at the first runs. |
| An account's page, section Selling | New: tested against simulated exchanges only. Start with small limits and look at the first runs. |
| An account's page, section Sending to the main account | New: tested against simulated exchanges only. Start with a small smallest transfer and look at the first transfers. |
| An account's page, section Paying payouts, and the page that sends payouts | New: tested against simulated exchanges only. Start with small payouts and look at the first ones. |
| An account's page, section Gift cards | New: tested against simulated exchanges only. No gift card was redeemed at an exchange with this plugin yet. Try it first with a card of a small amount of your own. |

## What the plugin does not do

### When it takes payments

- **One invoice per account and asset** in the default way of telling payments apart. The number
  of invoices that can wait for an asset at the same time is the number of accounts that offer it.
  A payer who comes while all are held gets no address
  ([The two ways to tell payments apart]({% link payments/modes.md %})).
- **Telling payments apart by the amount needs exact amounts.** The payer has to send the amount
  shown, to the last digit. If the sending service takes its fee out of the amount, the deposit
  matches no invoice and waits on the Deposits page. Invoices without a fixed amount cannot be
  paid this way.
- **Memo or tag.** Networks that need a memo or tag are offered, and the checkout warns that a
  transfer without it is not credited and can be lost. The QR code holds the address only.
- **Smallest deposit.** An exchange does not credit a deposit below its smallest deposit. The
  checkout names that amount where the exchange reports one.
- **Deposit addresses at OKX and Crypto.com Exchange** cannot be created through the API. Open
  them once on the exchange's site.
- **A rate is needed.** An asset without a rate rule cannot be used to pay
  ([Rates]({% link rates.md %})).
- **An account is read only while something waits on it.** Deposits at other times are found with
  **Read the account** on the Deposits page ([The Deposits page]({% link payments/deposits.md %})).
- **What the plugin knows about an account's assets and networks has an age.** It is read again
  after a time you can set, half an hour unless you change it. A network that the exchange
  switched off can still be offered until the next read
  ([The store's settings]({% link settings/store.md %})).
- **No push at Bybit, Coinbase and Bitstamp**, on OKX TR and on Gate TR. Payments there are found
  by the timed read. WhiteBIT has a webhook that has to be set up at WhiteBIT
  ([How a payment is found]({% link payments/finding.md %})).
- **Only Binance says on which network every deposit arrived.** So "The asset on one network",
  which lets two invoices wait on one account for the same asset on different networks, is used
  for Binance accounts alone.
- **An account that an invoice holds cannot be deleted.** Disable it, and delete it once no
  invoice holds it ([Deleting an account]({% link accounts/deleting.md %})).

### When it sells and sends

- **Sales are market orders.** The price is the market's at that moment, within the "Largest
  price gap" of the settings, and the exchange's trading fee applies. Nothing is bought back, no
  order is cancelled, and amounts below the exchange's minimum stay where they are.
- **A request is never sent twice.** When an exchange does not answer a sale or a withdrawal and
  cannot be asked about it afterwards, the plugin stops and waits for a person.
- **No selling at Bitstamp, no withdrawing at Coinbase and Bitstamp**, and neither on some
  regional sites. The table below has them.
- **Binance accounts under a local travel rule cannot send funds on.** Binance's documentation
  names a separate withdrawal request for accounts of some of its local entities, and the plugin
  does not use it. Binance refuses a transfer to the main account from such an account, and the
  run ends as failed.
- **No request that moves money is sent while the clocks disagree.** When the clock of the server
  and the clock of its database differ by more than 30 seconds, sales and transfers wait.

### When it pays payouts

- **Payouts only from OKX and WhiteBIT accounts**, and not on OKX Europe, whitebit.eu and
  whitebit.tr.
- **There is no automatic payout processor.** A person sends each payout.
- **A withdrawal cannot be cancelled.**
- **Recipients that need travel-rule details cannot be paid.**
- **An asset whose code is longer than 8 characters cannot be paid out.** This can only be an
  asset the owner of the server added.

[Payouts]({% link payouts/index.md %}) describes what there is.

## What each exchange cannot do

This is the state of the plugin, not a statement about what an exchange offers on its website.
[Exchanges]({% link exchanges/index.md %}) has a page for each exchange.

| Exchange | No selling | No sending to the main account | No payouts | No push |
| --- | --- | --- | --- | --- |
| Binance | | | All sites | |
| Bitget | | | All sites | |
| Bitstamp | All sites | All sites | All sites | All sites |
| Bybit | Bybit EU | | All sites | All sites |
| Coinbase | | All sites | All sites | All sites |
| Crypto.com Exchange | | | All sites | |
| Gate | Gate TR | | All sites | Gate TR |
| Kraken | | | All sites | |
| KuCoin | KuCoin TR | KuCoin TR | All sites | |
| OKX | | OKX Europe | OKX Europe | OKX TR |
| WhiteBIT | whitebit.eu, whitebit.tr | whitebit.eu, whitebit.tr | whitebit.eu, whitebit.tr | All sites; it has a webhook |

An empty cell means the plugin can do it there.
[Accounts that sell and send]({% link settlement/accounts.md %}) has the same facts with what the
key needs.

## Numbers you can change

Most times and amounts are settings. Each has a range, and the pages below name it:

- [The store's settings]({% link settings/store.md %}): how long an account is kept for an
  invoice, how many accounts one invoice may hold, how many invoices wait on one account and asset
  when payments are told apart by the amount, how often an account is read, and after what time
  its assets and networks and its deposit addresses are read again.
- [Settlement settings]({% link settings/settlement.md %}): the smallest and the largest sale, the
  largest total in 24 hours, the largest price gap, the smallest transfer and the largest fee
  share.
- [An account's own settings]({% link settings/own.md %}): other values for one exchange
  or one account.
- [The server's settings]({% link settings/server.md %}): more assets.

## Numbers that are fixed

These are built in. No setting changes them.

### Accounts and lists

| What | Limit |
| --- | --- |
| Exchange accounts in one store | 50. "A store can have at most 50 exchange accounts." |
| Length of an account's label | 64 characters |
| Rows on one page of a list | 50, 100, 250 or 500 |
| How far back a list pages and counts | Its last page starts 10,000 rows back, and it counts no further than 10,000 rows. For older rows, narrow the filters. |
| Networks that can be chosen for one asset | 64. "At most 64 networks can be chosen." |
| Names of your own on the Names page | 500 assets and 500 networks |
| "Networks for transfers" of one account | 6 |
| Search text in a filter | 100 characters on the lists of accounts, assets, names and own settings, 200 on the Deposits page |

### The menu and the Overview

| What | Limit |
| --- | --- |
| Accounts shown in the Wallets part of the menu | 8. With more, a line "All exchange accounts" with their number leads to the list. |
| Lines under the account whose page is open | 8 |
| Lines for closed networks under a green account whose page is not open | 3, then a line that counts the rest as "more closed" |
| Age of what the menu shows | Up to 15 seconds |
| Invoices the Overview names for one account and asset | The first 5 |
| Unfinished deposits the Overview lists | The newest 20 |

### Payments

| What | Limit |
| --- | --- |
| The checkout's search field for networks | Shown when an asset has more than 6 networks |
| How long the checkout waits for an address after a pick | 30 seconds |
| How long a page of the plugin waits for an exchange | 45 seconds |
| Invoices a deposit's page offers for crediting by hand | The store's invoices that asked for the asset in the seven days before the deposit. Any other invoice can be given by its id. |
| How long a deposit that was credited before the exchange finished it is followed | About every 10 minutes, for 14 days |
| How far back such a read reaches | 30 days at most |
| How far back **Read the account** on the Deposits page reads | The last 24 hours, or the last 3, 7 or 30 days |

### Gift cards

| What | Limit |
| --- | --- |
| Wrong tries where the exchange documents a limit | The plugin stops 2 tries before the exchange's limit. |
| Binance's documented limit | 5 wrong codes within 24 hours, and 5 wrong numbers within an hour |
| Wrong tries where the exchange documents no limit | 5 within an hour |
| How long the plugin looks up what became of a card | 24 hours. After that the entry waits for you. |

### Settlement and payouts

| What | Limit |
| --- | --- |
| Failed runs in a row before a pool stops and waits for you | 3 |
| Rows of one kind under "Needs you" on the Settlement page | 20 |
| Payouts one Send page sends | 20 |
| Payout withdrawals of each kind shown on the Settlement page | The first 10 |
| Difference between the server's and the database's clock before requests wait | 30 seconds |

### Calls that need no sign-in

| What | Limit |
| --- | --- |
| Calls of one caller to the checkout's addresses or to a webhook address | 100 at once, then 5 a second |
| Size of a checkout call | 4096 bytes |
| Size of a webhook call | 64 KB |

### Text

| What | Limit |
| --- | --- |
| An error text the plugin keeps | The exchange's own words are cut to 300 characters. The exchange's name, its code and the status of its answer stand beside them. |
| The code of an asset the owner of the server adds | 1 to 10 characters |
| Its decimals | 0 to 18 |

## What depends on BTCPay Server

- The plugin asks for BTCPay Server {{ site.data.version.btcpayserver }} or later, and it is built
  and tested against version {{ site.data.version.btcpayserver }}.
- It needs PostgreSQL as the server's database.
- An asset whose code BTCPay Server uses for a national currency cannot be accepted.
  [The assets the plugin knows]({% link assets-and-networks/more-assets.md %}) says why.

[What you need]({% link start/requirements.md %}) has the whole list.
