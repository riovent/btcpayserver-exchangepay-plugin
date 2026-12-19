---
title: The assets the plugin knows
parent: Assets and networks
nav_order: 4
---

# The assets the plugin knows
{: .no_toc }

1. TOC
{:toc}

## Why there is a list

BTCPay Server learns its payment methods when it starts. So the assets that can become a payment
method are fixed at start-up: the ones that come with the plugin, plus the ones the owner of the
server adds.

An exchange account may list hundreds of other coins. The plugin keeps and shows the ones on this
list and leaves the rest out.

## The assets that come with the plugin

{% include generated/assets.md %}

"Decimals" is how many decimals of an amount the plugin keeps and shows. "Decimals of an exact
amount" is how fine the amount is that a payer is asked for when payments are told apart by their
amount ([The two ways to tell payments apart]({% link payments/modes.md %})). It is coarse on
purpose: every wallet and every exchange must be able to send exactly that amount.

{: .note }
An asset whose code BTCPay Server uses for a national currency gets no payment method, because
BTCPay Server would price and show it as that currency. That is why MNT (Mantle) is on the list
and cannot be accepted: MNT is the Mongolian tögrög there.

## Adding an asset

More assets can be added when the server starts, with the setting `exchangepay-assets`, which is
the environment variable `BTCPAY_EXCHANGEPAY_ASSETS`. This is a step for the owner of the server,
and the server has to be restarted after it.

Its value is a list, separated by commas:

```
BTCPAY_EXCHANGEPAY_ASSETS=ARKM,PENDLE:8:2,MYCOIN:6:1:My Coin
```

Each entry is `CODE`, then optionally `:decimals`, `:decimals of an exact amount` and `:name`:

| Part | Rule | When left out |
| --- | --- | --- |
| Code | 1 to 10 upper case letters or digits, starting with a letter. Not `X`, which BTCPay Server's rate rules read as "any currency". | |
| Decimals | 0 to 18. | 8 |
| Decimals of an exact amount | 0 up to the decimals. | 2, or the decimals where they are fewer |
| Name | Any text. | The code |

- An asset that comes with the plugin is never replaced by an entry of the same code.
- A value that cannot be read is ignored as a whole, and the server's log says why: a typo must
  not stop the server from starting.

After the restart the asset shows on the Assets page of a store once an account that can receive
lists it. It still needs a rate: [Rates]({% link rates.md %}) says where an added asset gets one.

## The networks

{% include generated/networks.md %}

The plugin recognises these networks under the many names and codes the exchanges use for them. A
network an exchange lists that is not here is still offered: it is shown under the exchange's own
name for it, without a block explorer link, until you give it one on the
[Names page]({% link assets-and-networks/names.md %}).
