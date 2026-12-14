# Security

## Reporting a vulnerability

Please report a security problem in private, not in a public issue, discussion or pull request.

Use GitHub's private vulnerability reporting for this repository: open the **Security** tab and choose
**Report a vulnerability**, or go straight to
<https://github.com/riovent/btcpayserver-exchangepay-plugin/security/advisories/new>.
The report is visible only to you and the maintainer. A GitHub account is all it needs.

Never put a real API key, secret, passphrase or webhook address into a report. If a key may have been
exposed, delete it at the exchange first; the plugin then shows the account as "Key refused" until a
new key is saved.

A report is easiest to act on when it says:

- the version of the plugin and of BTCPay Server,
- the exchange and, if it matters, the region of the account,
- the steps that lead to the problem, what happened and what you expected,
- what someone could do with it.

The answer comes in the report's own thread. A fix is released before the details are published, and
the published advisory names you if you want that.

## Supported versions

Security fixes go into the newest release. Update to it before reporting, if you can.

## Scope

This policy covers the code in this repository. A problem in BTCPay Server itself belongs to
[BTCPay Server's own security policy](https://github.com/btcpayserver/btcpayserver/security/policy);
a problem in an exchange's API or account system belongs to that exchange.

## How the plugin treats what is sensitive

What a report can rely on as the intended behaviour:

- **API keys.** Key, secret and passphrase of an exchange account, and a webhook secret, are encrypted
  with the BTCPay Server's own data protection keys before they are written to the database. A saved
  key is never shown again: the account page shows the first four characters of the API key, nothing
  of the secret. Error texts the plugin stores or shows are cleaned of the account's key first.
- **What a key may do.** Receiving payments needs a key that can read the account, and at some
  exchanges one that can also create or show deposit addresses. When an exchange reports that a key
  can withdraw and is not restricted to an IP address, the plugin refuses the key. When a key can trade
  or withdraw, or the exchange does not report its rights, the account page says so. An account is
  allowed to sell only with a key that can trade, and to withdraw or to pay payouts only with a key
  that can withdraw and is restricted to an IP address, as far as the exchange reports these.
- **What the plugin does with an account that only receives.** It reads the account, its deposit
  addresses and its deposit history, and asks for a deposit address where the exchange needs that.
  This is every account until its own form allows more.
- **When the plugin trades.** Only from an account whose form says "This account may sell", in a
  store whose settings say "Settle automatically" and "Sell received assets for". It sells with
  market orders, at most what the store's payments brought into that account since settlement was
  switched on, within the limits of the store's settings. It buys nothing and cancels nothing.
- **When the plugin withdraws.** Only from an account whose form says "This account may withdraw",
  and only to one of two kinds of address. The first is a deposit address of the store's main
  account that the plugin read from that account's own API. No address can be typed. By default
  it is used as it was read, one transfer at a time: the next one waits until the last was seen
  among the main account's deposits. A store can ask that a signed-in user confirms each address
  on the Settlement page first; the first transfer there is then a small one, and larger ones
  follow only after it was seen among the main account's deposits. The second is the destination
  of a payout of BTCPay Server, from an account whose form also says "This account may pay
  payouts", and only after a user who may manage the store's payouts pressed "Send" for that
  payout and confirmed the figures the page showed. No payout is sent without a person.
- **Requests that move money.** A sale or a withdrawal is sent to the exchange at most once. When
  its result is not known, the plugin asks the exchange by the request's id and, where that cannot
  settle it, waits for a person. It never sends the request again by itself.
- **Who may do what.** The plugin's settings, the accounts and every decision about a sale or a
  transfer need BTCPay Server's right to change the store's settings. Paying a payout from an
  exchange account, and every decision about such a withdrawal, needs the right to manage the
  store's payouts.
- **What credits an invoice.** Only a deposit that the exchange's API returns for the account, read
  with the account's own key. Nothing a payer's browser sends and nothing a webhook call says is
  credited.
- **Webhook addresses.** An exchange that can call the server about deposits gets an address with a
  random 256-bit token per account. A call with a wrong token is answered like an unknown account, a
  call's content is never logged, and a valid call only makes the server read the account sooner.
- **The public checkout call.** The call a payer's browser makes to pick a network takes the network's
  id and nothing else, checks it against what the invoice offers, and is rate limited per invoice.

## Checking a release

Release files are signed with a key made for this plugin alone. The README's section "Checking a
download" has the key's fingerprint and the commands.
