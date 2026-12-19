---
title: OKX
parent: Exchanges
nav_order: 2
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# OKX
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

OKX runs 4 sites. A key only works on the site it was made on: choose that site as "Region" on the account form.

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| OKX.com | yes | yes | yes | yes | yes |
| OKX Europe (my.okx.com) | yes | yes | yes | no | no |
| OKX US and Australia (app.okx.com) | yes | yes | yes | yes | yes |
| OKX TR (tr.okx.com) | yes | no | yes | yes | yes |

## The key

A key of OKX comes with a passphrase, and the account form asks for it besides the key and the secret.

For taking payments:

- Create the API key on the OKX site your account is on and pick that site as the region here; the key's passphrase is needed too.
- The "Read" permission is all that receiving payments needs.
- Open each deposit address once on the OKX deposit page: the API can read addresses but not create them.

For selling what was received:

- Selling needs the "Trade" permission: the coin is moved to the trading account, sold there and moved back. The account must be in Spot mode or Futures mode with borrowing switched off; in the two margin modes nothing is sold.

For selling and for sending funds out:

- Sending funds to a main account and paying payouts need the "Withdraw" permission, and OKX only sends API withdrawals to addresses on the account's verified address list: add the main account's address, and the address of everyone you pay, to that list first. OKX Europe does not allow withdrawals by API.
- Selling received funds before they are sent on also needs the "Trade" permission: the coin is moved to the trading account, sold there and moved back. The account must be in Spot mode or Futures mode with borrowing switched off; in the two margin modes nothing is sold.
- Bind a key that can withdraw to your server's IP address; OKX disables such a key after 14 days without use when no IP address is bound.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

OKX reports a deposit by itself on OKX.com, OKX Europe (my.okx.com) and OKX US and Australia (app.okx.com): the plugin keeps a connection open and is told the deposit when it arrives.

On OKX TR (tr.okx.com) there is no such connection, and the account is read on a timer.

While the connection works, the account is still read from time to time as a check.

OKX is never read more often than every 5 seconds, whatever the settings say.

OKX does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

An account at OKX can sell what it received, once "This account may sell" is switched on for it.

OKX keeps what is traded apart from what is deposited: for a sale the plugin moves the coin to the trading wallet, sells it there and moves what it got back.

## Sending funds out and payouts

An account on OKX.com, OKX US and Australia (app.okx.com) and OKX TR (tr.okx.com) can send what it took to a main account, once "This account may withdraw" is switched on for it. On OKX Europe (my.okx.com) the plugin sends nothing out.

OKX charges its withdrawal fee on top: the amount that was asked for arrives, and the amount and the fee leave the account. Because this is known, an account there can also pay payouts, once "This account may pay payouts" is switched on for it.

## Gift cards

OKX gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.

## Rates

The plugin adds the rate source `cexokx`, which reads OKX's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
