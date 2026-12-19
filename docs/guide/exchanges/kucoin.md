---
title: KuCoin
parent: Exchanges
nav_order: 5
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# KuCoin
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

KuCoin runs 3 sites. A key only works on the site it was made on: choose that site as "Region" on the account form.

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| KuCoin.com | yes | yes, as a change of the balance | yes | yes | no |
| KuCoin Australia | yes | yes, as a change of the balance | yes | yes | no |
| KuCoin TR | yes | yes, as a change of the balance | no | no | no |

## The key

A key of KuCoin comes with a passphrase, and the account form asks for it besides the key and the secret.

For taking payments:

- Create an API key for "API-based trading" and choose a passphrase; it is needed here together with key and secret.
- The "General" permission is all that receiving payments needs. Such a key needs no IP restriction and does not expire.
- Use the main account: KuCoin sub-accounts cannot receive deposits.

For selling what was received:

- Selling needs the "Spot" permission and the permission for transfers between your own accounts ("FlexTransfers"), which KuCoin only allows on a key restricted to your server's IP address.
- Selling works with a classic KuCoin account. A unified trading account uses another API that is not supported here.

For selling and for sending funds out:

- Sending funds to a main account needs the withdrawal permission, which KuCoin only allows on a key restricted to your server's IP address.
- If the withdrawal address whitelist is switched on, add the main account's address to it first.
- Selling received funds before they are sent on also needs the "Spot" permission and the permission for transfers between your own accounts ("FlexTransfers"), which KuCoin again only allows on a key restricted to your server's IP address.
- Selling works with a classic KuCoin account. A unified trading account uses another API that is not supported here.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

KuCoin reports by itself that an account's balance changed: the plugin keeps a connection open and reads the deposits at once when it is told.

While the connection works, the account is still read from time to time as a check.

KuCoin is never read more often than every 10 seconds, whatever the settings say.

KuCoin does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

An account on KuCoin.com and KuCoin Australia can sell what it received, once "This account may sell" is switched on for it. On KuCoin TR the plugin does not sell.

KuCoin keeps what is traded apart from what is deposited: for a sale the plugin moves the coin to the trading wallet, sells it there and moves what it got back.

## Sending funds out and payouts

An account on KuCoin.com and KuCoin Australia can send what it took to a main account, once "This account may withdraw" is switched on for it. On KuCoin TR the plugin sends nothing out.

How KuCoin takes its withdrawal fee is not known to the plugin yet. So an account there pays no payouts: the plugin does not guess with a recipient's money.

## Gift cards

KuCoin gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.

## Rates

The plugin adds the rate source `cexkucoin`, which reads KuCoin's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
