---
title: How a payment is found
parent: Taking payments
nav_order: 3
---

# How a payment is found
{: .no_toc }

A payment arrives in your exchange account, not on your server. The server learns of it by asking
the exchange. This page says when and how often it asks, which invoice a deposit goes to, and when
the payment counts.

1. TOC
{:toc}

## The deposit history decides

The server reads the **deposit history** of the account with the account's API key. That list,
as the exchange returns it, is the only thing a payment is taken from:

- Only a deposit that the exchange's deposit history returns is credited.
- Only a deposit that the server first saw **after** the address was given to the invoice is
  credited to that invoice. Before an address is handed out, the account's history is read, unless
  it was read within the last 60 seconds, so that a deposit already on its way is not taken for
  the new invoice.
- The plugin does not look at a blockchain and counts no confirmations of its own. It goes by
  what the exchange says about the deposit.

A deposit is stored once, under the id the exchange gave it. Reading it again does not credit it
a second time, and one deposit pays one invoice.

What a redeemed gift card held is the one payment that is not taken from the deposit history.
[Gift cards]({% link payments/gift-cards.md %}) describes it.

## When an account is read

The server reads an account only while something waits on it:

| What waits | How often the account is read |
| --- | --- |
| An invoice holds the account and waits for its payment | Every 15 seconds |
| The same, on an account whose exchange reports deposits by itself, while that connection is up | Once a minute, as a check |
| No invoice holds the account, but a payment for an invoice that ended can still arrive | Every 3 minutes |
| A deposit of an invoice that the exchange has not finished | About every 10 minutes, during the 14 days after the server first read the deposit |

"An account that waits for nothing is not read at all", in the words of the Settings page. A
payment that arrives at such a time is not known to the server until the account is read for that
time. **Read the account** on [the Deposits page]({% link payments/deposits.md %}) does that.

Two kinds of account are left out:

- An account whose key the exchange refuses is not read until its key is saved again.
- A main account is read for settlement only. What arrives there is never taken for a payment.

## The three times you can set

The first three rows of the table are settings of the store, on the **Settings** page under
**Times and limits**:

| Field | Unless you change it | Can be |
| --- | --- | --- |
| **Time between two reads of an account while an invoice waits** | 15 seconds | 5 to 600 seconds |
| **Time between two reads while the exchange reports deposits by itself** | 60 seconds | 15 to 3600 seconds |
| **Time between two reads for late payments** | 180 seconds | 30 to 3600 seconds |

"A shorter time shows a payment sooner and asks the exchange more often. The server never reads
an account more often than its exchange allows." The plugin's shortest time between two reads of
one account is:

| Exchange | Shortest time |
| --- | --- |
| Binance, Bitget, Bybit, Crypto.com Exchange, Gate, OKX, WhiteBIT | 5 seconds |
| Bitstamp, Kraken, KuCoin | 10 seconds |
| Coinbase | 15 seconds |

A time below that is raised to it for accounts at that exchange.

An exchange or an account can have times of its own.
[Settings of an exchange or an account]({% link settings/own.md %}) describes that, and
[The store's settings]({% link settings/store.md %}) has every field of the page.

## When the exchange reports a deposit by itself

Some exchanges can tell the server about a deposit the moment it arrives. This only makes the
server read the account sooner. It credits nothing: the deposit history stays what a payment is
taken from.

### A push connection

Where the exchange has one, the server keeps a push connection to the exchange open while an
invoice waits on the account, and closes it when nothing waits there. A message on it makes the
server read the deposit history at once.

- The column "Push" of the table in [What the API key needs]({% link accounts/keys.md %}) says
  which exchanges have a push connection, and which right the key needs for it.
- There is no push at Bybit, Coinbase and Bitstamp, on OKX TR and on Gate TR. Payments there are
  found by the timed read.
- The **Overview** page shows the connection of each account: "Connected", "Not connected" ("The
  server keeps trying to connect."), "Ended" with the number of times in a row and the time of the
  next try, "Not started" ("No connection could be set up for this account."), "Off while the
  account's key can't be used.", or "Not open: it is kept only while an invoice waits on the
  account."

A push connection that fails costs nothing but time. The page says so itself: "With or without
it, the deposits of an account whose key works are read on a timer while an invoice waits there."

### A webhook

WhiteBIT has no push connection but can call your server about a deposit. The account's page has
the section **Messages from the exchange** for it, with the address WhiteBIT has to call.
[The page of an account]({% link accounts/account-page.md %}) describes the section.

A call has to carry a valid signature, and like a push message it only makes the server read the
account sooner. WhiteBIT calls HTTPS addresses on port 443 only, so the server has to be reachable
there.

## Which invoice a deposit goes to

Every deposit a read returns is held against the invoices that used the account for that asset.

1. **An invoice held the account when the deposit arrived.**
   - With one invoice per account, the deposit goes to that invoice, whatever its amount.
   - Where payments are told apart by the amount, it goes to the invoice whose amount it carries.
     A deposit that is short by no more than the store's payment tolerance goes to the only
     invoice it can belong to.
2. **Nobody held the account.** The deposit goes to the invoice that held it last, as long as
   BTCPay Server still watches that invoice. This is a late payment, described below.
3. **Neither.** No invoice is credited. The deposit waits on the Deposits page under "To decide",
   with the reason. The same happens when more than one invoice could be meant.

[Two ways to tell payments apart]({% link payments/modes.md %}) explains what "held" means, and
[The Deposits page]({% link payments/deposits.md %}) lists every reason a deposit can wait.

## When the payment counts

The payment is written on the invoice as soon as the exchange reports the deposit and the deposit
has its invoice. It counts as settled only when the exchange calls the deposit final.

| The exchange says | Shown as | The payment on the invoice |
| --- | --- | --- |
| It has seen the deposit and not credited it yet | "Not credited by the exchange yet" | Recorded, not settled |
| It has credited the deposit, but not for good | "Credited, not final yet" | Recorded, not settled |
| It holds the deposit until the account's owner acts | "Held by the exchange" | Recorded, not settled |
| The deposit is final | "Received" | Settled |
| It rejected or returned the deposit | "Rejected or returned" | Does not count |

BTCPay Server's own rules then decide the invoice: it marks the invoice as paid when its payments
cover the price, and as settled once those payments are settled.

How many confirmations an exchange waits for before it credits a deposit is the exchange's
matter. Where the exchange reports the number, the page of an account's assets shows it as
"Confirmations before it is credited".
[The assets and networks of an account]({% link accounts/account-assets.md %}) describes that
page.

### A deposit the exchange holds

An exchange can hold a deposit until you tell it something, for example who sent it. The invoice's
log then gets a note:

"ExchangePay: Bitstamp is holding deposit 4471 (25 USDT) until the account owner acts. Sign in to
Bitstamp and complete what it asks for (for example a travel-rule form). The payment stays pending
until then."

Sign in at the exchange and do what it asks. The payment settles by itself once the exchange calls
the deposit final.

### How long the server keeps asking

The exchange's answer about a deposit can change after the invoice has its payment. The server
keeps asking about such a deposit:

- with every read of the account for an invoice that can still be paid there;
- afterwards about every 10 minutes, during the 14 days after it first read the deposit, as long
  as the exchange dates the deposit within the last 30 days and a key of the account works.

After that, **Read this deposit again** on the deposit's page asks on request.

A payment that has settled stays settled when the exchange later repeats an older answer. It stops
counting only when the exchange says it rejected or returned the deposit.

## Late payments

A payer can send after the invoice has expired, or just before.

1. **During the time the account is still kept.** After an invoice expired, its account stays
   held for it for the time set in **Keep the account after an invoice expired**, 10 minutes
   unless you change it. What arrives then is counted for the invoice like any payment.
2. **After the account was given back.** While BTCPay Server still watches the invoice and no
   other invoice holds the account, the deposit goes to the invoice that held the account last.
   The payment is marked "Arrived late" on the invoice's page, and its reason reads: "The address
   was not held by any invoice; credited to the invoice that held it last."
3. **After BTCPay Server stopped watching the invoice.** No invoice is credited. The deposit waits
   under "To decide" with the reason "The invoice that held this address last is no longer
   watched.", if the account is read at that time at all.

{: .important }
With one invoice per account, a deposit that arrives while **another** invoice holds the account
is counted for that other invoice, because whatever arrives on a held account goes to the invoice
that holds it. The two times "Keep the account after an invoice expired" and "Keep the account
after an invoice was paid" are there to keep a slow payment away from the next invoice.

BTCPay Server does not reopen an expired invoice. It stays expired and shows the payment as paid
late, or as paid partly when the payments do not cover the price. To accept the order anyway, use
"Mark as settled" on the invoice's page.

## Too little, too much

**With one invoice per account** every deposit is counted, so nothing special happens:

- Too little leaves the invoice partly paid. The payer can send the rest to the same address until
  the invoice expires. BTCPay Server treats an invoice as paid when it is short by no more than
  the store's payment tolerance.
- Too much is credited whole. The plugin gives nothing back; a refund is yours to make.

**Where payments are told apart by the amount** the amount is what finds the invoice:

- A deposit of exactly the amount shown goes to the invoice.
- A deposit that is short by no more than the store's payment tolerance still goes to it.
- Any other amount, higher or lower, is credited to no invoice by itself and waits under "To
  decide". You can credit it to the invoice by hand.
- When a payment leaves such an invoice partly paid, the payer is asked for the rest as a new
  amount. The invoice's log says "USDT-EXCHANGEPAY: partly paid. The payer is now asked for 12.5
  USDT." If no account is free for the rest, it says "USDT-EXCHANGEPAY: a payment left the invoice
  partly paid and no account was free for the amount still due. The payer has to pick the network
  again." The checkout then tells the payer not to send to the address shown before.

## When the exchange cannot be reached

A read that fails loses nothing. The deposit is still in the exchange's history, and the next read
that works finds it: every read reaches back to the start of the oldest invoice that can still be
paid on the account.

- After a failed read the account is left alone for a while: at least 30 seconds at first, longer
  after each further failure, up to 15 minutes. The first read that works ends the pause.
- The **Overview** page shows the exchange's answer in the column "Last problem" of the account,
  with its time. [When the exchange says no]({% link accounts/errors.md %}) explains these
  answers.
- When the exchange refuses the key itself, the account is not read any more and no new invoice is
  sent to it, until you save its key again.
- After a restart of the server every account that something waits on is read at once.

While an account cannot be read, the payer's checkout stays as it is. A payment that arrived in
that time shows on the invoice as soon as a read works again. If the invoice expires in the
meantime, the time the exchange gives for the deposit decides: a deposit dated while the invoice
still held the account goes to that invoice like any payment, and a later one follows the rules
for late payments above.

## Other things that arrive in an account

Not everything in an account's deposit history is a customer's payment. The server sets some
deposits apart by itself:

- A deposit that carries the transaction of a withdrawal the plugin sent itself is credited to no
  invoice. Its reason reads "This is a withdrawal this plugin sent."
- Where the same exchange account is connected with two API keys, a deposit that already belongs
  to an invoice through one key is not credited again through the other.

Money you moved into the account yourself is not set apart. It is held against the invoices like
every other deposit. With one invoice per account, money that arrives while an invoice holds the
account is taken for a payment of that invoice, like everything else that arrives there, and
money that arrives after the account was given back, while BTCPay Server still watches the
invoice that held it last, is taken for a late payment of that invoice. Where payments are told
apart by the amount, it is taken for a payment only when its amount fits an invoice.
