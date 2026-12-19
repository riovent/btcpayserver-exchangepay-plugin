---
title: What the payer sees
parent: Taking payments
nav_order: 2
---

# What the payer sees
{: .no_toc }

The checkout is BTCPay Server's own page for paying an invoice. The plugin adds its part to it once
the payer picks an asset that the store takes through ExchangePay. This page goes through that
part step by step, with every sentence a payer can be shown.

1. TOC
{:toc}

## Picking the asset

Each asset the store accepts is one payment method of the invoice, beside the store's other
payment methods. The payer picks the asset first, in the checkout's own list of payment methods.

- Nothing of yours is kept busy before that. An account is chosen for the invoice only when the
  payer picks the network, or picks the asset where it has one network only. An invoice nobody
  opens holds no account.
- The plugin adds no network fee to the amount. What the payer's own wallet or exchange charges
  for sending is theirs to add.
- The checkout has no button that opens a wallet, and the QR code holds the address alone. The
  payer enters the amount, and the memo or tag where there is one, themselves.

Whoever has the link of an invoice can use its checkout. Nobody signs in to pay.

## Step 1: choosing the network

The payer is asked, for example: "Which network will you send Tether USD (USDT) on?" Under the
list stands: "The address depends on the network. Pick the network your wallet or exchange will
send on."

The question names the asset by the name it has in the store, followed by its code. Where the name
is the code itself, it is said once, as in "Which network will you send USDT on?".
[Names]({% link assets-and-networks/names.md %}) decides what assets and networks are called.

Each network is one large button. It shows:

- the network's name;
- "Minimum 1 USDT", where the exchange reports a smallest deposit for the network;
- "Needs a memo or tag", where the network needs one.

{% include picture.html file="checkout-networks.png" alt="The network step of the checkout after the payer picked USDT. The question Which network will you send TetherUS (USDT) on? stands above a list of four large buttons, one for each network. Ethereum (ERC20), Tron (TRC20) and BNB Smart Chain (BEP20) each show a minimum amount, and TON shows Needs a memo or tag." caption="Step 1: the payer picks the network." width="360" %}

With **more than six networks** the list has a search field above it, "Search 12 networks", and
scrolls within the checkout instead of growing. Typing a part of a network's name narrows the
list; with several words, each has to be found. Where nothing fits, the payer reads "No network
matches “xyz”." with the button **Show all networks**. With one network left, the Enter key picks
it. The Escape key and the cross in the field clear the search.

While the address is prepared, the button that was pressed shows a turning sign and the other
buttons cannot be pressed. A screen reader says "Preparing the address …", and while the payer
types in the search field it says how many networks are left, such as "3 of 12 networks".

**With one network only** the payer is not asked. The checkout goes straight to step 2.

Which networks are listed is decided on the page of the asset.
[The networks of an asset]({% link assets-and-networks/networks.md %}) describes it.

## Step 2: where to pay

After the pick the checkout shows, from top to bottom:

1. **One line with what is paid**, such as "Tether USD (USDT) on Tron (TRC20)", and **Change**
   beside it. The asset is named as in the question of step 1. With one network only there is no
   **Change**.
2. **The amount**, in a row labelled "Amount (USDT)".
3. **A red box about the memo or tag**, only on a network that needs one.
4. **The QR code**, with the line "Scan the code, or tap it to copy the address. Enter the amount
   yourself."
5. **The address**, in a row labelled "Address". A long address shows its start and its end.
   **Show full address** opens the whole address in groups of four characters, so that the payer
   can compare it with what their wallet shows.
6. **The memo or tag**, in a row labelled "Memo / tag", only where there is one.
7. A warning: "Send only USDT on Tron (TRC20). Other assets or networks can be lost."
8. "After you send, this page updates by itself. This can take a few minutes."
9. **Details**, which opens a few more sentences about the amount.

A press on the amount, the address or the memo row copies what the row shows, and so does the
copy button at its end. The row's label then reads "Amount copied", "Address copied" or "Memo or
tag copied" for a moment. A press on the QR code copies the address.

{% include picture.html file="checkout-address.png" alt="Step 2 of the checkout after the payer picked USDT on the Tron network: the line TetherUS (USDT) on Tron (TRC20) with Change under it, the amount 25.000000, a QR code with the plugin's mark in its middle, the deposit address with a copy button, Show full address, a warning to send only USDT on Tron (TRC20), and Details." caption="Step 2: the amount, the QR code and the address." width="360" %}

## What the checkout says about the amount

What stands at the amount depends on how the store tells payments apart.
[Two ways to tell payments apart]({% link payments/modes.md %}) explains the two.

| The store's setting and the invoice | At the amount | Under **Details** |
| --- | --- | --- |
| One invoice per account, invoice with an amount | The amount, nothing more | "You can also pay in more than one transfer: every transfer to this address is counted until the invoice expires." |
| One invoice per account, invoice without a fixed amount | No amount row. Instead: "Send any amount of USDT to this address." | There is no **Details**. |
| Told apart by the amount | The amount, and under it: "Exactly this amount must arrive, to the last digit. Add any sending fee on top." | "The payment is recognised by its exact amount, to the last digit. If you send a different amount, or the sending service takes its fee out of it, the payment can't be matched automatically." |

Where payments are told apart by the amount, the amount shown can be a little higher than the
invoice's amount in that asset. It is one step higher only when every account that can take the
payment already has an invoice that waits for the lower amount, two steps higher when that is so
for that amount as well, and so on.

{% include picture.html file="checkout-exact-amount.png" alt="The top of step 2 of the checkout in a store that tells payments apart by the amount: the line TetherUS (USDT) on Tron (TRC20), the amount 25.01 in the row Amount (USDT), and under it the sentence Exactly this amount must arrive, to the last digit. Add any sending fee on top." caption="The amount where payments are told apart by the amount." width="360" %}

### The smallest deposit

An exchange does not credit a deposit below its smallest deposit for a network. Where the exchange
reports that amount, the checkout names it three times: on the network's button in step 1
("Minimum 1 USDT"), under **Details** in step 2 ("Transfers below 1 USDT are not credited on this
network."), and beside "Send any amount" on an invoice without a fixed amount.

## Memo or tag

Some networks need a memo or tag beside the address, because the exchange uses one address for
many accounts. On such a network the checkout shows a red box above the QR code:

"Send to this address only together with the memo or tag below it. A transfer without the memo or
tag is not credited and can be lost."

"The QR code holds the address only. Enter the memo or tag yourself."

The memo or tag itself stands in its own row under the address, with its own copy button.

Where a network needs a memo or tag and the exchange gave none, the checkout shows no address at
all. The payer reads: "This network needs a memo or tag, but none is available right now. Please
choose another network." With one network only, the sentence ends: "Please use another payment
method or contact the store."

## Changing the network

**Change** brings the list of step 1 back. The network in use is marked with a tick and, in a
long list, stands first. **Keep Tron (TRC20)** returns to step 2 without changing anything.

The payer can change the network of an asset until a payment has arrived on an account the invoice
holds for that asset. After that a pick of another network is answered: "A payment was already
received for this invoice, so the network can't be changed any more." Only a network whose address
the invoice still holds can be picked again.

An invoice cannot keep any number of your accounts busy. A payer who has used up what the setting
**Accounts one invoice may hold** allows reads: "This invoice can't take another asset or network
any more. Please pay to an address it already showed, or ask the merchant for a new invoice."

## A transfer inside the exchange

The checkout has no separate way to pay from an account at the same exchange. Such a payer sends
to the address shown, like everyone else.

Where the exchange reports a deposit as a transfer inside the exchange and not as a transaction on
a network, the invoice's page says "Transfer inside the exchange" in place of the network, and
there is no link to a block explorer. [The invoice's page]({% link payments/invoice.md %}) shows
it.

## When something is not available

| What the payer reads | What it means |
| --- | --- |
| "All accounts are busy for USDT right now. Please try again in a moment or pick another asset." | No account is free for one more invoice, or no free account could give an address. [When no account is free]({% link payments/modes.md %}) says what to do. |
| "This network is not available for USDT right now. Please pick another network." | No account of the store takes the asset on this network any more, or the store no longer allows the network for the asset. |
| "No network is available for this payment right now. Please use another payment method or contact the store." | The checkout was given no network for the asset. BTCPay Server does not offer the asset without one, so a payer is not expected to meet this. |
| "USDT is not available for this invoice any more." | The asset's settings were removed from the store after the invoice was made, or they cannot be read. An asset that is only no longer accepted can still be paid with on an invoice that offers it. |
| "This invoice can no longer be paid." | The invoice is no longer waiting for payment: it was paid, has expired or was marked invalid. |
| "This payment method is not active for the invoice." or "Unknown network." | The server was asked for a network before the asset was picked, or for a network it cannot read. A payer who uses the page as it is does not meet these. |
| "The address and the amount shown before are no longer reserved for this invoice. Do not send to them. Pick the network again to see where to pay." | The invoice gave back what it held. This happens where payments are told apart by the amount, after a payment left the invoice partly paid and no account was free for the amount still due. |
| "Preparing the address took too long. Please try again." | The server did not answer a pick within 30 seconds. **Try again** repeats the pick. |
| "The network could not be selected. Please try again." | The pick failed without an answer the checkout could read. **Try again** repeats it. |
| "The network is selected, but this page could not be updated. Please try again." | The server took the pick, but the page could not load the address. **Try again** repeats it. |
| "Too many requests. Please wait a moment and try again." | The checkout was asked too often in a short time, for this invoice or by this visitor. |

In these cases the payer gets no sentence from the plugin, because the asset cannot be used before
there is anything to pick:

- the asset is offered on one network only and no account is free for it, or the one account
  gave no address;
- the store tells payments apart by the amount and the invoice has no fixed amount;
- no account of the store takes the asset any more;
- the store's settings for the asset cannot be read.

The reason then stands in the invoice's log, in a line such as "USDT-EXCHANGEPAY: Payment method
unavailable (All accounts are busy for USDT right now. Please try again in a moment or pick
another asset.)".

For you, the **Overview** page says in the part **Accounts in use** whether a new invoice would
get an account right now. [The plugin's pages]({% link start/pages.md %}) describes it.

## Paying with a gift card

This part of the checkout is there only when an account of the store takes gift cards.
[Gift cards]({% link payments/gift-cards.md %}) says how to switch it on and what happens on your
side. Here is what the payer sees.

Under the two steps stands one more button: **Pay with a gift card**. It opens a form in their
place. **Back** returns to the two steps.

{% include picture.html file="checkout-gift-card.png" alt="The gift card step of the checkout for a Binance Gift Card: the heading Pay with a gift card, the card's name Binance Gift Card, the empty fields Redemption code and Gift Card Number, the button Continue, pale because nothing is typed yet, and Back." caption="The gift card step, here for a Binance Gift Card." width="360" %}

### What the payer types

The fields carry the names the exchange uses for its card:

| Card | Fields |
| --- | --- |
| Binance Gift Card | "Redemption code" and "Gift Card Number" |
| WhiteBIT Code | "Code" and "Passphrase, if the code has one" |

Where the store takes the cards of more than one exchange, a list labelled "Gift card" chooses the
kind first. Nothing is filled in or remembered by the page. **Continue** can be pressed once the
code is typed, and the number where the card has one.

### Saying yes

Before anything is redeemed, the payer sees what they are about to do and has to press **Redeem
for this invoice**. **Change what I entered** goes back to the form.

- **A card that can be read first** (a Binance Gift Card, by its number): "This gift card holds
  25 USDT. Redeeming it cannot be undone."
- **A card that cannot** (a WhiteBIT Code): "What this gift card holds is known only once it is
  redeemed, and redeeming it cannot be undone. If it holds an asset this invoice does not take,
  the store keeps it and you would have to ask the store for it."

Both are followed by: "A gift card is redeemed whole. The store receives all it holds, also where
that is more than this invoice asks for."

While the exchange is asked, the button that was pressed shows a turning sign, and a screen reader
says "The exchange is being asked about the gift card …".

### The answer

When the card was redeemed, or may have been, the answer stands in a box, green when the invoice
was credited and yellow otherwise, with the buttons **Enter another gift card** and **Back**.
When nothing was redeemed, the answer stands in a red box above the form, which keeps what was
typed.

| What the payer reads | What happened |
| --- | --- |
| "The gift card was redeemed: 25 USDT were credited to this invoice." | The card was redeemed and its payment is on the invoice. |
| "The gift card was redeemed: 25 USDT. The payment appears on this invoice shortly." | The card was redeemed. Its payment is still being written on the invoice. |
| "The gift card was redeemed: 25 USDT. This invoice could not take the payment, so the store holds it. Contact the store." | The card was redeemed into your account, but the invoice does not take that asset or could not take the payment. The money waits for you on the page **Deposits**. |
| "The exchange did not say whether the gift card was redeemed. Do not enter it again: the outcome is being looked up. If the payment does not show up, contact the store." | The exchange's answer was lost. The server looks the outcome up by itself. |
| "This gift card was entered before and is still being looked at. If the payment does not show up, contact the store." | The same code was entered again while its first entry is still open. |
| "This gift card was already redeemed for this invoice." or "This gift card was already redeemed at this store." | The code was redeemed here before. It is not sent a second time. |
| "This gift card holds BTC, which this invoice does not take. Nothing was redeemed." | The card was read by its number and holds an asset the invoice does not take. The card stays the payer's. |
| "The exchange does not know this gift card. Check what you entered." | The exchange does not know the code or the number. |
| "This gift card was redeemed before." | The exchange says the code was used before. |
| "The exchange does not let this store redeem this gift card." | The exchange does not redeem this card into your account because of the card itself: its asset or its amount. |
| "The exchange turned the gift card down. Nothing was redeemed." | The exchange refused and gave no reason the plugin can read. At Binance this is also the answer to a wrong code and to a code that was used before, because Binance has no answer of its own for them. |
| "The exchange could not be asked about the gift card right now. Nothing was redeemed. Try again in a moment." | The exchange did not answer before the code was sent, or did not say what the card holds. |
| "Gift cards cannot be redeemed here at the moment. Pay another way, or try again later." | The plugin sends nothing for the account for a while. [Gift cards]({% link payments/gift-cards.md %}) says when. |
| "Another gift card is being redeemed right now. Try again in a moment." | Another card is being redeemed into the same account. One is redeemed at a time. |
| "Too many gift cards were entered for this invoice. Wait a moment and try again." | The gift card step was used too often in a short time. |
| "This invoice expires too soon for a gift card to be redeemed in time." | The invoice expires in less than two minutes. |
| "This invoice cannot be paid with a gift card any more." | The invoice has ended or was paid. |
| "This store does not take this gift card." | No account of the store takes this kind of card any more. |
| "Enter the code of the gift card." or "The number of the gift card is needed as well." | A field was left empty. |
| "What was entered is too long, or holds a character no gift card has." | The code, the number or the passphrase cannot be one. |

Where the page gets no answer it can read, it says one of two things. If nothing had been sent
yet: "No answer came back, and nothing was redeemed. Please try again." If the card may have been
redeemed: "No answer came back. If the gift card was redeemed, the payment shows on this invoice
shortly. You can enter the card again: it is not redeemed a second time."

A card that holds less than the invoice asks for leaves the rest to be paid, with another card or
with any payment method of the invoice.
