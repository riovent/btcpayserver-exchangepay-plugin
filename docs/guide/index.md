---
title: Home
layout: home
nav_order: 1
description: "The user guide of ExchangePay, a plugin for BTCPay Server."
permalink: /
---

# ExchangePay user guide
{: .fs-9 }

Crypto payments for BTCPay Server, straight into your own exchange accounts.
{: .fs-6 .fw-300 }

[Get started]({% link start/index.md %}){: .btn .btn-primary .fs-5 .mb-4 .mb-md-0 .mr-2 }
[What each exchange supports]({% link exchanges/index.md %}){: .btn .fs-5 .mb-4 .mb-md-0 }

---

ExchangePay is a plugin for BTCPay Server. A store that uses it takes crypto payments straight into
the merchant's own accounts at centralized exchanges.

You connect an exchange account with an API key. At the checkout the payer picks an asset, for
example USDT, and a network, and pays to a deposit address of one of your accounts. The plugin
finds the payment among the deposits of that account and records it on the invoice. For these
assets the server needs no wallet and no node.

{% include picture.html file="how-it-works.svg" alt="A payer pays to the deposit address of an exchange account. The plugin reads the account's deposits with the account's API key and records the payment on the invoice in BTCPay Server." caption="A payment from the checkout to the invoice. The money stays in your exchange account." %}

{: .warning }
> **The plugin is experimental.** Nothing in it has been run against a real exchange account yet.
> Selling, sending, payouts and gift cards move money, and they are newer than the rest. Read
> [Status and limits]({% link limits.md %}) before you use it, and test with small amounts.

## The video

{% include video.html caption="How to use ExchangePay, from installing it to a paid invoice. The video has no sound: every step is written on the screen." %}

[The same steps in writing]({% link start/video.md %}) ·
[The video as a file]({{ '/assets/video/' | append: site.data.video.file | relative_url }})

## What the plugin does

Receiving is all the plugin does until you switch more on. For receiving, it uses the key to read
the account, its deposit addresses and its deposits, and the funds stay in the exchange account
they arrived in.

Four more things are there for a store that wants them. Each is off by default, and each only
works from the accounts you allowed it for.

| | What it does | Where to read on |
| --- | --- | --- |
| **Selling** | What the payments brought is sold for one asset, for example USDT, with a market order on the exchange that received them. | [Settlement]({% link settlement/index.md %}) |
| **Sending to a main account** | What was received or sold leaves each account by withdrawal to one exchange account you chose, and only to an address the plugin read from that account with its own key. | [Settlement]({% link settlement/index.md %}) |
| **Payouts** | A payout or a refund of BTCPay Server in one of these assets is paid by a withdrawal from an exchange account, when a person presses "Send" for it. | [Payouts]({% link payouts/index.md %}) |
| **Gift cards** | A payer pays an invoice, or a part of it, with a gift card of the exchange. Today that is a Binance Gift Card or a WhiteBIT Code. | [Gift cards]({% link payments/gift-cards.md %}) |

## How this guide is laid out

| Part | What you find there |
| --- | --- |
| [Getting started]({% link start/index.md %}) | What you need, how to install the plugin, and the three steps to a first payment. |
| [Exchange accounts]({% link accounts/index.md %}) | Adding an account, what its API key needs, every part of the account's page, the list of accounts, the lights in the menu, deleting an account. |
| [Assets and networks]({% link assets-and-networks/index.md %}) | Which assets payers may use, on which networks, and what they are called. |
| [Taking payments]({% link payments/index.md %}) | The two ways to tell payments apart, what the payer sees, how a payment is found, the Deposits page and gift cards. |
| [Settlement]({% link settlement/index.md %}) | Selling what was received and sending it to a main account. |
| [Payouts]({% link payouts/index.md %}) | Paying payouts and refunds from an exchange account. |
| [Rates]({% link rates.md %}) | Where the rate of an asset comes from. |
| [Settings]({% link settings/index.md %}) | Every setting, with its range and its default. |
| [Exchanges]({% link exchanges/index.md %}) | What each exchange and each of its sites supports today, and a page for every exchange. |
| [Security]({% link security.md %}) | How keys are kept and what to give a key. |
| [When something is wrong]({% link troubleshooting.md %}) | What a red light, a missing address or a waiting deposit means and what to do. |
| [Removing the plugin]({% link removing.md %}) | Taking the plugin and its data off a server. |
| [Status and limits]({% link limits.md %}) | What is not tested, what is not there, and what to keep in mind. |

## About the pictures

The pictures of the plugin's pages in this guide were made from the pages themselves, as the
plugin builds them, filled with made-up accounts, invoices and amounts. No picture shows a real
account. Your pages carry BTCPay Server's menu around them and your own data in them.

Most pictures show the same example store. It has five exchange accounts: "Shop till" at Binance
and "Online shop" at OKX, which receive payments; "Second till" at Bybit, whose key the exchange
refuses; "Reserve" at KuCoin, which is switched off; and "Main account" at Kraken, the main
account. The store accepts USDT and USDC. The dates and times on a picture are those the picture
was made with and mean nothing else.

This guide describes ExchangePay {{ site.data.version.plugin }}, for BTCPay Server
{{ site.data.version.btcpayserver }} or later.
