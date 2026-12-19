---
title: Gift cards
parent: Taking payments
nav_order: 6
---

# Gift cards
{: .no_toc }

Two exchanges redeem a gift card through their API. An account at one of them can take such a card
as a payment: the payer types the card's code at the checkout, the plugin redeems the card into
your account, and what the card held is written on the invoice as a payment.

{: .warning }
Gift cards are new and experimental, and they are off until you switch them on. Redeeming a card
has been tested against simulated exchanges only. Nothing was tried at a real exchange. The
account's form says it this way: "Try it first with a card of a small amount of your own."

1. TOC
{:toc}

## Which exchanges

| Exchange | The card | What the payer types | What is known before the card is redeemed |
| --- | --- | --- | --- |
| Binance | Binance Gift Card | "Redemption code" and "Gift Card Number" | The card can be read by its number first: its asset and its amount. |
| WhiteBIT | WhiteBIT Code | "Code" and "Passphrase, if the code has one" | Nothing. What a code holds is known only once it was applied. |

No other exchange in version {{ site.data.version.plugin }} takes gift cards.

## Before you switch it on

The account's form lists, under **Before you switch this on**, what the exchange says about its
cards. Read these notes, and the exchange's own terms, before you take a card from a payer.

For a Binance account the form says:

- "Binance's Terms of Use for gift cards say that a gift card must not be given or received as
  payment for goods or services without Binance's prior written consent, and that Binance may void
  a card it believes was used against those terms, also after it was redeemed. Read those terms
  and take gift cards only where they allow it."
- "Binance says that whoever uses its gift card API agrees to its terms for gift cards and for
  Binance Pay."
- "Only an account whose identity Binance has verified can redeem a gift card, and not in every
  country."
- "After five wrong codes within 24 hours Binance redeems nothing more for the account that day."
- "A gift card is redeemed whole, and it is credited in the asset it was made in."
- "Binance's documentation does not settle whether a redeemed card is credited to the Spot or to
  the Funding wallet."

For a WhiteBIT account the form says:

- "What a WhiteBIT Code holds is only known once it was applied: a code of another asset or
  another amount than the invoice asks for is in your account all the same."
- "An applied code is credited to the Main balance, and applying cannot be undone."
- "WhiteBIT's user agreement leaves the risk of a code that came from somebody else with whoever
  applies it."
- "Only an account whose identity WhiteBIT has verified can apply a code, and an account in the
  European Economic Area cannot apply a USDT code."

{: .important }
By Binance's terms a gift card is not a means of payment unless Binance agreed in writing, and
Binance may void a card afterwards.

### What the API key needs

| Exchange | What the form says about the key |
| --- | --- |
| Binance | "Binance's documentation names no permission of the key for redeeming gift cards." |
| WhiteBIT | "Taking WhiteBIT Codes needs two more endpoints enabled on the key: /api/v4/main-account/codes/apply and /api/v4/main-account/codes/history." |

[API keys]({% link accounts/keys.md %}) lists everything else a key needs.

## Switching it on

Gift cards are switched on for each account, not for the store.

1. Open **Accounts** and open the account. [An account's page]({% link accounts/account-page.md %})
   describes that page.
2. Go to the section **Gift cards**. It is there only for an account at Binance or WhiteBIT.
3. Switch on "Payers may pay invoices with a Binance Gift Card" or "Payers may pay invoices with a
   WhiteBIT Code".
4. Press **Save**.

{% include picture.html file="account-gift-cards.png" alt="The section Gift cards on the form of a Binance account. A yellow box says that the feature is new and was tested against simulated exchanges only. Under it the switch Payers may pay invoices with a Binance Gift Card, switched on, with three paragraphs of explanation, a link to the page Gift cards, and a box Before you switch this on with six notes about Binance's terms. Under the box one line says that Binance's documentation names no permission of the key for redeeming gift cards." caption="The section \"Gift cards\" on a Binance account's form." %}

Under the switch the form says what it does:

- "The checkout of the store's invoices then has a step where a payer types the card's Redemption
  code. The plugin redeems the card into this account with the account's key, and what the card
  held is written on the invoice as a payment."
- "A card is redeemed whole. A card that holds less than is due leaves the rest to be paid, by any
  payment method of the invoice. A card that holds more is credited whole, and the plugin gives
  nothing back."
- "Switching this on asks the exchange nothing: whether the key may redeem shows with the first
  card a payer enters."

A main account cannot take cards. Its form says: "A main account only receives transfers. It takes
no gift cards."

### Which account takes a card

The checkout offers a kind of card when the store has an account that can take it at the moment
the payer picks an asset. That is an account at the card's exchange that receives payments, is
enabled, has a key the exchange accepts and has gift cards switched on. Where several accounts
fit, the card goes to the first of them in the order of the list on the **Accounts** page.

To stop taking cards, switch it off and press **Save**. Once no account takes the card, a
checkout whose payer picks an asset after that no longer offers it. A checkout that already
offered the card keeps the button, and an entry there is answered "This store does not take this
gift card."

## What happens when a payer enters a card

[What the payer sees]({% link payments/checkout.md %}) describes the checkout's side: the fields,
the question before the card is redeemed, and every answer the payer can read. This is what the
plugin does meanwhile.

1. **The invoice is checked.** A card is taken only for an invoice that still waits for payment
   and has at least two minutes left before it expires.
2. **The code is compared with earlier entries.** A code that was already redeemed here, or is
   still on its way, is not sent a second time.
3. **At Binance, the card is read by its number.** The payer then sees what the card holds and
   says yes or no. A card in an asset the invoice does not take through ExchangePay is turned
   down. Nothing is redeemed, and the card stays the payer's.
4. **The entry is written down, then the code is sent.** The entry exists before the code leaves
   the server, so no card is redeemed without a trace. One card at a time is redeemed for an
   account.
5. **The exchange answers.** There are five cases:

| The exchange's answer | What the plugin does |
| --- | --- |
| It redeemed the card and says what it held. | The amount is put among the deposits and written on the invoice as one payment. The invoice's log gets the line "ExchangePay: A Binance Gift Card ending in 7QK2 was redeemed for this invoice: 25 USDT." |
| It turned the card down. | Nothing was redeemed. The entry is closed as "Turned down", with the exchange's reason. |
| It redeemed the card, but the invoice cannot take the money. | The money is in your account. It waits on the Deposits page under "To decide". |
| It redeemed the card and does not say what it held. | No amount can be written. The entry waits for your decision. |
| No answer. | The plugin does not send the code again. It looks up what became of the card. See below. |

The third case happens with a WhiteBIT Code in an asset the invoice does not take: the plugin
cannot know the asset before the code is applied. The deposit then carries the reason "Redeemed
from a WhiteBIT Code at the checkout of invoice ..., which does not take BTC." It also happens
when the invoice could no longer take a payment; then the reason ends "which could not take the
payment." [The Deposits page]({% link payments/deposits.md %}) says how to credit such a deposit
to an invoice or set it aside.

### Less or more than is due

A card is redeemed whole.

- **The card holds less than is due.** The rest stays to be paid, by any payment method of the
  invoice or by another card.
- **The card holds more than is due.** The whole card is credited. The plugin gives nothing back.
  A refund is yours to make.

### What is kept of a code

A code is not kept. The plugin stores a digest of it, which lets it recognise the same code again,
and the code's last four characters, so that you can tell entries apart. The last four characters
are kept only for a code of at least eight characters.

There is one exception. At an exchange whose list of redeemed codes can be asked about a code,
which is WhiteBIT, the code is kept encrypted from before it is sent until the outcome is known
or the entry waits for your decision, and no longer. At
Binance the code is never kept. The number of a Binance Gift Card is kept and shown.

## When the exchange does not answer

When the answer to a code is lost, the entry reads "Being looked up": "The exchange's answer did
not arrive. Whether it redeemed the code is being looked up, and nobody has to do anything."

- The first lookup is made about a minute later. A lookup that fails is tried again after a
  minute, then after twice as long each time, up to one hour.
- The plugin concludes that a code was not redeemed only when a lookup made at least five minutes
  after the code was sent does not find it redeemed.
- After 24 hours without an outcome the entry is left to you. Its state becomes "Waits for your
  decision".

An entry is left to you earlier when a lookup cannot work. The entry's page then says why:

| The entry says | What it means |
| --- | --- |
| "The account is no longer connected, so the outcome cannot be looked up." | The account was removed from the store. |
| "The account's API key was replaced after the code was sent, so the outcome cannot be looked up with it." | The key that sent the code is no longer saved. |
| "The code is no longer readable on this server, so the exchange's list of redeemed codes cannot be asked about it." | The encrypted code could not be read back. |
| "The exchange offers no way to look up whether a code was redeemed." | There is nothing the plugin could ask. |
| "Read by its number, the card can no longer be redeemed. The exchange does not say which account redeemed it." | Somebody redeemed the card. Whether it was your account is for you to check. |
| "The exchange redeemed the code and did not say what the card held." | The card is redeemed. The amount is missing. |
| "The outcome could not be looked up:" and an error | The lookup failed for the reason named. |

## Protection against a lock-out

An exchange can lock an account out of redeeming after several wrong codes, and anyone at the
checkout can type wrong codes. The plugin therefore stops sending before the exchange does. While
it has stopped, the checkout tells the payer: "Gift cards cannot be redeemed here at the moment.
Pay another way, or try again later."

| Exchange | What is counted | The plugin stops after | The exchange's own limit, as the plugin knows it |
| --- | --- | --- | --- |
| Binance | Codes | 3 tries within 24 hours | 5 wrong codes within 24 hours |
| Binance | Reads of a card by its number | 3 tries within 1 hour | 5 within 1 hour |
| WhiteBIT | Codes | 5 tries within 1 hour | None is documented. |

The plugin keeps two tries back because the exchange may count tries the plugin does not know of,
such as codes you typed on the exchange's own pages.

What counts as a try: a code or number the exchange did not know, a code the exchange says was
redeemed before, an entry turned down for a reason the plugin cannot read, and an entry whose
outcome is not known or that ended as not redeemed. A card that was redeemed does not count.

Two more things stop the sending:

- The exchange says that it has locked the account out. Nothing is sent for the time of the
  exchange's limit.
- The exchange says that the account or its key cannot redeem. Nothing is sent for 10 minutes.

{: .note }
Payers who mistype can therefore switch gift cards off for every payer of the account for a while.
Other payment methods are not affected.

## The page "Gift cards"

The page **Gift cards** is one of the plugin's eight pages. It lists "The gift cards payers
entered at the checkouts of this store's invoices, and what became of each. A card is entered at
an invoice's checkout, never here."

{% include picture.html file="gift-cards-list.png" alt="The page Gift cards. At the top a box Needs you with one line that says a Binance Gift Card ending in 7QK2 was entered for an invoice on Shop till and that whether it was redeemed is for you to say, with the button Look at it. Under it the heading Entered cards, the filters State, Account and Invoice id, and a table with the columns Entered, Invoice, Account, Card, Holds and State with three rows, the newest first, in the states Waits for your decision, Turned down and Redeemed." caption="The page \"Gift cards\" with one entry that waits for a decision." %}

Until the first card was entered, the page says: "No gift card has been entered at a checkout of
this store yet." It adds where that is changed: "Whether payers may pay with one is switched on
for each exchange account, on the account's form."

### Needs you

Entries that wait for your decision stand first, the oldest first: "A Binance Gift Card ending in
7QK2 was entered for invoice ... on Shop till. Whether it was redeemed is for you to say." **Look at
it** opens the entry. The list shows up to 50 of them. Where there are more, "Page through all of
them" opens the full list.

The box "ExchangePay" on the store's dashboard counts the same entries in the line "Gift cards
that wait for your decision". The line is there only while an entry waits.

### Entered cards

The table lists every entry, the newest first, 50 on a page, or 100, 250 or 500.

| Column | What it shows |
| --- | --- |
| **Entered** | When the payer entered the card. A link to the entry's page. |
| **Invoice** | The invoice the card was entered for. |
| **Account** | The account the card was sent to. |
| **Card** | The kind of card and the last four characters of its code. |
| **Holds** | What the card held, where that is known. |
| **State** | The entry's state. See below. |

The filters above the table:

| Field | What it narrows the table to |
| --- | --- |
| **State** | "Waits for your decision", "On its way to the exchange", "Being looked up", "Redeemed", "Turned down" or "Not redeemed". "Every state" is the first entry. |
| **Account** | One account. "Every account" is the first entry. |
| **Invoice id** | One invoice. |

**Filter** applies them, and "Clear filters" removes them. "The invoice id is looked for exactly
as it is written. A card's code is not kept, so no card can be looked for by its code."

Where nothing fits, the page says "No gift card matches these filters." Past the last page it says
"There is no gift card this far back.", with the link "Back to the first page".

## An entry's page

The page of one entry is titled, for example, "Binance Gift Card for invoice ...".

{% include picture.html file="gift-card-entry.png" alt="The page of a gift card entry in the state Waits for your decision, with the line that says what the lookup found. A table of facts lists Invoice, Entered for, Code with the words ends in 7QK2, Number of the card, Holds, Entered, Code sent, Times looked up. Under it two cards, one under the other: Binance redeemed the code, with what the answer will write, a tick box, a note field and the button The exchange redeemed it, and Binance did not redeem the code, with a red warning, a tick box, a note field and the button The exchange did not redeem it." caption="An entry that waits for a decision, with the two answers." %}

### The states

| State | What the page says | Do you have to act? |
| --- | --- | --- |
| "On its way to the exchange" | "The code is on its way to the exchange. What the exchange answers is written here." | No. |
| "Being looked up" | "The exchange's answer did not arrive. Whether it redeemed the code is being looked up, and nobody has to do anything." | No. |
| "Waits for your decision" | "Whether the exchange redeemed this code, or what the card held, could not be found out here. Look at the account at the exchange and say below what happened." | Yes. |
| "Redeemed" | "The exchange redeemed the code. What the card held is among the deposits." | No. |
| "Redeemed, nothing written" | "The entry is closed as redeemed. Nothing was written on the invoice and nothing was put among the deposits." | Settle the invoice yourself. See below. |
| "Turned down" | "The exchange turned the code down. Nothing was redeemed." | No. |
| "Turned down when the card was read" | "The exchange turned the card down when it was read by its number. The code was never sent." | No. |
| "Not redeemed" | "Nothing was redeemed. The code can be entered again." | No. |

Under the state stands a line with the exchange's own answer, or with what a lookup found. While
an entry is on its way or being looked up, "This page loads itself again until the outcome is
known."

In the list the state is a coloured mark: green for "Redeemed", red for "Turned down", yellow for
"Waits for your decision".

### The facts

| Row | What it shows |
| --- | --- |
| **Invoice** | The invoice, as a link. |
| **Entered for** | The account and its exchange. |
| **Code** | "ends in" and the last four characters, with "The code itself is not kept." |
| **Number of the card** | The card's number, at Binance. |
| **Holds** | The amount and the asset, or "Not known here". |
| **The exchange's reference** | What the exchange gave back for the redemption, where it gave something. |
| **Among the deposits** | The link "What the card held", to the deposit's page. |
| **Entered**, **Code sent**, **Redeemed** | The times. |
| **Times looked up**, **Next lookup** | How often a lookup failed, and when the next lookup is made. |

## Deciding an entry that waits for you

An entry in the state "Waits for your decision" shows two answers. Sign in at the exchange first
and look at the account: did the card's money arrive?

{: .warning }
An answer cannot be changed afterwards: the two answers are offered only while the entry waits.
Give yours only after you have looked at the account at the exchange.

### The exchange redeemed the code

The page says what this answer will do. It depends on whether the plugin knows what the card held:

| The page says | What happens |
| --- | --- |
| "The card was read before its code was sent: it holds 25 USDT. That amount is put among the deposits and written on the invoice as a payment." | The invoice gets the payment. |
| "What the card held is not known here, or its account is no longer on this store, and an amount is never taken from what a person types. The entry is closed and no money is written anywhere: settle the invoice in BTCPay Server yourself for what the exchange shows the card held." | Nothing is written. The entry reads "Redeemed, nothing written" afterwards. |

1. Tick "I have looked at the account at Binance. It redeemed this code."
2. Write a **Note (optional)** if you want one kept with the decision.
3. Press **The exchange redeemed it**.

The page answers with one of these:

- "The entry is closed as redeemed. What the card held is written on the invoice."
- "The entry is closed as redeemed. The invoice could not take what the card held, so it waits
  among the deposits for a decision."
- "The entry is closed as redeemed. Nothing was written on the invoice: what the card held is not
  known here, so credit the invoice by hand."

### The exchange did not redeem the code

"The entry is closed and the code is free again: a payer can enter it once more." In red the page
adds: "If the exchange did redeem it, the card's money is in the account and nothing here says
so."

1. Tick "I have looked at the account at Binance. It did not redeem this code."
2. Write a note if you want one.
3. Press **The exchange did not redeem it**.

The page answers: "The entry is closed as not redeemed. The code can be entered again."

An entry closed this way can come back. When the exchange later says that the code was redeemed
before, the entry waits for you again and says: "This entry was closed as not redeemed. The
exchange has since said that the code was redeemed before, so this account may have redeemed it
with this entry after all."

### What the page refuses

| The page says | Why |
| --- | --- |
| "Tick the box to confirm that you looked at the account at the exchange." | The box was not ticked. |
| "The entry has changed since the page was loaded. Look at it again." | A lookup or another person changed the entry in the meantime. |
| "This entry does not wait for a decision." | The outcome is known already. |
| "A gift card is being redeemed on this account right now. Try again in a moment." | The account is busy with another card. |

### The record of a decision

The entry keeps who decided and when, under **Decisions**, with the note. The line under its state
then begins "A person said that the exchange redeemed the code." or "A person said that the
exchange did not redeem the code."

## The card's money among the deposits

What a redeemed card held also stands on the [Deposits page]({% link payments/deposits.md %}):

- In the list its network reads "Gift card", and its state at the exchange "Received".
- On its page the row **Network** says "None: a gift card is redeemed inside the exchange."
- The row **Gift card** says "This is what a redeemed gift card held. The exchange reported no
  deposit for it, so it has no deposit id of the exchange." and has the link "Open the card's
  entry".
- The page does not offer to ask the exchange again. The exchange reported no deposit for a card,
  so there is nothing it could be asked about.

On [the invoice's page]({% link payments/invoice.md %}) the payment's network reads "Transfer
inside the exchange".

### A deposit that arrives beside a card

A deposit can arrive in the account at about the time a card's code was sent for it: from two
minutes before to ten minutes after, in the card's asset and with the card's amount where these
are known. The exchange does not say whether such a deposit is the card's money once more or a
payment of its own. The plugin credits it to no invoice. It waits on the Deposits page under "To
decide" with a reason that begins "A gift card was redeemed into this account for invoice ... at
about the time of this deposit". Look at the account at the exchange, then credit the deposit or
set it aside.

This holds while the card was redeemed or may have been. When the exchange turned the card down,
or the card was found not redeemed, the next read of the account treats the deposit by the usual
rules.

## Limits

- Gift cards are experimental. Nothing was redeemed at a real exchange with the plugin yet.
- Binance and WhiteBIT only, and never a main account.
- A card is redeemed whole. Nothing is given back for a card that holds more than is due.
- What a WhiteBIT Code holds is not known before it is applied. A code in another asset is in your
  account all the same.
- An exchange can lock an account out of redeeming after wrong codes, and anyone at the checkout
  can type wrong codes.
- An account cannot be deleted while a code sent to it is still being looked up. See [Deleting an
  account]({% link accounts/deleting.md %}).
- What a Binance Gift Card held is not counted for
  [settlement]({% link settlement/index.md %}). What a WhiteBIT Code held is.
