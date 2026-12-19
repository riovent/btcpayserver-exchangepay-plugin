---
title: Gate
parent: Exchanges
nav_order: 4
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# Gate
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

Gate runs 3 sites. A key only works on the site it was made on: choose that site as "Region" on the account form.

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| Gate.com | yes | yes, as a change of the balance | yes | yes | no |
| Gate TR | yes | no | no | yes | no |
| Gate EU | yes | yes, as a change of the balance | yes | yes | no |

## The key

A key of Gate has no passphrase: the account form asks for the key and the secret.

For taking payments:

- Create an API v4 key. No passphrase is needed.
- Read-only "Wallet" is all that receiving payments needs; add read-only "Spot" for instant notifications and balances.
- Bind the key to your server's IP address: Gate lets a key without an IP whitelist expire after 90 days.

For selling what was received:

- Selling needs read-write "Spot", on a key in classic mode. With a key in unified account mode nothing is sold.

For selling and for sending funds out:

- Sending funds to a main account needs the "Withdraw" permission, and Gate only sends to an address you have already withdrawn to by hand at least 24 hours earlier.
- Selling received funds before they are sent on also needs read-write "Spot", on a key in classic mode. With a key in unified account mode nothing is sold.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

Gate reports by itself that an account's balance changed on Gate.com and Gate EU: the plugin keeps a connection open and reads the deposits at once when it is told.

On Gate TR there is no such connection, and the account is read on a timer.

While the connection works, the account is still read from time to time as a check.

Gate is never read more often than every 5 seconds, whatever the settings say.

Gate does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

An account on Gate.com and Gate EU can sell what it received, once "This account may sell" is switched on for it. On Gate TR the plugin does not sell.

## Sending funds out and payouts

An account at Gate can send what it took to a main account, once "This account may withdraw" is switched on for it.

How Gate takes its withdrawal fee is not known to the plugin yet. So an account there pays no payouts: the plugin does not guess with a recipient's money.

## Gift cards

Gate gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.

## Rates

The plugin adds the rate source `cexgate`, which reads Gate's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
