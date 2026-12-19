---
title: Taking payments
nav_order: 5
---

# Taking payments

This part follows a payment from the checkout to the invoice: what the payer sees, how the server
finds the money in your exchange account, and what you do when a payment could not be matched to
an invoice by itself.

An exchange gives an account one deposit address per asset and network. Every payer who pays to
that account on that network sends to the same address, so the address alone does not say which
invoice a deposit was meant for. Most of this part is about how the plugin knows it anyway.

- [Two ways to tell payments apart]({% link payments/modes.md %}): one invoice per account, or
  many invoices per account that differ by the amount. What "an invoice holds an account" means,
  how long it holds it, and what happens when no account is free.
- [What the payer sees]({% link payments/checkout.md %}): the checkout step by step, with every
  sentence a payer can be shown.
- [How a payment is found]({% link payments/finding.md %}): how and how often an account is read,
  which deposit goes to which invoice, and when a payment counts.
- [The invoice's page]({% link payments/invoice.md %}): what the plugin shows about a payment on
  BTCPay Server's own invoice page.
- [The Deposits page]({% link payments/deposits.md %}): everything the server read from your
  accounts, and the deposits that wait for your decision.
- [Gift cards]({% link payments/gift-cards.md %}): letting payers pay with a gift card of the
  exchange. New, and off until you switch it on.

## A payment in short

1. The payer opens the invoice's checkout, picks an asset such as USDT, and picks the network they
   will send on.
2. The plugin picks one of your exchange accounts for the invoice and shows its deposit address
   for that network. From then on the invoice **holds** the account for that asset.
3. While the invoice waits, the server reads the account's deposit history with the account's API
   key.
4. A deposit that arrives is matched to the invoice by the rules of the mode you chose, and
   written on the invoice as a payment.
5. The payment counts as settled when the exchange calls the deposit final. BTCPay Server's own
   rules then decide when the invoice is paid.
6. A deposit the rules could not match to one invoice is credited to none. It waits on the page
   **Deposits** until you credit it to an invoice yourself or set it aside.

Nothing in this needs a setting changed: with an account connected and an asset accepted, the
defaults work. [The first payment in three steps]({% link start/first-payment.md %}) shows the
shortest way there.
