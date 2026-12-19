---
title: Binance
parent: Exchanges
nav_order: 1
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# Binance
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| Binance.com | yes | yes, as a change of the balance | yes | yes | no |

## The key

A key of Binance has no passphrase: the account form asks for the key and the secret.

For taking payments:

- Create a system generated (HMAC) API key.
- "Enable Reading" is all that receiving payments needs.
- Keep the deposit wallet on Spot (the default).

For selling what was received:

- Selling needs "Enable Spot & Margin Trading" on the key.

For selling and for sending funds out:

- Sending funds to a main account needs "Enable Withdrawals", which Binance only allows on a key restricted to your server's IP address.
- Selling received funds before they are sent on also needs "Enable Spot & Margin Trading" on that key.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

Binance reports by itself that an account's balance changed: the plugin keeps a connection open and reads the deposits at once when it is told.

While the connection works, the account is still read from time to time as a check.

Binance is never read more often than every 5 seconds, whatever the settings say.

Binance says on which network every deposit arrived. So with "What one invoice holds" set to "The asset on one network", two invoices can wait on one account for the same asset on different networks.

## Selling

An account at Binance can sell what it received, once "This account may sell" is switched on for it.

## Sending funds out and payouts

An account at Binance can send what it took to a main account, once "This account may withdraw" is switched on for it.

How Binance takes its withdrawal fee is not known to the plugin yet. So an account there pays no payouts: the plugin does not guess with a recipient's money.

## Gift cards

An account at Binance that receives payments can take a Binance Gift Card as payment, once "Payers may pay invoices with a Binance Gift Card" is switched on for it. The switch is off until you switch it on. The payer types the card's "Redemption code" and its "Gift Card Number" at the checkout.

- By the "Gift Card Number" the plugin reads what a card holds before anything is redeemed.
- When the exchange's answer to a code is lost, the plugin reads the card by its number again. A card that can still be redeemed was not redeemed. One that cannot was redeemed by someone, and the exchange does not say by which account: the entry then waits for you on the page "Gift cards". The code itself is not kept.
- The exchange does not document that a redeemed code is credited where deposits are credited, so what it holds is counted for the invoice and is not moved on by settlement.
- After 5 wrong codes within 24 hours the exchange stops redeeming for the account.
- After 5 wrong numbers within 1 hour the exchange stops reading cards for the account.

Before you take these as payment:

- Binance's Terms of Use for gift cards say that a gift card must not be given or received as payment for goods or services without Binance's prior written consent, and that Binance may void a card it believes was used against those terms, also after it was redeemed. Read those terms and take gift cards only where they allow it.
- Binance says that whoever uses its gift card API agrees to its terms for gift cards and for Binance Pay.
- Only an account whose identity Binance has verified can redeem a gift card, and not in every country.
- After five wrong codes within 24 hours Binance redeems nothing more for the account that day.
- A gift card is redeemed whole, and it is credited in the asset it was made in.
- Binance's documentation does not settle whether a redeemed card is credited to the Spot or to the Funding wallet.

What the key and the account need for it:

- Binance's documentation names no permission of the key for redeeming gift cards.

## Rates

The plugin adds the rate source `cexbinance`, which reads Binance's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
