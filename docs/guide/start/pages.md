---
title: The plugin's pages
parent: Getting started
nav_order: 4
---

# The plugin's pages
{: .no_toc }

Where everything is in BTCPay Server once the plugin is installed.

1. TOC
{:toc}

## Who sees them

The plugin's pages belong to a store. They are for the people who may change that store's
settings. The pages for payouts are for the people who may manage the store's payouts. Somebody
without these rights sees none of what this page describes, and a payer only ever sees the
checkout.

## The eight pages

"ExchangePay" in the store's menu opens the Overview. Every page of the plugin has the same row of
links at its top:

| Page | What it is for | Read more |
| --- | --- | --- |
| **Overview** | What keeps the store from being paid, what waits for you, and how the accounts stand right now. | Below |
| **Accounts** | The store's exchange accounts: adding, ordering, editing, deleting. | [Exchange accounts]({% link accounts/index.md %}) |
| **Assets** | Which assets payers may use, and on which networks. | [Assets and networks]({% link assets-and-networks/index.md %}) |
| **Names** | What assets and networks are called in this store. | [Names]({% link assets-and-networks/names.md %}) |
| **Deposits** | Every deposit the plugin read, and the ones that wait for your decision. | [The Deposits page]({% link payments/deposits.md %}) |
| **Gift cards** | Every gift card payers entered, and what became of it. | [Gift cards]({% link payments/gift-cards.md %}) |
| **Settlement** | The sales and the transfers to the main account. | [The Settlement page]({% link settlement/page.md %}) |
| **Settings** | How the store's invoices share its accounts, and the settlement settings. | [Settings]({% link settings/index.md %}) |

{% include picture.html file="section-menu.png" alt="The row of links at the top of every page of the plugin: Overview, Accounts, Assets, Names, Deposits, Gift cards, Settlement, Settings." caption="The links at the top of every page of the plugin." %}

## The Overview page

The Overview answers three questions, from top to bottom.

{% include picture.html file="overview.png" alt="The Overview page of a store with five accounts. At the top a line about a deposit that waits for a decision, then the rates of the accepted assets, then the table of accounts with their status, and at the bottom which accounts are held by invoices." caption="The Overview of the example store." %}

### What keeps the store from being paid

When something stands between the store and a payment, a box at the top says what, and the link at
the end of its sentence leads to the page that mends it:

| The line says | What to do |
| --- | --- |
| No exchange account is connected yet. | "Connect an account": [add one]({% link accounts/adding.md %}). |
| None of the accounts can receive right now: they are disabled, or their key does not work. | "Look at the accounts": enable one, or enter a key that works. |
| No asset is accepted. | "Accept an asset" on the [Assets page]({% link assets-and-networks/accepting.md %}). |
| An asset is accepted, but none of the accounts that can receive takes it right now. | "Look at the accounts". A payer who picks the asset gets no address until an account takes it. |
| An asset is accepted, but every network it could be paid on is switched off for this store. | The link names the asset, for example "Choose the networks of USDT", and opens the asset's page. |
| The saved settings of an asset can't be read. | The link names the asset, for example "Open USDT". Open the asset and save it again. |
| BTCPay Server creates no invoice for this store right now. | The store has no payment method that is switched on. Accepting an asset here is enough; no wallet is needed. |

With none of these lines, a new invoice of the store can be paid through ExchangePay.

### What waits for you

**Deposits.** The page counts three kinds of deposit and links to each list:

- deposits that **wait for your decision**, because no invoice was credited with them. Credit each
  one to an invoice or set it aside;
- deposits of an invoice that **wait for their payment**: final at the exchange, and the server
  has no record of the payment on the invoice yet. The server writes it by itself, and the
  deposit's page offers it at any time;
- deposits of an invoice that **wait for an answer of the exchange**, because the exchange had not
  finished the deposit when it was last read. The newest of them are listed with what the server
  does about each by itself.

[The Deposits page]({% link payments/deposits.md %}) explains all three.

**Rates.** An invoice needs a rate for the asset its payer picks. The page names the store's
default currency and links to the store's rate rules. "Check the rates now" asks BTCPay Server for
the rate of every accepted asset the way a new invoice does and shows each answer, such as
"1 USDT = 0.92 EUR", or says which asset has no rate and why. After a check the button reads
"Check the rates again", as it does on the picture above. The page does not ask by itself, because
every check sends requests to the rate sources. [Rates]({% link rates.md %}) has the rest.

### How the accounts stand

A table lists every account with:

- its **status**: Enabled, Disabled, Key refused, or Key unreadable;
- when its **assets and networks** were last read;
- when its **deposits** were last read. An account's deposits are read while an invoice waits on
  it;
- its **push connection**, where the exchange has one: Connected, Not connected, Ended, Not
  started, or not open because no invoice waits on the account. A push connection only makes the
  server read an account sooner. With or without it, the deposits of an account whose key works
  are read on a timer while an invoice waits there;
- its **last problem**, in the exchange's own words, with its time.

Under it, **Accounts in use** says how the store's invoices share the accounts right now: which
mode the store uses, how many accounts are held by an invoice for each asset, whether one more
invoice would still get an account, and which invoice holds which account.
[The two ways to tell payments apart]({% link payments/modes.md %}) explains what "held" means.

## In BTCPay Server's own pages

The plugin also shows up in five places of BTCPay Server itself.

| Where | What is there |
| --- | --- |
| **The store's menu, part "Wallets"** | One line for each exchange account, with a light that says how the account stands. [The accounts in the menu]({% link accounts/menu.md %}) describes it. |
| **The store's menu, part "Plugins"** | The entry "ExchangePay", which opens the Overview. |
| **The store's dashboard** | A box "ExchangePay" with the number of exchange accounts, how many of them have a key the exchange refuses, and what waits for you: deposits, settlement runs, payout withdrawals and, only while one waits, gift cards. Each number is a link to its list. |
| **The dashboard's set-up guide** | A line "Connect an exchange account". It is ticked once the store has an account, and then a second line says how many things wait for you. |
| **The search of BTCPay Server** | The plugin's pages are found by their names and by words such as "API key", "Coins", "Unmatched", "Codes", "Convert" or "Withdrawals". |

{% include picture.html file="dashboard-box.png" alt="The box ExchangePay on the store's dashboard: five exchange accounts, one with a key the exchange refuses, one deposit that waits for a decision, no settlement run and no payout withdrawal that wait." caption="The box on the store's dashboard." width="640" %}

Three more places belong to an invoice and to money that leaves:

- **The checkout** of an invoice offers the accepted assets, and the gift card step where an
  account takes gift cards. [What the payer sees]({% link payments/checkout.md %}).
- **The invoice's page** lists the payments that arrived through ExchangePay, each with its
  account, its network and its transaction. [A payment on the invoice]({% link payments/invoice.md %}).
- **Payouts and Reports.** The store's payout pages can send a payout from an exchange account,
  and the page "Reports" has three reports of the plugin: "ExchangePay deposits", "ExchangePay
  settlement runs" and "ExchangePay payout withdrawals". [Payouts]({% link payouts/index.md %}).
