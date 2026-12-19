---
title: When the exchange says no
parent: Exchange accounts
nav_order: 8
---

# When the exchange says no
{: .no_toc }

1. TOC
{:toc}

## The exchange's own words

When an exchange does not carry out a request, the plugin shows what the exchange answered and
puts no words of its own in their place: the exchange's name, its own message, its error code and,
where the answer came with an error status, that status. For example:

```
OKX: Invalid OK-ACCESS-KEY (code 50111) [HTTP 401]
```

- Where an exchange spreads its reason over several fields or lists several errors, all of them
  are shown.
- Where it sends a code without a message, the text says so.
- Where it answers with a web page instead of data, the words of that page are shown.

The exchange's API documentation explains its codes. Searching for the code together with the
exchange's name usually leads straight to the page.

No part of an account's key appears in such a text.

## The plugin's own words

The plugin speaks in its own words only where no exchange answered: the exchange could not be
reached, or did not answer in time. Then look at the server's connection first: can it reach the
exchange's API, and is its IP address the one the key is restricted to?

## Where you see it

| Place | What is there |
| --- | --- |
| The top of [the account's page]({% link accounts/account-page.md %}) | The account's last error and its time. |
| [The list of accounts]({% link accounts/list.md %}) | The column "Last error". |
| The Overview | The column "Last problem" of the accounts, and the problem of a push connection. |
| The key test | The reason a key can't be used. |
| The page of a settlement run or of a payout withdrawal | What was asked of the exchange and what it answered. |

## What a payer sees

A payer never sees an exchange's error. The checkout only says that the network or asset cannot
be used right now, and offers the other networks and assets.

## The usual causes

| What the exchange says, in its words | The usual cause |
| --- | --- |
| The key is invalid, unknown or expired | The key was deleted or switched off at the exchange, it belongs to another site of the exchange (check "Region"), or a character was lost when it was pasted. |
| The signature is wrong | The API secret is not the one of this key, or a private key with several lines was changed when it was pasted. |
| The passphrase is wrong | The passphrase is the one you chose when you created the key, not your account's password. |
| The IP address is not allowed | The key is restricted to another address than the one the exchange sees your server come from. |
| The permission is missing | The key lacks a right the request needs. [What the API key needs]({% link accounts/keys.md %}) names it. |
| The timestamp is outside the window | The server's clock is wrong. Keep it set by a time service. |
| Too many requests | Something else uses the same key or the same account's limits. Give the plugin a key of its own. A read that was turned away is made again on the next round. |

[When something is wrong]({% link troubleshooting.md %}) goes on from here.
