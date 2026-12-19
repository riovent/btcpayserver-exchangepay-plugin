---
title: Exchange accounts
nav_order: 3
---

# Exchange accounts

Payments arrive in exchange accounts. An account is connected to a store with an API key, and from
then on the server reads the account: which assets it takes on which networks, its deposit
addresses, and its deposits.

- [Adding an account]({% link accounts/adding.md %}): the form, field by field, and the key test.
- [What the API key needs]({% link accounts/keys.md %}): the permission to give a key at each
  exchange.
- [The account's page]({% link accounts/account-page.md %}): everything a saved account can be
  told, from its role to its webhook.
- [The list of accounts]({% link accounts/list.md %}): the order, the filters and the actions.
- [An account's assets and networks]({% link accounts/account-assets.md %}): what the account
  lists at the exchange.
- [The accounts in the menu]({% link accounts/menu.md %}): the lights in the "Wallets" part of
  BTCPay Server's menu.
- [Disabling and deleting an account]({% link accounts/deleting.md %}).
- [When the exchange says no]({% link accounts/errors.md %}): how the plugin shows an exchange's
  answer.

## What to know first

**A store can have up to 50 accounts**, also several at one exchange. More accounts let more
invoices wait at the same time.

**An account is either a receiving account or a main account.** A receiving account is one payers
pay into. A main account receives nothing from payers: it is where the other accounts send what
they collected, when you switch that on. Most stores only have receiving accounts.

**An account does one thing until you allow more.** A new account only receives. Selling,
withdrawing, paying payouts and taking gift cards are switches on the account's page, all off for
a new account.

**The same exchange account can be connected to more than one store** of a server. The server
knows that it is one account: an account that an invoice of one store holds is held for the other
stores too, and their Overview then says "In use by another store".
