---
title: The first payment in three steps
parent: Getting started
nav_order: 3
---

# The first payment in three steps

Three steps are all a store needs to be paid: connect an exchange account, accept an asset, and
leave the settings as they are. Then try it with a small invoice.

## Step 1: connect an exchange account

1. Open **ExchangePay** in the store's menu and go to **Accounts**.
2. Press **Add account** and choose the exchange.
3. Fill in the form: a **Label** of your own, the **Region** where the exchange has more than one
   site, the **API key** and the **API secret**, and the **Passphrase** where the exchange's keys
   have one.
4. Press **Test key** to see what the key may do, then **Save**.

{% include picture.html file="account-new.png" alt="The form that connects a new Binance account, with the field Label, the choice of the role, the switch Enabled, the fields API key and API secret and the button Test key." caption="The form of a new account." %}

After saving, the server reads which assets and networks the account offers.
[Adding an account]({% link accounts/adding.md %}) goes through every field, and
[What the API key needs]({% link accounts/keys.md %}) names the permission to give the key.

## Step 2: accept an asset

1. Go to **Assets**. The page lists the assets your accounts reported.
2. Tick **Accept** for the assets payers may use, for example USDT.
3. Press **Save**.

{% include picture.html file="assets-list.png" alt="The Assets page with a list of assets, a tick box Accept for each and the button Save." caption="The Assets page. A ticked asset is offered on new invoices." %}

Each accepted asset becomes a payment method of BTCPay Server with the id `<ASSET>-EXCHANGEPAY`,
for example `USDT-EXCHANGEPAY`, and new invoices offer it.
[Accepting assets]({% link assets-and-networks/accepting.md %}) says how to limit an asset to some
networks.

## Step 3: look at the settings

The **Settings** page decides how the store's invoices share its accounts. The defaults work: one
invoice holds one account at a time, for the asset its payer chose. Read
[The two modes]({% link payments/modes.md %}) before you change them.

## Try it

1. Open **Overview**. It says what still keeps the store from being paid, if anything, and links
   to the page that mends it. Press **Check the rates now** to see that each accepted asset has a
   rate.
2. Create an invoice in BTCPay Server for a small amount.
3. Open its checkout, pick the asset, and pick the network you will send on. The checkout shows
   the amount, a QR code and the address.
4. Send exactly what you would send as a customer, from another wallet or account.
5. Watch the invoice: the payment is recorded as soon as the exchange reports the deposit, and it
   counts as settled when the exchange calls the deposit final.

{% include picture.html file="checkout-address.png" alt="Step 2 of the checkout after the payer picked USDT on the Tron network: the line TetherUS (USDT) on Tron (TRC20) with Change under it, the amount 25.000000, a QR code with the plugin's mark in its middle, the deposit address with a copy button, Show full address, a warning to send only USDT on Tron (TRC20), and Details." caption="The checkout after the payer picked a network." width="360" %}

{: .important }
Make one small test payment at each exchange you connect before you rely on it. The exchange
adapters were written from the exchanges' documentation and are tested with made-up answers only.

## If no address appears

The Overview page names the reason. The usual ones:

- The account is disabled or its key does not work.
- The asset is accepted, but no account that can receive takes it.
- The exchange takes no deposits on that network right now.
- The asset has no rate.
- Every account that offers the asset is held by another invoice.
  [The two modes]({% link payments/modes.md %}) says when that happens.

[When something is wrong]({% link troubleshooting.md %}) has the full list.
