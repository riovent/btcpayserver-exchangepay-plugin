---
title: The networks of an asset
parent: Assets and networks
nav_order: 2
---

# The networks of an asset
{: .no_toc }

"Networks" in a row of the Assets page opens the page of one asset, for example "USDT payments".

1. TOC
{:toc}

{% include picture.html file="asset-page.png" alt="The page USDT payments of the example store. A ticked box Accept USDT; the choice between Every network my accounts take it on, which is chosen, and Only the networks ticked below; a table of three networks with the accounts that take each and the smallest deposit; and the section Remove with the button Remove USDT." caption="The page of one asset." %}

## Accept

**Accept USDT** is the tick of the Assets page. New invoices offer the asset while it is ticked. A
payer who picks it gets an address only while an account that can receive takes it.

## Which networks

- **Every network my accounts take it on.** Payers choose among all of them, also a network an
  account starts to offer later. This is the default.
- **Only the networks ticked below.** Payers choose among the ticked networks that an account
  takes the asset on at that moment. A network that appears later is not offered until you tick
  it.

Limit the networks when you do not want payments on a network at all, for example one with high
fees for the payer, or one your bookkeeping does not follow.

## The table of networks

| Column | What it shows |
| --- | --- |
| **Offer** | The tick, used with "Only the networks ticked below". |
| **Network** | The network's name in this store. "Payers have to add a memo or tag to the transfer." stands under a network that needs one. |
| **Accounts that take it** | The store's accounts that take the asset on this network now. "None right now. Chosen earlier; it is offered again when an account takes it." stands there for a network you ticked that no account takes at the moment. |
| **Smallest deposit** | The smallest deposit the exchange credits, or "none reported". |

{: .warning }
An exchange does not credit a deposit below its smallest deposit. Where accounts differ, the
largest of their figures is shown. Keep your smallest invoice above it: a payment below the
exchange's minimum arrives at the exchange and is not credited to your account.

A change here also applies to invoices that already offer the asset and have not shown an address
yet.

## Remove

The section **Remove** has one button, named after the asset: **Remove USDT**. After you confirm,
it takes the asset out of this store together with the networks chosen here. To stop offering an
asset on new invoices and keep open invoices payable, untick "Accept USDT" instead.

## Networks that need a memo or tag

On some networks an exchange gives every customer the same address and tells deposits apart by a
memo, a tag or a comment: the XRP Ledger, Stellar, TON, Hedera, Cosmos Hub and others. A payment
without it reaches the exchange and is not credited to your account by itself.

The checkout shows the memo under the address and says: "Send to this address only together with
the memo or tag below it. A transfer without the memo or tag is not credited and can be lost."
Whether a network needs one comes from the exchange account where it says so, and from
[the store's names]({% link assets-and-networks/names.md %}) where it does not.
[The networks the plugin knows]({% link assets-and-networks/more-assets.md %}#the-networks) marks
the ones that usually need one.
