---
title: What the API key needs
parent: Exchange accounts
nav_order: 2
---

# What the API key needs
{: .no_toc }

1. TOC
{:toc}

## The rule

Give the key what its account needs and nothing else.

- **An account that only receives needs a key that can read.** Leave trading and withdrawal
  switched off on the key.
- **Restrict the key to your server's IP address** wherever the exchange lets you. It is the
  address the exchange sees your server come from. Some exchanges switch a key without such a
  restriction off after a while; the table says where.
- **Make a key that only this plugin uses.** A key shared with other software can run into the
  exchange's limits, and at one exchange the requests of a key have to arrive in order.

The key test helps: it refuses a key that can withdraw and is not restricted to an IP address,
and it warns about a key that can trade or withdraw when the account only receives. It can only
do that where the exchange reports what a key may do, and not every exchange does.

## For receiving payments

| Exchange | What the key needs | Push |
| --- | --- | --- |
| **Binance** | A system generated (HMAC) key with "Enable Reading". Keep the deposit wallet on Spot, which is the default. | yes |
| **OKX** | A key made on the OKX site the account is on, with its passphrase and the "Read" permission. The API cannot create deposit addresses, so open each deposit address once on OKX's deposit page. | yes, not on OKX TR |
| **Bybit** | A system-generated (HMAC) key that is read-only, made on the account itself and not on a sub-account. Bind it to your server's IP address: Bybit disables a key without one after 90 days. Keep the deposit wallet on Funding, which is the default. Bybit EU gives API access only through applications of its API brokers, so an account there may not be able to make a key of its own. | no |
| **Gate** | An API v4 key with read-only "Wallet". It has no passphrase. Add read-only "Spot" for the push connection. Bind the key to your server's IP address: Gate lets a key without an IP whitelist expire after 90 days. | yes, not on Gate TR |
| **KuCoin** | A key for "API-based trading" with a passphrase and the "General" permission. Use the account itself: KuCoin sub-accounts cannot receive deposits. | yes |
| **Kraken** | A Spot API key that only this plugin uses, because the requests of one key must arrive in order. It needs "Query Funds" and "Deposit Funds". Add "Access WebSocket API" for the push connection. Do not let the key add withdrawal addresses, and set no two-factor method on the key. | yes |
| **Coinbase** | A secret API key from the Coinbase Developer Platform with the ECDSA (ES256) signature. Ed25519 keys do not work. The API key is the key name `organizations/.../apiKeys/...`, the API secret is the whole private key. It needs "View" and "Receive" and has to be made for the default portfolio. Leave "Trade" and "Transfer" switched off. | no |
| **Crypto.com Exchange** | A key made on the Exchange, not in the Crypto.com App, and on the master account: sub-accounts cannot receive deposits. "Can Read" finds payments. Crypto.com shows deposit addresses only to a key with "Enable Withdrawal", and allows that only on a key restricted to your server's IP address. The API cannot create deposit addresses, so open the asset and network once on the Exchange's wallet page. | yes |
| **WhiteBIT** | A key made on the WhiteBIT site the account is on, with two endpoints enabled: `/api/v4/main-account/history` and `/api/v4/main-account/address`. Restrict it to your server's IP address. WhiteBIT switches off a key that made no request for 14 days. | webhook |
| **Bitstamp** | "View your transactions" and the permission that covers deposit addresses. Limit the key with its IP address filter. Bitstamp holds a crypto deposit until it knows the sender (travel rule); such a payment waits until you give the details in your Bitstamp account. | no |
| **Bitget** | A system-generated (HMAC) key with its passphrase and read-only permission. Keep the deposit account on Spot, which is the default. Only classic accounts work: an account upgraded to the unified trading account uses another API. | yes |

"Push" says whether the exchange can tell the server about a deposit the moment it arrives. It
only makes a payment show sooner; see [How a payment is found]({% link payments/finding.md %}).

The account form shows these hints for the exchange you chose, and the page of each exchange under
[Exchanges]({% link exchanges/index.md %}) has them in full. They were written from the exchanges'
documentation, and an exchange may have changed a name since.

{: .warning }
> **Crypto.com is the one exchange where receiving needs a key that can withdraw**, by these hints.
> The plugin withdraws only from an account whose form says "This account may withdraw", but such
> a key could do more. Decide for yourself whether you accept that.

## For selling, sending and payouts

An account that sells needs a key that can trade. An account that sends to the main account or
pays payouts needs a key that can withdraw, restricted to your server's IP address. These rights
are checked when you switch the matching switch on, and a key that does not have them is refused
with the reason.

- [What an account may do]({% link settlement/accounts.md %}) has the table for selling and
  withdrawing.
- [Payouts]({% link payouts/index.md %}) says what a paying account needs.

## For gift cards

Redeeming a gift card needs a right of its own at the exchange. The switch for gift cards on the
account's page shows what the key needs at that exchange, and
[Gift cards]({% link payments/gift-cards.md %}) repeats it.

## When a key stops working

When the exchange refuses a key, the account is not read any more and no new invoice is sent to
it. Its light turns red, its status reads "Key refused", and its page says what the exchange
answered. Check the key at the exchange, enter a new one if needed, and save: saving makes the
server try again.

A key can stop working without anybody touching it: an exchange switched it off after its time
without an IP restriction or without a request, the server's IP address changed, or a permission
was taken away at the exchange.
