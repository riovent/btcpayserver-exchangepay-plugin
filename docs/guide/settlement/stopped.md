---
title: When settlement needs you
parent: Settlement
nav_order: 4
---

# When settlement needs you
{: .no_toc }

Settlement stops and waits for a person wherever going on by itself could lose money or book
something that did not happen. This page goes through every such stop: what you see, what it
means, and what each button does.

1. TOC
{:toc}

## Where to look

- The Settlement page shows what waits in its parts **Pauses** and **Needs you**.
  [The Settlement page]({% link settlement/page.md %}) describes them.
- The plugin's box on the store's dashboard has the line "Settlement runs that wait for you".

Three things hold for every decision on these pages:

- **A decision sends nothing.** It tells the ledger what happened, or lets the plugin go on. Every
  request to an exchange is still made by the plugin, with its own checks.
- **A decision is recorded** with the time and the user. The decisions about a run are listed on
  the run's page under "Decisions".
- **A decision is for what you saw.** When something changed after you opened the page, the
  decision is refused: "The run changed after this page was opened. Look at it again.", "The
  request changed after this page was opened. Look at it again." or "The pool changed after this
  page was opened. Look at it again." Load the page and decide again.

When an exchange does not answer while you decide, nothing is changed: "The exchange did not
answer in time. Nothing was decided. Try again."

## Pauses

A pause stops new sales and transfers, for the whole store or for one exchange account. Requests
that are already out are still followed and booked. While a pause is open, the account, or every
account of the store, pays no payouts either; the page that sends payouts says "Settlement is
paused for this store or this exchange account."

| The sentence in the box | It stops | How it ends |
| --- | --- | --- |
| "Paused by {user} on {day}." | The store | **Resume** |
| "The books of {asset} on {account} do not add up. Nothing is converted or sent for this store. Wait until open runs have ended, then start a new ledger." | The store | **Start a new ledger** |
| "{Exchange} shows {balance} {asset}, the ledger expects at least {amount}. Funds were moved or spent at the exchange, are held by it, or are credited to a wallet the API cannot use." | One account | **Lift the pause**, after the balance was read again |
| "The last sale got a much worse price than the market showed." | One account | Tick "I looked at what happened.", then **Lift the pause** |
| "A request the exchange had not listed turned up later." | One account | Tick "I looked at what happened.", then **Lift the pause** |
| "The API key of {account} was changed on {day}, and {exchange} does not tell whose account a key belongs to. Nothing is converted or sent from this account until you confirm that it is the same account." | One account | Tick "This key belongs to the same {exchange} account as before.", then **Lift the pause**, after the balance was read again |

A box that came from a run or from a payout withdrawal has the link "Look at the run." or "Look at
the withdrawal."

### Your own pause

**Pause** at the top of the page stops the store; **Resume** ends it: "Settlement goes on." The
pools that hold something are then planned again, except with "Only when I press Settle now".

### The balance is lower than the ledger

Once an hour the plugin reads the balance of every account that may sell, send or pay payouts,
and compares it with what its ledger holds there. When the exchange shows less, the account is
paused. Before every request the plugin also checks that the balance covers the request. When it
does not, nothing is sent, the run ends as "Stopped" with the reason "The balance at the exchange
is lower than the amount of this request.", and the account is paused. A transfer back to the
funding wallet is the one request for which the account is not paused; that run needs a person.

The sentence in the box names three causes:

- Funds "were moved or spent at the exchange": somebody withdrew, traded or transferred by hand.
- They "are held by" the exchange: a part of the balance is locked.
- They "are credited to a wallet the API cannot use".

To end the pause, press **Lift the pause**. "The balance is read again and compared with the
ledger. The pause is lifted only when nothing is lower than the ledger expects. If funds were
moved at the exchange on purpose, take them out of their pool below first."

**Take out of the pool.** While the account is paused for this reason, each of its pools that
holds something has the field "Amount to take out" and the button **Take out of the pool**. Write
the amount you moved yourself. The ledger then no longer expects it: "The amount was taken out of
the pool. It is no longer settled." After that, **Lift the pause** passes.

What the page can answer:

| Answer | What it means |
| --- | --- |
| "The pause is lifted." | Done. |
| "The balance check does not pass: USDT: the exchange shows 80, the ledger expects at least 100" | Still lower. Take the difference out of the pool, or wait until the exchange has released it. |
| "The exchange did not answer in time, so the balance could not be checked. The pause stays. Try again." | Nothing was changed. |
| "The balance check does not pass: The exchange refused this account's key. Test the key first." | Open the account and test its key. |
| "The balance check does not pass: The exchange asked for fewer requests. Try again after {time}." | Wait until then. |
| "The balance check does not pass: A request left this account while its balance was read. Try again." | The balance was read while a request was on its way. |
| "Give an amount above zero.", "The pool has 100 USDT available, less than 120." | From **Take out of the pool**: the amount does not fit the pool. |

### A much worse price

After every sale the plugin compares the price the order got with the price it read just before
sending. When the order got less by more than **Largest price gap**, the sale stays as it is and
the account is paused. Open "Look at the run." and compare "Price just before sending" with "Price
it got". Then tick "I looked at what happened." and press **Lift the pause**. Without the tick:
"Tick the box to confirm that you looked at what happened."

### A request turned up later

A request that was settled as not sent, by the plugin or by a person, is still looked up at the
exchange afterwards. When the exchange lists it after all, the account is paused. Look at the run,
or at the payout withdrawal, and at the history of the account at the exchange. Then tick "I
looked at what happened." and press **Lift the pause**.

### The key was changed

Some exchanges do not tell whose account a key belongs to. When you give such an account a new key
while its pools hold something, or while a run or a payout withdrawal has not ended, the plugin
cannot know that the new key opens the same account. It pauses the account until you say so.

Tick "This key belongs to the same {exchange} account as before." and press **Lift the pause**.
The balance is read again as above, and the pause is lifted only when it is not lower than the
ledger expects. Without the tick: "Tick the box to confirm that the key belongs to the same
account as before."

Do not tick the box when the new key opens another account at the exchange. The ledger would then
count on funds that are not on that account.

### The books do not add up

Once an hour the plugin also adds up its own books for every pool. When the figures of a pool do
not add up, it stops the whole store. No button repairs such a pool. The way out is a new ledger.

Wait until the runs that have not ended are through, then press **Start a new ledger** in the
pause's box. A dialog with the title "Start a new ledger" asks:

> "Every pool of this store is brought to zero. What was credited until now is no longer sold or
> sent on by the plugin; it stays on the exchange accounts as it is. Only payments credited from
> now on are settled. This cannot be taken back."

Type "Start" to confirm. The page answers "A new ledger was started. Payments credited from now on
are settled; payments credited before stay as they are." While something is still open, it
refuses: "A sale, a transfer or a payout of this store has not ended. Start the ledger again once
it has ended."

{: .important }
A new ledger moves no money. What the pools held stays on the exchange accounts. Selling it or
sending it to the main account is then yours to do at the exchange.

## A pool that stopped

When three runs of a pool failed one after the other, the pool stops: "{asset} on {account}: three
runs in a row failed." The pool's line under "Pools" gives the last reason: "3 sales in a row
failed. The pool waits until a person looks. The last: …"

Read the reason and mend its cause. Then press **Try again**: "The pool is planned again." The
count of failed runs starts at zero.

## An amount is missing

A deposit can fail at the exchange after it was counted and after its amount was sold or sent. The
pool then owes that amount: "{amount} {asset} missing on {account}: a counted deposit failed after
it was settled. The next payments of {asset} pay it first, or you write it off."

- **Do nothing**, and the next payments of that asset on that account fill the gap before
  anything is settled again. Until then the pool is not planned: "The pool owes 12 USDT from
  deposits that no longer count. The next payments of USDT pay it first."
- **Write it off**, and the ledger forgets the gap: "What was missing is written off. The next
  payments are settled in full."

## A transfer waits for approval

With **Ask me before each transfer**, every transfer waits for **Approve** or **Decline**.
[Amounts, prices and fees]({% link settlement/amounts.md %}) says what each of them does.

## An address needs you

**It waits to be confirmed.** "The address of {asset} on {network} at {main account} waits for you
to confirm it." **Look at the address** leads to its line under "Destinations". Compare the address
and the memo with what the exchange's website shows as the main account's deposit address, then
press **Confirm the address**: "The address is confirmed. The first transfer to it is the small
proof transfer."

**It is suspended.** The line reads "The address of {asset} on {network} at {main account}:" with
the reason, and "Replace it once you have looked." Nothing is sent to a suspended address. Look at
the main account at the exchange, then press **Read the address again**. The plugin reads the
address the main account gives now. The old line stays as a record.

**It cannot be used.** An address that belongs to an account that receives payments on this server
is refused and suspended: "This address belongs to an account that receives payments."

What the page can answer:

| Answer | What it means |
| --- | --- |
| "The main account's address was read again. Compare it with the exchange's website, then confirm it." | The new address is listed. |
| "The exchange did not answer in time, so the address could not be read. Nothing was changed. Try again." | Nothing was changed. |
| "This address can be replaced only when it is suspended or a transfer to it is overdue." | The address is in use and nothing is wrong with it. |
| "The main account of this address is no longer one of this store's." | The main account was deleted or changed. Choose a main account in the settings. |
| "This address is not waiting to be confirmed." | The address is no longer in the state that waits for you. Load the page again. |
| "Give the amount of the proof transfer: above zero." | The field **Proof transfer** held nothing that can be sent. |

## A transfer was not seen at the main account

A withdrawal that the sending exchange reports as done should appear in the main account's
deposits. The plugin looks for it there. After 24 hours without it, two lines appear in "Needs
you":

- "{amount} {asset} from {account}: Sent {time}, not seen at the main account."
- "A transfer to the address of {asset} on {network} at {main account} has not been seen there.
  Replace the address if the exchange now shows another one."

Until one of them is settled, no further transfer goes to that address.

Look at the deposit history of the main account at the exchange.

- **The transfer is there.** Press **It arrived**: "The transfer is marked as arrived at the main
  account." The address then counts as proven.
- **The exchange shows another deposit address now.** Press **Read the address again**. What
  happened to the transfer itself is between you and the two exchanges.
- **It is not there, and the address is right.** Open the run, take the transaction from the
  withdrawal's card ("Open in the block explorer") and ask the main account's exchange about it.

The plugin goes on looking by itself for 15 days after the withdrawal. When it finds the transfer,
the lines disappear.

## A run needs a decision

A run in the state "Needs you" has a request whose outcome the plugin does not know, or a transfer
back that failed. While it waits, nothing else is sent on that exchange account: other runs and
payout withdrawals of the account read "Waits: another request on this exchange account is not
finished."

**Decide** opens the run's page. The request in question has its buttons on its own card under
"Requests".

{% include picture.html file="settlement-run-decide.png" alt="The page of a run that waits for a decision: the sentence Binance did not answer a sale of 0.015 BTC, and it cannot be found there. Nothing else is sent on this account until you say whether it happened. Under Requests the card of the sale in the state No answer, with the error Binance gave, the field The exchange's id of the request, the button It happened and the button It did not happen." caption="A sale without an answer: the two decisions on the request's card." %}

### What can have happened

| What you see | When |
| --- | --- |
| "{Exchange} did not answer a sale of {amount} at {time}, and it cannot be found there. Nothing else is sent on this account until you say whether it happened." | A request got no answer, and 5 minutes have passed. The same sentence is used for a withdrawal and for a transfer between wallets. |
| "{Exchange} accepted a withdrawal of {amount} at {time} and no longer lists it." | The exchange accepted a request and has not listed it for 1 hour. |
| "{Exchange} has not reported the end of this order. If it is still open there, wait or cancel it there; the result is booked either way. If it has ended there, say so." | A sale is still open after 30 minutes. |
| "The transfer between wallets has not ended after 10 minutes." | A transfer to or from the trading wallet has not ended. |
| "Still pending at the exchange." | A withdrawal is neither sent nor failed after 24 hours, and the exchange named no state for it. |
| "{Exchange} lists this withdrawal as "{word}", which cannot be read as sent or as failed. Look at it there and say what happened." | A withdrawal is neither sent nor failed after 24 hours, and the exchange lists it in a state the plugin cannot read. |
| "{amount} {asset} could not be moved back from the trading wallet." | The transfer back failed four times. The plugin had tried again after 1, 5 and 15 minutes. |

A request that got no answer is in "Needs you" from 5 minutes after it was sent, and the plugin
goes on looking it up. When two lookups, at least five minutes apart and the first one not earlier
than five minutes after the request, do not find it at the exchange, and the balance did not go
down, the plugin settles it as "Not sent" by itself: "Two lookups, five minutes apart, did not find
this request at the exchange." The run then goes on by itself, as it does after **It did not
happen**. When the balance does not allow that, the decision stays with you, and the run's page
says why:

- "Two lookups did not find this request, but the balance of the wallet it takes from is lower
  than before it was sent."
- "Two lookups did not find this request, and the balance of the wallet it takes from is not lower
  than before it was sent, but what was credited to the account since then may hide what left it."

The plugin looks a request up by its own id for 23 hours. After that the row "Reason" of the run's
page says "The exchange has not shown whether this request happened, and it is no longer looked
up."

### Before you decide

Open the exchange's website and find the request in the account's history: the order history for a
sale, the withdrawal history for a transfer. The card gives what to look for: the amount, the
market, the time under "Sent", "This server's id" and, where the exchange gave one, "The
exchange's id".

### It happened

Write the id the exchange shows for the order or the withdrawal into "The exchange's id of the
request" and press **It happened**. The plugin asks the exchange about that id and books what the
exchange reports: "The request is settled as it happened."

| Answer | What it means |
| --- | --- |
| "This id already belongs to run {id}." (or to a payout, or to "a request another store made with this exchange account") | The id is another request's. Look for the right entry. |
| "The exchange still shows this request as open." | It has not ended. Wait, or end it at the exchange. |
| "The exchange could not be asked:" and the reason | Try again later. |
| "The exchange reports 0.02 BTC sold by this order, more than the 0.015 of this request." | The id is an order that does not fit. |
| "The exchange reports 1400 USDT for this withdrawal; this request is for 1481.7018 with a fee of 3." | The id is a withdrawal that does not fit. |
| "The exchange cannot look this request up by that id. Give its figures as the exchange's website shows them." | See "The exchange cannot look it up" below. |

**The withdrawal is written another way.** Where the withdrawal the exchange lists under the id
does not read like the request the plugin made, the page shows a box: "Open the
withdrawal with this id at the exchange and compare it with this request: the asset, the address,
the memo and the amount." and "If it is another withdrawal, this request was not made by it.
Settling it here would book money as sent that was not." Only when you have compared them, tick "I
have compared the two at the exchange. It is the withdrawal of this request, written another way."
and press **Settle it as the exchange shows it**.

**The exchange cannot look it up.** Some exchanges cannot show a request by its id through their
interface. The page then asks for your word:

- For a sale: the fields **Sold**, **It brought**, **Fee** and **Fee paid in**, as the exchange's
  website shows them.
- For any other request: "The request is booked as done for its amount, with the fee it was
  planned with."

Press **It happened as the exchange's website shows**: "The request is settled with the figures
you gave." The figures are checked as far as they can be:

- "Give what was sold, above zero and at most 0.015, what it brought and its fee, none below zero."
- "Give what the sale brought, above zero. A sale that sold something brought something."
- "3100 USDT is more than twice what 0.015 BTC were worth at the price of 99880 read for this sale.
  Check the figures: what a person gives here is booked into the USDT pool."
- "Enter the figures as numbers, with a point for decimals."

The request's card then shows "figures given by a person" under "The exchange's word", and the
decision is listed under "Decisions" with your user name.

### It did not happen

**It did not happen** is offered for a request in the state "No answer". On a run's page the
button stands at the bottom of the request's card, in the same row as **It happened**, as the
picture above shows. It settles the request as "Not sent". The run ends as "Failed", and what was
reserved returns to the pool.

When the balance is lower than before the request, the plugin does not take your word at once. It
shows a box with "Before the request:", "Now:" and, where deposits came in since, "Credited to the
account since the request:" and "Without the request the balance would be at least:". The refusal
reads, for example, "The balance is lower than before the request (80 now, 100 before); it may
have happened. Look at the history of the exchange."

Only when you have looked at the exchange and the request is not there, tick "I looked at the
exchange, and the request is not there." and press **Decide**: "The request is settled as not
sent."

{: .warning }
If the request did happen and you say it did not, the amount is sold or sent a second time. The
plugin keeps looking the request up and pauses the account when it turns up, but by then the second
request may be out.

### It failed at the exchange

**It failed at the exchange** is offered for a request the exchange had accepted and no longer
lists, and for a withdrawal that is still open after 24 hours. Its button stands on the request's
card as well. It settles the request as failed: "The request is settled as failed at the
exchange." The same balance check applies as above.

### It has ended there

**It has ended there** is offered for a sale that is still open after 30 minutes. Use it when the
order is no longer open at the exchange but the exchange does not report its end. "The order is
closed as it was last seen." The run's page records: "A person closed this order as it was last
seen; what it sells after this is not booked."

If the order is still open at the exchange, cancel it there instead, or wait. The plugin books the
result either way.

### How much left the account

A withdrawal that the exchange has neither sent nor failed after 24 hours has the field "How much
left the account, the fee included" and the button **Settle it**. The hint gives the range: "0 up
to 1484.7018 USDT. 0 means it failed at the exchange."

- Write what the withdrawal took from the account at the exchange, with the fee: "The withdrawal is
  settled with the amount you gave." The rest of what was reserved returns to the pool.
- Write 0 when nothing left the account: "The withdrawal is settled as failed at the exchange."

### The transfer back from the trading wallet

After a sale on an exchange with a trading wallet of its own, the plugin moves the funds back to
the funding wallet. When that failed four times, the run's page shows "Try the transfer from the
trading wallet again, or say that you moved the funds back by hand at the exchange."

- **Try again**: "The transfer back is planned again."
- **I moved it back by hand**: "The run goes on as if the transfer back were done." Use it only
  after you made that transfer at the exchange yourself. If the funds are not there, the next
  request that needs them finds the balance too low, and the account is paused.

### Decisions that are refused

| Answer | What it means |
| --- | --- |
| "This decision is not open for this request now." | The request changed state in the meantime, or the time for this decision has not come. |
| "The request changed after this page was opened. Look at it again." or "The run changed after this page was opened. Look at it again." | Load the page and decide again. |
| "The exchange can look this request up by that id. Use it." | Use **It happened** with the id; the exchange's own answer is booked. |
| "The exchange account of this run no longer exists." | The account was deleted. The exchange cannot be asked. |
| "This is not one of this store's." | The link belongs to another store. |

## Payout withdrawals

A payout withdrawal can need the same kinds of decisions. Its line in "Needs you" reads "Payout of
{amount} {asset} from {account}:" with the reason, and **Look at it** opens the withdrawal's page.
That page is for people who may manage the store's payouts.
[Following a payout]({% link payouts/withdrawals.md %}) describes it. On that page the buttons
**It did not happen** and **It failed at the exchange** stand inside a red box at the bottom of
the request's card, not on the card itself as on a run's page, and in version 2.5.0 they are hard
to see there.
