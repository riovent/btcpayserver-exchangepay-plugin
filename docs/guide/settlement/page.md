---
title: The Settlement page
parent: Settlement
nav_order: 2
---

# The Settlement page
{: .no_toc }

The page **Settlement** shows what settlement holds, what it did, and what waits for you. It is in
the plugin's menu, and it is for the people who may change the store's settings.

1. TOC
{:toc}

## The top of the page

While settlement is switched off, the page has no buttons at the top and says: "Settlement is
switched off for this store. Payments stay on the exchange accounts as they arrive." The link
"Switch it on in the settings." leads to the settlement settings.

While it is switched on, the page has two buttons at the top:

| Button | What it does | What the page answers |
| --- | --- | --- |
| **Settle now** | Every pool that holds something is planned at once, whatever the setting "When" says. A pool that stopped after three failed runs is not started this way; it has its own button, **Try again**. | "Every pool with something to settle is planned now." When there is nothing: "No pool of this store has anything to settle." |
| **Pause** | Stops new sales and transfers of the store. | "Settlement is paused for this store. Requests that are already out are still followed and booked." |
| **Resume** | Shown in place of **Pause** while the store is paused by a person. Ends that pause. | "Settlement goes on." |

Below the buttons the page says what the store does:

- "Payments are sold for USDT on the account that received them.", with the asset you chose, or
  "Payments are counted. Selling is switched off in the settings."
- "Payments credited since" with the date the ledger started, "are counted."
- Where an exchange or an account has settings of its own: "That is the store's setting. An
  exchange or an account has selling or transfer settings of its own, which hold for it instead.",
  with the link "Settings per exchange and account".

{% include picture.html file="settlement-page.png" alt="The Settlement page of a store that sells for USDT and sends it to its main account: the buttons Settle now and Pause at the top, the line Payments are sold for USDT on the account that received them, then the sections Needs you with one address that waits to be confirmed and the button Look at the address, Pools with three pools, Destinations with two addresses and Runs with three ended runs." caption="The Settlement page. Pauses and Needs you only show when there is something in them." %}

The page has up to six parts, in this order: **Pauses**, **Needs you**, **Pools**,
**Destinations**, **Runs** and **Payout withdrawals**.

## Pauses

A pause stops new sales and transfers, for the whole store or for one exchange account. Each pause
is one box with the account's name, a sentence that says why, and the way to end it. A pause you
set yourself reads "Paused by {user} on {day}." and "Resume lifts it."

The plugin sets the other pauses by itself.
[When settlement needs you]({% link settlement/stopped.md %}) lists every one with what to do.

## Needs you

This list holds everything that waits for a person. Each line has a sentence and one or two
buttons.

| What waits | Button |
| --- | --- |
| A run whose request has no known outcome, or whose transfer back failed | **Decide** opens the run's page. |
| A pool that stopped after three runs in a row failed | **Try again** |
| A transfer that waits for your approval | **Approve**, **Decline** |
| An address of the main account that waits to be confirmed, or that is suspended | **Look at the address** |
| A transfer that left and was not seen at the main account within a day | **Look at it**, **It arrived** |
| A pool with an amount missing | **Write it off** |
| A payout withdrawal that needs a decision | **Look at it**. For somebody who may not manage payouts the line says "For a person who may manage payouts". |

The list shows at most 20 lines of each kind. Beyond that it says how many more there are, for
example "3 more runs need a decision.", with **Show them**.

## Pools

One line for each exchange account and asset that the ledger has counted something for. Before the
first payment was counted the part says "Nothing has been counted for settlement yet."

| Column | What it shows |
| --- | --- |
| Account | The account's name and its exchange. |
| Asset | The asset of the pool. |
| Available | What can be sold or sent. |
| Reserved | What a run that has not ended holds. It comes back to "Available" when the run ends without using it. |
| Missing | What a counted deposit took away after it had been settled. The next payments of the asset pay it first. |
| What happens next | The plan, or why nothing happens. |

"What happens next" is where to look when a pool does not move. Some lines you will meet:

- "Sale of 0.015 BTC planned at 99880 USDT."
- "Transfer of 1481.7018 USDT to the main account planned over ethereum, fee 3." The line names
  the network by the id the plugin uses for it. With approval switched on it goes on: "It waits for
  a person to approve it."
- "The address on tron (fee 1) waits for you to confirm it.", where the store confirms each
  address of the main account first.
- "The last sale ended: Sold 0.015 BTC for 1498.2 USDT, fee 1.4982 USDT." and "The last transfer
  ended: Sent 1481.7018 USDT to the main account over ethereum, fee 3 USDT.", after a run that
  ended as planned.
- "Kept on the account." followed by the reason, for example "The exchange account may not
  withdraw."
- "The pool holds less than the "Smallest sale" set in Settings (20 USDT). It is sold once more
  has come in."
- "The largest sum of sales a day is reached."
- "The last sale ended failed: …" with the reason, after a run that failed.
- "3 sales in a row failed. The pool waits until a person looks. The last: …"
- "Settlement is paused for this store or this exchange account."

Under such a line, "Looked at again from" and a time says when the plugin plans the pool again by
itself. [Amounts, prices and fees]({% link settlement/amounts.md %}) explains the lines about
amounts and fees.

The filter above the table narrows it by **Account**, by **Asset** and with **Show**: "Every
pool", "Pools with something in them" or "Pools that need you". **Filter** applies it, "Clear
filters" removes it.

While an account is paused because its balance is lower than the ledger expects, or because its
key was changed, each of its pools that holds something has a field and the button **Take out of
the pool**. It is how you tell the ledger that you moved funds at the exchange yourself. The
page answers "The amount was taken out of the pool. It is no longer settled."

Below the table the page may say "{n} counted deposits are not final after 14 days." These are
deposits that were credited to an invoice since the ledger started and that the exchange has still
not finished. The plugin follows a deposit for 14 days and then stops reading it by itself. Such a
deposit is in no pool, because a deposit goes into a pool only once the exchange shows it as final.
Look for them on the page [Deposits]({% link payments/deposits.md %}).

## Destinations

The deposit addresses of the main account, one line for each asset and network. The part shows
when transfers are switched on or an address was read before. Its first line names the main
account:

- "Settled funds are sent to the main account {name}, to the addresses read from it with its own
  key. An address is read when a transfer first uses its network."
- With **Let me confirm each address first** switched on: "Settled funds are sent to the main
  account {name}, only to addresses confirmed here."
- When the main account was deleted: "Settled funds are to be sent to a main account, but the one
  the settings name is no longer on this store."

Before the first transfer was planned the part says "No address of the main account has been read
yet. It is read when the first transfer is planned."

| Column | What it shows |
| --- | --- |
| Asset | The asset. |
| Network | The network, and the main account's name. |
| Address | The address in full, and "Memo:" with the memo where the address has one. |
| State | One sentence, see below. |
| Last arrival | When a transfer was last seen at this address. |

| The sentence under State | What it means |
| --- | --- |
| "Read from {exchange} with the main account's own key. Transfers are sent here." | The address is in use. |
| "Read from {exchange}. Compare it with the address the exchange's website shows, then confirm." | It waits for you. Nothing is sent to it yet. |
| "Confirmed by {user}. The first transfer is a small one that proves it." | Confirmed; the proof transfer has not arrived yet. |
| "Proven by a transfer on {day}." | A transfer arrived there. |
| "The exchange now shows another address. Nothing is sent here." | Suspended, because the exchange gave another address later. |
| "{reason}. Nothing is sent here." | Suspended for another reason, for example "This address belongs to an account that receives payments." |
| "Replaced by a newer address." | Kept as a record only. |

An address that waits for you has a small form: **Proof transfer** with an amount, and the button
**Confirm the address**. "The first transfer to this address sends only this amount. Ordinary
transfers follow once it has arrived." The page answers "The address is confirmed. The first
transfer to it is the small proof transfer."

A suspended address, and an address a transfer to which is overdue, has the button **Read the
address again**. The old line stays as a record, and the address the main account gives now takes
its place: it "is read again and used from then on", or, where you confirm addresses, it "is read
again and waits for you to confirm it".

The filter narrows the list by **Asset** and with **Show**: "Every address" or "Addresses that
need you". The choice **Asset** is only there once the list holds more than one asset.

{% include picture.html file="settlement-destinations.png" alt="The part Destinations of the Settlement page with confirming switched on: one address of USDT on Ethereum in the state Proven by a transfer, and a second address of USDT on Tron in the state Read from Kraken. Compare it with the address the exchange's website shows, then confirm, with the field Proof transfer and the button Confirm the address." caption="Destinations, where the store confirms each address first." %}

## Runs

A run is one sale or one transfer. Before the first one the part says "No run yet." After that it
has up to three lists.

**Not ended.** The runs that are waiting or working.

**Sent, arrival awaited.** "These transfers left and have not been seen at the main account yet.
They stay here until they are, whatever the list of ended runs shows."

**Ended.** Every run that has ended, the newest first.

Each line shows when the run started, when it ended, the account, the state and one sentence under
"What it says". The time under "Started" is the link to the run's own page.

### The states of a run

| State | What it means | What the sentence says |
| --- | --- | --- |
| "Waits for approval" | A transfer that waits for **Approve** or **Decline**. | "Waits for your approval: 1481.7018 USDT to {main account} over {network}, fee 3." |
| "Ready" | Planned, not started yet. | "Waits to start." or "Waits: another request on this exchange account is not finished." |
| "Running" | A request is out or about to leave. | "Selling 0.015 BTC.", "Sending 1481.7018 USDT." or "Waiting for the exchange." |
| "Needs you" | The plugin cannot go on without a person. | Why, for example "{Exchange} did not answer a sale of 0.015 BTC at {time}, and it cannot be found there. Nothing else is sent on this account until you say whether it happened." |
| "Done" | It ended as planned. | "Sold 0.015 BTC for 1498.2 USDT." or "Sent 1481.7018 USDT." |
| "Failed" | A request came to nothing: the exchange refused it or reported it as failed, or it was settled as not sent. | "Failed: {reason}. What was reserved is back in the pool." |
| "Stopped" | It ended before anything was sent. | "Stopped before anything was sent: {reason}." |

Where a person's decision ended a run, the sentence ends with "By {user}'s decision."

A transfer that is "Done" has left the sending account. Whether it arrived is a second fact, shown
as "Sent {time}. Waiting to see it at the main account." and, after a day, "Sent {time}, not seen
at the main account."

### The filters

- **Not ended** can be narrowed by **State**: "Every state", "Waits for approval", "Ready",
  "Running" or "Needs you".
- **Ended** can be narrowed by **Account**, by **Kind** ("Sales and transfers", "Sales",
  "Transfers to the main account"), by **State** ("Every state", "Done", "Failed", "Stopped") and
  by days.

The days are the fields "Ended, first day" and "Ended, last day". They are whole days in your
browser's time zone, whose name stands beside the fields. A day is written like 2026-01-31;
anything else is answered with "This is not a day. Write it as 2026-01-31.", and a last day before
the first with "This day is before the first day."

The ended runs are shown 50 on a page; "Page Size" also offers 100, 250 and 500, each once the list
has that many runs. "Prev" and "Next" turn the pages. The pages reach one page beyond the newest
10,000 runs; there the page says "This list is paged through its newest … rows. Narrow it with the
filters to see older ones." A filter that finds nothing answers "No ended run matches these
filters."

## Payout withdrawals

A store that has paid payouts from an exchange account sees their withdrawals at the bottom of the
page, the first ten of each list. [Following a payout]({% link payouts/withdrawals.md %}) describes
them.

## The page of one run

The title is "Sale of 0.015 BTC" or "Transfer of 1481.7018 USDT". Under it stands the same sentence
as in the list, and for a transfer the sentence about its arrival.

{% include picture.html file="settlement-run.png" alt="The page of one finished run, Sale of 0.015 BTC: the sentence Sold 0.015 BTC for 1498.2 USDT, the table of facts with Account, Reserved from the pool, Sold for, Planned with the price, Reason, Started and Ended, and under Requests three cards: Transfer to the trading wallet, Sale and Transfer back to the funding wallet, each Done." caption="The page of a sale on an exchange with a trading wallet of its own: three requests." %}

**The facts.** A table with what the run was planned with:

| Row | What it shows |
| --- | --- |
| Account | The account's name and its exchange. |
| Reserved from the pool | What the run still holds of the pool. For a transfer this is the amount and the room for the fee. What was sold or sent is taken off as it is booked, and a run that has ended holds nothing: the row then reads 0, as on the picture. |
| Sent to | For a transfer: the main account, the network, the address and the memo. A proof transfer carries the mark "Proof transfer". |
| Sold for | For a sale: the asset it is sold for. |
| Planned with the price | For a sale: the price the plan was made with. |
| Reason | Why the run ended as it did. |
| Started, Ended | The times. |

**The buttons.** A transfer that waits for approval has **Approve** and **Decline**. A transfer
whose arrival is awaited has **It arrived at the main account**.

**Requests.** One card for each request the run made of the exchange, numbered in their order.
There are four kinds:

| Kind | When |
| --- | --- |
| "Transfer to the trading wallet" | First request of a sale on an exchange with a trading wallet of its own. |
| "Sale" | The market order. |
| "Transfer back to the funding wallet" | After such a sale: what it brought, and what was not sold. |
| "Withdrawal" | The one request of a transfer to the main account. |

Each card has the state of the request:

| State | What it means |
| --- | --- |
| "Planned" | Not sent yet. |
| "Being sent" | On its way to the exchange. |
| "Accepted by the exchange" | The exchange took it and has not reported its end. |
| "No answer" | The exchange did not say whether it took the request. The plugin looks it up. |
| "Done" | The exchange reports it as done. |
| "Failed" | The exchange reports it as failed. |
| "Refused by the exchange" | The exchange turned it down. Nothing happened. |
| "Not sent" | It did not leave, or was settled as not sent. |
| "Cancelled" | The run ended before it was sent. |

The other rows of a card are there for comparing with the exchange's website: "This server's id",
"The exchange's id", "Market", "Sent", "Answered", "Sold", "Received", "Fee" or "Planned fee",
"Price just before sending", "Price it got", "Balance before", "Transaction" with the link "Open in
the block explorer", "Lookups" with how often and when the request was last looked up, "The
exchange's word" and "Error".

**Decisions.** At the bottom, every decision a person took about the run: the time, what was
decided and by whom, for example "Approve the transfer" or "The request happened". A user who has
left the store is shown as "a user who is no longer on this store".

## When a run stopped

| What you see | What to do |
| --- | --- |
| "Stopped" or "Failed" in the list of ended runs | Usually nothing. What was reserved is back in the pool, and the sentence gives the reason. The plugin looks at the pool again by itself, 15 minutes after a first failed run and 30 minutes after a second one. With "Only when I press Settle now" it waits for **Settle now**. |
| The same pool failing again and again | After three failed runs in a row the pool stops: "{asset} on {account}: three runs in a row failed." Read the reason, mend its cause, then press **Try again**. |
| "Waits for approval" | **Approve** or **Decline** it. |
| "Needs you" | Press **Decide** and follow the run's page. |
| "Sent …, not seen at the main account." | Look at the main account at the exchange. **It arrived** when it is there. |
| A pause at the top of the page | Read its sentence and lift it as the box says. |

[When settlement needs you]({% link settlement/stopped.md %}) goes through each of these.

## The report

BTCPay Server's page **Reports** has the report "ExchangePay settlement runs": the store's runs
that ended between two times, the oldest first, for looking at totals and for export.

| Column | What it holds |
| --- | --- |
| Ended, Started | The times of the run. |
| Kind | "Sale" or "Transfer". |
| Account, Exchange | The account's name and its exchange. |
| Asset | The asset that was sold or sent. |
| Amount | The amount the run was planned for. |
| Sold | For a sale: what was sold. |
| ReceivedAsset | For a sale: the asset it was sold for. For a transfer: the asset itself. |
| Received | For a sale: what it brought. For a transfer: what arrived at the main account. |
| State | Done, Failed or Cancelled. "Cancelled" is what the Settlement page calls "Stopped". |
| RunId | The run's id. |

The report adds up "Amount" and "Sold" by asset, kind and state, and "Received" by the asset
received and kind.

The report is for those who may change the store's settings. Somebody else who opens it reads one
line in place of the rows, saying that the report "is for those who may open the same list on the
plugin's pages". A report that could not be read says: "This report could not be read. If it
covers a long time, try a shorter one. The server's log names the kind of error."
