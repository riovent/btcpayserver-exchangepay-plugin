---
title: Disabling and deleting an account
parent: Exchange accounts
nav_order: 7
---

# Disabling and deleting an account
{: .no_toc }

1. TOC
{:toc}

## Disabling

Switch **Enabled** off on the account's page and save.

- A disabled account gets no new invoices.
- Payments for invoices it already has are still found: the account is still read while such an
  invoice waits.
- Its light in the menu is grey, with "Switched off."
- Everything about it stays: its key, its settings, its deposits. Switch "Enabled" on again to
  use it again.

Disable an account when you want it out of use for a while, and as the first step before you
delete one that invoices still wait on.

## Deleting

Press "Delete" in the list of accounts, or **Delete account** at the bottom of the account's page,
and confirm:
"This account will be removed from this store. Payments already recorded stay as they are."

What goes:

- the account, with its stored key, its webhook address and the deposit addresses the server
  remembered for it;
- its line in the menu;
- the account's part of the settlement ledger: it is closed when no other account of the store
  reads the same exchange account, because nothing could sell or send what it holds any more.

What stays:

- every payment already recorded on an invoice;
- the deposits the plugin read from the account, the settlement runs, the payout withdrawals and
  the gift card entries. Their pages then name "an account no longer on this store".

Nothing changes at the exchange. The account there, its balance and its API key are untouched;
delete the key at the exchange yourself when nothing else uses it.

## When an account cannot be deleted yet

The plugin refuses to delete an account that it still needs, and says why:

| What the page says | What to do |
| --- | --- |
| An invoice still holds this account. Disable the account and delete it once no invoice holds it. | The payment of that invoice could no longer be found. Disable the account; delete it when the open invoices are paid or have expired and the time the settings keep an account after that is over. |
| A store's settlement settings name this account as its main account. Choose another one there, or none, first. | Change "Send to my main account" in the [settlement settings]({% link settings/settlement.md %}). |
| A sale, a transfer or a payout of this account has not ended. Delete the account once it has ended. | The request can only be looked up at the exchange with this account's key. The Settlement page and the payout withdrawals show what is open. |
| A transfer to this account is planned or has not arrived yet. Delete the account once it has arrived. | For a main account: wait until the transfer was seen among its deposits. |
| A gift card's code was sent for this account and its outcome is still looked up with the account's key. Delete the account once that has ended. | The page "Gift cards" shows the entry. |
| A request of this account was not found at the exchange and is still looked for with the account's key. Delete the account once that has ended. | The plugin keeps looking for such a request until a date of its own. Wait for it. |

## Taking the whole plugin off

Deleting every account does not remove the plugin's data.
[Removing the plugin]({% link removing.md %}) describes how the plugin and its tables are taken off
a server.
