---
title: Exchanges
nav_order: 10
---

# Exchanges

What each exchange supports, and each of its sites where an exchange runs more than one.

The table and the page of each exchange are made from the plugin's code: they say what the plugin
itself goes by when it decides what an account can be used for. They hold for ExchangePay
{{ site.data.version.plugin }}. A test of the plugin fails when one of these pages no longer says
what the code says.

{% include generated/exchanges.md %}

## What the columns say

| Column | Meaning |
| --- | --- |
| Takes payments | An account there can receive the payments of invoices. Every site does. |
| Reports deposits by itself | "yes": the plugin keeps a connection to the exchange open and is told a deposit when it arrives. "yes, as a change of the balance": the exchange tells that the balance changed, and the plugin reads the deposits at once. "yes, by calling your server": the exchange calls a web address of your server. "no": the account is read on a timer while an invoice waits. Every account is read on a timer as well, as a check. |
| Sells | An account there can sell what it received for the asset you keep, when "This account may sell" is on. |
| Sends funds out | An account there can send what it took to a main account, when "This account may withdraw" is on. |
| Pays payouts | An account there can pay BTCPay Server's payouts and refunds. That needs "Sends funds out", and that the plugin knows how the exchange takes its withdrawal fee. |
| Gift cards | The exchange's own prepaid codes can be taken as payment, when the account's switch for it is on. |
| Gives a rate | The plugin reads the exchange's public price list as a rate source. |

Where a site says "no", the account form says so too, in one line, in the section the switch would
stand in.

## Before you choose

- **The site matters.** A key only works on the site it was made on, and the sites of one exchange
  do not support the same things. Choose the site on the account form, in the field "Region".
- **What a key needs** differs by exchange and by what the account is to do. Each exchange's page
  has the lines the account form shows for it:
  [What the API key needs]({% link accounts/keys.md %}) explains how to read them.
- **Everything here was written from the exchanges' documentation** and tried against simulated
  exchanges. [Status and limits]({% link limits.md %}) says what that means before real money
  is involved.
