---
title: The server's settings
parent: Settings
nav_order: 4
---

# The server's settings
{: .no_toc }

1. TOC
{:toc}

Almost everything about ExchangePay is set on the pages of a store. One thing is not: the list of
assets the plugin knows. BTCPay Server learns its payment methods while it starts, so this list is
read from the server's own configuration at that moment. It is a setting for the person who runs
the server, and it holds for every store.

The plugin reads this one setting from the server's configuration and no other. It has no setting
of its own for the database, for a folder, for an address or for the log: it uses BTCPay Server's
database and BTCPay Server's log.

## The setting at a glance

| About | The setting |
| --- | --- |
| **What it is for** | It adds assets to the ones that come with the plugin. |
| **Name** | `exchangepay-assets` |
| **Environment variable** | `BTCPAY_EXCHANGEPAY_ASSETS` |
| **Default** | Not set. The plugin then knows the assets that come with it and no others. |
| **Value** | A list of assets, such as `ARKM,PENDLE:8:2,MYCOIN:6:1:My Coin` |
| **Read** | Once, when BTCPay Server starts. A change needs a restart of the server. |
| **Holds for** | The whole server: every store gets the added assets. |

## What it does

An exchange account may list hundreds of coins. The plugin keeps and shows the ones it knows and
leaves the rest out. [The assets the plugin knows]({% link assets-and-networks/more-assets.md %})
has the list of the assets that come with it.

With `exchangepay-assets` you add assets to that list. After the restart each added asset is one
more payment method on the server. A store can accept it once one of its accounts that can receive
lists it, and it needs a rate before an invoice can be paid with it:
[Rates]({% link rates.md %}) says where an added asset gets one.

## Where to set it

The setting is part of BTCPay Server's own start-up configuration. The plugin finds it under each
of these spellings:

| Spelling | Where it is used |
| --- | --- |
| `exchangepay-assets` | The name of the setting itself, as the command line and the server's settings file have it. |
| `BTCPAY_EXCHANGEPAY_ASSETS` | The environment variable. |
| `exchangepay_assets`, `exchangepayassets` | Two more spellings the plugin looks under, so that the setting is also found in the form an environment variable takes once its `BTCPAY_` is cut off. |

Where more than one of them has a value, the first one in the order `exchangepay-assets`,
`exchangepay_assets`, `exchangepayassets` is used. A value that is empty or only spaces counts as
not set.

## The value

The value is a list of entries. One entry is the code of the asset, then optionally its decimals,
the decimals of an exact amount, and a name, with colons between them:

```
BTCPAY_EXCHANGEPAY_ASSETS=ARKM,PENDLE:8:2,MYCOIN:6:1:My Coin
```

[The assets the plugin knows]({% link assets-and-networks/more-assets.md %}) has the rule for each
part and what is taken when a part is left out. A few more things are good to know:

- Entries are separated by commas. A semicolon separates them as well.
- Spaces around an entry and around a part of it do not count.
- A code written in small letters is read in capital letters: `arkm` is `ARKM`.
- The decimals and the decimals of an exact amount have to be whole numbers. Where one of these
  two parts is there, it cannot be empty: `PENDLE::2` cannot be read.
- Everything after the third colon is the name, so a name can hold a colon. It cannot hold a comma
  or a semicolon, because these end the entry.
- An asset that comes with the plugin is never replaced by an entry with the same code. Of two
  entries with the same code the first one counts.
- An entry whose code BTCPay Server uses for a national currency adds nothing. The server would
  price and show such an asset as that currency.

## When the value cannot be read

A value with a mistake in it is ignored as a whole, not only the entry with the mistake. The
server starts as if the setting were not there, with the assets that come with the plugin. A typo
must not stop the server from starting.

The server's log then has a warning that starts with "ExchangePay: The setting
'exchangepay-assets' was ignored:" and gives the reason:

| The reason in the log | What is wrong |
| --- | --- |
| '1INCH' is not a valid asset code: 1 to 10 upper case letters or digits, starting with a letter. | The code is longer than 10 characters, starts with a digit, or holds something that is neither a letter from A to Z nor a digit. |
| 'X' can't be an asset code: rate rules use it for "any currency". | The code is `X`. |
| PENDLE: decimals must be between 0 and 18. | The decimals are below 0 or above 18. |
| PENDLE: decimals of the exact amount must be between 0 and 8. | The decimals of an exact amount are below 0 or above the asset's decimals. |

`1INCH` and `PENDLE` are examples: the log names the code you wrote. Where a part that has to be a
number is not one, the reason is a message of the server's runtime about a number that could not
be read.

## What the log says at each start

When BTCPay Server starts, the plugin writes down what it decided about its assets. These lines
are in the server's log:

| Line in the log | What it means |
| --- | --- |
| ExchangePay: 89 asset(s) available as payment methods | Written at every start, as a line of the level Information. The number counts the assets that have a payment method: the ones that come with the plugin and the ones you added. 89 is an example: the 90 assets that come with the plugin, less MNT, which gets no payment method. |
| ExchangePay: The setting 'exchangepay-assets' was ignored: … | The value could not be read. See above. |
| ExchangePay: MNT can't be offered: BTCPay Server uses the code for a national currency and would price the asset as that currency. | The assets named here got no payment method. The line names the assets of the plugin's own list this is true for, and the ones you added. |
| ExchangePay: no default rate rule could be added for MYCOIN. Set a rate rule for them in the store's rate settings. | The plugin could not give these assets a rate rule of its own. A store that wants to accept one of them needs a rate rule for it. [Rates]({% link rates.md %}) says how. |
| ExchangePay: payouts from exchange accounts are not offered, because BTCPay Server's network object could not be built: … | Written as an error. No payout from an exchange account is on offer on this server. This is not caused by a setting, and only the payouts are left out. |

The three lines in the middle are warnings. Where the log shows lines of the level Information,
the first line shows whether a change was read: its number is larger by one for each added asset
that got a payment method.

## Changing and removing it

- **Adding an entry.** Add it to the value and restart the server. The stores keep everything
  they have.
- **Taking an entry out.** After the restart the plugin no longer knows the asset, so it is no
  longer a payment method on the server.
- **Removing the plugin.** The setting is not part of the plugin's data. When the plugin is
  removed from the server, take `exchangepay-assets` out of the server's configuration by hand.
  [Removing the plugin]({% link removing.md %}) lists it under what stays.

## A setting of development builds

A build of the plugin that a developer makes for trying things out reads one more setting,
`exchangepay-standin` (environment variable `BTCPAY_EXCHANGEPAY_STANDIN`). It points the accounts
of one exchange at a small stand-in server on the same machine in place of the real exchange. The
released package has none of this: there the setting is not read and changes nothing.

## Settings of BTCPay Server the plugin relies on

These are not the plugin's settings, but the plugin lives on them:

- **The database.** The plugin keeps its tables in BTCPay Server's own PostgreSQL database, the
  one named in the server's `postgres` setting (environment variable `BTCPAY_POSTGRES`), in a
  schema of its own.
- **The server's version.** The plugin asks for BTCPay Server
  {{ site.data.version.btcpayserver }} or later. [What you need]({% link start/requirements.md %})
  has the whole list.
