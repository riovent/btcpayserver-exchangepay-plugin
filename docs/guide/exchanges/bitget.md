---
title: Bitget
parent: Exchanges
nav_order: 11
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# Bitget
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| Bitget.com | yes | yes, as a change of the balance | yes | yes | no |

## The key

A key of Bitget comes with a passphrase, and the account form asks for it besides the key and the secret.

For taking payments:

- Create a system-generated (HMAC) API key and keep the passphrase you set for it.
- Read-only permission is enough for receiving payments.
- Keep the deposit account on Spot (the default).
- Only classic accounts are supported. An account upgraded to the unified trading account (UTA) uses a different API.

For selling what was received:

- Selling needs the spot Trade permission on the key.

For selling and for sending funds out:

- Sending funds to a main account needs the Withdraw permission, which Bitget only accepts on a key bound to your server's IP address, and the destination address saved in Bitget's withdrawal address book.
- Selling received funds before they are sent on also needs the spot Trade permission on that key.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

Bitget reports by itself that an account's balance changed: the plugin keeps a connection open and reads the deposits at once when it is told.

While the connection works, the account is still read from time to time as a check.

Bitget is never read more often than every 5 seconds, whatever the settings say.

Bitget does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

An account at Bitget can sell what it received, once "This account may sell" is switched on for it.

## Sending funds out and payouts

An account at Bitget can send what it took to a main account, once "This account may withdraw" is switched on for it.

How Bitget takes its withdrawal fee is not known to the plugin yet. So an account there pays no payouts: the plugin does not guess with a recipient's money.

## Gift cards

Bitget gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.

## Rates

The plugin adds the rate source `cexbitget`, which reads Bitget's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
