---
title: Two ways to tell payments apart
parent: Taking payments
nav_order: 1
---

# Two ways to tell payments apart
{: .no_toc }

An exchange gives an account one deposit address per asset and network. Two payers who pay USDT on
Tron to the same account send to the same address. So the server needs a way to know which invoice
a deposit was meant for. The plugin has two, and the store chooses one.

1. TOC
{:toc}

## Where the choice is made

Open **Settings** in the plugin's menu. The first section, **Telling payments apart**, has the two
choices:

- **One invoice per account (recommended)**. This is the default.
- **Many invoices per account, told apart by the amount**.

{% include picture.html file="settings-telling-apart.png" alt="The Settings page with the section Telling payments apart. The first choice, One invoice per account (recommended), is selected; under it is the second choice, Many invoices per account, told apart by the amount, each with its explanation." caption="The two choices on the Settings page." %}

This page explains what the two do. [The store's settings]({% link settings/store.md %}) goes
through every field of the Settings page.

## One invoice per account

An invoice **holds** an account for the asset its payer chose, until the invoice ends. While it
holds the account, no other invoice is sent there for the same asset. Whatever arrives on the
account for that asset in that time is counted for the invoice.

What follows from that:

- **Any amount is counted.** The payer can pay in more than one transfer, pay too little or pay
  too much. Every deposit goes to the invoice, and BTCPay Server's own rules decide when the
  invoice is paid.
- **An invoice without a fixed amount works.** The checkout then says "Send any amount of USDT to
  this address."
- **One account takes one invoice at a time** for an asset. The store can take as many invoices at
  the same time as it has accounts that offer the asset. The Settings page counts them for you:
  "Accounts of this store that take payments right now: 3. No more invoices than that can wait for
  the same asset at the same time, and an invoice nobody pays holds its account until it has
  expired and the time after expiry set below has passed."

An account is held from the moment its address is shown, not from the moment the invoice is
created. An invoice whose payer never picks the asset holds nothing.

## Many invoices per account, told apart by the amount

Invoices that wait on the same account at the same time are each asked for a slightly different
amount, and a deposit belongs to the invoice whose amount it carries.

The difference is one **step** for each further invoice. A step is the smallest unit the amount is
shown in for that asset: 0.01 for USDT, 0.0000001 for BTC. The first payer is asked for the plain
amount, the next for one step more, and so on.

The plugin uses every account at the plain amount before it adds a step. An example with two
accounts and three invoices of 25 USDT that wait at the same time:

| Invoice | Account | The payer is asked for |
| --- | --- | --- |
| First | Account 1 | 25.00 USDT |
| Second | Account 2 | 25.00 USDT |
| Third | Account 1 | 25.01 USDT |

Invoices for different amounts do not get in each other's way: one for 25 USDT and one for 40 USDT
can wait on the same account, each at its plain amount.

What follows from that:

- **The payer has to send the amount shown, to the last digit.** The checkout says so:
  "Exactly this amount must arrive, to the last digit. Add any sending fee on top."
- **A deposit with another amount is credited to no invoice by itself.** It waits on the page
  **Deposits**, where you can credit it to an invoice yourself. This also happens when the payer's
  wallet or exchange takes its fee out of the amount it sends.
- **A deposit that is short by no more than the store's payment tolerance still counts.** The
  payment tolerance is a setting of the store in BTCPay Server.
- **The extra steps are not an overpayment.** A payer who was asked for 25.01 USDT and sent it has
  paid the invoice exactly.
- **An invoice without a fixed amount can't be paid this way.** Such an invoice cannot be paid
  with the asset, and its log names the reason: "USDT can't be used for an invoice without a fixed
  amount."

How far the steps go is limited by the field **Invoices per account and asset, when payments are
told apart by the amount** under **Times and limits**. It is 50 unless you change it, and can be 1
to 1000. It caps how much more than the invoice's amount a payer can be asked for: with 50 and
USDT, at most 0.49 USDT more. The field has no effect with one invoice per account.

## Which one to choose

| | One invoice per account | Told apart by the amount |
| --- | --- | --- |
| Invoices that can wait for one asset at the same time | As many as the store has accounts that offer the asset | Many on each account |
| The payer may send any amount | Yes | No, exactly the amount shown |
| Paying in more than one transfer | Yes | No |
| The sender's service takes its fee out of the amount | What arrives is counted, and the invoice can stay partly paid | The deposit matches no invoice and waits for you |
| Invoices without a fixed amount | Yes | No |
| What you do by hand | Nothing in the usual case | Credit every deposit with a wrong amount yourself |

The Settings page marks one invoice per account as recommended. Telling payments apart by the
amount lets more invoices wait at the same time than the store has accounts, and a deposit whose
amount fits no invoice then waits for you on the Deposits page.

## What each needs from the exchange

Both ways read the account's deposit history with the account's key and need nothing else from the
exchange.

One choice needs more: holding an asset on one network only. Holding it on every network "works
with every exchange", in the words of the Settings page. Both are described next.

## What one invoice holds

The section **What one invoice holds** decides how much of an account an invoice keeps busy.

- **The asset on every network (works with every exchange)**. This is the default. "While an
  invoice waits for an asset on an account, no other invoice is sent to that account for the same
  asset, whatever the network."
- **The asset on one network**. "Two invoices can wait on one account for the same asset when
  their payers chose different networks." One account can then take a USDT invoice on Tron and
  another on Ethereum at the same time.

The second choice is only safe where the exchange says on which network every deposit arrived.
The Settings page names the exchanges where that is so; in version
{{ site.data.version.plugin }} it is Binance alone. On accounts at other exchanges an invoice
keeps holding the asset on every network, whatever is chosen here. The page also says to which of
your accounts the choice applies, or: "None of your accounts that take payments is at such an
exchange, so this choice changes nothing right now."

## Which account a new invoice gets

The section **Which account a new invoice gets** has two choices:

- **The first free account in my order**. This is the default. "The order is the one of the list
  under Accounts." [The list of accounts]({% link accounts/list.md %}) says how to change the
  order.
- **The account that was unused the longest**. "Spreads payments over all accounts and leaves the
  longest pause before an address is shown to a payer again."

Only accounts that can take the payment are considered: accounts that receive payments, are
enabled, have a key the exchange accepts, and offer the asset on the network the payer picked. A
main account is never among them.

## How long an account is held

An account is not free the moment its invoice ends, because a payment may still be on its way.
Two fields under **Times and limits** say how long it stays held:

| Field | Unless you change it | What it does |
| --- | --- | --- |
| **Keep the account after an invoice expired** | 10 minutes | "A payment that was sent just before the invoice expired needs time to arrive. The account stays held for the invoice this long after it expired or was marked invalid, and what arrives in that time is counted for it." |
| **Keep the account after an invoice was paid** | 2 minutes | "A payer sometimes sends a second payment right after the first. For this long after an invoice was paid in full, what arrives on the account is still counted for that invoice and not for the next one." |

Both can be 0 to 1440 minutes. A longer time means the account is free for the next invoice
later.

A payment can also arrive after the account was given back. As long as BTCPay Server still watches
the invoice and no other invoice holds the account, the payment goes to the invoice that held the
account last. [How a payment is found]({% link payments/finding.md %}) describes these late
payments.

### When the payer changes their mind

A payer can pick another network, or go back and pick another asset, after an address was shown.
Once a payment has arrived on an account the invoice holds for an asset, the payer can no longer
move to another network of that asset, except back to an address the invoice still holds.

- With the default, **The asset on every network**, another network of the same asset stays on the
  same account where that account offers the network. The invoice keeps what it holds, and the
  checkout shows the account's address for the new network.
- In every other case the invoice gets a new address and holds something more: for another asset,
  for a network its account does not offer, and for another network where an invoice holds the
  asset on one network. In the words of the Settings page, the address "shown before stays held
  for the invoice as well, because a payment may already be on its way to it."

The field **Accounts one invoice may hold** caps how many of your accounts a single invoice can
keep busy this way. It is 3 unless you change it, and can be 1 to 20. "A payer who has used them
up is asked to pay to an address the invoice already showed."

## When no account is free

With one invoice per account this happens when every account that offers the asset is held by
another invoice. With the amount it happens when the steps are used up.

What the payer meets depends on the asset:

- **The asset is offered on several networks.** The payer picks a network and reads: "All accounts
  are busy for USDT right now. Please try again in a moment or pick another asset."
- **The asset is offered on one network only.** The payer is not asked for a network and gets no
  address to pay to for that asset. The reason is in the invoice's log.

What you see:

- The **Overview** page has the part **Accounts in use**. For each asset it says how many accounts
  are held, and which of the two a payer would meet now, for example: "No account is free for one
  more invoice: its payer is told that all accounts are busy when picking USDT." It goes on: "An
  account is free again a set time after the invoice that holds it is paid or ends; the settings
  say how long." A table names the invoices that hold each account.
- The server's log gets a line each time a payer found no free account.

{% include picture.html file="overview-accounts-in-use.png" alt="The part Accounts in use of the Overview page. It says that one invoice holds an account at a time, that 2 of 2 accounts are held for a USDT invoice and that no account is free for one more invoice. A table under it lists each account with the invoice that holds it. Under the table, USDC: the one account that takes it is free." caption="Accounts in use on the Overview, with every USDT account held." %}

What helps:

- Connect more accounts that offer the asset. [Adding an account]({% link accounts/adding.md %})
  says how.
- Shorten **Keep the account after an invoice expired**, or the time after which the store's
  invoices expire, so that an invoice nobody pays gives its account back sooner.

{: .note }
The same message appears when an account was free but could not give an address, for example
because the exchange did not answer. The account's last problem on the Overview then names the
cause.

## An account that two stores share

The same exchange account can be connected to more than one store of the server. An invoice of one
store that holds the account holds it for every store: the account is never given to two invoices
at the same time. On the Overview such an account reads "In use by another store".

## Changing the settings while invoices wait

The Settings page says how many invoices hold an account at the moment: "They keep the address and
the amount they were given; a change here applies to addresses handed out after you save."

An exchange or an account can have values of its own for some of these settings, in place of the
store's. [Settings of an exchange or an account]({% link settings/own.md %}) describes them.
