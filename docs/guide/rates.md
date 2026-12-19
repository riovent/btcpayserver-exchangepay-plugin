---
title: Rates
nav_order: 8
---

# Rates
{: .no_toc }

An invoice is written in a currency, for example 100 EUR. Its payer pays in an asset, for example
USDT. The rate between the two decides how much of the asset is due. This page says where that
rate comes from, how to look at it, and what to do when an asset has none.

1. TOC
{:toc}

## From the invoice's amount to the asset's amount

BTCPay Server works the rate out, not the plugin. It uses the store's rate rules, and it does so
once, when the invoice is created, for each asset the store accepts. The rate then stays with the
invoice. The plugin does not change it later.

With a rate of "1 USDT = 0.92 EUR", an invoice of 100 EUR comes to 100 ÷ 0.92, about 108.7 USDT.
[Two ways to tell payments apart]({% link payments/modes.md %}) says how the plugin then uses that
amount.

What the plugin adds to BTCPay Server is two things: rate sources that read the exchanges' prices,
and default rate rules for the assets that had none.

## The rate sources the plugin adds

A rate source is a price list that a rate rule can name. The plugin adds twelve. They read the
exchanges' public price lists of their spot markets. No API key is used for that, and it does not
matter whether the store has an account at the exchange.

| Source | Name in BTCPay Server | What it gives |
| --- | --- | --- |
| `cex` | "Median of the exchanges (ExchangePay)" | For each market, the median of the best bid and the median of the best ask over the exchanges that list it. |
| `cexbinance` | "Binance (ExchangePay)" | The prices of Binance. |
| `cexokx` | "OKX (ExchangePay)" | The prices of OKX. |
| `cexbybit` | "Bybit (ExchangePay)" | The prices of Bybit. |
| `cexgate` | "Gate (ExchangePay)" | The prices of Gate. |
| `cexkucoin` | "KuCoin (ExchangePay)" | The prices of KuCoin. |
| `cexkraken` | "Kraken (ExchangePay)" | The prices of Kraken. |
| `cexcoinbase` | "Coinbase (ExchangePay)" | The prices of Coinbase. |
| `cexcryptocom` | "Crypto.com Exchange (ExchangePay)" | The prices of the Crypto.com Exchange. |
| `cexwhitebit` | "WhiteBIT (ExchangePay)" | The prices of WhiteBIT. |
| `cexbitstamp` | "Bitstamp (ExchangePay)" | The prices of Bitstamp. |
| `cexbitget` | "Bitget (ExchangePay)" | The prices of Bitget. |

A few things to know about them:

- **The median leaves out an exchange that does not answer.** `cex` has no rate at all when none
  of the exchanges answers.
- **An exchange's list is read at most once in 20 seconds.** An exchange that takes longer than 15
  seconds to answer is left out of that round.
- **A market is named as the exchange lists it.** ETH/USDT is the market `ETH_USDT`. The sources
  do not turn a market around: `USDT_ETH` is not in them.
- **WhiteBIT's list has no bid and ask for all markets at once.** For WhiteBIT the price of the
  last trade stands for both.

## The default rules

A store that has not written rate rules of its own uses BTCPay Server's default rules. The plugin
registers default rules only for assets that had none before.

For an asset, say ETH, the plugin registers two lines:

```
ETH_X = ETH_USDT * USDT_X;
ETH_USDT = cex(ETH_USDT);
```

In words: the rate of ETH in any currency is the price of ETH in USDT, taken from the median of
the exchanges, times the rate of USDT in that currency.

For USDT itself, where it had no rule before, the plugin registers three lines:

```
USDT_USD = 1;
USDT_BTC = USD_BTC;
USDT_X = USDT_BTC * BTC_X;
```

In words: one USDT counts as one US dollar. For any other currency the rate goes through BTC, with
the store's own BTC rates.

What does not get a rule from the plugin:

- **BTC.** It keeps BTCPay Server's own rate, from the store's rate source.
- **An asset that BTCPay Server or another plugin already prices.** It keeps that rule.
- **USDT on a server where something else priced it first.** The three lines above are then not
  registered, and USDT has the rate those other rules give it.

Where another set of default rules on the server has a rule for the same asset, BTCPay Server may
take that one for some pairs instead of the plugin's.

### Stablecoins

Only USDT is tied to the US dollar by a rule, as shown above.

Every other stablecoin, for example USDC, DAI or FDUSD, is priced like any other asset: through
its market against USDT on the exchanges, and then through USDT. Its rate therefore follows the
market. The plugin fixes no peg for it.

A store that wants another rate for a stablecoin writes a rule for it, as described under "Your
own rules" below.

### Assets added by the server's owner

An asset added with `BTCPAY_EXCHANGEPAY_ASSETS` gets the same two lines as ETH above. It has a rate
as soon as one of the exchanges lists its market against USDT.

An asset gets no default rule when its code cannot be written in a rate rule, or when the plugin's
rules would become too long. The server's log then says "ExchangePay: no default rate rule could be
added for {assets}. Set a rate rule for them in the store's rate settings."
[The assets the plugin knows]({% link assets-and-networks/more-assets.md %}) says how an asset is
added.

## Your own rules

BTCPay Server lets a store write its rate rules as a script, under "Advanced rate rule scripting"
in the store's rate settings. A script can name any of the sources above. This pins ETH to
Kraken's price:

```
ETH_USDT = cexkraken(ETH_USDT);
```

{: .important }
With a script, BTCPay Server uses the script alone. The default rules above are not used any more.
The script needs a rule for every asset the store accepts that leads to the currency of its
invoices, and the source each rule names has to have that market.

The Overview page reminds a store with a script of this, and names the accepted assets:

> "This store's rate rules are a script you wrote ("Advanced rate rule scripting" in the store's
> rate settings). BTCPay Server then uses your script alone: the rules that price the assets of the
> exchanges by default are not used. Make sure the script has a rule for every asset this store
> accepts ({assets}) that leads to the currency of your invoices, and that the rate source each rule
> names has that market."

Below it the page shows what one of the accepted assets would get without the script:

| The page says | When |
| --- | --- |
| "Without a script, {asset} gets its rate from the default rules. ExchangePay registered these, which price {asset}:" and the rules | The plugin's rules price the asset. |
| "Without a script, {asset} gets its rate from the default rules. ExchangePay registered these for it:" and the rules | The plugin registered rules for the asset, and another set of default rules has a rule for the asset or for USDT too. |
| "They go through the rate of BTC, so a script that uses them needs a rule for BTC as well." | The plugin's own lines for USDT are among them. |
| "The rate of USDT in them comes from default rules that were on this server before ExchangePay's." | Something else priced USDT first. |
| "Other default rules on this server have a rule for {asset} as well, so for some pairs BTCPay Server may use one of those instead of one of these." | Another set of default rules has a rule for the asset, or for USDT, too. The line names which. |
| "Without a script, {asset} gets its rate from the default rules. ExchangePay registered none for it: BTCPay Server's own default rules, or another plugin's, price {asset}." | The asset had a rule before the plugin's. |
| "ExchangePay could register no default rule for {asset}, so there is none to show here." | The asset got no rule, see above. |
| "The store's fallback rates are not a script: when your script gives no rate, BTCPay Server asks them, and they do use the default rules." | The store has fallback rates that are not a script. |

## Checking the rates

Once the store accepts an asset, the plugin's **Overview** page has a section "Rates". It begins:
"An invoice needs a rate for the asset its payer picks. BTCPay Server works it out with this
store's rate rules; the store's default currency is {currency}." The link "The store's rate rules"
opens the store's rate settings in BTCPay Server.

Press **Check the rates now**. "Asks BTCPay Server for the rate of every accepted asset the way a
new invoice does, and waits at most 10 seconds for the answers. This page does not ask by itself,
because every check sends requests to the rate sources."

The page then lists every accepted asset under "Asset" and "Rate right now", and the button reads
**Check the rates again**.

{% include picture.html file="overview-rates.png" alt="The section Rates of the Overview page after a check: the line about the store's default currency EUR with the link The store's rate rules, a table with the columns Asset and Rate right now showing 1 USDT = 0.92 EUR and 1 USDC = 0.9203 EUR, and the button Check the rates again with the sentence that says what a check does." caption="The rates of the accepted assets after a check." %}

| What the line says | What it means | What to do |
| --- | --- | --- |
| "1 USDT = 0.92 EUR" | The rate a new invoice would get now. | Nothing. |
| "No rate: no rate rule covers {pair}. An invoice can't be paid with {asset} until the store's rate rules have one." | No rule leads from the asset to the currency. | Add a rule for the asset in the store's rate rules. With a script, the script lacks one. |
| "No rate right now." with "The rate source {source} gave no price for {market}." | The source answered and does not have that market. | Name a source that lists the market. With the default rules: none of the exchanges lists the asset against USDT. |
| "No rate right now." with "The rate source {source} could not be asked." | The source did not answer. | Check again in a moment. If it stays, name another source in the rule. |
| "No rate: the rate rule can't be worked out, or it comes to nothing above zero." | The rule exists and gives no usable number. | Look at the rule the page shows and correct it. |
| "Could not be checked: no answer within 10 seconds. The rate sources are still being asked, so check again in a moment." | The check took too long. | Press **Check the rates again**. |
| "Could not be checked: asking for the rate failed." | The check itself failed. | Try again. |

Under a line that gives no rate, the page also shows "The rule that was used:" and the rule, where
BTCPay Server named one. A line with a rate does not show the rule.

Two things the page says without a check, because they need no request:

- "{asset} has no rate: no rate rule covers {pair}. An invoice can't be paid with {asset} until the
  store's rate rules have one."
- "{asset} has no rate: its rate rule can't be worked out.", with "The rule that would be used:"
  and the rule.

When the rules themselves cannot be read, the section says "The store's rate rules could not be
read just now. Reload the page to try again."

## When an asset has no rate

An invoice cannot be paid with an asset that has no rate. The Overview page says it for each asset
that no rate rule covers: "An invoice can't be paid with {asset} until the store's rate rules have
one."

## Rates and settlement

Settlement does not use the store's rate rules. When it sells, it reads the price on the exchange
that holds the funds, from the same public price lists as the sources above, and compares it with
the other exchanges. [Amounts, prices and fees]({% link settlement/amounts.md %}) describes that.
