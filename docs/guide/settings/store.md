---
title: The store's settings
parent: Settings
nav_order: 1
---

# The store's settings
{: .no_toc }

The page **Settings** of the plugin is called "ExchangePay settings". Its upper form decides "How
this store's invoices share its exchange accounts." This page goes through that form from top to
bottom. The section "Settlement" further down the same page is a form of its own and has
[a page of its own]({% link settings/settlement.md %}).

1. TOC
{:toc}

{% include picture.html file="settings-store.png" alt="The top of the page ExchangePay settings: the button Save, and the sections Telling payments apart, What one invoice holds and Which account a new invoice gets, each with two choices and the first one chosen." caption="The upper form of the Settings page, as a new store has it." %}

## Opening and saving

Open the store's **ExchangePay** entry in the menu and choose **Settings**. Everybody who may
change the store's settings can open the page.

Change what you want and press **Save** at the top of the page. The page answers "The settings
were saved. They apply to every address handed out from now on."

While invoices hold an account, the page says so at the top of the form: "3 invoice(s) hold an
account right now. They keep the address and the amount they were given; a change here applies to
addresses handed out after you save." So a change never moves an invoice that is already open. It
holds its account the way the settings said when it got the account.

## Every setting at a glance

| Setting | Starts as | Values | Own value for an exchange or account |
| --- | --- | --- | --- |
| **Telling payments apart** | One invoice per account (recommended) | One of two ways | No |
| **What one invoice holds** | The asset on every network (works with every exchange) | One of two choices | Yes |
| **Which account a new invoice gets** | The first free account in my order | One of two choices | No |
| **Keep the account after an invoice expired** | 10 minutes | 0 to 1440 minutes | Yes |
| **Keep the account after an invoice was paid** | 2 minutes | 0 to 1440 minutes | Yes |
| **Accounts one invoice may hold** | 3 | 1 to 20 | No |
| **Invoices per account and asset, when payments are told apart by the amount** | 50 | 1 to 1000 | Yes |
| **Time between two reads of an account while an invoice waits** | 15 seconds | 5 to 600 seconds | Yes |
| **Time between two reads while the exchange reports deposits by itself** | 60 seconds | 15 to 3600 seconds | Yes |
| **Time between two reads for late payments** | 180 seconds | 30 to 3600 seconds | Yes |
| **Read an account's assets and networks again after** | 30 minutes | 5 to 1440 minutes | Yes |
| **Ask the exchange for a deposit address again after** | 360 minutes | 0 to 10080 minutes | Yes |

1440 minutes are one day, and 10080 minutes are seven days. All the numbers are whole numbers.
"Yes" in the last column means that all the store's accounts at one exchange, or one account, can
have another value: [An account's own settings]({% link settings/own.md %}).

## Telling payments apart

"An exchange gives an account one deposit address per asset and network, so the server needs a
way to know which invoice a deposit was meant for." This setting chooses the way. It is one choice
for the whole store.

| Choice | What it means |
| --- | --- |
| **One invoice per account (recommended)** | An invoice holds an account for the asset its payer chose until the invoice ends. Whatever arrives there in that time is counted for the invoice, so partial payments and overpayments work. The store can take as many invoices at the same time as it has accounts that offer the asset. |
| **Many invoices per account, told apart by the amount** | Invoices that wait on the same account at the same time are each asked for a slightly different amount, and a deposit belongs to the invoice whose amount it carries. The payer has to send exactly the amount shown. |

The first choice is the one a new store has.

With **one invoice per account**, a payer who comes while all accounts are held "is asked to try
again in a moment or to pick another asset". The page counts for you: "Accounts of this store that
take payments right now: 3. No more invoices than that can wait for the same asset at the same
time, and an invoice nobody pays holds its account until it has expired and the time after expiry
set below has passed. The server's log says each time a payer found no free account."

With **many invoices per account**, a deposit with another amount than the one asked for "is not
credited to any invoice by itself and waits under Deposits, where you can credit it to an invoice
yourself. A deposit that is short by no more than the store's payment tolerance still counts.
Invoices without a fixed amount can't be paid this way."

[The two ways to tell payments apart]({% link payments/modes.md %}) explains both in full and helps
you choose.

**When you change it:** new invoices are handled the new way. An invoice that already holds an
account keeps its address and its amount.

## What one invoice holds

This setting says how much of an account one waiting invoice keeps for itself.

| Choice | What it means |
| --- | --- |
| **The asset on every network (works with every exchange)** | While an invoice waits for an asset on an account, no other invoice is sent to that account for the same asset, whatever the network. |
| **The asset on one network** | Two invoices can wait on one account for the same asset when their payers chose different networks. |

The first choice is the one a new store has.

The second choice "is only safe where the exchange says on which network every deposit arrived."
The page names the exchanges where that is so: "Today that is: Binance." On accounts at other
exchanges "an invoice keeps holding the asset on every network, whatever is chosen here."

Under the choice the page says what it means for your store, in one of two lines:

- "Of your accounts this applies to:" and the names of those accounts.
- "None of your accounts that take payments is at such an exchange, so this choice changes nothing
  right now."

**When you change it:** with "The asset on one network", a store with accounts at such an exchange
can take more invoices for one asset at the same time, one for each network of each account. An
invoice that already holds an account keeps holding it the way it did.

## Which account a new invoice gets

When a payer has picked an asset and a network, the plugin chooses one of the accounts that are
free for it. This setting is the rule for that choice. It is one choice for the whole store,
because it is an order among the store's accounts.

| Choice | What it means |
| --- | --- |
| **The first free account in my order** | The order is the one of [the list under Accounts]({% link accounts/list.md %}). The account at the top is used whenever it is free. |
| **The account that was unused the longest** | Spreads payments over all accounts and leaves the longest pause before an address is shown to a payer again. |

The first choice is the one a new store has.

## Times and limits

{% include picture.html file="settings-times-and-limits.png" alt="The section Times and limits of the Settings page with its nine number fields, each with a help text under it and seven of them with their unit, minutes or seconds, filled with the values a new store has: 10, 2, 3, 50, 15, 60, 180, 30 and 360." caption="The section Times and limits with the values a new store has." %}

### Keep the account after an invoice expired

Minutes, 0 to 1440. A new store has 10.

"A payment that was sent just before the invoice expired needs time to arrive. The account stays
held for the invoice this long after it expired or was marked invalid, and what arrives in that
time is counted for it."

**When you change it:** "A longer time means the account is free for the next invoice later." A
shorter time frees the account for the next invoice sooner. With 0 no time is added after the
invoice expired.

### Keep the account after an invoice was paid

Minutes, 0 to 1440. A new store has 2.

"A payer sometimes sends a second payment right after the first. For this long after an invoice
was paid in full, what arrives on the account is still counted for that invoice and not for the
next one."

**When you change it:** a longer time keeps the account from the next invoice longer.

### Accounts one invoice may hold

1 to 20. A new store has 3. It is one number for the whole store, because it counts over all the
accounts one invoice holds.

"A payer who picks another asset after an address was shown gets a new address, and the one shown
before stays held for the invoice as well, because a payment may already be on its way to it. This
number caps how many of your accounts a single invoice can keep busy. A payer who has used them up
is asked to pay to an address the invoice already showed."

Where the payer chooses between several networks, the payer then reads: "This invoice can't switch
to another network any more. Please use an address it already showed, or ask the merchant for a
new invoice."

**When you change it:** a higher number lets one payer try more assets and networks, and lets one
invoice keep more of your accounts from other invoices. With 1 an invoice can hold one account
only.

### Invoices per account and asset, when payments are told apart by the amount

1 to 1000. A new store has 50.

"Invoices for the same amount that wait at the same time are kept apart by adding one more of the
asset's smallest shown unit for each: the first payer is asked for the plain amount, the next for a
little more. This number caps how far that goes, and so how much more than the invoice's amount a
payer can be asked for. It has no effect with one invoice per account."

**When you change it:** a higher number lets more invoices for the same amount wait on one account
at the same time, and lets the amount a payer is asked for move further from the invoice's amount.
When the steps are used up, the next payer gets no address for that asset until one is free.

### Time between two reads of an account while an invoice waits

Seconds, 5 to 600. A new store has 15.

While an invoice waits for a payment on an account, the server reads the account's deposits again
and again. This is the time between two reads. "A shorter time shows a payment sooner and asks the
exchange more often. The server never reads an account more often than its exchange allows. An
account whose exchange reports deposits by itself, and an account no invoice waits on, have times
of their own below."

The shortest time between two reads the plugin keeps for each exchange:

| Exchange | Never more often than every |
| --- | --- |
| Binance, Bitget, Bybit, Crypto.com Exchange, Gate, OKX, WhiteBIT | 5 seconds |
| Bitstamp, Kraken, KuCoin | 10 seconds |
| Coinbase | 15 seconds |

A shorter time in the settings changes nothing below these. The same holds for the two times that
follow.

Where the same exchange account is connected to several stores of the server, it is read at the
shortest time one of those stores asks for.

### Time between two reads while the exchange reports deposits by itself

Seconds, 15 to 3600. A new store has 60.

"Some exchanges tell the server about a deposit the moment it arrives. While an invoice waits on
such an account and the connection is up, the account is still read this often as a check."

The Overview shows for each account whether such a connection is up, in the column "Push
connection". While the connection is down, the account is read at the time of the setting before
this one. Bybit, Coinbase and Bitstamp accounts have no such connection, and a WhiteBIT account
hears of a deposit through a webhook call and not through a connection. For accounts at these four
exchanges this setting changes nothing.

**When you change it:** a longer time asks the exchange less often while the connection works. A
payment is still seen soon, because the exchange's message makes the server read the account
without waiting for this time.

### Time between two reads for late payments

Seconds, 30 to 3600. A new store has 180.

"While no invoice waits on an account and a payment for an invoice that ended can still arrive,
the account is read this often. An account that waits for nothing is not read at all."

**When you change it:** a shorter time shows a late payment sooner and asks the exchange more
often.

### Read an account's assets and networks again after

Minutes, 5 to 1440. A new store has 30.

"How old the assets, networks, fees and names an account reported may get before the server reads
them again by itself. It looks for old ones every 5 minutes."

So what the server knows about the networks of an enabled account whose key works can be this old,
plus up to 5 minutes, before the server starts to read it again. A network that the exchange
switched off in that time can still be offered to a payer until the next read. **Refresh** on the
account's page reads the account's assets and networks at once.

**When you change it:** a shorter time notices a change at the exchange sooner and asks the
exchange more often. This is the only setting of this page that also does something for a main
account.

### Ask the exchange for a deposit address again after

Minutes, 0 to 10080. A new store has 360, which is six hours.

"A deposit address read from the exchange is shown to payers for this long before the exchange is
asked again. With 0 the exchange is asked for every new invoice, which makes showing an address
slower."

**When you change it:** a longer time shows an address to a payer faster and asks the exchange
less often. With a shorter time the address a payer sees was read from the exchange more recently.

## Other values for an exchange or an account

The last section of the upper form has no field. It says: "What is set on this page holds for the
whole store. An exchange, and a single account, can have a value of its own for most of it: how
long an account is kept for an invoice, how often it is read, what it sells and how much, and what
it sends to the main account. An account's value comes first, then its exchange's, then the
store's."

Under it stands how many there are now, "No exchange and no account has a value of its own now."
or "Values of their own now: 1 exchange(s), 2 account(s).", and the button **Settings per exchange
and account**. [An account's own settings]({% link settings/own.md %}) describes the pages behind
that button.

## When the form is not saved

Nothing is saved while one value cannot be used. The page shows the form again with what you typed
and says what is wrong:

| What the page says | What to do |
| --- | --- |
| Choose how payments are told apart. | Choose one of the two ways under "Telling payments apart". |
| Choose what one invoice holds. | Choose one of the two choices. |
| Choose which account a new invoice gets. | Choose one of the two choices. |
| Enter a whole number for … | The field named is empty or holds something that is not a whole number. |
| The grace time must be between 0 and 1440 minutes. | "Keep the account after an invoice expired" is out of its range. |
| The cooldown must be between 0 and 1440 minutes. | "Keep the account after an invoice was paid" is out of its range. |
| The number of reservations per invoice must be between 1 and 20. | "Accounts one invoice may hold" is out of its range. |
| The number of amount slots must be between 1 and 1000. | "Invoices per account and asset, when payments are told apart by the amount" is out of its range. |
| The read interval must be between 5 and 600 seconds. | "Time between two reads of an account while an invoice waits" is out of its range. |
| The time between two reads while the exchange reports deposits by itself must be between 15 and 3600 seconds. | Enter a number in that range. |
| The time between two reads for late payments must be between 30 and 3600 seconds. | Enter a number in that range. |
| The time after which assets and networks are read again must be between 5 and 1440 minutes. | Enter a number in that range. |
| The time after which a deposit address is asked for again must be between 0 and 10080 minutes. | Enter a number in that range. |

## At the bottom of the page

Under the upper form follows the section "Settlement":
[Settlement settings]({% link settings/settlement.md %}).

A person who may change the server's settings sees one more section at the very bottom, "Remove
the plugin", with the button **Remove ExchangePay from this server**.
[Removing the plugin]({% link removing.md %}) describes it.
