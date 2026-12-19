---
title: An account's assets and networks
parent: Exchange accounts
nav_order: 5
---

# An account's assets and networks
{: .no_toc }

"Assets" in the list of accounts, and "See its assets and networks" on the account's page, open
the list of everything the account lists at the exchange: each asset on each network, as it was
last read.

1. TOC
{:toc}

{% include picture.html file="account-assets.png" alt="The page Assets and networks of Online shop, an OKX account. Four lines, one for each asset on each network, with the columns Asset, Network, Deposits, Withdrawals, Contract address and In this store. The two lines of USDT read Payers can pay on it. The line of USDC on Solana reads Closed in the column Deposits and Not offered: The exchange takes no deposits on it now. The line of BTC reads Not offered: The store does not accept BTC, with the link Open its page." caption="What an account lists at the exchange." %}

## What the page is for

It answers the questions that come up when a payment method does not show in a checkout or a
transfer waits:

- Does the account take this asset on this network at all?
- Has the exchange closed deposits or withdrawals there for the moment?
- What is the smallest deposit the exchange credits, and how many confirmations does it wait for?
- What does a withdrawal cost on each network?
- Does the store offer this line to payers, and if not, why not?

Opening the page asks the exchange nothing. It shows what the server read last, and says when.
**Refresh** reads the account again and comes back to the same list.

## The summary

Above the list: how many assets on how many networks the account lists, how many lines that makes,
on how many of them payers of this store can pay now, and when the account was last read.

A note stands there when the account is not one payers are sent to:

- **The exchange refused this account's key**, so the account is not read any more and payers are
  not sent to it. The list is the one of its last read.
- **The account is switched off**, so payers are not sent to it. The list shows what it lists at
  the exchange all the same.
- **This is the store's main account.** Payers are never sent to it: it receives what the other
  accounts send on. A transfer can reach it on a network where its deposits are open.

## The columns

| Column | What it shows |
| --- | --- |
| **Asset** | The asset's code and its name in this store. Where the exchange calls it otherwise, its name and code at the exchange stand under it. |
| **Network** | The network's name in this store. Under it stand the network's id on this server, the exchange's code for it and, where the exchange has another name for it, that name. |
| **Deposits** | "Open" or "Closed", the smallest deposit the exchange credits, the confirmations before a deposit is credited, and whether a memo or tag is needed. |
| **Withdrawals** | "Open" or "Closed", the fee, the smallest and the largest withdrawal, and the decimals of an amount. |
| **Contract address** | The token's contract on that network, where the exchange reports it. Compare it when two networks or two tokens have similar names. |
| **In this store** | Only for an account payers are sent to: what the store does with the line. |

Every figure is what the exchange reported when the account was last read. A figure it did not
report is left out.

## "In this store"

A line either reads **"Payers can pay on it"** or **"Not offered"** with the reason:

| The reason | What it means and what to do |
| --- | --- |
| The exchange takes no deposits on it now. | The exchange closed deposits on this network. Nothing to do but wait; the line opens again by itself after a later read. |
| The store does not accept BTC. | Tick "Accept" for the asset on the [Assets page]({% link assets-and-networks/accepting.md %}). "Open its page" beside the sentence leads to the asset's page. |
| The store accepts USDT on other networks only. | The asset's page has "Only the networks ticked below". Tick this network there; "Open its page" leads to it. |
| The store's settings of USDT cannot be read, so no invoice can use it. Saving its page writes them again. | Open the asset's page with "Open its page" and save it. |
| The account lists this network under another code as well, and payers are sent through that one. | Nothing to do. The exchange lists one network twice, and the plugin uses one of the two. |
| The exchange gave no code for this network, so no address can be asked for. | Nothing can be done in the plugin. |
| A Lightning deposit is an invoice that expires, not an address, so it is not offered. | The plugin takes payments to addresses. Use BTCPay Server's own Lightning for Lightning payments. |

## Finding a line

The list is shown a page at a time: 50 lines, or 100, 250 or 500.

- **Search**: a part of a code, a name or a contract address.
- **Asset** and **Network**: one asset, one network.
- **Show**: every line; the lines payers can or cannot pay on; deposits open or closed;
  withdrawals open or closed; the lines that need a memo or tag.
- **Order**: by asset or by network.

A line of the account in the menu opens this list narrowed to its asset and its network.

## What is on the list and what is not

The list holds the assets this server has a payment method for. What else the exchange lists is
not kept. [More assets]({% link assets-and-networks/more-assets.md %}) says how an asset the plugin
does not know is added.

Some exchanges describe their assets one at a time. Their list holds the ones the exchange was
asked about: its usual ones and the ones the store has settings for. The page says so where it
applies, and "An asset that is not on the list" on the Assets page asks about another one.
