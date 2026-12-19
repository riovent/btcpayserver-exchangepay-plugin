# Texts for BTCPay Server's plugin directory

This page is for the maintainer. It holds what is typed into the plugin's entry in BTCPay Server's
plugin directory. The texts describe the plugin as it is in this repository: read every sentence
against the plugin again before a release, and change the text here first.

## The entry

| Field | Value |
| --- | --- |
| Plugin slug | `exchangepay` |
| Plugin Title | `ExchangePay` |
| Git repository | `https://github.com/riovent/btcpayserver-exchangepay-plugin` |
| Git branch or tag | `main` |
| Directory to the plugin's project | `src/BTCPayServer.Plugins.ExchangePay` |
| Dotnet build configuration | `Release` |
| Documentation link | `https://github.com/riovent/btcpayserver-exchangepay-plugin/blob/main/README.md` |
| Logo | `docs/images/exchangepay-logo.svg` from this repository |
| Require GPG verification for plugin releases | on ([releasing.md](releasing.md) has the steps) |

The plugin's identifier, name and version are not typed in: the directory reads them from the
build. They come from the project file
(`src/BTCPayServer.Plugins.ExchangePay/BTCPayServer.Plugins.ExchangePay.csproj`), and the BTCPay
Server versions the plugin runs with from `ExchangePayPlugin.cs`. The project file also holds a
one-line description; the directory shows it only while the entry has no description of its own.

## Short description

For the page that creates the entry, which takes 500 characters at most.

```
Accept crypto payments in BTCPay Server straight into your own exchange accounts. At checkout the payer picks an asset and a network and pays to a deposit address of your exchange account.
```

## Description

For the entry's settings page. The directory shows this text as one paragraph: line breaks are not
kept, and nothing is formatted. Its list of plugins shows the first 300 characters. So the text is
plain sentences without lists, and its first two sentences say what the plugin is. BTCPay Server's
own plugin pages show the directory's pages, so the text looks the same there.

```
Accept crypto payments in BTCPay Server straight into your own exchange accounts. At checkout the payer picks an asset and a network and pays to a deposit address of your exchange account. BTCPay records the payment when the exchange reports the deposit, and the payment is settled when the exchange calls the deposit final. No extra wallet and no node are needed for these assets. Your funds stay in the exchange account they arrived in unless you switch more on.

Supported exchanges: Binance, OKX, Bybit, Gate, KuCoin, Kraken, Coinbase, Crypto.com, WhiteBIT, Bitstamp (experimental) and Bitget. You connect an account with an API key. The page that adds an account says which rights each exchange needs for receiving payments, and it tests the key. Keys are stored encrypted on your server.

A store can connect several accounts, also several at the same exchange, and chooses which assets and networks it accepts. Payments are told apart in one of two ways. One invoice per account is the default: an invoice holds an account for its asset until the invoice ends, so partial payments and overpayments work. With many invoices per account, each invoice is asked for a slightly different amount, and the payer has to send the amount shown. Deposits that matched no invoice wait on a page of their own, where you can credit one to an invoice by hand. Since 2.3.0 the lists of deposits, settlement runs, payout withdrawals, accounts and assets are shown page by page and can be filtered, and a long list of networks in the checkout has a search field.

New in 2.1.0 and off by default: a store can sell what it received for one asset such as USDT with market orders, send it on to one main exchange account of its own, and pay BTCPay payouts and refunds by a withdrawal from an OKX or WhiteBIT account when a person presses Send. Each of these works only from accounts you allowed it for, with a key that may trade or withdraw, within limits you set. Since 2.2.0 a transfer to the main account needs no step by hand: it takes the network with the lowest fee both accounts have, or the networks you chose on the account, and goes to the address read from the main account with its own key. They were tested against simulated exchanges only: start with small amounts.

Rates come from BTCPay, and the exchanges' public tickers are used only for assets BTCPay has no rate for. The plugin follows your store's invoice expiry, payment tolerance and monitoring time. It learns about deposits by push where the exchange offers it, and it reads the deposit history at intervals in any case.

Make one small test payment at each exchange you connect before you rely on it. The documentation has the setup, the key rights for each exchange and the limits. Requires BTCPay Server 2.5.0 or later. Open source under the MIT licence.
```

## Release note

For the listing request, which takes 200 characters at most. The request's page fills this field
with the description above; replace it with this text.

```
ExchangePay lets BTCPay Server stores take crypto payments straight into their own exchange accounts. The payer picks an asset and a network. 11 exchanges, no extra wallet or node needed.
```

A later version needs no new request. The release workflow writes the same two sentences into
every draft release on GitHub; add what is new to the draft before publishing it. For 2.1.0:

```
New, off by default: sell received assets for one asset, send them to a main exchange account, and pay BTCPay payouts and refunds from an OKX or WhiteBIT account. Tested against simulated exchanges only.
```

For 2.2.0:

```
Transfers to the main account need no step by hand any more: the address read from the main account with its own key is used as it is, with no confirmation and no proof transfer, over the network with the lowest fee both accounts have or the networks chosen on the account. Stores that want to confirm each address first switch "Let me confirm each address first" on in the settings. Tested against simulated exchanges only.
```

For 2.3.0:

```
Every list is paged and can be filtered: deposits, settlement runs, payout withdrawals, accounts and assets. The checkout's network list has a search field and scrolls when it is long. Without networks chosen on the account, a transfer to the main account uses only the network with the lowest fee and waits when that network cannot take the amount. A withdrawal from Gate with more decimals than Gate takes is refused with the reason instead of being shortened. Tested against simulated exchanges only.
```

For 2.3.1:

```
The mark of the network in use in the checkout's network list has the size of a line of text again; in 2.3.0 it took the size the checkout sets for the mark in the QR code and made its row too high.
```

For 2.3.2:

```
An invoice paid through ExchangePay now carries the plugin's own mark next to its status, on the list of invoices and on the invoice's page, and the checkout's QR code carries it in its middle. Before, both showed a plain round mark with two arrows.
```

For 2.4.0:

```
New: settings and assets for each account, a Names page with the exchanges' own names, a calmer checkout in two steps, three reports on BTCPay Server's Reports page, a box on the store's dashboard, the plugin's pages in the search, and a page that removes the plugin's data before it is uninstalled. Security fixes after a review of the whole plugin. New and off by default: payers can pay with a Binance Gift Card or a WhiteBIT Code; tested against simulated exchanges only.
```

For 2.5.0:

```
New: the store's exchange accounts stand in the "Wallets" part of BTCPay Server's menu, one line for each account, with a light: green when nothing is wrong, red when somebody has to look at the account, grey when nothing is paid there. Under an account stand the networks on which the exchange takes no deposits now, as red lines, and while one of the account's pages is open, all its networks stand there. The account's page carries the same light with its reason. The menu asks no exchange anything and shows no balance. For gift cards: what a redeemed card held is called "Gift card" among the deposits, and the removal page counts the cards whose outcome is not known yet.
```

For 2.5.1:

```
Fixes. On the page of a payout withdrawal that went nowhere, the buttons "It did not happen" and "It failed at the exchange" now stand under the red warning; before they stood inside it in the same red and could not be seen. Approving a transfer to the main account that can no longer be sent now answers that it was cancelled and why; before the page answered "The transfer is approved." An invoice whose payments are told apart by the amount is no longer refused an address after partial payments: "Accounts one invoice may hold" counts the accounts the invoice holds, not the ones it gave back. A gift card's payment no longer names a deposit address as its destination. Removing the plugin also takes the list of gift card exchanges out of the invoices it keeps. Six texts say more exactly what happens, among them the menu's sentence for a key that does not work.
```

## What the listing request asks for

The directory takes a listing request only when all of this is there:

- the entry's settings hold a description, the git repository, the documentation link, a video
  address and a logo
- every owner of the entry has a verified e-mail address, GitHub account and Nostr key
- a version has been released, and not as a pre-release
- the request names the release note, a link to the owner's own message in BTCPay Server's Telegram
  group (it starts with `https://t.me/btcpayserver/`) and a link to a public review by someone who
  tested the plugin
