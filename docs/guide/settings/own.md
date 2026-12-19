---
title: An account's own settings
parent: Settings
nav_order: 3
---

# An account's own settings
{: .no_toc }

The store's settings hold for every account of the store. An exchange, and a single account, can
have a value of its own in place of the store's. So one exchange can be read less often than the
others, one account can sell while the others do not, and one account can hand its funds on only
after you approved it.

1. TOC
{:toc}

## Three layers

A value can be set in three places:

| Layer | Holds for | Where it is set |
| --- | --- | --- |
| **The store** | Every account of the store | The [Settings page]({% link settings/store.md %}) and its section [Settlement]({% link settings/settlement.md %}) |
| **An exchange** | Every account of the store at that exchange, also accounts you connect there later | The page "Settings of … accounts", for example "Settings of Binance accounts" |
| **An account** | That one account | The page "Settings of the account "…"" |

"An account's value comes first, then its exchange's, then the store's. Where nothing is set here,
the store's settings hold."

A value of an exchange or an account is a value "of its own". A new store has no value of its own
anywhere, and every account follows the store's settings.

## The list: Settings per exchange and account

Press **Settings per exchange and account** in the section "Other values for an exchange or an
account" of the Settings page. The page that opens is called "Settings per exchange and account",
with the line "Values that hold for the accounts at one exchange, or for one account, in place of
the store's." **Back** leads to the Settings page.

{% include picture.html file="own-settings-list.png" alt="The page Settings per exchange and account: the filter with Search, Show and Values of its own, and a table with one row for each exchange and each account. One exchange row shows two values of its own, one account row shows one, and the other rows show None. Each row has the action Change." caption="Every exchange and every account of the store, with the values each has of its own." %}

The table has a row for each of the eleven exchanges and for each account of the store.

| Column | What it shows |
| --- | --- |
| **Exchange or account** | The name, with a mark "Exchange" or "Account". Under an exchange stands how many accounts the store has there, or "The store has no account there." Under an account stands the name of its exchange. An account can also carry the marks "Main account" and "Disabled". |
| **Values of its own** | Each value the row has of its own, as the setting's name and the value, or "None". |
| **Actions** | **Change** opens the row's page. |

Above the table is a filter:

| Field | What it does |
| --- | --- |
| **Search** | "A part of a name or of a setting's name". Finds the rows whose name holds the text, an account also by the name of its exchange, and the rows that have a value of their own for a setting whose name holds it. Large and small letters count the same. |
| **Show** | "Exchanges and accounts", "Exchanges" or "Accounts". |
| **Values of its own** | "With and without", "With values of its own" or "Without". |

Press **Filter** to apply it and "Clear filters" to see everything again. A long list is shown page
by page. Where the page shows fewer rows than the list has, because of the filter or because the
list has more pages, a line such as "Shown here: 20 of 61." says how much of it you see.

A store without accounts reads: "The store has no exchange account yet, so only exchanges are
listed. What you set for an exchange holds for the accounts you connect there later."

The same pages open from an account's page. Its section "Settings of its own" says how many values
the account has, "This account has 2 value(s) of its own." or "This account has no value of its
own.", and has the buttons **Settings of this account** and **Settings of all … accounts**, with
the exchange's name.

## The page of one exchange or one account

{% include picture.html file="own-settings-edit.png" alt="The page Settings of the account Shop till down to its groups Taking payments and Reading the account. Above the groups the page says that Binance has 2 values of its own in this store. The list What one invoice holds shows No value of its own with the value above in brackets; one number field holds a value of its own, 20 minutes; the other number fields are empty and show the value above in grey. Under each field stands a line that starts with Without a value of its own and says whether that value is the store's or that of Binance accounts, then the range and a help text." caption="The page of one account. Under each field stands the value that holds without a value of its own, and where it comes from." %}

The page of an exchange is called "Settings of Binance accounts", with the exchange's name. It
says: "What is set here holds for every account of this store at Binance, but for an account that
has a value of its own."

The page of an account is called "Settings of the account "…"", with the account's label. It says:
"What is set here holds for this Binance account alone, before the values of its exchange and of
the store."

### Setting a value

Each setting is one field. "Leave a field empty, or choose the first entry of a list, to have no
value of its own there: the value named under the field then holds."

- **A number**: type it into the field. An empty field shows, in grey, the value that holds
  without one.
- **A list**: choose an entry. The first entry of every list is "No value of its own", with the
  value that holds without one in brackets, for example "No value of its own (Yes)".

Press **Save** at the top. The page answers "The values were saved and hold from now on. An
invoice that is open keeps the address and the amount it was given."

### Seeing where a value comes from

Under each field the page says what holds when the field is left empty, and from where:

- "Without a value of its own: 60 seconds, the store's value." The store's setting would hold.
- "Without a value of its own: 30 seconds, the value of Binance accounts." The exchange has a
  value of its own, and it would hold for this account. This line can only stand on the page of an
  account.

The page of an account whose exchange has values of its own also says so at the top, "Binance has
2 value(s) of its own in this store. They hold for this account where it has none.", with a link
to the exchange's page.

Under the line follow the range the value has to be in and what the setting does.

### Taking a value away

- **One value**: empty its field, or choose the first entry of its list, and save.
- **All values**: the section "Back to the values above" below the fields has the button
  **Remove all values of its own**. For an exchange it "Takes away every value Binance has of its
  own in this store. The store's values then hold for its accounts." For an account it "Takes away
  every value this account has of its own. The values of its exchange and of the store then hold
  for it." The section is only there while the exchange or the account has a value of its own.

Afterwards the page answers "Binance has no values of its own any more. The store's values hold
for its accounts, but for accounts that have their own." or "The account "…" has no values of its
own any more. The values of its exchange and of the store hold for it."

### More on the page of an exchange

Below the fields, "The store's accounts at this exchange" lists the store's accounts there, each
with "no value of its own" or the number of values it has. Without accounts it says: "The store
has no account there yet. What is set here holds for the accounts you connect there later."

### What holds for the whole store

Every page ends with the section "What holds for the whole store" and a link to the store's
settings. "These have one value for the store, and no exchange or account has its own:"

| What | Why |
| --- | --- |
| How payments are told apart | The amount a payer is asked for is fixed before an account is chosen for the invoice. |
| Which account a new invoice gets | It is an order among the store's accounts. |
| Accounts one invoice may hold | It counts over all accounts one invoice holds. |
| Settlement on or off, when it starts, and the largest total of sales in 24 hours | The store has one ledger, and its pools are planned together. |
| The main account and confirming its addresses | A store has one main account. |

## The settings that can have a value of their own

The fields stand in four groups. The pages of an exchange and of an account have the same fields,
with one exception: "Sell for" is only on the page of an exchange.

The names on these pages are sometimes a little different from the names on the Settings page. The
tables give both where they differ.

### Taking payments

| Setting | Values | What it is |
| --- | --- | --- |
| **What one invoice holds** | "The asset on every network" or "The asset on one network" | [The store's setting]({% link settings/store.md %}) of the same name. |
| **Invoices per account and asset, when payments are told apart by the amount** | 1 to 1000 | The store's setting of the same name. |
| **Keep the account after an invoice expired** | 0 to 1440 minutes | The store's setting of the same name. |
| **Keep the account after an invoice was paid** | 0 to 1440 minutes | The store's setting of the same name. |

### Reading the account

| Setting | Values | What it is |
| --- | --- | --- |
| **Time between two reads of an account while an invoice waits** | 5 to 600 seconds | The store's setting of the same name. |
| **Time between two reads while the exchange reports deposits by itself** | 15 to 3600 seconds | The store's setting of the same name. |
| **Time between two reads for late payments** | 30 to 3600 seconds | The store's setting of the same name. |
| **Read the account's assets and networks again after** | 5 to 1440 minutes | On the Settings page: "Read an account's assets and networks again after". |
| **Ask the exchange for a deposit address again after** | 0 to 10080 minutes | The store's setting of the same name. |

### Selling what was received

| Setting | Values | What it is |
| --- | --- | --- |
| **Sell what was received** | "Yes" or "No" | The switch of "Sell received assets for" in the [settlement settings]({% link settings/settlement.md %}). |
| **Sell for** | One of the assets the server knows | The asset of "Sell received assets for". On the page of an exchange only. |
| **Smallest sale** | 0 or more | The store's setting of the same name. |
| **Largest sale** | More than 0 | The store's setting of the same name. "It is never more than the largest total of sales in 24 hours." |
| **Largest total of an account's own sales in 24 hours** | More than 0 | A limit that exists only here. See below. |
| **Largest price gap** | 0.1 to 20 percent | The store's setting of the same name. |

**Largest total of an account's own sales in 24 hours** has no field on the Settings page. Without
a value the page shows "No limit of its own". With one, it "Limits each account by itself, valued
in the asset that is sold for. The store's largest total of sales in 24 hours holds as well, over
all its accounts together." Set for an exchange, it is a limit for each account there by itself,
not for all of them together. It can only make an account sell less, never more than the store's
limit allows.

### Sending to the main account

| Setting | Values | What it is |
| --- | --- | --- |
| **Send to the main account** | "Yes" or "No" | The switch of "Send to my main account". |
| **Smallest transfer** | 0 or more | The store's setting of the same name. |
| **Largest fee of a transfer** | 0 or more, in percent | On the Settings page: "Largest fee share". |
| **Approving transfers** | "Send without asking" or "Ask me before each transfer" | The switch "Ask me before each transfer". |
| **Also send assets that were not sold** | "Yes" or "No" | On the Settings page: "Also send assets that could not be sold". |

### A main account

A main account has one field only, "Read the account's assets and networks again after". Its page
says why: "A main account takes no payments and sells nothing. It is only read, so that a transfer
to it can be planned. That is why this page has only what does something for it."

## When a value changes nothing

A value of its own can be saved and still do nothing, because something else decides. The page
says so where it knows.

At the top of the groups "Selling what was received" and "Sending to the main account":

| What the page says | What it means |
| --- | --- |
| Settlement is switched off for the store, so nothing is sold or sent now, whatever is set here. | "Settle automatically" is one switch for the store. A value here cannot switch settlement on for one account. |
| Bitstamp does not sell through its API, so these values change nothing there. | The plugin cannot sell at this exchange. |
| This account is not allowed to sell, so these values change nothing until it is. The switch is on the account's page. | Switch **This account may sell** on, on the account's page, first. |
| The store has no main account chosen, so nothing is sent now, whatever is set here. | Choose one under "Send to my main account" in the settlement settings. |
| This account is not allowed to send funds out, so these values change nothing until it is. The switch is on the account's page. | Switch **This account may withdraw** on, on the account's page, first. |

Under single fields:

| What the page says | Under which field |
| --- | --- |
| Kraken does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever is chosen here. | What one invoice holds |
| Suggested for Binance: the asset on one network. Binance says on which network every deposit arrived, so more invoices can wait on one account at the same time. | What one invoice holds |
| The store takes one invoice per account now, so this changes nothing until payments are told apart by the amount. | Invoices per account and asset, when payments are told apart by the amount |
| Binance is never read more often than every 5 seconds, whatever is set here. | Time between two reads of an account while an invoice waits |
| Bybit does not report deposits by itself, so this changes nothing there. | Time between two reads while the exchange reports deposits by itself |

The tables name an exchange as an example; the page names the one it is about.

## When the page is not saved

Nothing is saved while one field holds something that cannot be used. The page shows the fields
again with what you typed, and under the field what is wrong:

| What the page says | What to do |
| --- | --- |
| Enter a whole number from 5 to 600. | The numbers are those of the field. Enter a whole number in that range, or empty the field. |
| Enter a number, …, with a point for decimals. | Enter an amount in the range named, written like `0.5`, or empty the field. |
| Choose yes or no. | Choose an entry of the list. |
| Choose one of the values offered. | Choose an entry of the list. |
| Choose the asset to sell for. | Choose an asset of the list "Sell for". |
| … is not an asset this server knows. | Choose an asset of the list "Sell for". |
| This stored value can't be used, so the value above holds. Correct it or empty the field. | A value that was stored earlier is out of the range this version of the plugin takes. Until you change it, the page treats it as not there. |

## Two settings on the account's own page

Two things an account can have of its own are not on these pages. They are on
[the account's page]({% link accounts/account-page.md %}), beside the switches they belong to.

**Sell for**, in the section "Selling". The asset this one account sells for. The first entry of
its list is the value that holds without a choice: "The choice for Binance (USDC)" when the
exchange has an asset of its own, otherwise "The store's choice (USDT)". So the asset an account
sells for is found in this order:

1. "Sell for" on the account's own page;
2. "Sell for" on the page of the account's exchange;
3. the asset of "Sell received assets for" in the store's settlement settings.

**Networks for transfers**, in the section "Sending to the main account". Which networks a
transfer from this account to the main account may use. Under the heading stand as many lists as
there are networks to choose from, six at most, one under the other with the first choice at the
top. The lists carry no label of their own: until you choose, the first one reads "The network
with the lowest fee" and each further one "No further choice". "Choose none, and every transfer goes over the network with the lowest fee of all the
networks both accounts have, by the fees the exchange reports when the transfer is planned, and
over no other: a transfer that network does not take waits. To send over other networks, choose
them here, first choice first. A transfer then only uses a network chosen here: the first one both
accounts have whose address can be used." There is no store-wide setting for this.

## Where else you meet a value of its own

A value of its own changes what other pages tell you, so they point back here:

- **The Settings page** counts them: "Values of their own now: 1 exchange(s), 2 account(s)."
- **The Overview**, where it says how invoices hold accounts: "This is the store's rule. An
  exchange or an account has one of its own, which holds for it instead."
- **The Settlement page**: "That is the store's setting. An exchange or an account has selling or
  transfer settings of its own, which hold for it instead."
- **A reason on the Settlement page** names the layer that decided, for example "Conversion is
  switched off for this account, in its own settings." or "Transfers to the main account are
  switched off for this exchange, in its own settings."

When an account is deleted, the values it had of its own are no longer used.
