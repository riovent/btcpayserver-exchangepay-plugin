---
title: The account's page
parent: Exchange accounts
nav_order: 3
---

# The account's page
{: .no_toc }

"Edit" in the list of accounts, or the account's line in the menu, opens the page of a saved
account. It is the form you filled in when you added the account, with more on it. This page goes
through it from top to bottom.

1. TOC
{:toc}

{% include picture.html file="account-page.png" alt="The top of the page of a saved Binance account, here the account Shop till. A green light with the sentence No trouble. Networks payers can pay on here: 4. Under it the section Account with the label, the role and the switch Enabled, and the section Selling. The sections Sending to the main account, Paying payouts, Gift cards, API key, Settings of its own and Assets and networks follow further down the page." caption="The top of the page of a saved account." %}

## The light at the top

The page opens with the account's light and a sentence that says why it has it. It is the same
light and the same sentence the account has in the menu;
[The accounts in the menu]({% link accounts/menu.md %}) lists every one of them.

Under it, when there is one, stands the account's **last error**: what the exchange answered, in
the exchange's own words, and when. An account whose key the exchange refused says so here: "This
account's key does not work, so the account is not read any more. Check the key at the exchange,
enter a new one if needed, and save: saving makes the server try again."

## Account

**Label**, **Region** and **Country of the account holder** are the fields of the form for a new
account ([Adding an account]({% link accounts/adding.md %})).

### Role

An exchange account is either one or the other on this server:

- **Receives payments.** Payers are sent to it.
- **Main account.** It receives nothing from customers: settled funds are sent here. A main
  account is never given to an invoice, it does not sell, it does not withdraw and it takes no
  gift cards. So a transfer that arrives there can never be taken for a payment.

Making an account the main account switches its selling and withdrawing off.
[Settlement]({% link settlement/index.md %}) says how a main account is used.

### Enabled

A disabled account gets no new invoices. Payments for invoices it already has are still found.
Disable an account to take it out of use for a while, or before you delete it.

## Selling

{: .new }
New: tested against simulated exchanges only. Start with small limits and look at the first runs.

**This account may sell.** When the store settles automatically, what this account received is
sold here with a market order, within the limits of the store's settings.

Switching it on asks the exchange again what the key may do. A key that may not trade, or that may
withdraw without being restricted to this server's IP address, is refused, and nothing is saved.
The section shows what the key needs for selling at this exchange.

**Sell for.** The asset this account sells for. Left on the first choice, it follows the store's
choice, or the choice the store made for all accounts of this exchange. Choose another asset when
this exchange does not trade the store's choice for you. Some exchanges do not offer USDT to
customers in the European Economic Area; USDC is the usual choice there.

A section that cannot be used says why in one line and shows no switch: a main account does not
sell, the exchange does not let the account sell through its API, or what the account may do has
not been read from the exchange yet.

[What an account may do]({% link settlement/accounts.md %}) describes selling in full.

## Sending to the main account

{: .new }
New: tested against simulated exchanges only. Start with a small smallest transfer and look at the
first transfers.

**This account may withdraw.** When the store sends settled funds to its main account, they leave
this account by withdrawal, only to an address read from the main account with that account's own
key.

Switching it on asks the exchange again what the key may do. A key that may not withdraw, or that
is not restricted to this server's IP address, is refused, and nothing is saved.

**Networks for transfers.** Up to six choices, first choice first.

- Choose none, and every transfer goes over the network with the lowest fee of all the networks
  both accounts have, by the fees the exchange reports when the transfer is planned, and over no
  other. A transfer that network does not take waits.
- Choose networks, and a transfer only uses a network chosen here: the first one both accounts
  have whose address can be used, whatever its fee.

## Paying payouts

{: .new }
New: tested against simulated exchanges only. Start with small payouts and look at the first ones.

**This account may pay payouts.** The store's payouts with an ExchangePay payout method can then be
paid from this account, by a withdrawal to the recipient's address.

- A payout is only paid when a person who may manage payouts presses "Send" for it and confirms
  what the page shows. Nothing is paid automatically.
- The recipient receives exactly the payout's amount. The exchange's withdrawal fee is the store's
  and leaves this account with it.
- It needs "This account may withdraw" above.

[Payouts]({% link payouts/index.md %}) describes it in full.

## Gift cards

{: .new }
New: tested against simulated exchanges only. No gift card was redeemed at an exchange with this
plugin yet. Try it first with a card of a small amount of your own.

The section is there at the exchanges that redeem a gift card through their API.

**Payers may pay invoices with a ...** (the name of the exchange's card). The checkout of the
store's invoices then has a step where a payer types what is on the card. The plugin redeems the
card into this account with the account's key, and what the card held is written on the invoice as
a payment.

Switching this on asks the exchange nothing: whether the key may redeem shows with the first card
a payer enters. **Before you switch this on** lists what the exchange's own terms say about such
cards; read them first.

[Gift cards]({% link payments/gift-cards.md %}) describes it in full.

## API key

**Creating the key at the exchange** repeats the hints of
[What the API key needs]({% link accounts/keys.md %}) for this exchange.

A saved key is never shown again. The page shows its first four characters and says: "Leave the
fields below empty to keep it. To replace it, enter the new key completely." A new key needs all
its parts again: the key, its secret and, where it has one, its passphrase.

**Test key** asks the exchange what the key may do and saves nothing. With empty fields it tests
the saved key.

"Unreadable on this server - enter the key again" stands there when the server cannot decrypt the
stored key any more, for example after the server's own keys were replaced. Enter the key again.

## Messages from the exchange

This section is there where the exchange can call the server about a deposit the moment it
arrives. Without it, deposits are still found by reading the account, only a little later.

- **Webhook secret.** The secret the exchange shows when you switch its webhook on, if it has
  one. "Remove the saved webhook secret" deletes a saved one.
- **Webhook address.** The address the exchange has to call. It starts with your server's address
  and ends with a secret part. The complete address is shown **once**, when it is made: copy it
  then and enter it at the exchange.
- **Make a new address.** If you did not copy the address, or think somebody else knows it, make a
  new one. The old address stops working at once, so enter the new one at the exchange.

For a new account the address is made after the account is saved. The hints in the section say
where the exchange's site has its webhook settings.

## Settings of its own

The store's settings hold for every account. This account, and all accounts at its exchange, can
have other values: how long it is kept for an invoice, how often it is read, what and how much it
sells and sends.

The section says how many values of its own the account has, and how many its exchange has in
this store, which hold for the account where it has none. Two buttons open the two forms:
**Settings of this account** and **Settings of all ... accounts** (of its exchange).
[Settings of an exchange or an account]({% link settings/own.md %}) describes them.

## Assets and networks

How many assets the account offers for deposits and when they were last read.

- **See its assets and networks** opens [the account's list]({% link accounts/account-assets.md %}).
- **Refresh** reads them again at once, for instance after you switched a coin or a network on or
  off at the exchange.

## Delete

**Delete account** removes the account from this store after you confirm.
[Disabling and deleting an account]({% link accounts/deleting.md %}) says what stays and when an
account cannot be deleted yet.
