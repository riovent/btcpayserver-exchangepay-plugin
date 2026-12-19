---
title: Amounts, prices and fees
parent: Settlement
nav_order: 3
---

# Amounts, prices and fees
{: .no_toc }

This page says how the plugin decides what to do with a pool: whether it is sold, sent or kept,
how much, at which price, over which network and with which fee. The settings it names are on the
plugin's page **Settings**, in the section "Settlement";
[Settlement settings]({% link settings/settlement.md %}) lists them with their limits.

1. TOC
{:toc}

## Sold, sent or kept

The first decision is about the pool as a whole.

| The pool | What happens |
| --- | --- |
| Its asset is the asset the account sells for | It is sent to the main account. With transfers switched off it stays: "Kept on the account." |
| **Sell received assets for** is switched off | Every pool is sent as it is, in its own asset. With transfers switched off it stays. |
| Selling is on, and the account can sell the asset | It is sold. What the sale brought goes into the account's pool of the asset it sold for, and that pool is carried on at once, whatever "When" says. |
| Selling is on, and the account cannot or may not sell the asset | With **Also send assets that could not be sold** it is sent as it is. Without it, it stays: "Kept on the account." and the reason. |

An account does not sell for one of these reasons, which the pool shows in "What happens next":

- "The exchange account is switched off."
- "The exchange account may not sell."
- "The plugin can't sell on this exchange account."
- "The exchange refused this account's key. Test the key first."
- "The key of this account does not pass the check for selling. Test the key first."
- "Conversion is switched off for this exchange, in its own settings.", or "for this account, in
  its own settings."
- "No market for ETH/USDT on this account." The exchange does not trade the asset for the asset
  you sell for. Where you sell for USDT the line goes on: "Some exchanges do not trade USDT for
  customers in the EEA; if that is the cause, the account can be given another asset to sell for,
  for example USDC."

A pool that owes something is not planned at all: "The pool owes 12 USDT from deposits that no
longer count. The next payments of USDT pay it first."

## A sale

A sale is a market order on the exchange that received the payment. The exchange's trading fee
applies.

### The price

The plugin takes the price from the exchange's public price list, the same list the plugin's rate
sources read. It is the best bid: what a buyer on that exchange pays right now. The setting
**Largest price gap** is used three times.

1. **When the sale is planned.** Where at least two other exchanges list the same market, the
   plugin takes the middle value of all their bids and this exchange's. When this exchange's bid
   is further below that value than the gap, nothing is sold: "The price on this exchange is far
   from the other exchanges." With no price at all the line is "No price for ETH/USDT on this
   exchange."
2. **Just before the order is sent.** The price is read again. When it is lower than the planned
   price by more than the gap, the order is not sent, and the run ends as "Stopped" with "The
   price fell from 3000 to 2800, more than 2 percent, after the sale was planned." When it cannot
   be read: "The price could not be read just before the sale."
3. **After the sale.** The price the order got is compared with the price read just before it was
   sent. When it is lower by more than the gap, the sale stays as it is, and the account is paused:
   "The last sale got a much worse price than the market showed."
   [When settlement needs you]({% link settlement/stopped.md %}) says how to lift that pause.

The run's page shows the three prices: "Planned with the price", "Price just before sending" and
"Price it got".

### The amount

The plugin sells the smallest of these, cut down to the step the market trades in:

- what is available in the pool;
- **Largest sale**, divided by the price;
- what is left of **Largest total in 24 hours**, divided by the price. The total counts the sales
  of all the store's accounts for the same asset in the last 24 hours;
- the largest order the market takes.

A pool that holds more than one sale may take is sold in several sales, one after the other.

The sale is not made while the amount is below the larger of **Smallest sale** and the market's
own minimum. The pool then says which of them it was:

- "The pool holds less than the "Smallest sale" set in Settings (20 USDT). It is sold once more
  has come in."
- "The pool holds less than the smallest sale Kraken takes on this market (0.002 ETH). It is sold
  once more has come in."
- "The largest sum of sales a day is reached." The sale is made when older sales have dropped out
  of the 24 hours.
- "The largest total of this account's own sales in 24 hours, set in this account's own settings,
  is reached." An exchange or an account can have a smaller total of its own. It never lifts the
  store's.

A line that reads "set in Settings" names the store's value. "This exchange's own settings" and
"this account's own settings" name a value set on the page
[Settings per exchange and account]({% link settings/own.md %}).

### What is booked

When the sale is done, the amount sold leaves the pool of the asset, and what it brought goes into
the account's pool of the asset it sold for. A trading fee the exchange took in that asset is
taken off first. The run reads "Sold 0.5 ETH for 1498.2 USDT."

On an exchange that trades from a wallet of its own, the plugin moves the amount to the trading
wallet first and moves what the sale brought back to the funding wallet afterwards, together with
anything that was not sold. Each of these is a request of its own on the run's page. A transfer
back that fails is tried again after 1, 5 and 15 minutes; after that the run needs you: "The
transfer back to the funding wallet failed 4 times."

## A transfer to the main account

A transfer is one withdrawal from the receiving account to the main account's deposit address.

### The network

The plugin looks at the networks both accounts have for the asset: the sending account can
withdraw on it with a fee the exchange names, and the main account takes deposits on it.

- With nothing chosen under **Networks for transfers** on the account's page, only the network
  with the lowest fee of these is used. When that network does not take the amount, the transfer
  waits, and the pool says: "A transfer only goes over the network with the lowest fee. To send
  over another one, choose it under "Networks for transfers" on the account."
- With networks chosen there, only those are used. The plugin tries them in your order and takes
  the first one that passes the checks below.

When no network fits: "No network with a known withdrawal fee takes USDT from this account to the
main account."

The plugin reads the sending account's networks and fees again when what it knows is older than
10 minutes, and the main account's address when it is older than an hour.

### The amount

The plugin sends what is available in the pool, less the withdrawal fee, at most what the exchange
sends in one withdrawal, rounded down to the decimals the exchange sends. Then it checks, in this
order:

| Check | What the pool says when it does not pass |
| --- | --- |
| Something is left after the fee | "Too little to send: the pool holds 0.8 USDT, and the network fee is 1 USDT on tron." |
| **Smallest transfer** | "After the network fee, 12 USDT could be sent, less than the "Smallest transfer" set in Settings (50 USDT)." |
| The exchange's smallest withdrawal | "Kraken sends at least 10 USDT on tron; after the network fee, the pool could send 6 USDT." |
| The main account's smallest deposit | "The main account is credited with at least 10 USDT on tron; less would arrive." |
| **Largest fee share** | "The network fee of 1 USDT on tron is more than 2% of the 30 USDT that would be sent. The share is the "Largest fee share" in Settings." |

These lines, and the reason of a run, name a network by the id the plugin uses for it, here
"tron". The sentence of a run that waits for approval names it by the name the store's pages show
for the network.

**Smallest transfer** is an amount in the asset you sell for, and it is applied only to pools of
that asset. A pool of another asset that is sent as it is has only the exchanges' own minimums.

A pool that did not pass waits until more has come in.

### Just before the withdrawal is sent

The plugin asks the exchange once more and does not send when something changed. The run then ends
as "Stopped" with the reason:

- "The exchange no longer allows withdrawals of USDT on tron."
- "The withdrawal fee on tron is now 2, more than the 1 planned."
- "The address of this transfer waits for a person to confirm it."
- "The address of this transfer was replaced or suspended."
- "The main account has changed since this transfer was planned."

Before every request, a sale as well as a withdrawal, the plugin also reads the account's balance.
When the exchange shows less than the request needs, nothing is sent. The run ends as "Stopped"
with the reason "The balance at the exchange is lower than the amount of this request.", and the
account is paused. Before a transfer back to the funding wallet the account is not paused; the run
then needs a person.

### The fee

The exchange's withdrawal fee is paid out of the pool. The plugin reserves the amount and the fee
together, which is the row "Reserved from the pool" on the run's page.

| The exchange takes its fee | What is booked |
| --- | --- |
| On top of the amount (OKX) | The amount and the fee leave the pool. When the exchange reports a lower fee than planned, the rest returns to the pool; a higher one is taken from the pool as well. |
| Out of the amount (WhiteBIT) | The amount leaves the pool, and the main account receives the amount less the fee. The room reserved for the fee returns to the pool. |

These are the two exchanges of which the plugin knows how the fee is taken. For the others it
books the amount and the fee as leaving the pool, and it does not know in advance how much
arrives.

### Approval

With **Ask me before each transfer** a planned transfer does nothing until you decide. It is in
"Needs you" and reads "Waits for your approval: 1500 USDT to {main account} over {network}, fee 1."

- **Approve**: the plugin checks the fee and the address once more. When they still fit, the page
  answers "The transfer is approved." and the transfer is sent. When they do not, the page answers
  in red "The transfer could not be approved and was cancelled:" with what no longer fits; the run
  ends as "Stopped" with the same reason, and the pool is planned again.
- **Decline**: "The transfer is declined. What was reserved is back in the pool." The pool is
  planned again when it has grown, or when you press **Settle now**.

## The main account's addresses

The plugin never takes an address from you. It reads the deposit address of the main account from
the exchange, with the main account's own key, when a transfer first uses a network. Where you
confirm addresses, it reads the address of every network a transfer could use when the transfer is
planned. The addresses are listed under "Destinations" on the Settlement page.

- **One transfer at a time.** While a transfer to an address has not been seen at the main
  account, no second one is sent to that address, from whichever account of the store: "The next
  transfer over tron waits until the last one was seen at the main account." Where you confirm
  addresses the line reads "A transfer over tron is still on its way.", and the plugin tries the
  next network of your list.
- **A changed address.** When the exchange gives another address than before, nothing more is sent
  to the old one. Where you confirm addresses, the old one is suspended. Without confirming, the
  new one takes its place, and the transfer is planned again for it: "The exchange now gives
  another address on tron. It was read again and is used from now on."
- **A receiving account's address.** An address that belongs to an account that receives payments
  on this server is never used: "This address belongs to an account that receives payments."

### Confirming an address

With **Let me confirm each address first**, a newly read address waits: "The main account's
address of USDT on tron was read and waits for you to confirm it." Compare it with the deposit
address the exchange's website shows for the main account, then press **Confirm the address**.

The first transfer to a confirmed address is a proof transfer: a small amount that shows the
address works. The field **Proof transfer** holds the amount the plugin proposes: the sending
exchange's smallest withdrawal, or the main account's smallest deposit plus the fee where that is
more, rounded up. You can write another amount, and the proof transfer sends exactly what the
field held when you confirmed. Ordinary transfers follow once the proof transfer was seen at
the main account; the address then reads "Proven by a transfer on" and the day.

The proof transfer can fail to be planned:

- "The proof amount 1 USDT is below the exchange's minimum on tron."
- "The proof amount 5000 USDT is above the most the exchange sends in one withdrawal on tron."
- "The pool holds less than the proof amount (12 USDT) and its fee on tron."

### Watching for the arrival

After a withdrawal is done the plugin reads the main account's deposits to see it arrive: every 2
minutes in the first hour, every 15 minutes for the rest of the first day, then once an hour for
14 more days. It knows the transfer by its transaction id. Where one side gives none, or where the
exchange moved the funds inside its own books, it takes the deposit that fits by network, address,
memo, amount and time, when exactly one does.

A transfer that was not seen after 24 hours is overdue. It appears in "Needs you" as "Sent …, not
seen at the main account.", and no further transfer goes to that address until you press **It
arrived** or **Read the address again**.

## When the plugin looks at a pool again

A pool that got no run says why in "What happens next", and "Looked at again from" gives the time
of the next look where there is one.

| Why nothing was planned | With "As soon as a payment is credited" | With "Every … minutes" | With "Only when I press Settle now" |
| --- | --- | --- | --- |
| A reason that passes with time: no price, a price gap, the 24-hour total, a read that failed | After 15 minutes | After one interval | At **Settle now** |
| Too little in the pool, or no market | When more has come in | After one interval | At **Settle now** |
| A switch that is off, a pause, a run that has not ended | When that changes | When that changes | When that changes |
| A run ended as "Stopped" | After 15 minutes | After one interval | At **Settle now** |
| A run failed | After 15 minutes; after a second failure in a row, after 30 minutes | After one interval, or after those minutes where they are longer | At **Settle now** |
| Three runs in a row failed | When you press **Try again** | When you press **Try again** | When you press **Try again** |
