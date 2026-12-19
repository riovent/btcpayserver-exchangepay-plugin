---
title: The Deposits page
parent: Taking payments
nav_order: 5
---

# The Deposits page
{: .no_toc }

The page **Deposits** shows what the server read from this store's exchange accounts. Most
deposits there need nothing from you: the rules matched them to an invoice. The page is for the
rest. In its own words: "A deposit that the rules could not match to one invoice waits here for
you: credit it to an invoice yourself, or set it aside when it is not a payment."

1. TOC
{:toc}

{% include picture.html file="deposits-to-decide.png" alt="The Deposits page with the list To decide open. Five buttons with counts stand at the top: To decide, Set aside, With an invoice, Waiting for their payment, Waiting for the exchange. Under the filters a table lists two deposits, 25 USDT on Shop till and 500 USDT on Online shop, with the columns First read, Account, Amount, Network, At the exchange, Why no invoice was credited and Actions with the link Decide. At the bottom the part A payment that is not listed, with the fields Account, Asset and Period and the button Read the account." caption="The Deposits page with two deposits to decide." %}

## The five lists

Five buttons at the top choose the list. Each shows how many deposits its list holds. The numbers
count whole lists, whatever the filters say.

| List | What is in it |
| --- | --- |
| **To decide** | Deposits no invoice was credited with, and that you have not set aside. These wait for you. |
| **Set aside** | Deposits you said are not payments. |
| **With an invoice** | Deposits that belong to an invoice of this store. |
| **Waiting for their payment** | "Deposits that belong to an invoice and are final at the exchange, while this server has no record of their payment on the invoice." |
| **Waiting for the exchange** | "Deposits that belong to an invoice, where what the invoice gets for them can still change: the exchange had not finished the deposit when it was last read, or the payment on record is not the one that the exchange's last answer calls for." |

A deposit is in exactly one of the first three lists. The two waiting lists are parts of the
third: "They are also counted under "With an invoice"."

Moving from one list to another keeps the filters.

## What "waits for you" means

The **Overview** page and the box "ExchangePay" on the store's dashboard count deposits that wait.
They mean these lists:

| What the Overview says | The list | Do you have to act? |
| --- | --- | --- |
| "2 deposit(s) wait for your decision" | To decide | Yes. Credit each one to an invoice, or set it aside. |
| "1 deposit(s) of an invoice wait for their payment" | Waiting for their payment | Usually not. The server writes the payment by itself for 14 days. |
| "1 deposit(s) of an invoice wait for an answer of the exchange" | Waiting for the exchange | Usually not. The server keeps asking the exchange for 14 days. |

The dashboard's line "Deposits that wait for your decision" counts the first list only.

For the two waiting lists the Overview says when the server has stopped by itself, for example:
"For 1 of them that time is over." Then open the deposit and use the button on its page, as
described under [A deposit's page](#a-deposits-page).

## The columns

Every list has these columns:

| Column | What it shows |
| --- | --- |
| **First read** | When the server first saw the deposit. The small clock beside the heading switches the date format. |
| **Account** | Your label of the account, and its exchange. |
| **Amount** | The amount and the asset, as the exchange gave them. |
| **Network** | The network, by the name the store gives it. "Gift card" for what a redeemed gift card held. "not reported" where the exchange did not say. |
| **At the exchange** | What the exchange said about the deposit when it was last read. See the states below. |
| **Actions** | **Decide** on the list "To decide", **Details** on the others. Both open the deposit's page. The list "Set aside" also has **Put back**. |

One or two more columns depend on the list:

| List | Column | What it shows |
| --- | --- | --- |
| To decide | **Why no invoice was credited** | The reason, in a sentence. The reasons are listed below. |
| Set aside | **Set aside** | When you set it aside. |
| With an invoice, and the two waiting lists | **Invoice** | The invoice, as a link, and how its payment stands. |
| The two waiting lists | **What the server does by itself** | Until when the server keeps trying, or why it does not. |

### The states at the exchange

| Mark | What it means |
| --- | --- |
| "Received" | The exchange counts the deposit as final. |
| "Credited, not final yet" | Credited to the account, but not final yet. |
| "Not credited by the exchange yet" | Seen by the exchange, not credited to the account yet. |
| "Held by the exchange" | Held by the exchange until the account's owner acts. Sign in at the exchange and do what it asks. |
| "Rejected or returned" | The amount does not belong to the account. |

The invoice's page uses the same five marks.

### How the payment stands

In the column **Invoice**, small marks follow the invoice's id:

| Mark | What it means |
| --- | --- |
| "by hand" | A person credited the deposit to this invoice. |
| "payment counts" | The payment is on the invoice and counts. |
| "payment does not count yet" | The payment is on the invoice, and the exchange has not finished the deposit. |
| "payment does not count" | The exchange rejected or returned the deposit. Nothing is credited. |
| "no payment on record" | The deposit belongs to the invoice, but the server has no record that its payment is on the invoice. |
| "payment not up to date" | The payment on record is not the one the exchange's last answer calls for. |

### What the server does by itself

On the two waiting lists this column says one of these:

| The column says | What it means |
| --- | --- |
| "Tries to write the payment until" and a date | The server keeps trying to write the missing payment until then. |
| "Asks the exchange about it until" and a date | The server keeps reading the account for this deposit until then. |
| "Makes no try of its own: ..." or "Makes no read for its sake: ..." | The server has stopped, for the reason named. |

The reasons it can name:

- "it first read the deposit 14 days ago or earlier": the server follows a deposit for 14 days.
- "the exchange dates the deposit more than 30 days back": the server's own reads for a deposit
  never reach back further.
- "no key of the account works": an account is not read without a working key.

Where an invoice can still be paid on the account, the sentence goes on: "Its reads of the account
for an invoice that can be paid there still try." or "... still ask about it."

## Filters and paging

Above the table are the filters:

| Field | What it narrows the list to |
| --- | --- |
| **Account** | The deposits of one exchange account. "Every account" is the first entry. |
| **Asset** | One asset. "Every asset" is the first entry. |
| **At the exchange** | One of the five states. "Every state" is the first entry. |
| **First read, from** and **First read, to** | The days on which the server first read the deposit. "The two days are whole days in this time zone:", followed by your browser's time zone. |
| **Find by id** | "The whole id of an invoice, or the exchange's id of a deposit". |

**Filter** applies them, and "Clear filters" removes them.

About **Find by id**: "An id is found only when it is entered whole and exactly; a transaction id
is not searched for." An id is looked for in the list that is open. When it is in another list,
the page says "A deposit with this id is listed under:" and links to that list.

What the page says when a filter cannot be used:

| The page says | What to do |
| --- | --- |
| "... is not a day, so the list is not narrowed by it. A day is written like 2026-01-31." | Write the day as year, month, day, or pick it from the calendar. |
| "The first day is after the last day, so no deposit can match." | Swap the two days. |
| "The text to search for is longer than any id, so the list is not searched for it." | Enter one id only. |
| "No deposit in this list matches the filters." | Look in another list, or press "Clear filters". |
| "The list ends before this page." | Press "Back to the first page". |

A list shows 50 deposits on a page, or 100, 250 or 500, the newest first. With filters the page
says how many fit: "Deposits in this list that match the filters: 12". On the lists "With an
invoice" and "Set aside" it says so only for a search by id. These two lists grow without end, so
without a search the page moves through them page by page.

A list is paged 10,000 rows back and one page further. On that last page it says, with 50
deposits on a page: "This list is paged through its newest 10050 rows. Narrow it with the filters
to see older ones."

## A deposit's page

**Decide** or **Details** opens the page of one deposit, titled "Deposit of 25 USDT".

{% include picture.html file="deposit-page.png" alt="The page of a deposit of 25 USDT that waits for a decision. A table of facts lists Amount, Account, Network, At the exchange with the words Received: the exchange counts it as final, the exchange's time, First read here, Last read here, the exchange's deposit id, Transaction with the link Open in the block explorer, and Paid to. Under it the reason why no invoice was credited, the heading Credit it to an invoice with a table that holds one expired invoice and the link Choose, the field Another invoice: its id with the button Continue, then the headings Ask the exchange again with the button Read this deposit again and Not a payment with the button Set aside." caption="The page of a deposit that waits for a decision." %}

### The facts

| Row | What it shows |
| --- | --- |
| **Amount** | The amount and the asset. |
| **Account** | Your label and the exchange. "(this store no longer has the account)" where the account was deleted. |
| **Network** | The network. "The exchange did not report it." where it did not. "None: a gift card is redeemed inside the exchange." for a gift card. |
| **At the exchange** | The state in a sentence, such as "Received: the exchange counts it as final.", then "The exchange's own word for it:" with the exchange's status, and "A transfer inside the exchange, not a transaction on a network." where that is so. |
| **The exchange's time** | The time the exchange gives for the deposit. |
| **First read here** | When the server first saw it. |
| **Last read here** | When the exchange last returned it. For a deposit the exchange has finished, this time is written at most every 60 minutes while nothing about the deposit changes. |
| **The exchange's deposit id** | The id the exchange gave the deposit. A gift card has the row **Gift card** instead, with the link "Open the card's entry". |
| **Transaction** | The transaction id, with "Open in the block explorer" where a block explorer is known for the network. |
| **Paid to** | The address, and "Memo or tag:" where the deposit carried one. |
| **Settlement** | "Counted for settlement:" and an amount, where the deposit was counted for [settlement]({% link settlement/index.md %}). |
| **Sender, as the exchange reports it** | The sender, where the exchange names one. |

### A deposit with an invoice

Under the facts the page says whose the deposit is, with a link to the invoice:

| The page says | What it means |
| --- | --- |
| "This deposit was credited to invoice ..." | The rules matched it, and its payment counts. |
| "This deposit came after its invoice had ended and was credited to invoice ..." | A late payment. |
| "A person credited this deposit to invoice ..." | It was credited by hand. |
| "This deposit belongs to invoice ..." (also "A person gave this deposit to invoice ...", "This deposit came after its invoice had ended and belongs to invoice ...") | The deposit has its invoice, but its payment does not count, or not yet. A sentence under it says which. |

The sentences that can follow:

- "Its payment is on the invoice and does not count yet: the exchange had not finished the deposit
  when it was last read."
- "Its payment does not count, because the exchange rejected or returned the deposit. Nothing is
  credited."
- "When the deposit was last read, the exchange no longer reported it as final. The payment stays
  counted unless the exchange rejects or returns the deposit."
- "What the exchange said last about the deposit calls for another payment than the one this
  server has on record for the invoice: the payment was not brought up to date, or that could not
  be noted on the deposit. Every read of the account that returns the deposit tries to bring the
  payment up to date."

Where the rules matched the deposit, their reason stands there too, for example "The address was
held by the invoice." or "The amount matches the invoice."

For a deposit the exchange has not finished, the page also says how long the server keeps asking:
"The server asks the exchange about this deposit by itself, about every 10 minutes, until" and a
date. When it has stopped, the page names the reason.

### A payment that is missing

A box appears when the deposit has its invoice but the payment is not on record: "This server has
no record that its payment is on the invoice: writing it is under way, failed, was interrupted or
was refused, or the payment was written and that could not be noted here."

- If the exchange has finished the deposit, the server tries to write the payment by itself:
  "about every 10 minutes at first, less often after tries that failed", during the 14 days after
  it first read the deposit. The button **Write the payment now** does it at once, at any time. It
  is "Safe to press more than once: a payment that is already on the invoice is found, not written
  again."
- If the exchange has not finished the deposit, there is no button: "its payment is not written
  from what is stored. A read of the account that returns the deposit writes it, with what the
  exchange says then." Use **Read this deposit again**.

What **Write the payment now** answers:

| The page says | What happened |
| --- | --- |
| "The payment of 25 USDT was written to invoice ..." | Done. |
| "Invoice ... had the payment of this deposit already; only the deposit's note of it was missing, and that is written now. The payment itself was not changed." | Done. Nothing was written twice. |
| "Invoice ... already has the payment of this deposit. Nothing was written again." | Nothing was missing. |
| "The deposit was noted on invoice ... as a payment that does not count, because the exchange rejected or returned it. Nothing was credited." | The exchange rejected the deposit. |
| "Invoice ... can't take the payment: it no longer exists, or it can no longer be paid with USDT through ExchangePay. Nothing was written." | The invoice no longer exists, or it can no longer be paid with the asset through ExchangePay. |
| "BTCPay Server already has a payment for this deposit on another invoice, so nothing was written to invoice ..." | The payment exists elsewhere. |
| "Writing the payment to invoice ... ended in an error on this server, so it is not certain whether the invoice has it. Trying again is safe: a payment that is on the invoice is found, not written a second time. The server's log says what went wrong." | Try again, and look at the server's log. |

### Ask the exchange again

What the page shows is what the exchange said when the deposit was last read. **Read this deposit
again** asks the exchange at once.

- For a deposit with an invoice: "When the exchange returns the deposit, the server writes the
  invoice's payment or brings it in line with what the exchange says."
- For a deposit without one: "The server does not read an account for the sake of a deposit that
  no invoice owns: this one is read again only when the account is read for another reason and
  that read reaches back to it, or when you ask for it here."

The button is offered for a deposit without an invoice, and for a deposit of the list "Waiting
for the exchange". The store must still have the deposit's account, with a working key. It is not
offered for what a gift card held, because the exchange reported no deposit for a card.

| The page says | What it means |
| --- | --- |
| "The deposit was read again from ..." | The page now shows the exchange's latest answer. |
| "... did not return this deposit, so this read changed nothing about it." | The exchange's history no longer returned it. |
| "... did not answer in time, so nothing about this deposit changed. Try again in a moment." | The exchange was slow. |
| "... could not be read:" and the exchange's answer | The read failed. [When the exchange says no]({% link accounts/errors.md %}) explains such answers. |
| "The exchange can't be asked: this store has no account with a working key for this deposit." | Save a working key on the account first. |
| "The deposit was read again, and the usual rules credited it to invoice ..." | The read gave the deposit its invoice. |

## Why no invoice was credited

A deposit under "To decide" carries its reason, in the list and on its page.

| The reason | What it means |
| --- | --- |
| "No invoice that is open or still watched has used this account for this asset." | The deposit arrived on an account that no open or watched invoice has used for that asset. |
| "The invoice that held this address last is no longer watched." | A payment that came too late: BTCPay Server no longer watches the invoice it was meant for. |
| "No open or recent invoice fits this deposit." | Invoices used the account, but none fits. Where payments are told apart by the amount, this is a deposit with an amount no invoice asked for. |
| "The amount is close to more than one open invoice." | The amount is a little less than several invoices asked for, inside the store's payment tolerance of each. |
| "More than one invoice claims this deposit." | Several invoices could be meant, and the rules do not guess. |
| "The exchange did not report the network and more than one invoice is waiting on this account." | Several invoices wait on the account, and without the network the rules cannot tell which one is meant. |
| "The exchange reports no amount for this deposit." | The exchange returned the deposit without an amount. |
| "This exchange account is connected with another API key as well, and through that key this deposit already belongs to an invoice. One deposit pays one invoice." | The same deposit was read through two keys. It is not credited twice. |
| "This is a withdrawal this plugin sent." | The deposit has the transaction id of a withdrawal the plugin sent. It is your own money arriving, not a payer's. |
| "A gift card was redeemed into this account for invoice ... at about the time of this deposit, and the card's money is credited there. The exchange does not say whether this deposit is that money once more or a payment of its own, so it waits for a person." | Look at the account at the exchange. If the deposit is the card's money, set it aside. |
| "Redeemed from a ... at the checkout of invoice ..., which does not take USDT." | A gift card held an asset the invoice does not take. The money is in your account. |
| "Crediting it to an invoice by hand failed, so it waits for a decision again." | BTCPay Server did not take the payment for the invoice you chose. |

## Crediting a deposit to an invoice

Open the deposit and go to **Credit it to an invoice**.

### What it does

"Crediting adds this deposit to the invoice's payments in full. You see the invoice once more
before anything is written, and it can't be taken back afterwards."

- The whole deposit goes to one invoice. It cannot be split.
- It "is counted at the rate that invoice has" for the asset.
- The payment is marked "Assigned by hand" on the invoice's page, and the invoice's log gets the
  line "Deposit ... was assigned to this invoice by hand."
- It cannot be taken back or moved to another invoice.

{: .warning }
Crediting by hand cannot be undone.

### Step 1: choose the invoice

The page offers "Invoices of this store that asked for USDT in the seven days before this deposit
arrived:", the newest first, at most ten. Each row shows:

| Column | What it shows |
| --- | --- |
| **Invoice** | The invoice's id. |
| **Status** | "Waiting for payment", "Paid, not settled yet", "Settled", "Expired" or "Invalid". |
| **Price** | The invoice's price in its own currency. |
| **Asked for USDT** | When the invoice asked for the asset. |
| **Where it was to be paid** | The network, "asked to send 25.01 USDT" where the invoice asked for an exact amount, and "on this account" or "on another account". |

**Choose** takes the invoice of that row. For an invoice that is not listed, type its id into
**Another invoice: its id** and press **Continue**. Where the page lists no invoice, the field is
labelled **The invoice's id**. Copy the id from the invoice's page.

### Step 2: confirm

The next page is titled "Credit the deposit to invoice ...?". It shows the deposit and, under it,
the invoice, and says what will happen, depending on where the invoice stands:

| The invoice is | What the page says |
| --- | --- |
| Waiting for payment | "The invoice still waits for payment, so this deposit counts like any other payment: BTCPay Server marks the invoice as paid when its payments cover the price." |
| Paid, not settled yet | "The invoice is already paid in full. This deposit is added on top of that, so the invoice will show as paid over." |
| Settled | "The invoice is already settled. This deposit is added to its payments, and the invoice stays settled." |
| Expired | "The invoice has expired, and BTCPay Server does not reopen an expired invoice: it stays expired and shows the payment as paid late, or as paid partly when the payments don't cover the price. To accept the order anyway, use "Mark as settled" on the invoice's page afterwards." |
| Invalid | "The invoice is marked invalid, and a payment does not change that: the deposit is added to its payments and the invoice stays invalid. To accept the order anyway, use "Mark as settled" on the invoice's page afterwards." |

Under it: "The whole deposit goes to this one invoice and is counted at the rate that invoice has
for USDT. It can't be taken back or moved to another invoice afterwards."

**Credit the deposit to this invoice** writes it. **Back, without crediting** changes nothing.

{% include picture.html file="deposit-credit-confirm.png" alt="The page Credit the deposit to invoice. Two tables show the deposit, with amount, account, network, time and transaction, and the invoice, with id, status Expired, price and creation time. A yellow box says that BTCPay Server does not reopen an expired invoice and that the whole deposit goes to this one invoice. Under it the buttons Credit the deposit to this invoice and Back, without crediting." caption="The page that asks before a deposit is credited by hand." %}

After a success the page says "25 USDT was credited to invoice ...".

### What is refused

Only a deposit the exchange counts as final can be credited, and only one that no invoice has
yet.

| The page says | Why |
| --- | --- |
| "The exchange has not finished this deposit yet. It can be credited once the exchange counts it as final." | The deposit is not final. Wait, or press **Read this deposit again**. |
| "The exchange is holding this deposit until the account's owner acts. Sign in at the exchange and complete what it asks for; the deposit can be credited after that." | The exchange holds it. |
| "The exchange rejected or returned this deposit, so it can't be credited." | The money is not in the account. |
| "The deposit has no amount." | The exchange reported none. |
| "Choose an invoice from the list or enter its id." | No invoice was named. |
| "This store has no invoice with the id you entered. Copy the id from the invoice's page." | The id is wrong, or the invoice belongs to another store. |
| "Invoice ... can't be paid with USDT through ExchangePay, so this deposit can't be credited to it." | The invoice does not offer the deposit's asset through the plugin. |
| "The deposit or the invoice is not as the page you confirmed showed it, so nothing was credited. This page shows both as they are now." | Something changed between the two pages. Read the page again and confirm again. |
| "The deposit was not credited: The exchange reports another amount for this deposit than the page you confirmed showed. Look at the deposit again." | The exchange corrected the amount in the meantime. |
| "The deposit was not credited: The deposit was credited to an invoice in the meantime." | A read or another person was faster. |
| "The deposit was not credited: This exchange account is connected with another API key as well, and through that key this deposit already belongs to an invoice. One deposit pays one invoice." | The deposit is already paid for an invoice through the other key. |
| "The deposit was not credited: A payment for this deposit already exists on another invoice." | BTCPay Server has the payment elsewhere. |
| "The deposit was not credited: Invoice ... can't take the payment: it no longer exists, or it can no longer be paid with USDT through ExchangePay." | BTCPay Server did not take the payment. The deposit waits for a decision again. |

Three more answers are warnings, not refusals. The deposit belongs to the invoice in each:

- "... belongs to invoice ... now, but its payment is not on record ...": the payment is made up
  for like every missing payment. See [A payment that is missing](#a-payment-that-is-missing).
- "... belongs to invoice ... now, but the exchange no longer reports it as final. Its payment
  waits on the invoice until the exchange has finished the deposit."
- "The exchange rejected or returned the deposit while it was being credited. It belongs to
  invoice ... now as a payment that does not count. Nothing was credited."

## Setting a deposit aside

Some deposits are not payments: "Money you moved into the account yourself, for instance."

Open the deposit and press **Set aside** under **Not a payment**. "Setting a deposit aside takes
it off the list of deposits to decide on; it stays stored, no invoice is credited, and you can put
it back." The page answers: "The deposit of 25 USDT was set aside. It stays listed under "Set
aside" and can be put back from there."

To undo it, press **Put back** in the list "Set aside", or **Put back among the deposits to decide
on** on the deposit's page. The page answers: "The deposit of 25 USDT waits for a decision again."

Only a deposit without an invoice can be set aside. Otherwise the page says "Nothing was changed:
the deposit belongs to invoice ...".

## A payment that is not listed

The server does not watch your accounts all the time. The section **A payment that is not listed**
at the foot of the page says when it reads:

"The server reads an account whose key works while an invoice waits for a payment there, for as
long as BTCPay Server keeps watching that invoice afterwards, and, for up to 14 days after it
first read the deposit, while the payment of a deposit that belongs to an invoice can still
change. A payment that arrived at another time is not known here until the account is read for
that time."

To read an account for such a time:

1. Choose the **Account**. Accounts with a working key are offered, disabled ones too.
2. Choose the **Asset**.
3. Choose the **Period**: "The last 24 hours", "The last 3 days", "The last 7 days" or "The last
   30 days".
4. Press **Read the account**.

"What the read finds is handled like every other read: a deposit without an invoice that the rules
can match to one invoice goes to that invoice, and one they cannot match waits under "To decide"
unless you set it aside."

| The page says | What it means |
| --- | --- |
| "... was read for USDT over the last 7 days. Deposits found: 3. New here: 1. Matched to an invoice by the usual rules: 0." | The read worked. A new deposit that matched no invoice is now under "To decide". |
| "... reports no USDT deposit in the last 7 days." | The exchange returned nothing for that time. |
| "... did not answer in time, so the list may be incomplete. Try again, or choose a shorter period." | The exchange was slow. |
| "... can't be read: its key does not work. Check the key on the account's page first." | Save a working key first. |
| "... could not be read:" and the exchange's answer | The read failed. |
| "Choose the account, the asset and the period to read." | One of the three was missing. |

In place of the form the page can say "No account of this store can be read: none is connected, or
no key works." or "This store accepts no asset through ExchangePay yet, so no invoice could take a
payment."
