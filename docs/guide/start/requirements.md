---
title: What you need
parent: Getting started
nav_order: 1
---

# What you need

## On the server

- **BTCPay Server {{ site.data.version.btcpayserver }} or later.** This is the condition the plugin
  declares. It is built and tested against version {{ site.data.version.btcpayserver }}.
- **PostgreSQL as the server's database.** The plugin keeps its accounts, its reservations and the
  deposits it read in tables of its own, in the schema `BTCPayServer.Plugins.ExchangePay`, and these
  tables use features of PostgreSQL.
- **A way out to the exchanges.** The server calls the exchange's API over HTTPS, and where the
  exchange has a push connection it keeps a WebSocket connection open while an invoice waits. If
  you restrict a key to an IP address, it is the address the exchange sees your server come from.
- **Nothing else.** For the assets taken through ExchangePay the server needs no wallet and no
  node.

## At the exchange

- **An account at one of the supported exchanges.** [Exchanges]({% link exchanges/index.md %}) lists
  them, with their regional sites.
- **An API key of that account.** For receiving payments the key only has to read the account.
  [What the API key needs]({% link accounts/keys.md %}) names the permission at each exchange.

{: .important }
Give a key what its account needs and nothing else. A key that can only read cannot move your
money if it leaks. [Security]({% link security.md %}) says more.

## In BTCPay Server

- **A store**, and the right to change its settings. The plugin's pages are for the people who may
  change the store's settings.
- **The right to change the server's settings**, once, for installing the plugin and later for
  removing it.

## People who pay

A payer needs nothing special: a wallet or an exchange account that can send the asset on one of
the networks your exchange account takes it on.
