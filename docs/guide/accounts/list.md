---
title: The list of accounts
parent: Exchange accounts
nav_order: 4
---

# The list of accounts
{: .no_toc }

The page **Accounts** lists the store's exchange accounts.

1. TOC
{:toc}

{% include picture.html file="accounts-list.png" alt="The Accounts page with five accounts. Each row has its place in the order, the exchange, the label and role, the status, the first characters of the API key, the last read, the last error and the links Edit, Assets, Refresh and Delete." caption="The Accounts page of the example store." %}

## The order matters

By default an invoice is given the **first free account from the top** of the list. So the
account you want used first belongs at the top.

Change the order by dragging a row by its handle, or with the arrows "Move up" and "Move down".
The new order is saved at once.

The store's settings can change this: with "The account that was unused the longest" the invoices
are spread over all the accounts instead, which leaves the longest pause before an address is used
again. [The store's settings]({% link settings/store.md %}) has the setting "Which account a new
invoice gets".

## What a row shows

| Column | What it shows |
| --- | --- |
| **Order** | The account's place among all the store's accounts, the handle and the arrows. |
| **Exchange** | The exchange the account is at. |
| **Label** | Your name for the account, and its role: "Receives payments" or "Main account". |
| **Status** | "Enabled", "Disabled", or "Key refused" when the exchange refused the key. |
| **API key** | The first four characters of the saved key, or "unreadable" when the server cannot read the stored key. |
| **Last read** | When the account's deposits were last read, or "never". An account is read while an invoice waits on it. |
| **Last error** | What the exchange last answered when something failed, and when. |

## The actions

- **Edit** opens [the account's page]({% link accounts/account-page.md %}).
- **Assets** opens [what the account lists at the exchange]({% link accounts/account-assets.md %}).
- **Refresh** reads the assets and networks the account offers again at once, for instance after
  you switched a coin or a network on or off at the exchange. The server also reads them again by
  itself, every half hour unless the settings say another time.
- **Delete** removes the account from the store after you confirm
  ([Disabling and deleting an account]({% link accounts/deleting.md %})).

## Finding an account

Above the list:

- **Search**: a part of the label or of the exchange's name.
- **Role**: every role, "Receives payments", or "Main account".
- **Status**: every status, "Enabled", "Key refused", or "Disabled".

"Filter" narrows the list and "Clear filters" shows all accounts again.

In a narrowed list the number in front of an account is still its place among all of them, and
the page says how many are shown: "Accounts shown here: 3 of 12." An account that is moved there
changes places with the accounts shown only; the others stay where they are.
