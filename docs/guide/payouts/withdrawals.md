---
title: Following a payout
parent: Payouts
nav_order: 2
---

# Following a payout
{: .no_toc }

Every payout that is sent from an exchange account has a withdrawal, and every withdrawal has a
page of its own. This page describes that page, every state a withdrawal can be in, what to do
when the exchange does not say what happened, the list "Payout withdrawals" and the report.

All of it is for people who may manage the store's payouts.

1. TOC
{:toc}

## Where to find a withdrawal

- After you sent one payout you are on its withdrawal's page.
- The payout in BTCPay Server links to its withdrawal.
- The list "Payout withdrawals" has them all. BTCPay Server's search finds the list under that
  name. The Settlement page links to it at its bottom with "All payout withdrawals", and the
  number under "Payout withdrawals that wait for you" on the store's dashboard opens the ones that
  need you.

## The page of one withdrawal

The title is "Payout of 250 USDT". Under it stand the state and one sentence, for example "Sent"
and "Sent 250 USDT." While the withdrawal is on its way, the page says "This page loads itself
again while the withdrawal is on its way."

{% include picture.html file="payout-withdrawal.png" alt="The page Payout of 250 USDT in the state Sent: the sentence Sent 250 USDT, the table with Payout, In BTCPay Completed, The recipient receives, Sent to, Paid from, Asked of the exchange, Fee that was confirmed, Confirmed to leave the account, Left the account, Started by, Started and Ended, under The request the exchange's id and the link Open in the block explorer, and under Decisions the line Send the payout." caption="The page of a withdrawal that was sent." %}

**The facts.**

| Row | What it shows |
| --- | --- |
| Payout | The payout's id in BTCPay Server. |
| In BTCPay | The payout's state when the plugin last compared it with the withdrawal. See below. |
| The recipient receives | The payout's amount. |
| Sent to | The network, the address in full and, where there is one, "Memo:" with the memo. |
| Paid from | The account's name and its exchange. |
| Asked of the exchange | The amount in the request, with "the exchange adds its fee to this" or "the exchange takes its fee out of this". |
| Fee that was confirmed | The fee the person saw when confirming. |
| Confirmed to leave the account | The amount and that fee together. |
| Out of the settlement pool | The part that came from settled funds, where there is one. |
| Left the account | What left in the end, once that is known. |
| Started by, Started, Ended | The user who confirmed, and the times. |

**The request.** What the plugin and the exchange know of the request itself: "This server's id",
"The exchange's id", "Sent", "Answered", "Amount the exchange lists", "Fee the exchange reported",
"Balance before", "Transaction" with the link "Open in the block explorer", "Lookups" with how
often and when it was last looked up, "The exchange's word" and "Error".

**Other withdrawals of this payout.** A payout that was sent again after a withdrawal came to
nothing has more than one. They are listed here.

**Decisions.** Every decision a person took about this withdrawal, with the time and the user.

## The states of a withdrawal

| State | What the sentence says | What it means |
| --- | --- | --- |
| "Waits to be sent" | "Waits to start." or "Waits: another request on this exchange account is not finished." | Written, not asked of the exchange yet. It can still be taken back. |
| "Being sent" | "Sending 250 USDT." | The request is on its way to the exchange. |
| "Accepted by the exchange" | "Sending 250 USDT." Later, where it does not end, one of the sentences under "When a withdrawal needs you". | The exchange took the request and has not reported its end. |
| "No answer" | "Waiting for the exchange." After five minutes: "{Exchange} did not answer a withdrawal of 250 USDT at {time}, and it cannot be found there. Nothing else is sent on this account until you say whether it happened." | The exchange did not say whether it took the request. The plugin looks it up. |
| "Sent" | "Sent 250 USDT." | The exchange reports the withdrawal as done. The payout is completed. |
| "Failed" | The exchange's reason, "The exchange reports this withdrawal as failed.", "A person settled this withdrawal as failed at the exchange." or "Nothing was sent." | The withdrawal failed at the exchange. The payout is awaiting payment again. |
| "Refused by the exchange" | The exchange's reason. | The exchange turned the request down. The payout is awaiting payment again. |
| "Not sent" | "A person settled this withdrawal as not sent." | A person said that the request did not happen. The payout is awaiting payment again. |
| "Taken back" | Why, for example "A person took this withdrawal back before it was sent." or "Sending took too long and the withdrawal was taken back. Nothing was sent; the payout can be sent again." | Nothing was asked of the exchange. The payout is awaiting payment again. |
| "Sent a second time" | See "A withdrawal that turns up later". | A withdrawal that a person had settled turned up at the exchange after another withdrawal of the same payout had been sent. |

### In BTCPay

The row "In BTCPay" shows how the plugin last left the payout in BTCPay Server.

| Word | What it means |
| --- | --- |
| "Not marked yet" | The plugin has not set the payout's state yet. |
| "In progress" | The withdrawal is on its way. |
| "Completed" | The payout is completed in BTCPay Server. The plugin completes it when the withdrawal is sent, and the payout then carries the transaction id. |
| "Awaiting payment again" | The withdrawal ended with nothing sent, and the payout can be sent again. |
| "Cancelled" | The payout was cancelled in BTCPay Server. |
| "No longer in BTCPay" | The payout was deleted. |
| "Not in progress for this withdrawal" | The payout is in another state than this withdrawal left it in, for example because it was sent again or marked by hand. |

## Taking a withdrawal back

A withdrawal that still waits to be sent has the button **Take back**: "Nothing was asked of the
exchange yet. Taking the withdrawal back gives the payout back to BTCPay as awaiting payment." The
page answers "The withdrawal is taken back. Nothing was sent." Once the request has left, it
refuses: "This withdrawal has already been sent."

## When a withdrawal needs you

A withdrawal waits for a person's decision in three cases. The plugin never decides them by
itself, because a wrong guess either pays the recipient twice or leaves a payout marked as paid
that was not.

| What you see | When |
| --- | --- |
| "{Exchange} did not answer a withdrawal of {amount} at {time}, and it cannot be found there. Nothing else is sent on this account until you say whether it happened." | 5 minutes after a request got no answer. |
| "{Exchange} accepted a withdrawal of {amount} at {time} and no longer lists it." | The exchange accepted the request and has not listed it for 1 hour. |
| "Still pending at the exchange.", or "{Exchange} lists this withdrawal as "{word}", which cannot be read as sent or as failed. Look at it there and say what happened." | The withdrawal has neither been sent nor failed after 24 hours. |

Such a withdrawal is in the list under "Needs you", on the Settlement page under "Needs you", and
it counts in the number on the dashboard. While a withdrawal without an answer waits, nothing else
is sent from that exchange account, neither payouts nor settlement.

{% include picture.html file="payout-withdrawal-decide.png" alt="The page of a payout withdrawal in the state No answer: the sentence OKX did not answer a withdrawal of 250 USDT, and it cannot be found there. Below The request, the lines Open the withdrawal history of OKX and look for 250 USDT, the field The exchange's id of the withdrawal with the button It happened, and a red box with the warning about paying twice and the line about the two lookups and the balance. The button It did not happen stands at the bottom of the red box and cannot be made out on the picture, because its words and its border have the red of the box." caption="A withdrawal without an answer: the decisions on its request. The button It did not happen is at the bottom of the red box, in the box's own red." %}

### Look at the exchange first

The page tells you what to look for: "Open the withdrawal history of {exchange} and look for
{amount} {asset} at about {time}." and "Take the id from the entry at {exchange} that shows exactly
these."

### It happened

Write the id the exchange shows for the withdrawal into "The exchange's id of the withdrawal" and
press **It happened**. The plugin asks the exchange about that id and settles the withdrawal as the
exchange reports it: "The withdrawal is settled as the exchange shows it."

- The exchange reports it as done: the withdrawal is "Sent", and the payout is completed.
- The exchange reports it as failed: the withdrawal is "Failed" with the sentence "The exchange
  reports this withdrawal as failed.", and the payout is awaiting payment again.
- The exchange reports it as still open: the withdrawal is "Accepted by the exchange", and the
  plugin follows it again.

The page can also answer:

| Answer | What it means |
| --- | --- |
| "This id already belongs to payout {id}." (or to a run, or to "a request another store made with this exchange account") | The id is another request's. Look for the right entry. |
| "The exchange still shows this request as open." | It has not ended. Wait. |
| "The exchange could not be asked:" and the reason | Try again later. |
| "The exchange reports 200 USDT for this withdrawal; this request is for 250 with a fee of 1.5." | The id is a withdrawal of another amount. Look for the right entry. |
| "The exchange cannot look this withdrawal up by that id. Say below that it happened as the exchange's website shows it." | See the next paragraph. |

**The exchange cannot look it up.** The page then says "{Exchange} cannot show a withdrawal by its
id through its interface, so this server cannot check the id you gave." and "The withdrawal is
settled as sent for its amount, with the fee that was confirmed." Press **It happened as the
exchange's website shows**: "The withdrawal is settled as sent, on your word."

**The withdrawal is written another way.** Where the withdrawal the exchange lists under the id
does not read like the one on the page, a box asks you to compare: "Open the withdrawal with this
id at {exchange} and compare it with the withdrawal on this page: the asset, the address, the memo
and the amount." and "If it is another withdrawal, this payout was not paid by it. Settling it
here would mark a payout as paid that was not." Only when they are the same withdrawal, tick "I
have compared the two at {exchange}. It is the withdrawal of this payout, written another way." and
press **Settle it as the exchange shows it**.

### It did not happen

**It did not happen** is offered for a withdrawal in the state "No answer". The button stands at the
bottom of a red box, the last thing on the request's card. Above the button the box holds the
warning quoted below. Once two lookups, five minutes apart, did not find the withdrawal, it also
says what the plugin saw itself: "{Exchange} did not list this withdrawal at {time} and at
{time}." and one of:

- "The balance is not lower than before the request."
- "The balance is lower than before the request."
- "The balance is not lower than before the request, but what was credited to the account since
  then may hide what left it."

{: .warning }
"If the withdrawal did happen and you send this payout again, the recipient is paid twice. Look at
the withdrawal history of {exchange} first."

{: .note }
In version 2.5.0 the button **It did not happen** is hard to see. It stands at the bottom of the
red box, under these sentences, and in BTCPay Server's default theme its words and its border have
the same red as the box. The words show, in white, while the pointer is over the button.

When the balance is lower than it would be without the request, or the deposits since the request
could not be counted, the page shows the figures ("Before the request:", "Now:" and, where
deposits were credited since, "Credited to the account since the request:" and "Without the
request the balance would be at least:") and asks for a tick before it takes your word. The tick
begins "I have looked at the withdrawal history of {exchange}. This request is not there." and,
with no deposits since, ends "The balance is lower for another reason." Then press **Decide**.

The page answers "The withdrawal is settled as not sent." The payout is awaiting payment again.

The plugin still looks the withdrawal up afterwards. And when you send the payout again, the page
that sends it reminds you of this withdrawal and asks for a tick of its own.

### It failed at the exchange

**It failed at the exchange** is offered for a withdrawal the exchange had accepted and no longer
lists, and for one that is still open after 24 hours. The page answers "The withdrawal is settled
as failed at the exchange. Nothing left the account for it." The payout is awaiting payment again.
The balance is checked as for **It did not happen**.

{: .note }
This button stands in the same red box as **It did not happen**, and in version 2.5.0 it is as
hard to see: it is at the bottom of the box and shows while the pointer is over it.

### How much left the account

After 24 hours the page also has the field "How much left the account, the fee included" with the
button **Settle it**: "Look at the withdrawal at the exchange and give what left the account for
it. What this server last read of it is above." The hint gives the range: "0 up to 251.5 USDT. 0
means nothing left the account."

- With an amount: "The withdrawal is settled with the amount you gave." The payout is completed.
  When the amount is less than the whole payout, the payout is completed all the same, so that it
  cannot be sent again in full, and the page says what is still owed. See "Differences nothing can
  repair" below.
- With 0: "The withdrawal is settled as one from which nothing left the account." The payout is
  awaiting payment again.

### Decisions that are refused

| Answer | What it means |
| --- | --- |
| "The withdrawal changed after this page was opened. Look at it again." | Load the page and decide again. |
| "This decision is not open for this withdrawal now." | The withdrawal changed state, or the time for this decision has not come. |
| "The exchange did not answer in time. Nothing was decided. Try again." | Nothing was changed. |

## Differences nothing can repair

Some things the plugin can only show you. Such a withdrawal stays under "Needs you" until you
press **Noted**: "Nothing can repair this by itself. "Noted" says that you have seen it and takes
it off the list of what needs you." The page then shows "Noted." The button appears once the
difference can no longer change by itself, that is, once the withdrawal has ended.

| What the page says | What happened |
| --- | --- |
| "BTCPay says completed; the withdrawal failed." | The payout was marked as completed in BTCPay Server, and the withdrawal is in the state "Failed". The recipient was not paid by it. |
| "Paid from {account}, cancelled in BTCPay." | The payout was cancelled in BTCPay Server while its withdrawal was on its way or done. |
| "The exchange took a fee of 1.5 USDT out of the amount, not the 1 USDT that were confirmed. The recipient received that much less or more." | At an exchange that takes its fee out of the amount, the fee was another one than the page showed. |
| "The exchange took a fee of 2 USDT on top of the amount, not the 1.5 USDT that were confirmed. The recipient received the amount, and 0.5 USDT more left the account than this payout was confirmed with." | At an exchange that takes its fee on top, the fee was higher. |
| "The exchange lists this withdrawal with an amount of {a} {asset}. That is neither the {b} {asset} the request named nor the {c} {asset} that amount makes with the fee. Look at the withdrawal at the exchange: the recipient may not have received the payout's {d} {asset}." | The exchange's entry shows an amount the request does not explain. |
| "{Exchange} sent only a part of this payout: 200 of 250 USDT. The payout is closed so that it cannot be sent again in full. What the recipient is still owed is yours to send." | A person settled the withdrawal with less than its amount. |

## A withdrawal that turns up later

A withdrawal that was settled as not sent is still looked up at the exchange: before every later
request of its account, before a later withdrawal of the same payout, and once more shortly before
the lookups end. A withdrawal that was settled as failed at the exchange is looked up once an hour
for 14 days.

When it turns up after all, the page says so, and the exchange account is paused until somebody
has looked ("A request the exchange had not listed turned up later.";
[When settlement needs you]({% link settlement/stopped.md %}) says how to lift that pause).

| What the page says | What it means |
| --- | --- |
| "This withdrawal was settled by a person and turned up at the exchange later." | It reached the exchange after all, and it is settled as the exchange reports it now. |
| "This withdrawal was settled as not sent and turned up at the exchange later. It failed there: nothing left the account for it." | It reached the exchange and failed there. Nothing was paid. |
| "An earlier withdrawal of this payout turned up at its exchange. This one was not sent and is taken back." | A second withdrawal was stopped in time. |
| "This withdrawal was settled as not sent and turned up at the exchange after another withdrawal of the same payout had been sent. It has not ended yet." | State "Sent a second time". Both requests reached an exchange. |
| "This withdrawal was settled as not sent, turned up at the exchange after another withdrawal of the same payout had been sent, and completed. The recipient was paid twice, and nothing the plugin can do changes that." | State "Sent a second time". Getting the second amount back is between you and the recipient. |
| "This withdrawal was settled as not sent and turned up at the exchange after another withdrawal of the same payout had been sent. It failed at the exchange: nothing left the account for it." | State "Sent a second time". Nothing was paid by this withdrawal. |

## The list "Payout withdrawals"

The page begins: "The withdrawals that pay this store's payouts from an exchange account. A payout
is sent from BTCPay's payouts page: choose approved payouts there and press "Send"." Before the
first one: "No payout has been sent from an exchange account yet."

It has two headings, "Needs you" and "Withdrawals", and three lists.

**Needs you.** Up to 50 withdrawals, the oldest first, each with its sentence and **Look at it**.
With more: "{n} more need you. These are the oldest." and the link "Page through all of them".
On the list as it opens, this heading is only there while a withdrawal needs you.

**Withdrawals.** Under this heading stand first the withdrawals that have not ended, up to 100,
the oldest first. Their table has no heading of its own. With more: "{n} more have not ended.
These are the oldest." and "Page through all of them". Only when you page through them do they
stand under a heading "Not ended", with the link "Back to the ended withdrawals" and a filter of
their own: **State** ("Every state", "Waits to be sent", "Being sent", "Accepted by the exchange",
"No answer") and **Asset**.

Under them, headed **Ended**, stands every withdrawal that has ended, the newest first, 50 on a
page; "Page Size" also offers 100, 250 and 500, each once the list has that many withdrawals. The
filter has:

- **State**: "Every state", "Sent", "Failed", "Refused by the exchange", "Not sent", "Taken back",
  "Sent a second time";
- **Asset**;
- the days "Ended, first day" and "Ended, last day", as on the Settlement page;
- **Payout id**: "The payout id is looked for exactly as it is written, and finds the payout's
  withdrawals whether or not they have ended." The part is then headed "Withdrawals of this
  payout".

Each line shows when the withdrawal started, the account, the state and the sentence under "What
it says"; a withdrawal that has ended also shows when it ended. The time under "Started" is the
link to the withdrawal's page. While a withdrawal is on its way, the list loads itself again every
15 seconds.

{% include picture.html file="payout-withdrawals.png" alt="The list Payout withdrawals: under Needs you one withdrawal that OKX did not answer, with the button Look at it; under Withdrawals three that have not ended, in the states Accepted by the exchange, No answer and Waits to be sent; and under Ended the filter with State, Asset, the two day fields and Payout id above a table of withdrawals in the states Refused by the exchange and Sent." caption="The list of payout withdrawals: what needs you, what has not ended, and what has ended." %}

The Settlement page shows the first ten of each part under "Payout withdrawals", with "These are
the first of each list." and the link "All payout withdrawals". For somebody who may not manage
payouts it says "The whole list is for a person who may manage payouts."

## The report

BTCPay Server's page **Reports** has the report "ExchangePay payout withdrawals": the withdrawals
that ended between two times, for looking at totals and for export.

| Column | What it holds |
| --- | --- |
| Ended, Started | The times of the withdrawal. |
| PayoutId | The payout's id in BTCPay Server. |
| Account, Exchange | The paying account's name and its exchange. |
| Asset | The asset. |
| Network | The network, by the id the plugin uses for it. |
| Amount | The payout's amount. |
| ConfirmedFee | The fee the person confirmed. |
| ReportedFee | The fee the exchange reported. |
| State | See below. |
| Destination | The address. |
| TransactionId | The transaction, where the exchange named one. |

The column "State" holds other words than the pages:

| In the report | On the pages |
| --- | --- |
| Completed | "Sent" |
| Failed | "Failed" |
| Refused | "Refused by the exchange" |
| NotSent | "Not sent" |
| TakenBack | "Taken back" |
| Duplicate | "Sent a second time" |

The report adds up "Amount", "ConfirmedFee" and "ReportedFee" by asset and state.

The report is for those who may manage the store's payouts. Somebody else who opens it reads one
line in place of the rows, saying that the report "is for those who may open the same list on the
plugin's pages". A report that could not be read says: "This report could not be read. If it
covers a long time, try a shorter one. The server's log names the kind of error."
