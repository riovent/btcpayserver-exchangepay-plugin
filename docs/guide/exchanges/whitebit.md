---
title: WhiteBIT
parent: Exchanges
nav_order: 9
---

<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->

# WhiteBIT
{: .no_toc }

1. TOC
{:toc}

## Sites and what each can do

WhiteBIT runs 4 sites. A key only works on the site it was made on: choose that site as "Region" on the account form.

| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |
| --- | --- | --- | --- | --- | --- |
| WhiteBIT.com | yes | yes, by calling your server | yes | yes | yes |
| WhiteBIT EU (whitebit.eu) | yes | yes, by calling your server | no | no | no |
| WhiteBIT TR (whitebit.tr) | yes | yes, by calling your server | no | no | no |
| WhiteBIT Georgia (whitebit.ge) | yes | yes, by calling your server | yes | yes | yes |

## The key

A key of WhiteBIT has no passphrase: the account form asks for the key and the secret.

For taking payments:

- Create the API key on the WhiteBIT site your account is on and pick that site as the region here.
- Receiving payments needs two endpoints enabled on the key: /api/v4/main-account/history and /api/v4/main-account/address.
- Restrict the key to your server's IP address.
- WhiteBIT switches off a key that made no request for 14 days.

For selling what was received:

- Selling needs /api/v4/main-account/transfer, /api/v4/main-account/transfer/history, /api/v4/trade-account/balance, /api/v4/order/market, /api/v4/orders, /api/v4/trade-account/order/history and /api/v4/trade-account/executed-history. It is not available on whitebit.eu and whitebit.tr.

For selling and for sending funds out:

- Sending funds to a main account and paying payouts also need /api/v4/main-account/balance and /api/v4/main-account/withdraw, and two-factor authentication switched on for the WhiteBIT account. It is not available on whitebit.eu and whitebit.tr.
- Selling received funds before they are sent on also needs /api/v4/main-account/transfer, /api/v4/main-account/transfer/history, /api/v4/trade-account/balance, /api/v4/order/market, /api/v4/orders, /api/v4/trade-account/order/history and /api/v4/trade-account/executed-history. Like sending funds out, it is not available on whitebit.eu and whitebit.tr.

The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.

## How a payment is found

WhiteBIT can call a web address of your server when a deposit arrives. The plugin shows that address when the account is saved.

To switch it on:

- In WhiteBIT open the API keys page, go to the web-hook settings and enter this server's webhook address. WhiteBIT only calls HTTPS addresses on port 443.
- Press "Generate a new key" and store the secret here. WhiteBIT shows it only once.
- Prove that the domain is yours the way WhiteBIT asks: a DNS TXT record with the webhook's public key, or a file whiteBIT-verification.txt with that key in the root of the domain.
- Switch the webhook on. An account has one webhook, so a second server cannot share the account.
- WhiteBIT does not repeat a call that was missed for a day, so payments are still looked up on a timer.

WhiteBIT is never read more often than every 5 seconds, whatever the settings say.

WhiteBIT does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever "What one invoice holds" is set to.

## Selling

An account on WhiteBIT.com and WhiteBIT Georgia (whitebit.ge) can sell what it received, once "This account may sell" is switched on for it. On WhiteBIT EU (whitebit.eu) and WhiteBIT TR (whitebit.tr) the plugin does not sell.

WhiteBIT keeps what is traded apart from what is deposited: for a sale the plugin moves the coin to the trading wallet, sells it there and moves what it got back.

## Sending funds out and payouts

An account on WhiteBIT.com and WhiteBIT Georgia (whitebit.ge) can send what it took to a main account, once "This account may withdraw" is switched on for it. On WhiteBIT EU (whitebit.eu) and WhiteBIT TR (whitebit.tr) the plugin sends nothing out.

WhiteBIT takes its withdrawal fee out of the amount: the amount that was asked for leaves the account, and the amount less the fee arrives. Because this is known, an account there can also pay payouts, once "This account may pay payouts" is switched on for it.

## Gift cards

An account at WhiteBIT that receives payments can take a WhiteBIT Code as payment, once "Payers may pay invoices with a WhiteBIT Code" is switched on for it. The switch is off until you switch it on. The payer types the card's "Code" at the checkout.

- What a code holds is known only once it was redeemed.
- Whoever made a code can have put a passphrase on it. The payer then types it with the code.
- When the exchange's answer to a code is lost, the plugin asks the exchange's list of redeemed codes about it. For that the code is kept encrypted on your server until the outcome is known.
- What a redeemed code holds is credited where deposits are credited, so it is counted and moved on together with them.

Before you take these as payment:

- What a WhiteBIT Code holds is only known once it was applied: a code of another asset or another amount than the invoice asks for is in your account all the same.
- An applied code is credited to the Main balance, and applying cannot be undone.
- WhiteBIT's user agreement leaves the risk of a code that came from somebody else with whoever applies it.
- Only an account whose identity WhiteBIT has verified can apply a code, and an account in the European Economic Area cannot apply a USDT code.

What the key and the account need for it:

- Taking WhiteBIT Codes needs two more endpoints enabled on the key: /api/v4/main-account/codes/apply and /api/v4/main-account/codes/history.

## Rates

The plugin adds the rate source `cexwhitebit`, which reads WhiteBIT's public price list. No API key is used for that. Its prices also go into the source `cex`, the median of the exchanges that list a market.
