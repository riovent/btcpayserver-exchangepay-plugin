---
title: Bybit
parent: Exchanges
nav_order: 3
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# Bybit
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

Bybit runs 10 sites. A key only works on the site it was made on: choose that site as "Region" on the account form.

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| Bybit.com | yes | no | yes | yes | no |
| Bybit.com (second host, api.bytick.com) | yes | no | yes | yes | no |
| Bybit EU | yes | no | no | yes | no |
| Bybit Turkey | yes | no | yes | yes | no |
| Bybit Kazakhstan | yes | no | yes | yes | no |
| Bybit Georgia | yes | no | yes | yes | no |
| Bybit UAE | yes | no | yes | yes | no |
| Bybit Indonesia | yes | no | yes | yes | no |
| Japan (api.manepa.jp) | yes | no | yes | yes | no |
| Hong Kong (api.spark-fintech.com) | yes | no | yes | yes | no |

## The key

A key of Bybit has no passphrase: the account form asks for the key and the secret.

For taking payments:

- Create a system-generated (HMAC) API key on the main account.
- A read-only key is enough for receiving payments.
- Bind the key to your server's IP address: Bybit disables a key without one after 90 days.
- Keep the deposit wallet on Funding (the default).
- Bybit EU only gives API access through third-party applications of its API brokers, so an account there may not be able to create a key of its own.

For selling what was received:

- Selling needs Spot > Trade and Wallet > Account Transfer on the key: the coin is moved to the Unified Trading Account, sold there and moved back.
- Keep the deposit wallet on Funding (the default): a deposit that Bybit credits to the Unified Trading Account instead is not seen in the Funding balance, and is then not sold.
- Selling is not available on Bybit EU.

For selling and for sending funds out:

- Sending funds to a main account needs a read-write key with Wallet > Withdraw, and the destination address saved in Bybit's withdrawal address book.
- Selling received funds before they are sent on also needs Spot > Trade and Wallet > Account Transfer on that key: the coin is moved to the Unified Trading Account, sold there and moved back.
- Keep the deposit wallet on Funding (the default): a deposit that Bybit credits to the Unified Trading Account instead is not seen in the Funding balance, and is then neither sold nor sent on.
- Selling is not available on Bybit EU.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

Bybit does not report deposits by itself, so the account is read on a timer while an invoice waits.

Bybit is never read more often than every 5 seconds, whatever the settings say.

Bybit does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

An account on Bybit.com, Bybit.com (second host, api.bytick.com), Bybit Turkey, Bybit Kazakhstan, Bybit Georgia, Bybit UAE, Bybit Indonesia, Japan (api.manepa.jp) and Hong Kong (api.spark-fintech.com) can sell what it received, once "This account may sell" is switched on for it. On Bybit EU the plugin does not sell.

Bybit keeps what is traded apart from what is deposited: for a sale the plugin moves the coin to the trading wallet, sells it there and moves what it got back.

## Sending funds out and payouts

An account at Bybit can send what it took to a main account, once "This account may withdraw" is switched on for it.

How Bybit takes its withdrawal fee is not known to the plugin yet. So an account there pays no payouts: the plugin does not guess with a recipient's money.

## Gift cards

Bybit gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.

## Rates

The plugin adds the rate source `cexbybit`, which reads Bybit's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
