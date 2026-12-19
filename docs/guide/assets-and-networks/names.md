---
title: Names
parent: Assets and networks
nav_order: 3
---

# Names
{: .no_toc }

The page **Names** decides what this store calls assets and networks, in its checkout and on its
pages. It also holds each network's block explorer and whether a network needs a memo or tag.

1. TOC
{:toc}

{% include picture.html file="names.png" alt="The Names page with the list Networks, cut after its first six rows. Each row has the network, the name it is shown as with where the name comes from, a field Your name, a field Block explorer address and a choice Memo or tag. The first five networks are the ones the accounts of the example store list, each named From the plugin's list. The sixth, abstract, reads None of your accounts lists it now." caption="The Names page, list \"Networks\"." %}

## Where a name comes from

Exchanges do not agree on names. One calls a network "TRC20", another "Tron (TRC20)", a third
"TRX". The plugin gives every asset and every network one name in a store, taken from the first of
these that has one:

1. **Your name**: a name you typed on this page.
2. **An exchange account**: the name an account reported when it was last read. Of several
   accounts that name the same thing, the first in the store's order of accounts gives the name.
3. **The plugin's list**: the name that comes with the plugin.
4. **No name, so its code.**

"Where you typed no name, show" turns 2 and 3 around for the whole store:

- **The name an exchange account gives, then the plugin's.**
- **The plugin's own name, then an exchange account's.** Choose this when you want the same names
  whatever exchange an account is at.

## The two lists

The page has two lists, **Assets** and **Networks**. Each row shows what the thing is shown as
now and where that name comes from. Under it stand the name an exchange account gives, where an
account gives one of its own, and the name of the plugin's list.

A network's name that an account reports counts as the account's own only when it says something
else than the network's usual name or code. So in the example store every network of the picture
is named "From the plugin's list", and only the plugin's name stands under it.

Type a name in **Your name** and press **Save** to use it instead of both. Empty the field to go
back to the name it had.

A network that none of your accounts lists now says so; its name is kept for the invoices and
deposits that still mention it.

## Block explorer address

Only in the list "Networks". A block explorer address is where a transaction of the network can
be looked at: it starts with `https://` and holds `{0}` where the transaction id goes, for
example `https://tronscan.org/#/transaction/{0}`.

The store's pages link a deposit's or a withdrawal's transaction to it. Empty the field to use
the address of the plugin's list.

## Memo or tag

Only in the list "Networks". The choices are "As the plugin's list says" (with what it says:
needed or not needed), "Needed" and "Not needed".

An exchange account that says whether its deposits on a network need a memo or tag is always
believed. "Memo or tag" only decides for a network where no account says.

{: .warning }
Set "Not needed" only when you are sure. Where an exchange needs a memo and the checkout shows
none, a payment reaches the exchange and is not credited to your account by itself.

## Finding a name

Each list is shown a page at a time.

- **Search**: a part of the id or code, or of a name.
- **Show**: every name, the names you typed, the names from an exchange account, the names from
  the plugin's list, or the things without a name.

{: .important }
"Save" saves the fields shown on the page; everything else stays as it is. Save before you move
to another page, to the other list, or change the filters.

## When a new name shows

The names of the exchange accounts are the ones they reported when they were last read. The
server reads them again by itself, every half hour unless the settings say another time; "Refresh"
on the Accounts page does it at once.

An invoice that is open keeps the names its payer was shown.
