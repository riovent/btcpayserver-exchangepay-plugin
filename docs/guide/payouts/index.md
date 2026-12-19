---
title: Payouts
nav_order: 7
---

# Payouts
{: .no_toc }

BTCPay Server pays pull payments and refunds as payouts. With the plugin, a payout in one of the
store's assets can be paid from an exchange account, by a withdrawal to the recipient's address.

{: .new }
New: tested against simulated exchanges only. Start with small payouts and look at the first ones.

{: .warning }
A withdrawal to somebody else cannot be called back. The page that sends payouts says it itself:
"Send the first payout from each exchange to an address of your own and compare what arrives with
what was sent."

1. TOC
{:toc}

## The pages of this part

- [Sending payouts]({% link payouts/sending.md %}): the page "Send from an exchange account", what
  it shows for each payout, and why a payout cannot be sent.
- [Following a payout]({% link payouts/withdrawals.md %}): the page of one withdrawal, every state
  it can be in, what to do when the exchange does not say what happened, the list "Payout
  withdrawals" and the report.

## What the plugin adds

- **A payout method for each asset.** Its name is the asset and "-EXCHANGEPAY", for example
  `USDT-EXCHANGEPAY`. BTCPay Server offers it in the store for every asset that an account which
  pays payouts can withdraw.
- **The page "Send from an exchange account".** BTCPay Server's "Send" for approved payouts opens
  it.
- **A page for every withdrawal, and the list "Payout withdrawals".**
- **The report "ExchangePay payout withdrawals"** on BTCPay Server's page **Reports**.

The plugin adds no payout processor. Nothing is paid automatically: a person sends every payout
and confirms what the page shows.

A payout leaves the paying account in the payout's own asset. The plugin sells nothing and buys
nothing to pay one. An account that sold what it received for USDT can pay a refund in USDT, and
not in the asset the customer paid with.

## Which accounts can pay

An account pays payouts when all of this holds:

- it is switched on and has the role "Receives payments";
- **This account may withdraw** and **This account may pay payouts** are switched on;
- its key passes the check for withdrawing;
- the exchange lets the plugin withdraw through its API, and the plugin knows how the exchange
  takes its withdrawal fee.

The last point leaves two exchanges today:

| Exchange | How the fee is taken | Not available on |
| --- | --- | --- |
| OKX | On top of the amount: the plugin asks for the payout's amount, and OKX takes the fee from the account as well. | OKX Europe |
| WhiteBIT | Out of the amount: the plugin asks for the amount and the fee together, and WhiteBIT takes its fee out of that. | whitebit.eu and whitebit.tr |

At every other exchange that lets the plugin withdraw through its API, the section says "It is not
known how {exchange} takes its withdrawal fee, so it pays no payouts." A way of taking the fee
that was only guessed would make a withdrawal wrong by the fee.

## Switching it on

You need the right to change the store's settings.

1. Open the receiving account on the page **Accounts**.
2. In the section **Sending to the main account**, switch **This account may withdraw** on. The
   section lists what the key needs at this exchange:
   - OKX: "Sending funds to a main account and paying payouts need the "Withdraw" permission, and
     OKX only sends API withdrawals to addresses on the account's verified address list: add the
     main account's address, and the address of everyone you pay, to that list first. OKX Europe
     does not allow withdrawals by API." And: "Bind a key that can withdraw to your server's IP
     address; OKX disables such a key after 14 days without use when no IP address is bound."
   - WhiteBIT: "Sending funds to a main account and paying payouts also need
     /api/v4/main-account/balance and /api/v4/main-account/withdraw, and two-factor authentication
     switched on for the WhiteBIT account. It is not available on whitebit.eu and whitebit.tr."
3. In the section **Paying payouts**, switch **This account may pay payouts** on. The section
   explains:

   > "The store's payouts with an ExchangePay payout method can then be paid from this account, by
   > a withdrawal to the recipient's address. A payout is only paid when a person who may manage
   > payouts presses "Send" for it and confirms what the page shows; nothing is paid
   > automatically. The recipient receives exactly the payout's amount. The exchange's withdrawal
   > fee is the store's and leaves this account with it."

4. Save. "Switching this on asks the exchange again what the key may do: a key that may not
   withdraw, or that is not restricted to this server's IP address, is refused, and nothing is
   saved."

{% include picture.html file="account-paying-payouts.png" alt="The section Paying payouts of an OKX account's page: the line New: tested against simulated exchanges only. Start with small payouts and look at the first ones, the switch This account may pay payouts switched on, and the two paragraphs of explanation under it." caption="The section Paying payouts on an account's page." %}

The payout method then appears in BTCPay Server, at the latest half a minute later. Settlement
does not have to be switched on for payouts.

[Accounts that sell and send]({% link settlement/accounts.md %}) describes the section "Sending to
the main account" and the check of the key. [API keys]({% link accounts/keys.md %}) says how to
make a key.

What the section can say when it does not work:

| Text | What it means |
| --- | --- |
| "A main account only receives transfers. It pays no payouts." | Use a receiving account. |
| "{Exchange} does not let this account withdraw through its API, so it can't pay payouts." | The exchange, or this site of it, has no withdrawals by API. |
| "It is not known how {exchange} takes its withdrawal fee, so it pays no payouts." | The exchange is not one of the two above. |
| "An account pays payouts by withdrawing. Switch "This account may withdraw" on as well." | The upper switch is off. |
| "This account pays no payouts any more, because it may no longer withdraw." | You switched **This account may withdraw** off; the plugin switched paying off with it. |

## What the recipient writes

The recipient of a pull payment, or the person who makes a refund, gives the destination as the
network, a colon and the address:

```
tron:TXYZ...
TRC20:TXYZ...
```

The network is written by its id or by one of the names the plugin knows for it. Where the
receiving side needs a memo or a tag, it follows the address:

```
ton:UQ...?memo=123456
```

The plugin checks what can be checked without asking anybody:

- An address and a memo are plain letters, digits and signs only. An address is at most 200
  characters long, a memo 120. Spaces around a memo are dropped.
- On the networks `ethereum`, `bsc`, `arbitrum`, `optimism`, `base`, `polygon` and `avalanche-c`
  an address is `0x` and 40 hexadecimal digits.
- A Tron address has to pass the check it carries in itself. So has an `0x` address that mixes
  capital and small letters; written in letters of one case only, it carries no check.

Every other address is checked by the exchange when the withdrawal is requested.

| Text | What is wrong |
| --- | --- |
| "Write the network before the address, for example tron:T..." | The network and the colon are missing. |
| "{name} is not a network this server knows." | The name before the colon is not a network. |
| "The address is empty." | Nothing follows the colon. |
| "The address is longer than 200 characters." | |
| "The address contains spaces or characters that are not plain letters, digits or signs." | Often a space or an invisible character from copying. |
| "Only a memo can follow the address, written as ?memo=..." | A question mark with something else than `memo=`. |
| "A memo is written after the address as ?memo=..., not after a colon." | On a network with memos, the memo was written as `address:memo`. |
| "This is not an address on {network}." | The address has the wrong form for the network. |
| "This address does not pass its own check: at least one of its characters is wrong." | A typing or copying mistake. |
| "The memo is longer than 120 characters." | |
| "The memo contains characters that are not plain letters, digits, signs or spaces." | |

The plugin also tells BTCPay Server the smallest amount that can be claimed: the smallest
withdrawal one of the paying accounts can make of that asset on that network.

## One payout from start to end

1. **The payout is made.** A pull payment is claimed or a refund is made with the payout method
   `USDT-EXCHANGEPAY`, and the destination is given as above.
2. **It is approved.** Approving is BTCPay Server's own step. The payout is then awaiting payment.
3. **A person presses "Send".** Somebody who may manage the store's payouts selects approved
   payouts on BTCPay Server's payouts page and presses "Send". The plugin's page "Send from an
   exchange account" opens with these payouts.
4. **The person compares and confirms.** For each payout the page shows the amount, the network,
   the address in full, and the accounts that can pay it, each with its fee and with what leaves
   the account. The button **Send 1 payout** writes the withdrawal.
5. **The withdrawal is sent.** The plugin reads the fee and the balance once more and asks the
   exchange for the withdrawal. In BTCPay Server the payout is in progress.
6. **The exchange reports the end.**
   - Done: the payout is completed in BTCPay Server, with the transaction id.
   - Refused or failed: the payout is awaiting payment again and can be sent again. The
     withdrawal's page has the exchange's sentence.
   - No clear answer: the plugin does not send again and does not call it failed. The withdrawal's
     page asks a person to look at the exchange's withdrawal history and say what happened.

The payout in BTCPay Server carries a link to its withdrawal. For somebody who is signed in it
leads to the plugin's page of the withdrawal. For everybody else, for example the recipient on the
pull payment's page, it leads to the transaction in a block explorer, once the exchange has named
the transaction.

## Where the money comes from

- **The recipient receives exactly the payout's amount.** The exchange's withdrawal fee is the
  store's and leaves the account with it.
- **One payout is one withdrawal.** It is never divided over two accounts.
- **Settled funds first.** When the store's settlement pool of that asset on that account holds
  something and owes nothing, the payout takes from it first. The page says how much: "{amount}
  {asset} of it comes out of the settlement pool."
- **The rest has to be free.** What the pool does not cover must be on the account beyond
  everything the plugin's ledger holds there. Otherwise the account is not offered: "{Exchange}
  holds 100 USDT. This payout takes 60, of which 20 would come from funds held for something
  else."
- **A pause stops payouts too.** While settlement is paused for the store or for the account, the
  account pays nothing: "Settlement is paused for this store or this exchange account."
  [When settlement needs you]({% link settlement/stopped.md %}) lists the pauses.

## Who may do what

| To do this | You need |
| --- | --- |
| Switch **This account may pay payouts** on or off | The right to change the store's settings |
| Open "Send from an exchange account" and send payouts | The right to manage the store's payouts |
| Open "Payout withdrawals" and the page of a withdrawal, and decide there | The right to manage the store's payouts |
| See the report "ExchangePay payout withdrawals" | The right to manage the store's payouts |
| See the first withdrawals at the bottom of the Settlement page | The right to change the store's settings |

Somebody who may manage payouts but may not change the store's settings sees the payout pages
without the plugin's menu above them. Somebody who may change the settings but may not manage
payouts sees the withdrawals on the Settlement page without links: "For a person who may manage
payouts".

The plugin's box on the store's dashboard is for those who may change the store's settings. Its
line "Payout withdrawals that wait for you" shows only to those of them who may also manage
payouts.

## When the payout method is missing

- No account of the store pays payouts yet. Go through "Which accounts can pay" above.
- No paying account can withdraw the asset. The method is offered only for assets a paying account
  can withdraw.
- On the whole server: the server's log has a line that begins "ExchangePay: payouts from exchange
  accounts are not offered, because BTCPay Server's network object could not be built". That is
  for the server's administrator.
