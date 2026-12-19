---
title: Sending payouts
parent: Payouts
nav_order: 1
---

# Sending payouts
{: .no_toc }

The page "Send from an exchange account" is where a person looks at each payout once more and
confirms it. It is for people who may manage the store's payouts.

1. TOC
{:toc}

## Opening the page

On BTCPay Server's payouts page, select approved payouts that have an ExchangePay payout method
and press "Send". The plugin's page opens with these payouts.

Opened without payouts, the page says: "No payout was chosen. Choose approved payouts on BTCPay's
payouts page and press "Send" there."

One page takes 20 payouts. With more, it says "{n} more payouts were chosen. One page sends 20
payouts; send these first, then choose the others again."

## What the page shows

At the top, three sentences that hold for every payout. The first two stand in a yellow box, the
third under it:

- "New: tested against simulated exchanges only. Start with small payouts and look at the first
  ones."
- "Send the first payout from each exchange to an address of your own and compare what arrives
  with what was sent."
- "The recipient receives exactly the payout's amount. The exchange's withdrawal fee is the
  store's and leaves the account with it. Compare every address with the one you mean to pay: a
  withdrawal cannot be called back."

Then one box for each payout. Its heading is the amount and the asset.

| Row | What it shows |
| --- | --- |
| **Payout** | The payout's id in BTCPay Server. |
| **The recipient receives** | The payout's amount. |
| **Network** | The network the recipient named. |
| **Address** | The address in full. |
| **Memo** | The memo, where the recipient gave one. |

{% include picture.html file="payout-send.png" alt="The page Send from an exchange account with one payout of 250 USDT: the yellow box that says payouts were tested against simulated exchanges only, the lines about the fee and the address, the box with Payout, The recipient receives, Network, Address, and under Paid from two accounts, the first one, Back office (WhiteBIT), chosen and reading fee 1 USDT, 251 USDT leaves the account, the second, Online shop (OKX), reading fee 1.5 USDT, 251.5 USDT leaves the account, and the button Send 1 payout." caption="One payout, two accounts that can pay it. The one with the lowest fee is chosen." %}

### Paid from

Under **Paid from** the box lists every account that can pay this payout now, the lowest fee
first. Each line reads like this:

> Online shop (OKX): fee 1.5 USDT, 251.5 USDT leaves the account.

On the picture two accounts can pay the payout of 250 USDT: "Online shop" of the example store,
and "Back office", a WhiteBIT account that was added to the store for this picture.

Where a part comes from settled funds, the line goes on: "100 USDT of it comes out of the
settlement pool."

The first account is chosen. Choose another one if you want; a payout is paid from one account
only.

Below, the accounts that may pay payouts but cannot pay this one are listed with the reason:

| Reason | What it means |
| --- | --- |
| "{Exchange} does not send {asset} on {network} now." | The exchange does not list the asset on that network for withdrawals, or has them switched off. |
| "{Exchange} names no fixed withdrawal fee for {asset} on {network}." | Without a known fee the plugin cannot say what leaves the account. |
| "{Exchange} sends at least {amount} {asset} on {network}; this payout is smaller." | Below the exchange's smallest withdrawal. |
| "{Exchange} sends at most {amount} {asset} in one withdrawal on {network}; this payout asks for {amount} {asset}." | Above the exchange's largest withdrawal. A payout is never divided. |
| "{Exchange} sends {asset} on {network} with {n} decimals; this payout has more." | The amount cannot be sent exactly. |
| "{Exchange} does not say how many decimals it sends on {network}." | The plugin cannot tell whether the amount can be sent exactly. |
| "{Exchange} holds {amount} {asset}, less than the {amount} the plugin's ledger holds there." | The balance is lower than what settlement counts on. |
| "{Exchange} holds {amount} {asset}. This payout takes {amount}, of which {amount} would come from funds held for something else." | The account does not hold enough free funds. |
| "Settlement is paused for this store or this exchange account." | A pause is open. [When settlement needs you]({% link settlement/stopped.md %}) lists them. |
| "The exchange refused this account's key. Test the key first." | Open the account and test its key. |
| "The key of this account does not pass the check for withdrawing. Test the key first." | The same. |
| "The account's networks could not be read again:" and the reason | The exchange did not answer. Load the page again. |
| "The balance could not be read:" and the reason | The same. |
| "Another request left this exchange account while its balance was read." | Load the page again. |
| "OKX takes the address and the memo of a withdrawal as one text with a colon between them. With a colon inside the address or the memo OKX could divide the two at another place, so this withdrawal is not asked of OKX." | The address or the memo holds a colon. Another account has to pay. |

### A memo the network does not use

When the recipient gave a memo on a network for which the plugin knows no memos, the box warns:

> "No memo is known on {network}. The memo goes to the exchange with the address as it was given,
> and the exchange may refuse the withdrawal or leave the memo out. Compare the address and the
> memo with what the recipient gave you before you send."

### An earlier withdrawal that was settled as not sent

When a withdrawal for the same payout was asked of an exchange before and a person settled it as
not sent, the box warns:

> "A withdrawal for this payout was requested from {account} on {day and time} and settled as not
> sent by {user}. Sending again pays the recipient twice if that withdrawal happened after all."

Look at the withdrawal history of that exchange first. Then tick "I have looked at the withdrawal
history of {exchange}". Without the tick the payout is not sent: "An earlier withdrawal of this
payout was settled as not sent. Look at the withdrawal history of {exchange} first."

## Sending

Compare every address with the one you mean to pay. Then press **Send 1 payout**, or **Send {n}
payouts**.

For each payout the plugin writes one withdrawal and puts the payout in progress in BTCPay Server.
The withdrawals are then sent one after the other.

- With one payout you land on the page of its withdrawal: "The withdrawal is written and is sent
  now."
- With several: "{n} withdrawals are written. They are sent one after the other."

[Following a payout]({% link payouts/withdrawals.md %}) describes what happens next.

Nothing is written for a payout when something changed between opening the page and pressing the
button. The page comes back with a note in that payout's box:

| Note | What to do |
| --- | --- |
| "Choose the exchange account that pays this payout." | No account was chosen. |
| "The figures changed after the page was opened. Nothing was written for this payout. Look at the new figures." | The fee or what leaves the account is different now. Look and send again. |
| "The fee rose from {old} to {new}." or "The fee changed from {old} to {new}." | The same, with the figures. |
| "The store's funds on this account changed while the payout was written. Look at the figures again." | The settlement pool changed in that moment. Look and send again. |
| "The payout changed in BTCPay before the withdrawal was sent." | The payout was cancelled or paid in BTCPay Server meanwhile. |
| "The payout could not be marked in BTCPay just now. The plugin looks again within a minute; it sends nothing unless the payout is in progress for this withdrawal." | Wait a minute and look at the withdrawal. |
| "Sending took too long and the withdrawal was taken back. Nothing was sent; the payout can be sent again." | Send again. |

When some payouts of the page were written and others were not, the page lists the written ones
under "Written, and sent one after the other:".

When an exchange is slow:

- "An exchange did not answer in time, so the figures could not be read. Load the page again."
- "An exchange did not answer in time. A payout that shows a withdrawal below was written; nothing
  was written for the others."

## Cannot be sent now

Payouts that cannot be sent at all are listed under "Cannot be sent now", each with its reason.
Where the payout already has a withdrawal, the line has the link "Look at its withdrawal."

| Reason | What it means |
| --- | --- |
| "BTCPay no longer has this payout." | It was deleted. |
| "This payout is not paid through an exchange account." | It has another payout method. |
| "The payout is not awaiting payment in BTCPay." | It is not approved yet, or it is already in progress, completed or cancelled. |
| "BTCPay has not priced this payout yet." | BTCPay Server has not set the payout's amount yet. |
| "The payout's destination cannot be read:" and the reason | The destination is not written as the network, a colon and the address. |
| "This payout already has a withdrawal." | A withdrawal for it is on its way. |
| "No exchange account of this store may pay payouts." | Switch paying on for an account. [Payouts]({% link payouts/index.md %}) says how. |
| "No exchange account can pay this payout now." | Accounts may pay, but none can pay this one. The reasons are listed with it. |

## What the plugin checks again before it sends

Between your confirmation and the request to the exchange, the plugin looks once more:

- **One request at a time.** Each exchange account has one request out at a time. A withdrawal
  that has to wait reads "Waits: another request on this exchange account is not finished."
  Payout withdrawals go before settlement runs.
- **The fee.** The networks and the fee are read again. When a fee that comes on top has risen,
  or a fee that comes out of the amount has changed, the withdrawal is taken back and nothing is
  sent. The payout is awaiting payment again.
- **The balance.** When the exchange shows less than the plugin's ledger holds there, the
  withdrawal is taken back and the account is paused.
- **Earlier withdrawals of the same payout.** They are looked up first. "An earlier withdrawal of
  this payout turned up at its exchange. Nothing was sent for this one." Or, when the lookup
  fails: "An earlier withdrawal of this payout could not be looked up at its exchange. Nothing was
  sent; the payout can be sent again."
- **The payout itself.** When the payout is no longer in progress for this withdrawal in BTCPay
  Server, nothing is sent: "The payout changed in BTCPay before the withdrawal was sent."
