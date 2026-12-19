---
title: Accounts that sell and send
parent: Settlement
nav_order: 1
---

# Accounts that sell and send
{: .no_toc }

The store's settlement settings say what should happen. Whether an account takes part is decided
on the account's own page: nothing is sold on an account, and nothing leaves it, until its page
allows it.

1. TOC
{:toc}

## The two roles

Every account has a **Role**, a choice in the section "Account" of its page:

| Role | What the account does |
| --- | --- |
| "Receives payments" | Payers pay into it. It can sell what it received and send it to the main account, when you allow that. |
| "Main account (receives nothing from customers; settled funds are sent here)" | It only receives the transfers of the other accounts. It does not sell, does not withdraw and pays no payouts. |

The page explains why the two never mix: "An exchange account is either one or the other on this
server: a main account never receives payments, so a transfer that arrives there can't be taken
for a payment."

The rule holds for the whole server, not only for one store. An exchange account that receives
payments in any store cannot become a main account in another one, and the other way round. The
page then says, for example, "This exchange account receives payments on this server. A main
account must never receive payments, so it can't be a main account as well."

A role cannot be changed at every moment:

- "An invoice still holds this account. Make it a main account once no invoice holds it."
- "A gift card's code was sent for this account and its outcome is still looked up. Make it a main
  account once that has ended."
- "A transfer to this account is planned or has not arrived yet. Change its role once it has
  arrived."

Making an account a main account switches off its selling, its withdrawing, its payouts and its
gift cards.

To use a main account, choose it in the store's settlement settings in the list below **Send to
my main account**, whose first line reads "Choose the main account". While the store has none,
that place says: "This store has no main account yet. Connect the exchange account you want to
collect funds in under Accounts and choose the role "Main account"."

A main account needs a key that can read the account, because the plugin reads its deposit
addresses and its deposits with it. It needs no permission to trade or to withdraw.

## Selling

The section **Selling** of the account's page has one switch and one choice.

{% include picture.html file="account-selling.png" alt="The section Selling on the page of Online shop, an OKX account: the line New: tested against simulated exchanges only, one line that says what the key needs for selling at OKX, the switch This account may sell switched on, and the list Sell for showing The store's choice (USDT)." caption="The section Selling on the page of a receiving account." %}

**This account may sell.** "When the store settles automatically, what this account received is
sold here with a market order, within the limits of the store's settings. Switching this on asks
the exchange again what the key may do: a key that may not trade, or that may withdraw without
being restricted to this server's IP address, is refused, and nothing is saved."

So a key for selling must be able to trade. If it can also withdraw, it must be restricted to your
server's IP address at the exchange. The page words the refusals like this:

- "This key can't trade, so it can't sell."
- "This key can withdraw and is not restricted to an IP address. Use a key that can only read and
  trade, or restrict the key to your server's IP address."

**Sell for.** The asset this account sells for. The first entry is the store's choice, shown as
"The store's choice (USDT)", or the choice made for the exchange where it has one of its own. The
other entries are the assets the server knows. The page says when to change it: "Choose another
asset when this exchange does not trade the store's choice for you. Some exchanges do not offer
USDT to customers in the EEA; USDC is the usual choice there."

Where an account cannot sell, the section has no switch and one line instead:

| The line | What it means |
| --- | --- |
| "A main account only receives transfers. It does not sell." | The role is "Main account". |
| "What this account may do has not been read from the exchange yet. Test the key or save the account to read it." | Test the key or save the account once. |
| "{exchange} does not let this account sell through its API, so it can't sell here." | The plugin cannot sell on this exchange or on this site of it. See the table below. |

## Sending to the main account

The section **Sending to the main account** has a switch and the choice of networks.

**This account may withdraw.** "When the store sends settled funds to its main account, they leave
this account by withdrawal, only to an address read from the main account with that account's own
key. Switching this on asks the exchange again what the key may do: a key that may not withdraw,
or that is not restricted to this server's IP address, is refused, and nothing is saved."

A key for withdrawing is always restricted to your server's IP address. The refusals read:

- "This key can't withdraw, so it can't send funds out."
- "This key isn't restricted to an IP address. Restrict it to your server's IP address first."

Where an exchange does not say whether a key is restricted, the page warns instead: "The exchange
doesn't report whether this key is IP-restricted. Make sure it is."

**Networks for transfers.** Lists that stand one under the other, the first choice at the top:
one for each network the account can withdraw on, six at most. The first list starts as "The
network with the lowest fee", the others as "No further choice". The page explains:

> "Choose none, and every transfer goes over the network with the lowest fee of all the networks
> both accounts have, by the fees the exchange reports when the transfer is planned, and over no
> other: a transfer that network does not take waits. To send over other networks, choose them
> here, first choice first. A transfer then only uses a network chosen here: the first one both
> accounts have whose address can be used."

In other words:

- **Nothing chosen:** only the cheapest network that both this account and the main account have
  is used. If that network does not take the amount, for example because the amount is below its
  minimum, the transfer waits. It does not move to a dearer network by itself.
- **Networks chosen:** only those are used, in your order. A network that is not on your list is
  never used, even when it is cheaper.

A network in the list can carry a remark: "(its withdrawals are off at the exchange now)" or "(the
exchange does not list it now)". Choosing a network the account does not have is refused with
"{network} is not a network of this account. Read the account's assets and networks again if it is
new."

{% include picture.html file="account-sending.png" alt="The section Sending to the main account of an OKX account's page: the line New: tested against simulated exchanges only, the list of what the key needs, the switch This account may withdraw switched on, and under Networks for transfers four drop-downs one under the other, the first showing The network with the lowest fee and the others No further choice." caption="The section Sending to the main account, with the choice of networks." %}

Where an account cannot send, the section has one line instead: "A main account only receives
transfers. It does not withdraw." or "{exchange} does not let this account withdraw through its
API, so it can't send funds to the main account."

## When the key changes or stops passing

- **Switching a use on tests the key first.** A key that does not pass is refused, and nothing is
  saved.
- **A new key for an account that already sells or sends is saved all the same**, so that
  receiving payments does not stop. The section then shows a red box that begins "This account
  does not sell while its key fails the check for selling:" or "This account sends nothing while
  its key fails the check for withdrawing:", with the reasons.
- **The server reads again what each key may do once a day.** A key whose permissions were changed
  at the exchange is noticed that way.
- **A changed key can pause the account.** Where the exchange does not tell whose account a key
  belongs to, a new key pauses settlement for the account until you confirm that it is the same
  account. That happens when one of the account's pools holds something, or when a run or a
  payout withdrawal of the account has not ended.
  [When settlement needs you]({% link settlement/stopped.md %}) describes the pause.

While an account cannot sell or send, the pool's line on the Settlement page says why, for example
"Kept on the account. The exchange account may not sell." or "Kept on the account. The key of this
account does not pass the check for selling. Test the key first."

## What each exchange can do

Selling and sending go through the exchange's API, and not every exchange, or every site of one,
offers that. The table is the state of the plugin, not a statement about what the exchange offers
on its website.

| Exchange | Selling | Sending to the main account | A wallet of its own for trading |
| --- | --- | --- | --- |
| Binance | Yes | Yes | No |
| OKX | Yes | Yes, but not on OKX Europe | Yes: the funding and the trading account |
| Bybit | Yes, but not on Bybit EU | Yes | Yes: Funding and the Unified Trading Account |
| Gate | Yes, but not on Gate TR | Yes | No |
| KuCoin | Yes, but not on KuCoin TR | Yes, but not on KuCoin TR | Yes: the funding and the spot account |
| Kraken | Yes | Yes | No |
| Coinbase | Yes | No | No |
| Crypto.com Exchange | Yes | Yes | No |
| WhiteBIT | Yes, but not on whitebit.eu and whitebit.tr | Yes, but not on whitebit.eu and whitebit.tr | Yes: the Main and the Trade balance |
| Bitstamp | No | No | No |
| Bitget | Yes | Yes | No |

Where an exchange has a wallet of its own for trading, a sale has three requests instead of one:
the coin is moved to the trading wallet, sold there, and what it brought is moved back.

A few exchanges have something more to know:

- **Kraken** asks for the country of the account. The account's page has the field **Country of
  the account holder**: "Optional. The two-letter country code, for example DE, FR or US. This
  exchange asks for it with some requests." Without it nothing is sold for or from USDT and some
  other stablecoins, as the key hints below say.
- **Coinbase** may ask for a second factor. The section Selling then says: "Where Coinbase asks
  for a second factor for a sale, every sale needs you to look."
- **OKX and WhiteBIT** are the only exchanges that can also pay payouts, because only for them the
  plugin knows how the withdrawal fee is taken. See [Payouts]({% link payouts/index.md %}).

## What the key needs at each exchange

Both sections of the account's page list what the key needs at the account's exchange. These are
the lines as the page shows them. At an exchange that can send, the section "Sending to the main
account" has one line more, which begins "Selling received funds" and says once more what selling
needs; it is left out here. A key that only receives payments needs none of this:
[What the API key needs]({% link accounts/keys.md %}) covers the key for receiving.

### Binance

- Selling: "Selling needs "Enable Spot & Margin Trading" on the key."
- Sending: "Sending funds to a main account needs "Enable Withdrawals", which Binance only allows
  on a key restricted to your server's IP address."

### OKX

- Selling: "Selling needs the "Trade" permission: the coin is moved to the trading account, sold
  there and moved back. The account must be in Spot mode or Futures mode with borrowing switched
  off; in the two margin modes nothing is sold."
- Sending: "Sending funds to a main account and paying payouts need the "Withdraw" permission, and
  OKX only sends API withdrawals to addresses on the account's verified address list: add the main
  account's address, and the address of everyone you pay, to that list first. OKX Europe does not
  allow withdrawals by API."
- Sending: "Bind a key that can withdraw to your server's IP address; OKX disables such a key
  after 14 days without use when no IP address is bound."

### Bybit

- Selling: "Selling needs Spot > Trade and Wallet > Account Transfer on the key: the coin is moved
  to the Unified Trading Account, sold there and moved back."
- Selling: "Keep the deposit wallet on Funding (the default): a deposit that Bybit credits to the
  Unified Trading Account instead is not seen in the Funding balance, and is then not sold."
- Selling: "Selling is not available on Bybit EU."
- Sending: "Sending funds to a main account needs a read-write key with Wallet > Withdraw, and the
  destination address saved in Bybit's withdrawal address book."

### Gate

- Selling: "Selling needs read-write "Spot", on a key in classic mode. With a key in unified
  account mode nothing is sold."
- Sending: "Sending funds to a main account needs the "Withdraw" permission, and Gate only sends
  to an address you have already withdrawn to by hand at least 24 hours earlier."

### KuCoin

- Selling: "Selling needs the "Spot" permission and the permission for transfers between your own
  accounts ("FlexTransfers"), which KuCoin only allows on a key restricted to your server's IP
  address."
- Selling: "Selling works with a classic KuCoin account. A unified trading account uses another
  API that is not supported here."
- Sending: "Sending funds to a main account needs the withdrawal permission, which KuCoin only
  allows on a key restricted to your server's IP address."
- Sending: "If the withdrawal address whitelist is switched on, add the main account's address to
  it first."

### Kraken

- Selling: "Selling needs "Create & Modify Orders", "Query Open Orders & Trades" and "Query Closed
  Orders & Trades" as well."
- Selling: "Enter the country the Kraken account is registered in. Kraken does not let accounts of
  the European Economic Area trade USDT and some other stablecoins, so without a country nothing
  is sold for or from them; USDC is not affected."
- Sending: "Sending funds to a main account needs "Withdraw Funds", and the main account's address
  must be saved in Kraken as a withdrawal address first. Kraken only sends to saved addresses."

### Coinbase

- Selling: "Selling needs "Trade" as well."
- Selling: "Create the key for the default portfolio. A key sees and sells only the balances of
  its own portfolio, so a key of another portfolio would trade there and not where payments
  arrive."
- Sending is not available.

### Crypto.com Exchange

- Selling: "Selling needs "Enable Trading", which Crypto.com only allows on a key restricted to
  your server's IP address."
- Sending: "Sending funds to a main account needs "Enable Withdrawal" too, and the destination
  address on the account's withdrawal whitelist."

### WhiteBIT

- Selling: "Selling needs /api/v4/main-account/transfer, /api/v4/main-account/transfer/history,
  /api/v4/trade-account/balance, /api/v4/order/market, /api/v4/orders,
  /api/v4/trade-account/order/history and /api/v4/trade-account/executed-history. It is not
  available on whitebit.eu and whitebit.tr."
- Sending: "Sending funds to a main account and paying payouts also need
  /api/v4/main-account/balance and /api/v4/main-account/withdraw, and two-factor authentication
  switched on for the WhiteBIT account. It is not available on whitebit.eu and whitebit.tr."

### Bitstamp

- Selling is not available.
- Sending is not available.

### Bitget

- Selling: "Selling needs the spot Trade permission on the key."
- Sending: "Sending funds to a main account needs the Withdraw permission, which Bitget only
  accepts on a key bound to your server's IP address, and the destination address saved in
  Bitget's withdrawal address book."

{: .important }
Several exchanges only send to an address they already know: OKX's verified address list, Bybit's
and Bitget's withdrawal address book, Kraken's saved withdrawal addresses, the whitelist of
Crypto.com, the whitelist of KuCoin where it is switched on, and at Gate an address you have
withdrawn to by hand at least 24 hours earlier. Add the main account's deposit address there
before the first transfer.

## Who pays which fee

- **The exchange's trading fee** of a sale is the store's. The plugin books it with the sale.
- **The exchange's withdrawal fee** of a transfer is the store's as well. It is paid out of the
  pool: the plugin sends what the pool holds less the fee.
- **OKX** adds its withdrawal fee to the amount: the amount arrives at the main account, and the
  amount and the fee leave the sending account.
- **WhiteBIT** takes its withdrawal fee out of the amount: the amount leaves the account, and the
  amount less the fee arrives.
- For the other exchanges the plugin does not know yet which of the two it is. It keeps room for
  the fee beside the amount, and it does not say in advance how much will arrive at the main
  account.

What is said here about OKX and WhiteBIT comes from the documentation of the two exchanges. No
real withdrawal has confirmed it yet, which is one more reason to look at the first transfers.

[Amounts, prices and fees]({% link settlement/amounts.md %}) has the figures.
