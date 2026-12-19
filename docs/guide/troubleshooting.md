---
title: When something is wrong
nav_order: 12
---

# When something is wrong
{: .no_toc }

1. TOC
{:toc}

This page starts from what you see. Find the heading that fits, read what it means, and follow
the link to the page that explains it in full.

## Where to look first

The plugin says on its own pages what is wrong. Look there before you look anywhere else:

| Where | What it tells you |
| --- | --- |
| The **Overview** page | What keeps the store from being paid, what waits for you, the rates, how each account stands and whether a new invoice would get an account ([The plugin's pages]({% link start/pages.md %})). |
| The box **ExchangePay** on the store's dashboard | The number of accounts and of things that wait for you. |
| The lights in the **Wallets** part of the menu | One light for each account: green, red or grey ([The accounts in the menu]({% link accounts/menu.md %})). |
| An account's page | The sentence behind its light, and the last error ([The account's page]({% link accounts/account-page.md %})). |
| The **Deposits** page | Every deposit the plugin read, and why one was not credited ([The Deposits page]({% link payments/deposits.md %})). |
| The invoice's page in BTCPay Server | The table "Exchange deposits" and the invoice's log ([The invoice's page]({% link payments/invoice.md %})). |
| The **Settlement** page | Pauses, what needs you, and every run ([The Settlement page]({% link settlement/page.md %})). |
| The server's log | The same events with more detail, for the person who runs the server. See [The server's log](#the-servers-log) below. |

{% include picture.html file="overview-setup-problems.png" alt="The top of the Overview page of a store that cannot be paid: a box that says None of this store's accounts can receive right now, with the link Look at the accounts, and under it the line that one deposit waits for your decision." caption="The Overview says first what keeps the store from being paid." %}

The dashboard box has these lines:

| Line | Where it leads |
| --- | --- |
| Exchange accounts, and "2 with a key the exchange refuses" | The list of accounts |
| Deposits that wait for your decision | The Deposits page |
| Settlement runs that wait for you | The Settlement page |
| Payout withdrawals that wait for you | The payout withdrawals |
| Gift cards that wait for your decision | The Gift cards page |

## BTCPay Server creates no invoice

**What you see.** Creating an invoice fails with "To create an invoice, you need to setup a wallet
first". The Overview says: "BTCPay Server creates no invoice for this store right now. It answers
"To create an invoice, you need to setup a wallet first", because the store has no payment method
that is switched on. An asset you accept here is such a payment method; no wallet is needed."

**What to do.** Accept at least one asset on the Assets page
([Accepting an asset]({% link assets-and-networks/accepting.md %})). The store needs no wallet for
that.

## An asset cannot be used to pay

The Overview names the reason at its top. Each line has a link that leads to the page where it is
mended.

| The Overview says | What to do |
| --- | --- |
| No exchange account is connected yet, so no payment can arrive through ExchangePay. | **Connect an account** ([Adding an account]({% link accounts/adding.md %})). |
| None of this store's accounts can receive right now: they are disabled, or their key does not work. Until one can, no new invoice can be paid through ExchangePay: a payer who picks one of its assets gets no address to pay to. | **Look at the accounts**. Enable one, or mend its key. See [The exchange refuses the key](#the-exchange-refuses-the-key). |
| No asset is accepted, so no new invoice can be paid through ExchangePay. | **Accept an asset** ([Accepting an asset]({% link assets-and-networks/accepting.md %})). |
| The saved settings of USDT can't be read. Until they are saved again, a payer who picks USDT in a checkout gets no new address to pay to. Open the asset and save it again. | Open the asset on the Assets page and save it. |
| USDT is accepted, but none of the accounts that can receive takes it right now. A new invoice can still show USDT in its checkout, but a payer who picks it there gets no address to pay to. | Look at the account that should take the asset: is it enabled, does its key work, does the exchange list the asset ([The assets of an account]({% link accounts/account-assets.md %}))? |
| USDT is accepted, but every network it could be paid on is switched off for this store. A new invoice can still show USDT in its checkout, but a payer who picks it there gets no address to pay to. | **Choose the networks of USDT** ([Choosing the networks]({% link assets-and-networks/networks.md %})). |

USDT is an example: the page names the asset.

Three more reasons are not on that list:

- **The asset has no rate.** An invoice cannot be paid with an asset that has no rate. See
  [A rate is missing](#a-rate-is-missing).
- **The plugin does not know the asset.** An exchange lists more coins than the plugin knows. The
  owner of the server can add one
  ([The assets the plugin knows]({% link assets-and-networks/more-assets.md %})).
- **The store tells payments apart by the amount and the invoice has no fixed amount.** Such an
  invoice cannot be paid this way
  ([The two ways to tell payments apart]({% link payments/modes.md %})).

## The payer gets no address

**What the payer sees.** One of these sentences after picking the asset or the network:

| The payer reads | What it means for you |
| --- | --- |
| All accounts are busy for USDT right now. Please try again in a moment or pick another asset. | No account is free for one more invoice, or no free account could give an address. |
| This network is not available for USDT right now. Please pick another network. | No account takes the asset on this network any more, or the store no longer allows the network for the asset. |
| No network is available for this payment right now. Please use another payment method or contact the store. | The checkout was given no network for the asset. |
| Too many requests. Please wait a moment and try again. | The checkout was asked too often in a short time. |

[What the payer sees]({% link payments/checkout.md %}) has every sentence of the checkout.

In some cases the payer gets no sentence from the plugin, because the asset cannot be used for the
invoice before there is anything to pick. The reason then stands in the invoice's log, for example
"No exchange account takes USDT right now. Please pick another payment method." when the asset
can be paid on no network at that moment.

**Where you see it.** The Overview has a part "Accounts in use". When nothing is free it says "No
account is free for one more invoice: its payer is told that all accounts are busy when picking
USDT." Where the asset can be paid on one network only, it says "No account is free for one more
invoice: its payer gets no address to pay to when picking USDT." A payer never sees the exchange's
own error. You find it on the account's page and in the server's log
([When the exchange says no]({% link accounts/errors.md %})).

**What to do when all accounts are busy.** In the default way of telling payments apart, one
account takes one invoice for an asset at a time. You have three ways out:

- Connect more accounts.
- Give accounts back sooner: shorten "Keep the account after an invoice expired" and "Keep the
  account after an invoice was paid" ([The store's settings]({% link settings/store.md %})).
- Tell payments apart by the amount, so that several invoices share one account
  ([The two ways to tell payments apart]({% link payments/modes.md %})).

## A payment was sent and the invoice is not paid

Only a deposit that the exchange's API returns for the account is credited. So go through these
in order:

1. **Is the deposit at the exchange?** Open the account at the exchange and look at its deposit
   history. A transfer that the exchange has not listed yet cannot be seen by the plugin either.
   Wait until the exchange lists it.
2. **Is it on the Deposits page?** Narrow the lists there by account, asset and day, or use "Find
   by id" with the whole id the exchange gave the deposit. A transaction id is not searched for.
   - It is under **To decide**: the plugin read it and credited no invoice. The list says why.
     See [A deposit waits for you](#a-deposit-waits-for-you).
   - It is under **With an invoice** and the invoice is still not settled: the exchange has not
     finished the deposit yet. The column for the state at the exchange says where it stands
     ([How a payment is found]({% link payments/finding.md %})).
3. **Is it not on the Deposits page at all?** An account is read only while something waits on
   it. Use "A payment that is not listed" on the Deposits page: choose the account, the asset and
   the period, and press **Read the account**.
4. **Can the account be read?** Look at its light. A red light with a refused key means that the
   account is not read until its key is saved again.
5. **Did the payer do what the checkout said?** These are causes of a payment that is not
   credited:
   - Another network than the one picked at the checkout.
   - A missing memo or tag on a network that needs one. Such a transfer is not credited and can
     be lost.
   - Less than the exchange's smallest deposit. The exchange does not credit it.
   - Where payments are told apart by the amount: another amount than the one shown, for example
     because the sending service took its fee out of it.
   - A payment after the invoice had expired and its account was given back.

A deposit that the plugin read and credited to no invoice can be credited by hand: open it on the
Deposits page and choose the invoice. [The Deposits page]({% link payments/deposits.md %}) says
what is refused there.

{: .note }
Payments that come late are a matter of two settings: how long an account is kept after an invoice
expired, and how often it is read in that time
([The store's settings]({% link settings/store.md %})).

## A deposit waits for you

The Overview counts three kinds of deposits that wait:

| The Overview says | What it means | What to do |
| --- | --- | --- |
| 2 deposit(s) wait for your decision | The plugin read them and could not tell which invoice they pay. They are under **To decide** on the Deposits page, each with its reason. | Credit the deposit to an invoice by hand, or press **Set aside** when it pays no invoice. |
| 1 deposit(s) of an invoice wait for their payment | The deposit belongs to an invoice, and the payment could not be written on the invoice yet. The plugin tries again by itself during the 14 days after it first read the deposit. | Open the deposit and press **Write the payment now**. |
| 1 deposit(s) of an invoice wait for an answer of the exchange | The exchange has not finished the deposit: it waits for confirmations, or the exchange holds it. | Wait. **Read this deposit again** on the deposit's page asks the exchange now. If the exchange holds the deposit, look at the account at the exchange. |

[The Deposits page]({% link payments/deposits.md %}) explains every reason of a deposit under
**To decide**, and what crediting by hand does.

## A light in the menu is red

A red light means that somebody has to look. The sentence behind it shows when the pointer rests
on the account's line in the menu, and it stands at the top of the account's page.

| The sentence | What to do |
| --- | --- |
| Its key does not work: the exchange refused it, or the stored key can't be read on this server. Check the key and enter it again on the account's page. | See [The exchange refuses the key](#the-exchange-refuses-the-key). |
| The exchange refused its key when money was to be moved. Check what the key may do, then test it. | Give the key the permission the account needs, or switch selling or sending off for the account. Then press **Test key** ([Accounts that sell and send]({% link settlement/accounts.md %})). |
| A call to the exchange failed, and no read of the account has worked since. | Read the exchange's message on the account's page ([When the exchange says no]({% link accounts/errors.md %})). This reason ends with the next read of the account's deposits, or of its assets and networks, that works. |
| Its assets and networks could not be read the last 3 times. | The same: read the exchange's message. The number is an example. |
| The exchange takes no deposits now on any network the store uses here. | The exchange has closed deposits on these networks. Payers are not sent to this account until it opens one of them again. |

A grey light is no trouble. It says "Switched off.", "Its assets and networks have not been read
yet." or "Nothing can be paid here yet: the store accepts nothing this account takes."

[The accounts in the menu]({% link accounts/menu.md %}) says what each light is made from.

## The exchange refuses the key

**What you see.** The account has the state "Key refused" with "The account is not read until its
key is saved again.", or "Key unreadable" with "The stored key can't be read on this server, so
the account is not read. Enter the key again."

**What it means.** While an account is in one of these states, no deposit is found on it and no
new invoice gets it.

**What to do.**

1. Look at the key at the exchange. Was it deleted, did it expire, was its IP address list
   changed, did it lose a permission?
   [What the API key needs]({% link accounts/keys.md %}) names what each exchange asks for.
2. Open the account in the plugin, enter the key completely, with its secret and, where it has
   one, its passphrase.
3. Press **Test key**. "The key works." is the answer you want. "This key can't be used." comes
   with the reason.
4. Save the account.

Usual causes, as far as the plugin can tell them apart, are on
[When the exchange says no]({% link accounts/errors.md %}). Two are worth naming here:

- **The region.** "The site of the exchange where the account was opened. A key only works on its
  own site." A key of a regional site is refused under another region.
- **The IP address.** A key that is restricted to an IP address works only from the address the
  exchange sees your server come from.

"Key unreadable" has nothing to do with the exchange. The server can no longer decrypt what it
stored, for example after the database was moved to another server. Enter the key again
([Security]({% link security.md %})).

## A rate is missing

**What you see.** The Overview has a part for the rates of the accepted assets. Press **Check the
rates now**. It asks BTCPay Server for the rate of every accepted asset the way a new invoice
does.

| The Overview says | What to do |
| --- | --- |
| No rate: no rate rule covers USDT_USD. An invoice can't be paid with USDT until the store's rate rules have one. | Give the store a rate rule for the asset. |
| The rate source … gave no price for … | The source has no market for this pair. Choose another source, or a rule that goes through another currency. |
| The rate source … could not be asked. | The source did not answer. Check again in a moment. |
| No rate: the rate rule can't be worked out, or it comes to nothing above zero. | Look at the rule in the store's rate settings. |
| Could not be checked: no answer within 10 seconds. The rate sources are still being asked, so check again in a moment. | Press **Check the rates again**. |

Where the store's rate rules are a script you wrote yourself, the Overview adds: "This store's
rate rules are a script you wrote ("Advanced rate rule scripting" in the store's rate settings).
BTCPay Server then uses your script alone: the rules that price the assets of the exchanges by
default are not used." The script then needs a rule for every asset the store accepts.

[Rates]({% link rates.md %}) explains where a rate comes from.

## Settlement stopped

Everything that stops settlement is on the Settlement page, at its top.

| What you see | What to do |
| --- | --- |
| A box under "Pauses" | Read its sentence. It says why sales and transfers are paused, for the store or for one account, and how the pause is lifted. |
| A line under "Needs you" with **Decide** | A request to the exchange has no known outcome. Open the run, look at the exchange as the page says, and tell the page what happened. The plugin does not send the request again by itself. |
| A line that says three runs in a row failed, with **Try again** | Read the reason of the failed runs, mend its cause, then press **Try again**. |
| A transfer that waits for your approval | **Approve** or **Decline**. |
| An address of the main account that waits to be confirmed | **Look at the address**. Compare it with the exchange's website and confirm it. |
| A transfer that left and was not seen at the main account | Look at the main account at the exchange. Press **It arrived** when it is there. |
| Nothing is sold, and nothing is listed as stopped | Look at the settings: is "Settle automatically" on, does it start by itself, and is the amount above the smallest sale ([Settlement settings]({% link settings/settlement.md %}))? Is the account allowed to sell ([Accounts that sell and send]({% link settlement/accounts.md %}))? |

[The Settlement page]({% link settlement/page.md %}) describes every state of a run and every
button.

{: .important }
When a page asks whether a sale or a withdrawal happened, look at the exchange first. Your answer
decides whether the money is counted as moved. An answer that is wrong can make the plugin sell or
send the same money a second time, or never.

**The clocks.** No sale, transfer or payout is sent while the clock of the server and the clock of
its database differ by more than 30 seconds. The run then waits with "The clocks of this server
and of the database differ." Set the clocks right; nothing else has to be done.

## A payout withdrawal has no known outcome

**What you see.** The dashboard counts "Payout withdrawals that wait for you", and the Settlement
page has a line for the withdrawal under "Needs you" with **Look at it**. For somebody who may not
manage payouts the line says "For a person who may manage payouts".

**What it means.** The plugin asked the exchange to pay a payout and does not know whether the
exchange did. It never sends such a request a second time.

**What to do.** Open the withdrawal. Its page names the amount, the address and the time, and
tells you what to look for in the withdrawal history at the exchange. Then say what you found:

- The withdrawal is there: give the exchange's id of it and press **It happened**.
- It is not there: press **It did not happen**. The page then reads the account's balance. Where
  the balance does not show that nothing left the account, the page asks you to tick "I have
  looked at the withdrawal history of … This request is not there. …" and to press **Decide**.

{: .note }
The button **It did not happen** stands under the red box. In version 2.5.0 it stood inside the
box, in the box's own red, and was hard to see.

[Payouts]({% link payouts/index.md %}) describes each box of that page.

## A gift card entry is undecided

**What you see.** The dashboard counts "Gift cards that wait for your decision", and the Gift
cards page has a part "Needs you" with a line such as "A Binance Gift Card ending in 7QK2 was
entered for invoice … on …. Whether it was redeemed is for you to say."

**What it means.** A payer entered a card, and the plugin could not find out whether the exchange
redeemed it. It looks such a card up for up to 24 hours before it leaves the entry to you.

**What to do.** Look at the account at the exchange: did the card's money arrive? Then open the
entry with **Look at it** and press **The exchange redeemed it** or **The exchange did not redeem
it**. [Gift cards]({% link payments/gift-cards.md %}) says what each answer does to the invoice.

## A form is not saved

A form that is not saved says why, at its top or beside the field. The pages of the settings list
every message:

- [The store's settings]({% link settings/store.md %})
- [Settlement settings]({% link settings/settlement.md %})
- [An account's own settings]({% link settings/own.md %})

## The plugin's pages are missing

Go through these when the **ExchangePay** entry is not in the menu, or a page of the plugin
answers "not found":

1. **Was the server restarted?** After the plugin is installed or updated, the server has to be
   restarted ([Installing the plugin]({% link start/installing.md %})).
2. **Is the plugin installed?** Look at **Manage Plugins** in BTCPay Server.
3. **Is BTCPay Server new enough?** The plugin asks for BTCPay Server
   {{ site.data.version.btcpayserver }} or later
   ([What you need]({% link start/requirements.md %})).
4. **May you see the pages?** The plugin's pages and its menu entry are for people who may change
   the store's settings. The payout pages are for people who may manage the store's payouts.
5. **Was a removal started?** From the moment a removal of the plugin begins, all its pages but
   the removal page answer "not found" ([Removing the plugin]({% link removing.md %})).
6. **Did the plugin start?** At each start the plugin writes a line into the server's log that
   begins with "ExchangePay:" and ends with "asset(s) available as payment methods". It is a line
   of the level Information. Where the log shows that level and the line is missing, the plugin
   did not start.

## An asset you added does not show

The owner of the server adds assets with the setting `exchangepay-assets`.

- The server has to be restarted after the setting was changed.
- A value with a mistake is ignored as a whole. The server's log then has a warning that starts
  with "ExchangePay: The setting 'exchangepay-assets' was ignored:".
- An added asset shows on the Assets page once an account that can receive lists it.

[The server's settings]({% link settings/server.md %}) has every reason the log can give.

## Payouts from exchange accounts are not offered

- Only OKX and WhiteBIT accounts can pay payouts, and not on every site of theirs
  ([Status and limits]({% link limits.md %})).
- The account's form has to say "This account may pay payouts", and its key has to be able to
  withdraw and be restricted to an IP address.
- If the server's log has the line "ExchangePay: payouts from exchange accounts are not offered,
  because BTCPay Server's network object could not be built:" at start, no payout from an exchange
  account is on offer on this server.

## The server's log

The plugin writes what it does into BTCPay Server's own log. It has no log file of its own. The
lines name an account by an id of the plugin. An error text is cleaned of the account's key
before it is written, and neither a webhook address nor what a webhook call holds is logged.

These lines are worth searching for. The parts in the middle differ from case to case:

| A line that begins or reads | What happened |
| --- | --- |
| Account … : the exchange rejected the API key. The account is not read until it is saved again. | The state "Key refused" began. |
| Account … : the stored API key can't be used. The account is not read until it is saved again. | The key stored on the server could not be used at all. Nothing was asked of the exchange. Enter the key again. |
| Account … : reading deposits failed (…). Next try in … s | A read of the deposit history failed. The plugin tries again by itself. |
| Account … : no push connection (…) | The push connection could not be opened. Payments are still found by the timed read. |
| Account … : the push connection ended (…) | The same, for a connection that was open. |
| Invoice … : no account is free for … on … : … account(s) offer it and … claim(s) of other invoices hold them; the payer is asked to try again | A payer met "All accounts are busy". |
| Invoice … : account … gave no … address on … : … | An account could not give a deposit address. The exchange's reason is at the end. |
| Deposit … on … was not credited to any invoice: … | A deposit went to **To decide**. The reason is at the end. |
| Run … needs a person: … | A settlement run waits for a decision. |
| Exchange account … : the balance of … is …, the ledger claims …. The account is paused. | The account holds less than settlement expects. The account is paused until you lift the pause. |
| The clock of this server and the clock of the database differ by … seconds. No sale, transfer or payout is sent until they agree. | The clocks disagree. |
| ExchangePay: The setting 'exchangepay-assets' was ignored: … | The server's setting could not be read. |

## When you ask somebody for help

Say which version of the plugin and of BTCPay Server you run, which exchange and which region the
account has, what you did, what happened and what you expected.

{: .warning }
Never send an API key, a secret, a passphrase or a webhook address to anybody, and never put one
into an issue. If you think a problem is a security problem, report it in private as
[Security]({% link security.md %}) says.
