---
title: The accounts in the menu
parent: Exchange accounts
nav_order: 6
---

# The accounts in the menu
{: .no_toc }

BTCPay Server's menu has a part "Wallets", where the store's Bitcoin and Lightning wallets stand
with a small light. The store's exchange accounts stand there too.

1. TOC
{:toc}

{% include picture.html file="wallets-menu.png" alt="The part Wallets of BTCPay Server's menu: Bitcoin and Lightning with grey lights, because the store has neither wallet, and under them five exchange accounts, each with a light. Three are green, one is red, one is grey. Under one green account stands a red line, USDC on Solana, for a network on which the exchange takes no deposits now." caption="The store's exchange accounts in the \"Wallets\" part of the menu." width="380" %}

## One line for each account

Each account has one line, in the order of the Accounts page. The line carries the account's label
and leads to the account's page. Resting the pointer on a line shows the reason for its light in a
sentence, and the account's page has the same light and the same sentence at its top.

The lines are for the people who may change the store's settings.

## What a light says

### Green: no trouble

| The sentence | What it means |
| --- | --- |
| No trouble. Networks payers can pay on here: 4. | The account is read, and payers can pay there on that many networks. |
| No trouble. Networks payers can pay on here: 2. Closed at the exchange now: 1. | As above, and the exchange takes no deposits now on some networks the store uses there. Those stand under the account as red lines. |
| No trouble. A main account only receives transfers. | A main account. |

### Red: somebody has to look

| The sentence | What to do |
| --- | --- |
| Its key does not work: the exchange refused it, or the stored key can't be read on this server. Check the key and enter it again on the account's page. | The account is not read any more. Check the key at the exchange and enter it again on the account's page, then save. Where the server could not read the key it had stored, entering it again is all it takes. |
| The exchange refused its key when money was to be moved. Check what the key may do, then test it. | A sale, a transfer or a payout was refused. Give the key the right it needs and press "Test key". |
| A call to the exchange failed, and no read of the account has worked since. | The account's page shows what the exchange answered. A failure that follows a working call within three minutes is not shown: one failed call is not trouble yet. |
| Its assets and networks could not be read the last 2 times. | The server reads them again by itself once they are older than the setting "Read an account's assets and networks again after" allows: 30 minutes unless you changed it. A read that failed is tried again half an hour later, and after longer waits when it fails again. Two failed reads in a row turn the light red; the number counts on while it lasts. |
| The exchange takes no deposits now on any network the store uses here. | Nothing can be paid there now. It turns green by itself once the exchange opens a network again and the account was read. |

### Grey: nothing is wrong and nothing is paid there

| The sentence | What it means |
| --- | --- |
| Switched off. | The account is disabled. |
| Its assets and networks have not been read yet. | A new account, a moment after it was saved. "Refresh" reads them at once. |
| Nothing can be paid here yet: the store accepts nothing this account takes. | Accept an asset the account takes on the [Assets page]({% link assets-and-networks/accepting.md %}). |

## The networks under an account

A green light does not say that every network is open. So under a green account stand the networks
the store uses there **on which the exchange takes no deposits now**, as red lines: up to three,
and a line such as "2 more closed" for the rest.

While one of the account's pages is open, **every network the account lists for an asset the
store accepts** stands under it instead, as a line such as "USDT · Tron (TRC20)". An asset the store
does not accept has no line at all, on any network.

| Light | The sentence | When |
| --- | --- | --- |
| Green | Payers can pay USDT on Tron (TRC20) here. | The store accepts the asset on this network, and the exchange takes deposits on it. |
| Red | The exchange takes no USDT deposits on Tron (TRC20) now. | The store accepts the asset on this network, and the exchange takes no deposits on it now. |
| Red | Payers are not sent here: the exchange refused the account's key. | The store accepts the asset on this network, and the exchange refused the account's key. |
| Grey | The store does not accept USDT on Tron (TRC20). | The store accepts the asset, but on other networks only. |
| Grey | Payers are not sent here: the account is switched off. | Every line of a disabled account. |

Up to eight lines are shown, the ones to look at first, and "Assets and networks" under them leads
to the whole list. A network's line opens
[the account's list]({% link accounts/account-assets.md %}) narrowed to the asset and the network.

A main account only receives transfers, so it has no such lines.

{% include picture.html file="wallets-menu-open.png" alt="The Wallets part of the menu while the page of the account Online shop is open. Under that account stand its networks: USDC on Solana in red, USDT on Ethereum (ERC20) in green, USDT on Tron (TRC20) in green, and a link Assets and networks." caption="The networks of the account whose page is open." width="380" %}

## Many accounts, and none

A store with more than eight accounts has eight lines, the open account and the ones in trouble
first, and a line **"All exchange accounts"** with their number. Its light tells about the
accounts that are not shown: red when one of them is in trouble, green when none is, grey when
they are not in use.

A store without an exchange account has one grey line, **"Exchange accounts"**, that leads to
where one is added.

## What the lights are made from

The menu asks no exchange anything. It shows what the server already noted: the key test, how the
last calls went, and the reading of the account's assets and networks. The server reads those again
after the time of the setting "Read an account's assets and networks again after" on the
[Settings page]({% link settings/store.md %}), which is 30 minutes unless you changed it.

- **It shows no balance.**
- **A network that an exchange closed shows as closed after the next reading**, or after "Refresh".
- What changes on the plugin's own pages shows with the next page. What the server notes by itself
  can take up to fifteen seconds to show.
