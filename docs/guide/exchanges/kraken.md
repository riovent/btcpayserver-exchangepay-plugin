---
title: Kraken
parent: Exchanges
nav_order: 6
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# Kraken
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| Kraken | yes | yes, as a change of the balance | yes | yes | no |

## The key

A key of Kraken has no passphrase: the account form asks for the key and the secret.

The account form also has the field "Country of the account holder". It is optional: Kraken asks for the country with some requests, and without one the account trades only on the markets every account of Kraken may trade on.

For taking payments:

- Create a Spot API key for this plugin alone: requests of one key must arrive in order, so it cannot be shared with other software.
- "Query Funds" and "Deposit Funds" are all that receiving payments needs.
- Add "Access WebSocket API" to be told about deposits at once instead of at the next poll.
- Do not let the key add withdrawal addresses, and do not set a two-factor method on the key.
- Restricting the key to your server's IP address is optional and recommended.

For selling what was received:

- Selling needs "Create & Modify Orders", "Query Open Orders & Trades" and "Query Closed Orders & Trades" as well.
- Enter the country the Kraken account is registered in. Kraken does not let accounts of the European Economic Area trade USDT and some other stablecoins, so without a country nothing is sold for or from them; USDC is not affected.

For selling and for sending funds out:

- Sending funds to a main account needs "Withdraw Funds", and the main account's address must be saved in Kraken as a withdrawal address first. Kraken only sends to saved addresses.
- Selling received funds on Kraken before they are sent on needs "Create & Modify Orders", "Query Open Orders & Trades" and "Query Closed Orders & Trades" as well.
- Enter the country the Kraken account is registered in. Kraken does not let accounts of the European Economic Area trade USDT and some other stablecoins, so without a country nothing is sold for them and they are not sold; USDC is not affected.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

Kraken reports by itself that an account's balance changed: the plugin keeps a connection open and reads the deposits at once when it is told.

While the connection works, the account is still read from time to time as a check.

Kraken is never read more often than every 10 seconds, whatever the settings say.

Kraken does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

An account at Kraken can sell what it received, once "This account may sell" is switched on for it.

## Sending funds out and payouts

An account at Kraken can send what it took to a main account, once "This account may withdraw" is switched on for it.

How Kraken takes its withdrawal fee is not known to the plugin yet. So an account there pays no payouts: the plugin does not guess with a recipient's money.

## Assets

Kraken describes the networks of one asset at a time. So the plugin reads them for the assets a store accepts and for these: USDT, USDC, BTC, ETH, LTC, SOL, XRP, TRX, DOGE, BNB.

## Gift cards

Kraken gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.

## Rates

The plugin adds the rate source `cexkraken`, which reads Kraken's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
