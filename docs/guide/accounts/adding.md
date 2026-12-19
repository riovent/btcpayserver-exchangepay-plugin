---
title: Adding an account
parent: Exchange accounts
nav_order: 1
---

# Adding an account
{: .no_toc }

1. TOC
{:toc}

## Before you start

Create an API key at the exchange first. [What the API key needs]({% link accounts/keys.md %})
says which permission to give it, and the form itself shows the same hints for the exchange you
chose. Keep the key's secret at hand: an exchange shows it once.

## Choose the exchange

Open **Accounts** and press **Add account**. The page lists the exchanges; choose the one where
the account is.

{% include picture.html file="choose-exchange.png" alt="The page Add an exchange account: a list with one line for each of the eleven supported exchanges." caption="Choosing the exchange." %}

## The form

{% include picture.html file="account-new.png" alt="The form of a new Binance account: label, role, the switch Enabled, the hints for creating the key, and the fields API key and API secret with the button Test key." caption="The form of a new account." %}

| Field | What to enter |
| --- | --- |
| **Label** | Your own name for the account, to tell accounts apart, up to 64 characters. Payers do not see it. Left empty, the account is called by its exchange's name. |
| **Region** | Only where the exchange runs more than one site. Choose the site the account was opened on: a key only works on its own site. [Exchanges]({% link exchanges/index.md %}) lists the sites. |
| **Country of the account holder** | Only where the exchange asks for it with some requests. Optional: the two-letter country code, for example DE, FR or US. |
| **Role** | "Receives payments" for an account payers pay into. "Main account" for the one account the others send to. See [The account's role]({% link accounts/account-page.md %}#role). |
| **Enabled** | A disabled account gets no new invoices. Payments for invoices it already has are still found. |
| **API key** | The key, as the exchange shows it. |
| **API secret** | The key's secret. Some exchanges call it the private key. If it has several lines, paste it as one line exactly as the exchange's key file has it. |
| **Passphrase** | Only where a key has one: at OKX, KuCoin and Bitget. It is the passphrase you chose when you created the key. |
| **Webhook secret** | Only where the exchange can call the server about a deposit. See [Messages from the exchange]({% link accounts/account-page.md %}#messages-from-the-exchange). |

The eye beside a secret field shows or hides what you typed.

## Test the key

**Test key** asks the exchange what the key may do. It saves nothing.

{% include picture.html file="key-test.png" alt="The outcome of a key test in a green box: The key works. The key you typed was tested. It was not saved, and the page does not keep it: type it again to save it. Read the account and its deposits: yes. Trade: no. Withdraw: no. Only usable from fixed IP addresses: yes." caption="The outcome of a key test." width="640" %}

The outcome is a box at the top of the form. Its heading is the verdict: **"The key works."** or
**"This key can't be used."** With nothing typed on the form of a new account it reads "There is
no key to test yet." Under the heading the box says which key was tested and, for a key that
can't be used, the reason. Then it answers four questions, each with "yes", "no" or "the exchange
does not say":

- **Read the account and its deposits.** This is what receiving needs.
- **Trade.**
- **Withdraw.**
- **Only usable from fixed IP addresses.**

Under the answers:

- A note when the key can do more than receiving needs: reading the account is enough, and a key
  that can only read is safer.
- What else there is to say about the key, for instance "The exchange doesn't report all of this
  key's permissions. Make sure it can do no more than you intend."

The box is green when there is nothing to say against the key, yellow when the key works and
there is such a note, and red when the key can't be used. The test **refuses a key that can
withdraw and is not restricted to an IP address**.

The test can only say what the exchange reports about a key, and not every exchange reports
everything. The key you typed is not kept by the page after a test: type it again to save it.

## Save

**Save** makes the same test. An account whose key fails it is not saved, and the page says why.

After saving:

1. The key is stored encrypted. It is never shown again; the list shows its first four characters
   so that you recognise it.
2. The server reads which assets and networks the account offers. It reads them again by itself,
   every half hour unless the settings say another time, and "Refresh" does it at once.
3. The account stands at the end of the list of accounts and, with its light, in the "Wallets"
   part of the menu.

The next step is to [accept an asset]({% link assets-and-networks/accepting.md %}): until the
store accepts something the account takes, nothing can be paid there, and the account's light is
grey.

{: .note }
At some exchanges an address has to exist before the plugin can use it, because their API cannot
create deposit addresses. The hints on the form say so where it applies, and the page of the
exchange under [Exchanges]({% link exchanges/index.md %}) repeats it.
