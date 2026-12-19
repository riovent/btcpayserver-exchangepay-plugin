---
title: Settlement settings
parent: Settings
nav_order: 2
---

# Settlement settings
{: .no_toc }

Settlement is what the plugin can do with the money after a payment was credited: sell it for one
asset on the exchange that received it, and send it on to one main account of the store. All of it
is switched off in a new store. [Settlement]({% link settlement/index.md %}) describes how it
works from payment to transfer. This page goes through its settings, which are the section
"Settlement" of the plugin's **Settings** page.

{: .warning }
The section starts with the plugin's own warning: "New: tested against simulated exchanges only.
Start with small limits and look at the first runs." [Status and limits]({% link limits.md %}) says
what that means.

1. TOC
{:toc}

{% include picture.html file="settings-settlement.png" alt="The section Settlement of the Settings page as a new store has it: the warning line, the switch Settle automatically off, Sell received assets for off with USDT chosen, When set to As soon as a payment is credited, the four limits on sales, Send to my main account off, the settings for transfers, the line The ledger starts when you switch settlement on, and the button Save settlement settings." caption="The section Settlement of the Settings page, as a new store has it." %}

## Where the form is and how it is saved

Open the store's **ExchangePay** entry and choose **Settings**. The section "Settlement" follows
the upper form. It is a form of its own: its button is **Save settlement settings**, at the end of
the section, and the **Save** button at the top of the page does not save it.

The page answers "The settlement settings were saved." When one value cannot be used, it says
"Nothing was saved.", names what is wrong next to the field, and keeps what you typed.

Amounts are typed with a point for decimals, for example `0.5`.

## What else has to be in place

The settings on this page are the store's side. Nothing is sold or sent until an account allows
it:

- An account sells only when **This account may sell** is switched on, on its page.
- An account sends funds on only when **This account may withdraw** is switched on, on its page.
- The account that collects the funds has the role "Main account".

[What an account needs for settlement]({% link settlement/accounts.md %}) describes these
switches and what the account's key needs for them.

## Every setting at a glance

| Setting | Starts as | Values | Own value for an exchange or account |
| --- | --- | --- | --- |
| **Settle automatically** | Off | On or off | No |
| **Sell received assets for** | Off, with USDT chosen | On or off, and one of the assets the server knows | Yes |
| **When** | As soon as a payment is credited | One of three choices; the interval is 5 to 1440 minutes and starts as 60 | No |
| **Smallest sale** | 0 | 0 or more | Yes |
| **Largest sale** | 1000 | More than 0, and not more than "Largest total in 24 hours" | Yes |
| **Largest total in 24 hours** | 10000 | More than 0 | No, but an account can have a limit of its own beside it |
| **Largest price gap** | 2 percent | 0.1 to 20 percent | Yes |
| **Send to my main account** | Off, with no main account chosen | On or off, and one of the store's main accounts | On or off: yes. The main account: no |
| **Smallest transfer** | 0 | 0 or more | Yes |
| **Largest fee share** | 1 percent | 0 or more | Yes |
| **Ask me before each transfer** | Off | On or off | Yes |
| **Let me confirm each address first** | Off | On or off | No |
| **Also send assets that could not be sold** | Off | On or off | Yes |

The amounts of "Smallest sale", "Largest sale", "Largest total in 24 hours" and "Smallest transfer"
are amounts of the asset you sell for. With USDT chosen, 1000 means 1000 USDT.

"Yes" in the last column means that all the store's accounts at one exchange, or one account, can
have another value: [An account's own settings]({% link settings/own.md %}).

## Settle automatically

This is the switch for all of it. "Off: the plugin only receives payments. On: it sells and sends
what it credited from now on, within the limits below. Payments credited before you switch this on
are never touched."

The switch alone sells and sends nothing. What happens is decided by the two switches further
down: "Sell received assets for" and "Send to my main account". With both of them off, payments
are counted and stay on the account they arrived in.

### Switching it on

When you switch it on and press **Save settlement settings**, nothing is saved yet. The page comes
back with a question in a box at the top of the section, under the warning line: "Start settling
from now? Payments credited before now stay as they are."

{% include picture.html file="settlement-start-question.png" alt="The top of the section Settlement of the Settings page after Settle automatically was switched on and Save settlement settings was pressed: under the warning line a box with the question Start settling from now? Payments credited before now stay as they are, and the two buttons Start settling from now and Not now. Under the box the switch Settle automatically is on." caption="The question the Settings page asks before settlement starts." width="640" %}

**Start settling from now** saves the section and starts the ledger. **Not now** saves nothing:
settlement stays off, and whatever else you changed in the section in the same step is not saved
either.

After your yes the page answers "Settlement is switched on. Payments credited from now on are
settled; payments credited before stay as they are." and the section shows "Ledger started" with
the date and time. Before settlement was ever switched on, that line reads "The ledger starts when
you switch settlement on."

The ledger is the plugin's own count of what the store's payments brought into each account since
that moment. The plugin sells and sends from that count alone. What an account held before, and
what you move into it yourself, is not in the ledger and is never touched.

Each time the switch goes from off to on, a new ledger starts. Payments that were credited while
settlement was off are not settled afterwards.

Switching on is refused while something of the store is still on its way. The page then says: "A
sale, a transfer or a payout of this store has not ended. Start the ledger again once it has
ended."

### Switching it off

Switch it off and save. Nothing new is sold or sent, and the Settlement page says "Settlement
is switched off for this store. Payments stay on the exchange accounts as they arrive."

## Sell received assets for

A switch and a list of assets. Switched on, the plugin sells what an account received for the
asset chosen in the list. "A market order on the exchange that received the payment. The exchange's
trading fee applies. Only accounts you allowed to sell, under Accounts, sell."

- The list holds every asset the server knows. A new store has USDT chosen.
- A payment that already arrived in the asset you sell for is not sold.
- An asset for which the account's exchange has no market against the asset you sell for is not
  sold. Unless it is sent to the main account as it is, the Settlement page says so, for example
  "No market for BTC/USDT on this account. Some exchanges do not trade USDT for customers in the
  EEA; if that is the cause, the account can be given another asset to sell for, for example
  USDC." The second sentence stands there only where the asset you sell for is USDT.

One asset is chosen here for the whole store. All the store's accounts at one exchange, and a
single account, can sell for another one. The account's page explains when that is needed: "Choose
another asset when this exchange does not trade the store's choice for you. Some exchanges do not
offer USDT to customers in the EEA; USDC is the usual choice there."
[An account's own settings]({% link settings/own.md %}) says where each of the two is set.

**When you change it:** switching it off stops new sales. Nothing is to be sold then, so with "Send
to my main account" on, every asset is sent to the main account as it arrived, whether "Also send
assets that could not be sold" is on or not. Choosing another asset changes what later sales sell
for. The four amounts of this page are then amounts of the new asset.

## When

When the plugin starts to sell and send.

| Choice | What it means |
| --- | --- |
| **As soon as a payment is credited** | The plugin looks at what an account has to settle as soon as a payment was counted for it. This is what a new store has. |
| **Every … minutes** | The plugin looks at it once in that time. "The interval is 5 to 1440 minutes." The field starts as 60. |
| **Only when I press Settle now on the Settlement page** | Nothing is sold or sent by itself. |

**Settle now** on [the Settlement page]({% link settlement/page.md %}) starts the work at once,
whatever is chosen here.

When a sale or a transfer cannot be planned for a reason that passes with time, such as a missing
price, a price gap or the largest total in 24 hours, the plugin looks again after 15 minutes. With
"Every … minutes" it looks again after the interval, and with "Only when I press Settle now" it
does not look again by itself.

The number in the interval field has to be between 5 and 1440 also when another choice is chosen.

## The limits on sales

### Smallest sale

0 or more. A new store has 0.

"In the asset you sell for. Less than this waits until more has come in. 0: only the exchange's own
minimum applies."

A market has a smallest order of its own. The larger of the two holds. While an account holds less
than that of an asset, the Settlement page says that it "is sold once more has come in".

### Largest sale

More than 0. A new store has 1000.

"In the asset you sell for. More than this is sold in several sales."

It can't be more than "Largest total in 24 hours". The page refuses such a pair with "The largest
sale can't be more than the largest sum of sales a day."

### Largest total in 24 hours

More than 0. A new store has 10000.

"In the asset you sell for, over all accounts of this store. Once it is reached, sales wait."

The 24 hours are the last 24 hours at the moment a sale is planned, not a calendar day. While the
limit is reached, the Settlement page says "The largest sum of sales a day is reached."

This limit has one value for the store. An account, or all accounts at one exchange, can be given
a limit beside it, "Largest total of an account's own sales in 24 hours". It limits that account
by itself, and the store's limit holds as well.

### Largest price gap

Percent, 0.1 to 20. A new store has 2.

"A sale is not sent when the exchange's price is more than this below the expected price. A higher
price never stops a sale."

A market order is filled at the market's price of that moment. This setting is the guard against
selling at a price that is much lower than it should be. The plugin checks the price three times:

1. **When a sale is planned.** The price on the account's exchange is compared with the prices of
   the other exchanges for the same market, when at least two of them have one. If it is lower
   than the middle value of all these prices, its own among them, by more than the gap, nothing is
   sold, and the Settlement page says "The price on this exchange is far below the other
   exchanges."
2. **Just before the sale is sent.** The price is read again and compared with the price the sale
   was planned with. If it fell by more than the gap, the sale is not sent: "The price fell from …
   to …, more than … percent, after the sale was planned." A sale is not sent either when the
   price cannot be read at that moment.
3. **After the sale.** The price the sale got is compared with the price read just before it was
   sent. If it is lower by more than the gap, the plugin pauses that exchange account: "The last
   sale got a much worse price than the market showed." A person lifts the pause on the Settlement
   page.

**When you change it:** a smaller gap stops more sales in a moving market, and they wait. A larger
gap lets a sale go through at a worse price.

## Send to my main account

A switch and the list "Main account". Switched on, what was settled is sent to the main account
chosen in the list.

"What was settled leaves each account by withdrawal to the main account, only from accounts you
allowed to withdraw under Accounts, and only to an address the plugin read from the main account
with that account's own key. Which network a transfer uses is chosen on each account under
"Networks for transfers": the network with the lowest fee of all, or the networks you choose there.
The exchange's withdrawal fee applies."

- The list holds the store's accounts with the role "Main account", each with its exchange's
  name. The first entry is "Choose the main account". A disabled main account is marked
  "disabled".
- While the store has no main account, the page shows this in place of the list: "This store has
  no main account yet. Connect the exchange account you want to collect funds in under Accounts
  and choose the role "Main account"."
- No address is typed anywhere. The plugin reads the main account's deposit address from the
  exchange, with the main account's own key.
- A store has one main account. It cannot be different for an exchange or an account.

An account that is named here cannot be deleted. Choose another main account, or "Choose the main
account" with the switch off, first.

## The settings for transfers

### Smallest transfer

0 or more. A new store has 0.

"In the asset you sell for. Less than this waits until more has come in. 0: only the exchanges' own
minimums apply."

This minimum is used for transfers of the asset you sell for. A transfer of another asset, sent as
it is, has no minimum from this page. Whatever is set here, a transfer also waits while it is less
than the smallest withdrawal of the sending exchange, or while what would arrive is less than the
smallest deposit of the main account's exchange.

### Largest fee share

Percent, 0 or more. A new store has 1.

"A transfer waits while the withdrawal fee is more than this share of its amount."

With 1, a transfer whose withdrawal fee is 1 USDT waits until at least 100 USDT would be sent. The
Settlement page says what it waits for and names the fee and the share.

**When you change it:** a smaller share makes transfers wait for larger amounts and spends less on
fees. A larger share lets small amounts go at a higher cost. With 0, every transfer with a fee
waits.

### Ask me before each transfer

On or off. A new store has it off.

"Each transfer waits on the Settlement page until you approve it." The transfer stands there under
"Needs you" with the buttons **Approve** and **Decline**.

### Let me confirm each address first

On or off. A new store has it off. It is one choice for the whole store.

"Off: the main account's address is read with the main account's own key and used as it is. On:
nothing is sent to an address until you confirmed it on the Settlement page, and the first
transfer to it is a small proof transfer."

With the switch on, each address of the main account that waits to be confirmed stands on the
Settlement page under "Destinations" with a field "Proof transfer" and the button **Confirm the
address**. "The first transfer to this address sends only this amount. Ordinary transfers follow
once it has arrived."

### Also send assets that could not be sold

On or off. A new store has it off.

"An asset the account can't sell, or that you did not let it sell, is sent as it is. Off: it stays
on the account."

The switch decides about an asset that is to be sold and cannot be: the account is not allowed to
sell, its key does not pass the check for selling, or its exchange has no market for the asset.
With the switch off, such an asset stays on the account, and only the asset you sell for is sent
to the main account.

It has nothing to decide while "Sell received assets for" is off. Then nothing is to be sold, and
every asset is sent as it arrived.

## When the form is not saved

| What the page says | What to do |
| --- | --- |
| Choose when settlement starts. | Choose one of the three choices under "When". |
| Enter a whole number of minutes for the interval. | The interval field is empty or not a whole number. It is checked also when another choice is chosen. |
| The interval must be between 5 and 1440 minutes. | Enter a number in that range. |
| Enter a number for …, with a point for decimals. | The field named is empty or not a number. Write `0.5`, not `0,5`. |
| Choose the asset to sell for. | Choose an asset in the list beside "Sell received assets for". |
| … is not an asset this server knows. | Choose an asset from the list. |
| The smallest sale can't be negative. | Enter 0 or more. |
| The largest sale must be more than zero. | Enter more than 0. |
| The largest sum of sales a day must be more than zero. | Enter more than 0 under "Largest total in 24 hours". |
| The largest sale can't be more than the largest sum of sales a day. | Lower "Largest sale" or raise "Largest total in 24 hours". |
| The largest price gap must be between 0.1 and 20 percent. | Enter a number in that range. |
| The smallest transfer can't be negative. | Enter 0 or more. |
| The largest fee of a transfer can't be negative. | Enter 0 or more under "Largest fee share". |
| Choose the main account to send to. | "Send to my main account" is switched on and no account is chosen in the list. |
| The main account was not found in this store. | The account was deleted in the meantime. Load the page again and choose another. |
| The account chosen to send to is not a main account. Make it a main account first. | Give the account the role "Main account" on its page. |
| A sale, a transfer or a payout of this store has not ended. Start the ledger again once it has ended. | Wait until it has ended, then switch settlement on. |
