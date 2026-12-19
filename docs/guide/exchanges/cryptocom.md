---
title: Crypto.com Exchange
parent: Exchanges
nav_order: 8
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# Crypto.com Exchange
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| Crypto.com Exchange | yes | yes, as a change of the balance | yes | yes | no |

## The key

A key of Crypto.com Exchange has no passphrase: the account form asks for the key and the secret.

For taking payments:

- Create the API key on the Crypto.com Exchange, not in the Crypto.com App, and on the master account: sub-accounts cannot receive deposits.
- The default "Can Read" permission is enough to find payments.
- Crypto.com only shows deposit addresses to a key with "Enable Withdrawal", which it only allows on a key restricted to your server's IP address.
- The API cannot create deposit addresses. When one is missing, open that asset and network on the Exchange's wallet page.

For selling what was received:

- Selling needs "Enable Trading", which Crypto.com only allows on a key restricted to your server's IP address.

For selling and for sending funds out:

- Sending funds to a main account needs "Enable Withdrawal" too, and the destination address on the account's withdrawal whitelist.
- Selling received funds before they are sent on needs "Enable Trading", which Crypto.com also only allows on a key restricted to your server's IP address.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

Crypto.com Exchange reports by itself that an account's balance changed: the plugin keeps a connection open and reads the deposits at once when it is told.

While the connection works, the account is still read from time to time as a check.

Crypto.com Exchange is never read more often than every 5 seconds, whatever the settings say.

Crypto.com Exchange does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

An account at Crypto.com Exchange can sell what it received, once "This account may sell" is switched on for it.

## Sending funds out and payouts

An account at Crypto.com Exchange can send what it took to a main account, once "This account may withdraw" is switched on for it.

How Crypto.com Exchange takes its withdrawal fee is not known to the plugin yet. So an account there pays no payouts: the plugin does not guess with a recipient's money.

## Gift cards

Crypto.com Exchange gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.

## Rates

The plugin adds the rate source `cexcryptocom`, which reads Crypto.com Exchange's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
