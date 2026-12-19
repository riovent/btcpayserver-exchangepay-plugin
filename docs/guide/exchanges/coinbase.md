---
title: Coinbase
parent: Exchanges
nav_order: 7
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# Coinbase
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| Coinbase | yes | no | yes | no | no |

## The key

A key of Coinbase has no passphrase: the account form asks for the key and the secret.

For taking payments:

- Create a secret API key in the Coinbase Developer Platform and choose the ECDSA (ES256) signature. Ed25519 keys do not work with this API.
- API key: the key name, "organizations/.../apiKeys/...". API secret: the whole private key, from -----BEGIN EC PRIVATE KEY----- to the END line.
- "View" and "Receive" are all that receiving payments needs: View finds the payments, Receive creates deposit addresses. Neither can send funds.
- Create the key for the default portfolio: payments arrive there, and a key sees only the balances of its own portfolio.
- Leave "Trade" and "Transfer" switched off: receiving payments needs neither.
- Restricting the key to your server's IP address is optional and recommended.

For selling what was received:

- Selling needs "Trade" as well.
- Create the key for the default portfolio. A key sees and sells only the balances of its own portfolio, so a key of another portfolio would trade there and not where payments arrive.

For selling and for sending funds out:

- Selling received funds on Coinbase needs "Trade" as well. Without selling, leave it switched off.
- Create the key for the default portfolio. A key sees and sells only the balances of its own portfolio, so a key of another portfolio would trade there and not where payments arrive.
- Leave "Transfer" switched off: sending funds to a main account is not available for Coinbase.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

Coinbase does not report deposits by itself, so the account is read on a timer while an invoice waits.

Coinbase is never read more often than every 15 seconds, whatever the settings say.

Coinbase does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

An account at Coinbase can sell what it received, once "This account may sell" is switched on for it.

Coinbase may ask the holder of an account for a second factor before it carries out a sale that was ordered through its API. Where it does, every sale waits for you.

## Sending funds out and payouts

The plugin sends nothing out of an account at Coinbase: such an account takes payments, and what it took stays on it.

## Gift cards

Coinbase gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.

## Rates

The plugin adds the rate source `cexcoinbase`, which reads Coinbase's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
