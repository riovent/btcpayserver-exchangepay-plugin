---
title: The invoice's page
parent: Taking payments
nav_order: 4
---

# The invoice's page
{: .no_toc }

BTCPay Server's own page of an invoice lists the invoice's payments. For payments that arrived
through ExchangePay the plugin adds a table of its own there, **Exchange deposits**. This page
explains every column and mark of that table.

1. TOC
{:toc}

## Where the table is

Open the invoice in BTCPay Server. Under the invoice's payments stands the heading **Exchange
deposits**, with one row for each payment that came through an exchange account. BTCPay Server
shows the same table where it lists an invoice's payments in its list of invoices.

An invoice without such a payment has no such table.

{% include picture.html file="invoice-exchange-deposits.png" alt="The table Exchange deposits that the plugin adds to the page of a settled invoice in BTCPay Server. Under the heading Exchange deposits a table with the columns Account, Network, Destination, Deposit, Exchange status and Paid shows one row: the account Binance (Shop till), the network Tron (TRC20), the shortened address, under Deposit the shortened transaction with a button to copy it and a small round i that is the link to the block explorer, and the exchange's deposit id, the green mark Received with the exchange's own word for it, and the amount 25.000000 USDT in green." caption="The table \"Exchange deposits\" on the page of an invoice." %}

## The columns

| Column | What it shows |
| --- | --- |
| **Account** | The exchange and your label of the account that took the payment, such as "Binance (Shop till)". Only people who may change the store's settings see this column. Somebody who may only look at invoices sees the payment, but not which of your accounts took it. |
| **Network** | The network the payment arrived on, by the name the store gives it. "Transfer inside the exchange" stands here where the exchange reported the deposit as a transfer between two of its accounts and not as a transaction on a network. |
| **Destination** | The address this payer was shown. A long address is shortened in the middle; resting the pointer on it shows it whole, and the small button beside it copies it. |
| **Deposit** | Up to three lines, described below: "Transaction", "The exchange's deposit id" and "From". |
| **Exchange status** | What the exchange said about the deposit when it was last read, and the marks "Arrived late" and "Assigned by hand". |
| **Paid** | The amount of the deposit in the asset. Green when BTCPay Server counts the payment, grey and struck through when it does not. |

### The column "Deposit"

- **Transaction**: the id of the transaction on the network, shortened like the address and with
  the same button to copy it. The small round "i" after it is the link to the block explorer,
  where the store has one for that network. [Names]({% link assets-and-networks/names.md %}) holds
  the block explorers. A transfer inside the exchange has no link.
- **The exchange's deposit id**: the id the exchange gave the deposit. The line is left out where
  the exchange uses the transaction id for both.
- **From**: the sender, as the exchange reports it. The line is left out where the exchange names
  none.

BTCPay Server's search finds an invoice by the address it was paid to, by the transaction id and
by the exchange's deposit id.

### The column "Exchange status"

A coloured mark says where the deposit stood when the server last read it:

| Mark | Colour | What it means | The payment |
| --- | --- | --- | --- |
| "Received" | Green | The exchange counts the deposit as final. | Settled |
| "Credited, not final yet" | Grey | The exchange has credited the deposit to the account, but not for good. | Recorded, not settled |
| "Not credited by the exchange yet" | Grey | The exchange has seen the deposit and not credited it yet. | Recorded, not settled |
| "Held by the exchange" | Yellow | The exchange holds the deposit until the account's owner acts. Sign in at the exchange and do what it asks; the invoice's log has a note about it. | Recorded, not settled |
| "Rejected or returned" | Red | The amount does not belong to the account. | Does not count |

Beside the mark stands "The exchange's own word for it:" with the status exactly as the exchange
wrote it.

Two more marks can follow:

- **Arrived late**: the deposit came after the invoice had given its account back, while BTCPay
  Server still watched the invoice. It was credited to the invoice that held the account last.
- **Assigned by hand**: no rule matched the deposit to this invoice. A person credited it on the
  page **Deposits**.

[How a payment is found]({% link payments/finding.md %}) explains the states and late payments,
and [The Deposits page]({% link payments/deposits.md %}) explains crediting by hand.

{% include picture.html file="invoice-late-and-by-hand.png" alt="The table Exchange deposits of an invoice with two rows. The first row has the green mark Received and the mark Arrived late. The second row has the green mark Received and the mark Assigned by hand." caption="A payment that arrived late and one that was assigned by hand." %}

## A payment that changes

The row follows the exchange. A payment that is "Credited, not final yet" turns to "Received" by
itself when a later read finds the deposit final, and the payment is settled then. If the exchange
rejects or returns the deposit, the mark turns red and the amount is struck through: the payment
no longer counts.

The status is as old as the last read of the deposit. To ask the exchange at once, open the
deposit on the page **Deposits** and press **Read this deposit again**.

## A gift card on the invoice

A gift card that was redeemed for the invoice is a payment like the others and has its own row:

- **Network** reads "Transfer inside the exchange".
- **Destination** is empty: a card is paid to no address. A card that was redeemed with version
  2.5.0 or earlier keeps the address its invoice showed at that moment, although the card was not
  paid to it.
- **Exchange status** reads "Received", with "The exchange's own word for it: redeemed".
- The line "The exchange's deposit id" holds an id that starts with `gift-card:`. It is the
  plugin's own id for the card's entry; the exchange reports no deposit for a gift card.

The invoice's log gets a line such as "ExchangePay: A Binance Gift Card ending in 7QK2 was
redeemed for this invoice: 25 USDT." [Gift cards]({% link payments/gift-cards.md %}) has the rest.

## What the invoice's log says

The plugin writes a line into the invoice's log when something happens that the table does not
show:

| The log says | When |
| --- | --- |
| "ExchangePay: Bitstamp is holding deposit 4471 (25 USDT) until the account owner acts. Sign in to Bitstamp and complete what it asks for (for example a travel-rule form). The payment stays pending until then." | The exchange holds a deposit of the invoice. |
| "ExchangePay: Deposit 4471 (25 USDT) was assigned to this invoice by hand." | A person credited a deposit to the invoice on the Deposits page. |
| "ExchangePay: A Binance Gift Card ending in 7QK2 was redeemed for this invoice: 25 USDT." | A gift card was redeemed for the invoice. |
| "USDT-EXCHANGEPAY: partly paid. The payer is now asked for 12.5 USDT." | The store tells payments apart by the amount, and a payment left the invoice partly paid. |
| "USDT-EXCHANGEPAY: a payment left the invoice partly paid and no account was free for the amount still due. The payer has to pick the network again." | The same, and no account was free for the rest. |
| A line such as "USDT-EXCHANGEPAY: Payment method unavailable (USDT can't be used for an invoice without a fixed amount.)" | The asset could not be used for the invoice. BTCPay Server writes the line, and the reason stands in its brackets. |

## If a row cannot be read

"The details stored with this payment can't be read." stands in a row whose stored details the
plugin can no longer read. The payment itself and its amount are still on the invoice. The deposit
is on the page **Deposits**, where it can be found by the invoice's id.
