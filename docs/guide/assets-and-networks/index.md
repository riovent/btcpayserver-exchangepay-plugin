---
title: Assets and networks
nav_order: 4
---

# Assets and networks

An **asset** is what a payer pays with: USDT, USDC, BTC and so on. A **network** is the way it
travels: USDT on Tron is not USDT on Ethereum, and an exchange has a separate deposit address for
each.

The store decides which assets its payers may use, and can limit the networks of each. The
exchange accounts decide what is possible at all: an asset can be paid with on the networks on
which an account of the store takes deposits of it.

- [Accepting assets]({% link assets-and-networks/accepting.md %}): the Assets page.
- [The networks of an asset]({% link assets-and-networks/networks.md %}): the page of one asset.
- [Names]({% link assets-and-networks/names.md %}): what assets and networks are called in the
  store, block explorers, and memos and tags.
- [The assets the plugin knows]({% link assets-and-networks/more-assets.md %}): the list, and how
  the owner of a server adds to it.

## How an asset becomes a payment method

Each accepted asset is a payment method of BTCPay Server with the id `<ASSET>-EXCHANGEPAY`, for
example `USDT-EXCHANGEPAY`. New invoices offer it like any other payment method, and everything
in BTCPay Server that works with payment methods works with it: the checkout, the invoice's page,
the store's rate rules, the reports and the API.

The payer picks the asset in the checkout first and the network second. Only then does the plugin
choose an account and show its deposit address for that network.
