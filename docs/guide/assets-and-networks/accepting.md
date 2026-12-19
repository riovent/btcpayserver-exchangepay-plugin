---
title: Accepting assets
parent: Assets and networks
nav_order: 1
---

# Accepting assets
{: .no_toc }

The page **Assets** ("Assets and networks") lists what this store's payers can pay with through
its exchange accounts.

1. TOC
{:toc}

{% include picture.html file="assets-list.png" alt="The Assets page. A row for each asset with a box Accept, the asset's code and name, the networks payers can choose, and a link Networks. USDT and USDC are ticked, BTC is not." caption="The Assets page of the example store." %}

## Accept an asset

Tick **Accept** for the assets payers may use and press **Save**.

- New invoices offer every asset you tick, on every network your accounts take it on unless you
  choose networks for it.
- An asset you untick is not offered on new invoices any more. An invoice that already offers it
  can still be paid with it.

The list holds what the accounts that can receive reported when they were last read. The server
reads them again by itself, every half hour unless the settings say another time; "Refresh" on the
Accounts page does it at once.

## What a row shows

| Column | What it shows |
| --- | --- |
| **Accept** | The tick. |
| **Asset** | The asset's code and its name in this store. |
| **Networks payers can choose** | The networks on which an account that can receive takes the asset now. "Only the networks you chose." stands there when you limited them. |
| **Actions** | "Networks" opens [the asset's page]({% link assets-and-networks/networks.md %}). |

Two notes can stand in place of the networks:

- **Not payable.** The asset is accepted, and no account that can receive takes it right now, or
  none takes it on a network you chose. A new invoice can still show the asset in its checkout,
  but a payer who picks it there gets no address to pay to. Look at the accounts, or at the
  asset's networks.
- **Settings unreadable.** The saved settings of the asset can't be read. A payer who picks it
  gets no new address until its settings are saved again: open the asset and save it.

## Finding an asset

The list shows 50 assets on a page, or 100, 250 or 500.

- **Search**: a part of the code or of the name.
- **Show**: every asset, the accepted ones, the ones not accepted, or "Accepted, but not payable".

{: .important }
"Save" saves the ticks of the assets shown on the page; every other asset stays as it is. Save
before you move to another page or change the filters.

## An asset that is not on the list

Some exchanges have to be asked about each asset on its own; today that is Kraken. The list then
holds the exchange's most used assets and the ones this store has settings for.

Under the list, **An asset that is not on the list** asks such an exchange about one more asset:
choose the asset and press "Ask and accept". If the account takes it, the asset is accepted.

An asset that no list offers at all is one the plugin does not know.
[The assets the plugin knows]({% link assets-and-networks/more-assets.md %}) says how it is added.

## When the page has nothing to list

| The page says | What to do |
| --- | --- |
| No exchange account is connected yet. | [Add an account]({% link accounts/adding.md %}). |
| None of this store's accounts can receive right now: they are disabled, or their key does not work. | Enable an account, or enter a key that works. |
| The accounts that can receive reported no asset this server has a payment method for. | "Refresh" on the Accounts page reads them again. If it stays, the account takes none of the assets the plugin knows. |
