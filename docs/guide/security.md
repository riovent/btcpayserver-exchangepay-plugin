---
title: Security
nav_order: 11
---

# Security
{: .no_toc }

1. TOC
{:toc}

An exchange account holds money, and an API key is a way into it. This page says how the plugin
keeps a key, what a key should be able to do, who can open which page, what leaves your server and
what a payer can learn.

## The short list

- Give a key what its account needs and nothing else. An account that only receives needs a key
  that can read. A key that can only read cannot move your money if it leaks.
- A key that can trade or withdraw can do so for anybody who holds it. Use one only for an account
  that sells or withdraws, and restrict it to your server's IP address.
- Limit every key to your server's IP address where the exchange can do that.
- Where the exchange has a withdrawal whitelist or address book, keep it switched on: it holds
  even when a key leaks.
- Give the right to change a store's settings and the right to manage its payouts in BTCPay Server
  only to people you would let sell and send the store's money.
- Treat a webhook address as a secret.
- Never put a key, a secret, a passphrase or a webhook address into an issue or a report.

The rest of the page explains each point.

## How a key is kept

The API key, its secret and its passphrase, and the webhook secret of an account, are encrypted
before they are written to the database. They are encrypted with the BTCPay Server's own data
protection keys. The plugin adds no key of its own.

A saved key is never shown again:

- The account's page shows "A key is saved:" and then the first four characters of the API key
  followed by stars. That is enough to recognise a key and useless to anyone else. Nothing of the
  secret and nothing of the passphrase is shown.
- The key fields of the form are empty when you open a saved account. A grey hint in them reads
  "saved - leave empty to keep it"; it is not the key. Above them the page says: "Leave the fields
  below empty to keep it. To replace it, enter the new key completely."
- **Test key** "Asks the exchange what the key may do. Nothing is saved." On the page of an account
  that has a key, it goes on: "With empty fields the saved key is tested." When you tested a key
  you had just typed, the page says: "The key you
  typed was tested. It was not saved, and the page does not keep it: type it again to save it."
- Texts of errors that the plugin keeps or shows are cleaned of the account's key first.

{% include picture.html file="security-saved-key.png" alt="The section API key of a saved account's page: the box Creating the key at the exchange, the line A key is saved, followed by four characters and stars, the sentence Leave the fields below empty to keep it, and the empty fields API key and API secret, each with the grey hint saved - leave empty to keep it, with the button Test key under them." caption="A saved key shows its first four characters and nothing else." width="640" %}

### When the server cannot read a key any more

In place of the four characters the page can say "unreadable on this server - enter the key
again". The Overview page then shows the account as "Key unreadable": "The stored key can't be
read on this server, so the account is not read. Enter the key again." This happens when the
server's data protection keys are no longer the ones the key was encrypted with, for example after
the database was moved to another server without them.

{: .note }
The encrypted keys are in the database, and the data protection keys that open them belong to the
server. Whoever has both can read the API keys.

## What the plugin never asks for

The form of an account has fields for the API key, its secret, a passphrase where the exchange's
keys have one, and a webhook secret where the exchange calls the server. It has no field for
any other secret of your exchange account. So the plugin never asks for:

- the password you sign in to the exchange with,
- a code of your two-factor app, or a code the exchange sends you,
- the recovery phrase or the private key of a wallet: the assets taken through ExchangePay need
  no wallet on the server,
- an address to withdraw to. No page of the plugin has a field for one.

A page that asks you for one of these is not a page of this plugin.

## What a key should be able to do

[What the API key needs]({% link accounts/keys.md %}) names the permissions at each exchange.
[Accounts that sell and send]({% link settlement/accounts.md %}) does the same for selling and
sending. The rule behind both is the same: a key gets what its account does, and no more.

| What the account does | What the key has to do | What the plugin refuses |
| --- | --- | --- |
| It only receives payments | Read the account. At some exchanges also create or show deposit addresses. | A key that cannot read. A key that can withdraw and is not restricted to an IP address. |
| It sells | Read and trade. | A key that cannot trade. A key that can withdraw and is not restricted to an IP address. |
| It sends to the main account, or pays payouts | Read and withdraw, restricted to an IP address. | A key that cannot withdraw. A key that is not restricted to an IP address. |

The plugin can only check what the exchange reports about a key. Where an exchange does not say
what a key may do, the page says so, and you have to look at the exchange yourself.

These are the plugin's words when a key can do too much or too little:

| Message | Kind |
| --- | --- |
| This key can't read the account. | The key is refused. |
| This key can withdraw and is not restricted to an IP address. Use a key that can't withdraw, or restrict the key to your server's IP address. | The key is refused for an account that only receives. |
| This key can withdraw and is not restricted to an IP address. Use a key that can only read and trade, or restrict the key to your server's IP address. | The key is refused for an account that sells. |
| This key can't trade, so it can't sell. | The account is not allowed to sell with it. |
| This key can't withdraw, so it can't send funds out. | The account is not allowed to send with it. |
| This key isn't restricted to an IP address. Restrict it to your server's IP address first. | The account is not allowed to send with it. |
| This key can withdraw. Receiving payments needs that at very few exchanges; where it doesn't, a key that can't withdraw is safer. | A warning. |
| This key can trade. A key that can't trade is safer. | A warning. |
| This key can also trade. A key that can only read and withdraw is safer. | A warning. |
| This key can withdraw. A key that can only read and trade is enough unless this account also sends funds out. | A warning. |
| The exchange doesn't report all of this key's permissions. Make sure it can do no more than you intend. | A warning. |
| The exchange doesn't report whether this key is IP-restricted. Make sure it is. | A warning. |
| The exchange doesn't report whether this key can trade. | A warning. |
| The exchange doesn't report whether this key can withdraw. | A warning. |
| The exchange doesn't report whether this key can withdraw. Make sure it can't, or that the key is restricted to your server's IP address. | A warning. |

After a key test the page also lists what the key may do: "Read the account and its deposits",
"Trade", "Withdraw" and "Only usable from fixed IP addresses", each with "yes", "no" or "the
exchange does not say". For an account that only receives it adds, where it applies: "This key
can do more than receiving payments needs. Reading the account is enough. A key that can only read
is safer: if it leaks, nobody can move your money with it."

## What the plugin does with a key

**An account that only receives.** The plugin reads the account, its deposit addresses and its
deposit history, and asks for a deposit address where the exchange needs that. This is every
account until its own form allows more.

**When the plugin trades.** Only from an account whose form says "This account may sell", in a
store whose settings say "Settle automatically" and "Sell received assets for". It sells with
market orders, at most what the store's payments brought into that account since settlement was
switched on, within the limits of the store's settings. It buys nothing and cancels nothing.
[Settlement]({% link settlement/index.md %}) describes it.

**When the plugin withdraws.** Only from an account whose form says "This account may withdraw",
and only to one of two kinds of address:

- A deposit address of the store's main account that the plugin read from that account's own API.
  Nobody can type this address, so a transfer to the main account goes where the main account's
  key points. Make sure that key is the key of the account you mean. To compare each address with
  the exchange's website before anything is sent to it, switch on "Let me confirm each address
  first" ([Settlement settings]({% link settings/settlement.md %})).
- The destination of a payout of BTCPay Server, from an account whose form also says "This account
  may pay payouts", and only after a person who may manage the store's payouts pressed "Send" for
  that payout and confirmed the figures the page showed. No payout is sent without a person
  ([Payouts]({% link payouts/index.md %})).

**A request that moves money is sent at most once.** When the result of a sale or a withdrawal is
not known, the plugin asks the exchange by the request's id. Where that cannot settle it, it waits
for a person. It never sends the request again by itself.

## Who may open which page

The plugin has no users and no passwords of its own. It uses the rights of BTCPay Server:

| Right in BTCPay Server | BTCPay Server's name for it | What it opens |
| --- | --- | --- |
| Change the store's settings | `btcpay.store.canmodifystoresettings` | Every page of the plugin in a store but the payout pages of the next line: Overview, Accounts, Assets, Names, Deposits, Gift cards, Settlement and Settings. Also every decision about a deposit, a sale or a transfer, and the names of the exchange and the account on an invoice. |
| Manage the store's payouts | `btcpay.store.canmanagepayouts` | Paying payouts from an exchange account, and every decision about such a withdrawal. |
| Change the server's settings | `btcpay.server.canmodifyserversettings` | The page that removes the plugin from the server. Installing and uninstalling a plugin are BTCPay Server's own pages for the same people. |
| None beyond being signed in | | The page that describes the plugin's combined rate source, which BTCPay Server's rate settings link to. It says nothing a store keeps to itself, and opening it asks no exchange anything. |

What follows from this:

- Who may change the store's settings can connect and delete accounts, see the first four
  characters of each key, switch selling and sending on, and change their limits. Give this right
  only to people you would let do that.
- Who may manage the store's payouts can send the store's money from an exchange account to the
  destination of a payout. Give this right only to people you would let do that.
- Somebody who may look at the store's invoices and may not change its settings sees that an
  invoice was paid, and is not told through which exchange and which account.
- Every form of the plugin that changes something carries BTCPay Server's token against forged
  requests.

## What can be called without signing in

Three addresses of the plugin answer without a signed-in user, because the people and machines
that call them cannot sign in:

| Address | Who calls it | What it can do |
| --- | --- | --- |
| The checkout's call that picks a network | A payer's browser | It takes the id of a network and nothing else, checks it against what the invoice offers, and gives the payer the address to pay to. |
| The checkout's call for a gift card | A payer's browser | It takes what the payer typed for the card. The exchange decides whether the card is good. |
| The webhook address of an account | The exchange | A valid call makes the server read the account sooner. Nothing is credited from what the call says. |

Whoever has the link of an invoice may pay it; that is how a checkout works. All three calls are
limited:

- Each caller may make 100 calls at once and 5 calls a second after that. More are answered with
  "Too many requests. Please wait a moment and try again." in the checkout.
- The two checkout calls are also limited for each invoice, and take at most 4096 bytes.
- A webhook call takes at most 64 KB. A caller without the address of an account is answered
  before a byte of what it sent is read.

## What credits an invoice

Only a deposit that the exchange's API returns for the account, read with the account's own key.
Nothing a payer's browser sends and nothing a webhook call says is credited.
[How a payment is found]({% link payments/finding.md %}) describes the way from the exchange's
deposit history to the invoice.

## The webhook address is a secret

An exchange that calls the server about deposits gets an address of its own for each account.
Today this is WhiteBIT. The last part of the address is a random token of 256 bits.

- The complete address is shown once, when it is made: "Copy this address now and enter it at the
  exchange. It is shown only this once. Any address made earlier for this account has stopped
  working."
- A call with a wrong token is answered like a call for an account that does not exist.
- A call also has to be signed, with the account's webhook secret or with the secret of its API
  key. An unsigned call does nothing.
- The plugin writes the address into no log, and never logs what a call holds.

{: .important }
A reverse proxy in front of the server usually writes every address that is called into its access
log, and so do the web framework's log lines at the Information level. Treat these logs as secret,
or keep the webhook's calls out of them.

If the address may be known to somebody else, make a new one on the account's page with **Make a
new address**: "The complete address is shown once, when it is made. If you did not copy it, or
think somebody else knows it, make a new one. The old address stops working at once, so enter the
new one at the exchange."

## What leaves the server

The plugin talks to the exchanges and to nobody else. It has no statistics and no update check of
its own.

| What is sent | To whom | With a key |
| --- | --- | --- |
| Requests that read an account: its assets and networks, its deposit addresses, its deposit history | The exchange of the account | Yes |
| Sell orders, for an account that may sell | The exchange of the account | Yes |
| Withdrawals, for an account that may withdraw or pay payouts | The exchange of the account | Yes |
| What a payer typed for a gift card, to redeem it | The exchange of the account that takes the card | Yes |
| Requests for the public price lists, for rates | Each exchange that is a rate source | No |

A gift card's code is passed on to the exchange. The plugin keeps a digest of it and its last four
characters, and its pages show no more of the code than those characters. Where a card has a
number, as at Binance, the plugin keeps and shows the number too; the number redeems nothing. At
an exchange whose list of redeemed codes can be asked about a code afterwards, which today is
WhiteBIT, the code is also kept, encrypted like an API key, from the moment it is sent until the
outcome is known.

The calls go out over HTTPS. Where the exchange has a push connection, the server also keeps a
WebSocket connection open while an invoice waits. These are the hosts, if you limit what your
server may reach. Which of an exchange's hosts is called depends on the region of the account.

| Exchange | Hosts |
| --- | --- |
| Binance | `api.binance.com`, `ws-api.binance.com`, `data-api.binance.vision` |
| Bitget | `api.bitget.com`, `ws.bitget.com` |
| Bitstamp | `www.bitstamp.net` |
| Bybit | `api.bybit.com`, `api.bytick.com`, `api.bybit.eu`, `api.bybit.tr`, `api.bybit.kz`, `api.bybitgeorgia.ge`, `api.bybit.ae`, `api.bybit.id`, `api.manepa.jp`, `api.spark-fintech.com` |
| Coinbase | `api.coinbase.com`, `api.exchange.coinbase.com` |
| Crypto.com Exchange | `api.crypto.com`, `stream.crypto.com` |
| Gate | `api.gateio.ws`, `api.gateeu.com`, `api.gate.tr` |
| Kraken | `api.kraken.com`, `ws-auth.kraken.com` |
| KuCoin | `api.kucoin.com`, `api.kucoin.tr`, `ws-api-spot.kucoin.com`, `ws-api-spot.kucoin.tr`, and a stream server that KuCoin names, which is used only when it is under the same domain |
| OKX | `openapi.okx.com`, `eea.okx.com`, `us.okx.com`, `tr.okx.com`, `ws.okx.com`, `wseea.okx.com`, `wsus.okx.com` |
| WhiteBIT | `whitebit.com`, `whitebit.eu`, `whitebit.ge`, `whitebit.tr` |

The form of an account lets you choose the **Region**, "The site of the exchange where the account
was opened. A key only works on its own site." It has no field for an address of your own, so the
plugin sends a key to no host that is not on this list.

The links "Open in the block explorer" on the plugin's pages are links. The server calls no block
explorer; your browser opens the explorer when you follow one.

## What a payer can and cannot learn

A payer's browser gets what it needs to pay, and nothing about your accounts:

| A payer gets | A payer does not get |
| --- | --- |
| The asset, and the networks it can be paid on, each with its smallest deposit and whether it needs a memo | Which exchange the store uses, and which account |
| After picking a network: the deposit address, the memo, the smallest deposit and whether the amount has to be exact | The label you gave the account |
| Where the store takes gift cards: the names of the cards it takes | Balances, other invoices, other deposits |
| A plain message when something is not available | The exchange's own error text |

Two things a payer can still work out:

- The address a payer gets is a deposit address of your exchange account, and a later invoice on
  the same account and network can show the same one. Somebody who looks the address up in a
  block explorer can see what else was paid to it.
- The name of a gift card says which exchange issued it.

The same holds for the data BTCPay Server gives out about an invoice through its API: for somebody
who may not change the store's settings, the plugin takes out the exchange, the account, its label
and the reservation, and which exchanges' gift cards the invoice takes.

## If a key may have leaked

1. Delete the key at the exchange first. That is what stops it.
2. The plugin then shows the account as "Key refused" until a new key is saved. No new payment is
   found on the account until then.
3. Make a new key at the exchange, with the permissions the account needs and restricted to your
   server's IP address where the exchange can do that.
4. Open the account, enter the new key completely, test it and save.

For a webhook address that may have leaked, make a new address as described above and enter it at
the exchange.

## When the plugin is removed

Removing the plugin deletes the encrypted keys from the server's database. Nothing is called at
the exchanges: the API keys still exist there until you delete them on the exchange's site, and a
webhook still points at the server until you remove it there.
[Removing the plugin]({% link removing.md %}) has the whole list.

## Checking what you install

The files of a download are signed with a key that is used for nothing else.
[Checking a download]({% link download.md %}) has the key's fingerprint and the commands.

## Reporting a security problem

Report a security problem in private, not in a public issue, discussion or pull request. Use
GitHub's private vulnerability reporting for the plugin's repository:
<https://github.com/riovent/btcpayserver-exchangepay-plugin/security/advisories/new>. The report
is visible only to you and the maintainer.

Never put a real API key, secret, passphrase or webhook address into a report. If a key may have
been exposed, delete it at the exchange first.

A report is easiest to act on when it says the version of the plugin and of BTCPay Server, the
exchange and, if it matters, the region of the account, the steps that lead to the problem, what
happened and what you expected, and what someone could do with it.
