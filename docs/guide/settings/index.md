---
title: Settings
nav_order: 9
---

# Settings

What ExchangePay does for a store is set in four places. This part of the guide goes through each
of them, setting by setting: what a setting is for, the value it starts with, the values it takes,
and what changes when you change it.

- [The store's settings]({% link settings/store.md %}): the first form of the page "Settings". How
  the store's invoices share its exchange accounts, how long an account is kept for an invoice,
  and how often an account is read.
- [Settlement settings]({% link settings/settlement.md %}): the second form of the same page.
  Whether the store sells what it received and sends it to a main account, when it does, and
  within which limits.
- [An account's own settings]({% link settings/own.md %}): the page "Settings per exchange and
  account". Most of the two forms can have another value for all the store's accounts at one
  exchange, or for one account.
- [The server's settings]({% link settings/server.md %}): what the person who runs the server
  sets in BTCPay Server's configuration. This is one setting.

## Where each kind is found

| Kind | Where it is | Who can change it |
| --- | --- | --- |
| **The store's settings** | The store's **ExchangePay** entry in the menu, then **Settings**. The form at the top of the page, with the button **Save**. | Who may change the store's settings |
| **Settlement settings** | The same page, section "Settlement", with its own button **Save settlement settings**. | Who may change the store's settings |
| **Values for an exchange or an account** | **Settings per exchange and account** on the Settings page, or **Settings of this account** on an account's page. | Who may change the store's settings |
| **The server's settings** | BTCPay Server's configuration. It is read when the server starts. | Who runs the server |

The two forms of the Settings page are saved apart. **Save** stores the upper form and leaves the
settlement settings as they were; **Save settlement settings** stores the section "Settlement" and
leaves the upper form as it was. A value you typed into the other form and did not save is lost.

## Three layers, and which one wins

The store's settings hold for every account of the store. An exchange, and a single account, can
have a value of its own for most of them. The page says it in one sentence: "An account's value
comes first, then its exchange's, then the store's."

So when the plugin needs a setting for an account, it looks in this order:

1. the account's own value, if it has one;
2. the value set for all the store's accounts at that exchange, if there is one;
3. the store's value.

Some settings have one value for the whole store and no other, for example how payments are told
apart, or whether settlement is on. [An account's own settings]({% link settings/own.md %}) lists
which is which.

## When a change takes effect

- **The store's settings** apply to addresses that are handed out after you save. An invoice that
  holds an account at that moment keeps the address and the amount it was given.
- **Values of an exchange or an account** hold from the moment they are saved. An invoice that is
  open keeps the address and the amount it was given.
- **Settlement settings** hold from the moment they are saved. While settlement is on and does not
  start only by hand, the plugin looks at what the store has to settle right after the save.
- **The server's setting** is read once, at start-up. A change needs a restart of BTCPay Server.

## Settings that are somewhere else

Not everything that can be set is on the Settings page.

- **What one account is and may do**: its role, whether it is enabled, whether it may sell,
  withdraw, pay payouts or take gift cards, the asset it sells for, and the networks its transfers
  use. These are on [the account's page]({% link accounts/account-page.md %}).
- **Which assets the store accepts, and on which networks**:
  [Accepting assets]({% link assets-and-networks/accepting.md %}) and
  [The networks of an asset]({% link assets-and-networks/networks.md %}).
- **What assets and networks are called in the store**:
  [Names]({% link assets-and-networks/names.md %}).
- **Rates**: an invoice needs a rate for the asset its payer picks, and BTCPay Server works it out
  with the store's own rate rules. [Rates]({% link rates.md %}) has the details.
- **The store's payment tolerance** is BTCPay Server's own setting. The plugin uses it when
  payments are told apart by their amount: a deposit that is short by no more than the tolerance
  still counts.
