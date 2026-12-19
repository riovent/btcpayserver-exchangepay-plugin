---
title: Settlement
nav_order: 6
---

# Settlement
{: .no_toc }

Settlement is what the plugin can do with payments after they arrived on an exchange account:

- **sell** them for one asset, for example USDT, with a market order on the exchange that received
  them;
- **send** them to one exchange account of yours, the main account, by a withdrawal;
- or both, one after the other.

All of it is off until you switch it on. A store that never switches it on only receives payments,
and they stay on the exchange accounts as they arrive.

{: .new }
New: tested against simulated exchanges only. Start with small limits and look at the first runs.

1. TOC
{:toc}

## The pages of this part

- [Accounts that sell and send]({% link settlement/accounts.md %}): the two roles of an account,
  the switches on the account's page, what the API key needs at each exchange, and which exchange
  can do what.
- [The Settlement page]({% link settlement/page.md %}): what the page shows, the states of a run
  and of its requests, the filters, a run's own page and the report.
- [Amounts, prices and fees]({% link settlement/amounts.md %}): how much is sold and sent, which
  price checks a sale passes, which network a transfer uses and who pays which fee.
- [When settlement needs you]({% link settlement/stopped.md %}): the pauses, and every decision the
  plugin asks a person for.
- [The settlement settings]({% link settings/settlement.md %}): the list of the settings with
  their limits.

## What is settled, and what is never touched

The plugin keeps a ledger. For every exchange account and asset it has one **pool**: the sum of
what the store's payments brought into that account in that asset. It sells and sends out of the
pools and out of nothing else.

A deposit is counted into a pool when all of this is true:

- it belongs to an invoice, with a payment recorded for it;
- the exchange shows it as final, and BTCPay Server has settled the payment;
- it was first seen after the ledger started.

Each deposit is counted once. What an account held before the ledger started, and what you move
into the account yourself, is in no pool, so it is never sold or sent by the plugin.

When a counted deposit fails later at the exchange, it is taken out of its pool again. If the pool
no longer holds that much, because it was already sold or sent, the pool shows the amount as
**Missing**. The next payments of that asset pay it first.

## Switching it on

Three things have to be switched on, and each one can stop everything by being off.

1. **The store.** On the page **Settings**, the section "Settlement" has the switch **Settle
   automatically**: "Off: the plugin only receives payments. On: it sells and sends what it
   credited from now on, within the limits below. Payments credited before you switch this on are
   never touched."
2. **What to do.** In the same section, **Sell received assets for** switches selling on and names
   the asset to sell for, and **Send to my main account** switches the transfers on and names the
   main account.
3. **The accounts.** An account sells only with **This account may sell** switched on, on the
   account's page, and it sends only with **This account may withdraw**. Both are off for a new
   account. [Accounts that sell and send]({% link settlement/accounts.md %}) has the details.

When you save the section with **Settle automatically** newly switched on, nothing is saved yet.
The page first asks, in a box at the top of the section:

> "Start settling from now? Payments credited before now stay as they are."

{% include picture.html file="settlement-start-question.png" alt="The top of the section Settlement of the Settings page after Settle automatically was switched on and Save settlement settings was pressed: under the warning line a box with the question Start settling from now? Payments credited before now stay as they are, and the two buttons Start settling from now and Not now. Under the box the switch Settle automatically is on." caption="The question the Settings page asks before settlement starts." width="640" %}

**Start settling from now** saves the section and starts the ledger at that moment. **Not now**
saves nothing. After a yes the end of the section, above its button, shows "Ledger started" with
the date and time; before that it says "The ledger starts when you switch settlement on."

Every time the switch is turned on again, the ledger starts again: the pools begin at zero, and
only payments credited from then on are settled. While a sale, a transfer or a payout of the store
has not ended, this is refused with "A sale, a transfer or a payout of this store has not ended.
Start the ledger again once it has ended."

{: .note }
The settings of the section hold for the whole store. An exchange, and a single account, can have
values of their own for selling and for the transfers, and those hold for it instead. See
[Settings per exchange and account]({% link settings/own.md %}).

## When the plugin settles

The setting **When** has three choices:

| Choice | What happens |
| --- | --- |
| "As soon as a payment is credited" | A pool is looked at as soon as a deposit is counted into it. This is the default. |
| "Every … minutes" | A pool is looked at that many minutes after a deposit was counted into it. The interval is 5 to 1440 minutes. |
| "Only when I press Settle now on the Settlement page" | Nothing starts by itself. |

**Settle now** on the Settlement page starts the work at once for every pool that holds something,
whatever this setting says.

What a sale brought is sent on at once, whatever the choice: the proceeds do not wait for the next
interval.

The server looks for work every five seconds. Work for one exchange account is done one piece
after the other: while a request of an account is not finished, the next run on that account
waits, and its line reads "Waits: another request on this exchange account is not finished."

## What happens to a pool, step by step

A **run** is one sale or one transfer. The plugin plans a run for a pool like this:

1. **It chooses what to do with the pool.**
   - The pool holds the asset the account sells for: it is sent to the main account.
   - Selling is switched off: the pool is sent to the main account as it is.
   - The account cannot sell this asset, or may not sell, and **Also send assets that could not be
     sold** is switched on: the pool is sent as it is.
   - Otherwise the pool is sold.

   Where a pool is neither to be sold nor to be sent, it stays where it is, and the pool's line on
   the Settlement page starts with "Kept on the account.", followed by the reason where the page
   gives one.
2. **It reads the account's deposits of the asset once more.** This is done before a sale or a
   transfer is planned. A deposit that failed after it was counted is taken out before anything is
   reserved.
3. **A sale.** The plugin reads the market and the price, checks the price against the other
   exchanges, and works out the amount within your limits. Then the run starts:
   1. Where the exchange keeps trading in a wallet of its own, the amount is moved there
      ("Transfer to the trading wallet").
   2. The amount is sold with a market order ("Sale"). Just before the order leaves, the price is
      read again.
   3. Where the amount was moved, what the sale brought is moved back ("Transfer back to the
      funding wallet").

   What the sale brought is counted into the account's pool of the asset it was sold for.
4. **A transfer.** The plugin chooses the network, reads the main account's deposit address with
   the main account's own key, and works out the amount and the fee. With **Ask me before each
   transfer** switched on, the run waits for your approval. Then one request leaves
   ("Withdrawal").
5. **The arrival.** After a transfer has left, the plugin reads the main account's deposits until
   it sees the transfer there. The next transfer to the same address waits until then.

[Amounts, prices and fees]({% link settlement/amounts.md %}) describes each of these in figures.

## What the plugin does not do

- **It never sends a request a second time by itself.** When an exchange does not say what became
  of a sale or a withdrawal, the plugin looks the request up. If it still cannot tell, the run
  stops, nothing else is sent on that account, and the Settlement page asks you to look at the
  exchange and say what happened.
- **It never sends to an address somebody typed.** The address of a transfer is always read from
  the main account with that account's own key.
- **It stops when its books and the exchange disagree.** When an account holds less than the
  ledger expects, when a sale got a much worse price than the market showed, or when an account
  got a new API key at an exchange that does not tell whose account a key belongs to, the plugin
  pauses that account and waits for you.

[When settlement needs you]({% link settlement/stopped.md %}) says what to do in each of these
cases.

## Who may see and do this

The Settlement page, a run's page and every decision on them are for the people who may change
the store's settings.
