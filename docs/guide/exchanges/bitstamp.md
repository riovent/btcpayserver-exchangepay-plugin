---
title: Bitstamp
parent: Exchanges
nav_order: 10
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# Bitstamp
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| Bitstamp | yes | no | no | no | no |

## The key

A key of Bitstamp has no passphrase: the account form asks for the key and the secret.

For taking payments:

- Bitstamp support is experimental: Bitstamp's own API reference could not be read when this adapter was written, so it rests on other descriptions of that API. Make a small test payment before you rely on it.
- Give the API key "View your transactions" and the permission that covers deposit addresses. Receiving payments needs nothing else.
- Leave the withdrawal and trading permissions off.
- Bitstamp holds a crypto deposit until it knows the sender (travel rule). Such a payment waits until you supply the details in your Bitstamp account.
- Limit the key to your server's IP address with the key's IP address filter.

For selling and for sending funds out:

- Sending funds to a main account is not available for Bitstamp.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

Bitstamp does not report deposits by itself, so the account is read on a timer while an invoice waits.

Bitstamp is never read more often than every 10 seconds, whatever the settings say.

Bitstamp does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

The plugin does not sell at Bitstamp.

## Sending funds out and payouts

The plugin sends nothing out of an account at Bitstamp: such an account takes payments, and what it took stays on it.

## Gift cards

Bitstamp gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.

## Rates

The plugin adds the rate source `cexbitstamp`, which reads Bitstamp's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
