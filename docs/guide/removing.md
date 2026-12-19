---
title: Removing the plugin
nav_order: 13
---

# Removing the plugin
{: .no_toc }

1. TOC
{:toc}

This page is for the person who runs the BTCPay Server. It says how the plugin is taken off a
server together with its data, what is removed, what stays and why.

{: .warning }
A removal cannot be undone, and it is for every store of the server at once. Make a backup of
BTCPay Server's database first.

## Uninstalling is not removing

BTCPay Server's own "Uninstall" on the server's plugins page only takes the plugin's files away at
the next start. It calls nothing in the plugin, and the plugin's data stays in the database: its
own tables with the API keys of the exchange accounts, and its names in the stores, the invoices
and the payouts.

So there are two ways to remove the data, one for each situation:

| Situation | Way |
| --- | --- |
| The plugin is still installed | The plugin's own page "Remove ExchangePay from this server". This is the way to prefer. It works through BTCPay Server itself, shows first what it will do, and ends by telling BTCPay Server to uninstall the plugin. |
| The plugin is already uninstalled and its data is still there | The script `remove-exchangepay.sql`, run on the database by hand. |

Both leave the same rows in BTCPay Server's tables: a database that looks like the database of a
server that never had the plugin, but for the records named under
[What stays, and why](#what-stays-and-why).

## What the plugin keeps on a server

- **Its own tables**, in the schema `BTCPayServer.Plugins.ExchangePay` of BTCPay Server's
  database: the exchange accounts with their encrypted API keys, the deposits it read, the
  reservations, the settlement ledger, the withdrawals for payouts and every setting of every
  store. Beside the schema there is one table in the public schema,
  `__EFMigrationsHistory_ExchangePay`, that says which version of these tables is in place.
- **Its names in BTCPay Server's own tables:**
  - in a store: the payment methods ending in `-EXCHANGEPAY`, their limits ("enable only when the
    invoice is above or below"), their place among the excluded methods, the default payment
    method when it is one of them, and a rate source of the plugin the store prefers;
  - in the settings new stores start with: the same, when the server's default store template was
    saved from a store that used the plugin;
  - in an invoice: one prompt for every asset the invoice could be paid with through the plugin;
  - payments that came in through the plugin, and payouts made or asked for through it.

The plugin keeps no files of its own and writes none of BTCPay Server's server settings. The API
keys are encrypted with the server's own data protection keys; the plugin adds no key of its own.

## What is removed

- The plugin's schema with everything in it, and the table `__EFMigrationsHistory_ExchangePay`.
- From every store: the plugin's payment methods, their limits, their entries among the excluded
  methods, the default payment method when it was the plugin's, and a preferred rate source of the
  plugin, in the primary and in the fallback rate settings. A store that prefers a source that no
  longer exists gets no rates at all; emptied, it takes the source BTCPay Server recommends.
- From the settings new stores start with: the same.
- From every invoice: each prompt of the plugin that never received a payment.
- Payouts through the plugin that wait to be approved or to be paid are **cancelled**. Whoever
  claimed them can claim again another way, as long as the pull payment allows it.

## What stays, and why

- **Payments that came in through the plugin, with their invoices.** They are BTCPay Server's own
  records of money received, and a store's accounting rests on them. Each payment keeps what it
  was recorded with: the name of the exchange and of the exchange account, the deposit's number at
  the exchange and the transaction it came with.
- **The prompt of the plugin on an invoice that was paid through it.** BTCPay Server works out
  what an invoice received from its prompts and its payments together; without the prompt a
  settled invoice would not add up. The prompt loses what only the store's owner could read: the
  exchange, the account, its label, the reservation and the exchanges whose gift cards the store
  took. Where such an invoice also has prompts of
  other payment methods, the kept prompt becomes the invoice's default method, so that BTCPay
  Server's checkout page shows the receipt for it.
- **Payouts that were paid through the plugin, with their proofs,** and the rows of the cancelled
  ones.
- **Payouts that were being paid** at that moment. They stay "in progress", and nobody marks them
  as paid afterwards. Look at the exchange to see whether the withdrawal went out. The store's
  payouts page in BTCPay Server has tabs only for the payout methods that are installed, so such a
  payout is not on a tab there any more. Better let these payouts end before the removal.
- **Pull payments** that list a payout method of the plugin still list it.
- **What the invoices' own logs say** about the plugin, and the addresses and transaction numbers
  an invoice can be searched by.
- **A rate script a store wrote itself** that names a rate source of the plugin. A script is the
  store's own text and is not changed. Take the source out of it by hand, or the store gets no
  rate from that rule. The removal page counts such stores; the script does not look for them.
- **The server's own configuration.** If the setting `exchangepay-assets` (environment variable
  `BTCPAY_EXCHANGEPAY_ASSETS`) was set, take it out of the server's configuration by hand.
  [The server's settings]({% link settings/server.md %}) describes it.
- **Everything at the exchanges.** Nothing is called there. The API keys still exist at the
  exchange: delete them on the exchange's site. A webhook that was set up at an exchange for the
  plugin still points at the server: remove it there. Deposit addresses and balances stay as they
  are.

## Before you remove

Some things are cut off by a removal. The removal page counts them and goes on only when you
switch "Remove anyway" on; with the script nobody asks. Better let them end first:

- **Open invoices that show a payer a deposit address.** Whoever pays to it afterwards is not
  credited by anybody.
- **Payments that are not final at the exchange yet.** Nobody makes them final in BTCPay Server
  afterwards.
- **Payouts that wait** are cancelled, and **payouts that are being paid** are left as they are.
- **Settlement runs that have not ended.** What they still had to sell or to send stays on the
  exchange accounts.
- **Withdrawals for payouts that have not ended.** Whether the exchange sent them is not read any
  more.
- **Gift cards whose outcome is not known yet.** Whether the exchange redeemed them is not looked
  up any more: what such a card held may be on the exchange account with nothing written on its
  invoice. Before the removal, wait until the plugin has looked up what became of a card, and
  where an entry waits for you on the Gift cards page, say there what the exchange did
  ([Gift cards]({% link payments/gift-cards.md %})).

## With the plugin installed: the removal page

Only someone who may change the server's settings can open the page. Everybody else is turned
away, and the Settings page does not show them the way to it.

### Opening the page

Open a store's **ExchangePay** entry, then **Settings**. At the very bottom is the heading "Remove
the plugin", with the text "BTCPay Server's "Uninstall" leaves the plugin's data in the database.
To take it away for every store on this server, use the removal page before you uninstall." and
the button **Remove ExchangePay from this server**. The page's address is
`/plugins/exchangepay/remove`.

{% include picture.html file="remove-page.png" alt="The page Remove ExchangePay from this server: the lists What is removed, What stays and Still under way with their counts, the switch Remove anyway, the field for the phrase and the red button." caption="The removal page counts first, and removes nothing until the phrase is typed." %}

### What the page shows

The page is called "Remove ExchangePay from this server" and says under its title: "Takes
everything the plugin keeps on this server away, for every store. It cannot be undone." Nothing is
removed by opening it. It counts what is on this server and lists it in up to three parts. The
numbers below are examples; in the lines that the picture shows they are the picture's. The
server of the picture has two stores that use the plugin: the example store with its five
accounts, and a second store with two. The page words every line in the plural, whatever the
number is.

**"What is removed"**

| Line on the page | When it is shown |
| --- | --- |
| The plugin's own tables with everything in them: 7 exchange accounts with their API keys, 3 deposits, the settlement ledger, the payout withdrawals and every setting of every store. | Always. |
| The plugin's payment methods, their limits and its rate sources in the settings of 2 stores. | Always. |
| The settings new stores start with name the plugin too, and are cleaned as well. | Added to the line above when the server's settings for new stores name the plugin. |
| The plugin's part of 9 invoices, wherever no payment came in through it. | Always. |
| 2 payouts through the plugin that wait to be approved or paid are cancelled. They can be claimed again another way. | Always. |

**"What stays"**

| Line on the page | When it is shown |
| --- | --- |
| 3 payments that came in through the plugin, with their invoices. They are BTCPay Server's own records of money received. Each keeps the exchange account's name, the deposit's number at the exchange and the transaction it came with. | Always. |
| 4 payouts that were paid through the plugin, with their proofs. | Always. |
| What the invoices' own logs say about the plugin, and the addresses an invoice can be searched by. | Always. |
| 1 stores wrote a rate script of their own that names a rate source of the plugin. A script is the store's own text and is not changed: take the source out of it by hand, or the store gets no rate from it. | When there is such a store. |

**"Still under way"** is shown only when something is. Under it the page says: "The removal cuts
these off. Better let them end first, and come back."

| Line on the page | What to do first |
| --- | --- |
| 2 open invoices show a payer a deposit address. Whoever pays to it afterwards is not credited. | Wait until the invoices are paid or have expired. |
| 2 payments are not final at the exchange yet. Nobody makes them final in BTCPay Server afterwards. | Wait until the exchange has made them final. |
| 2 payouts wait to be approved or paid. They are cancelled. | Pay them or cancel them yourself, or accept that they are cancelled. |
| 1 payouts are being paid. They stay "in progress", and nobody marks them as paid afterwards. | Wait until they are paid. |
| 1 settlement runs have not ended. What they still had to sell or send stays on the exchange accounts. | Let the runs end on the Settlement page. |
| 1 withdrawals for payouts have not ended. Whether the exchange sent them is not read any more. | Wait until the withdrawals have ended. |
| 3 gift cards were entered and it is not known yet whether the exchange redeemed them. That is not looked up any more: what a card held may be on the exchange account with nothing written on its invoice. | Wait for the plugin's lookup, or decide them on the Gift cards page. |

Where BTCPay Server was already told to uninstall the plugin, the page adds: "BTCPay Server
already has the order to uninstall the plugin at its next start."

### Starting the removal

1. Read the three lists.
2. If something is still under way and may be cut off, switch **Remove anyway, and cut off what
   is still under way** on. The switch is on the page only when something is under way.
3. Type `REMOVE EXCHANGEPAY` into the field "Type REMOVE EXCHANGEPAY to say that you mean it". It
   has to be in capitals, with one space.
4. Press **Remove all ExchangePay data from this server**.

The page counts again when the form is sent, because the page you read may be minutes old. So the
switch is asked for whenever something is in the way at that moment. When the form is not accepted,
nothing was removed, and the page says why:

| Message | What to do |
| --- | --- |
| Type REMOVE EXCHANGEPAY to say that you mean it. Nothing was removed. | Type the phrase exactly, in capitals. |
| Something is still under way. Tick "Remove anyway" if it may be cut off. Nothing was removed. | Let it end first, or switch "Remove anyway" on. The message says "Tick"; on the page it is a switch. |

### Watching the removal

After the button the page is called "Removing ExchangePay from this server". While the removal
runs it says "The removal is running. This page shows how far it is; it can be left and opened
again." and shows six steps. The page reloads by itself every two seconds until the removal has
ended.

{% include picture.html file="remove-progress.png" alt="The page Removing ExchangePay from this server with its six steps: the first ones marked done, one marked now, the last ones marked waiting." caption="The six steps of a removal. The page can be left and opened again." %}

| Step on the page | What happens |
| --- | --- |
| The plugin stops working: its workers end, its pages close. | The plugin's pages, the webhook address, the page of its rate source and the address the checkout calls answer "not found". Work that is under way gets up to 30 seconds to end and is cut off after that. |
| The stores stop naming the plugin. | The stores are saved through BTCPay Server, so the running server knows the change at once. Under the step: "2 stores cleaned." and, where it applies, "The settings new stores start with were cleaned too." |
| Payouts that wait are cancelled. | They are cancelled through BTCPay Server's own payout service. Under the step, for example: "2 payouts cancelled, 1 left in progress." |
| The invoices lose the plugin's part. | Under the step, for example: "40 unpaid prompts removed. 310 prompts stay, on invoices that were paid through the plugin." |
| The plugin's own tables are dropped. | The schema and the table that names its version are gone. |
| BTCPay Server is told to uninstall the plugin at its next start. | At its next start BTCPay Server takes the plugin's files away. |

Each step carries a mark:

| Mark | Meaning |
| --- | --- |
| done | The step has ended. |
| now | The step is running. |
| waiting | The step has not started. |
| stopped here | The removal stopped at this step. |
| by hand | The last step could not be done. Uninstall the plugin yourself. |

### When the removal has ended

The page says "ExchangePay's data is removed from this server." and then one of two things:

- "Restart BTCPay Server now: at its next start it takes the plugin's files away. Until then the
  plugin's pages answer "not found"." **Restart BTCPay Server.** That is the last step.
- "BTCPay Server could not be told to uninstall the plugin. Uninstall it on the server's plugins
  page before the next restart; a start that still finds the plugin sets its tables up again,
  empty." The link **The server's plugins** leads there. Uninstall the plugin there, then
  restart.

### Things that can happen on the way

- **The removal stops with an error.** The page says: "The removal stopped before it was finished.
  What it had done stays done, and the plugin does no work any more. It can go on from here. The
  server's log says more about what stopped it." It shows at which step it stopped and names the
  kind of error. **Go on with the removal** takes it up again; every step can be run a second
  time.
- **The server restarts before the plugin is uninstalled**, or the pending uninstall is cancelled
  on the server's plugins page. A start that still finds the plugin sets its tables up again,
  empty, and the plugin works again. Nothing that was removed comes back. Open the removal page
  once more, or uninstall the plugin and use the script.
- **While the removal runs**, a store whose only payment methods are the plugin's cannot create
  invoices, and an invoice that is created gets no prompt of the plugin.

## With the plugin already uninstalled: the script

The script is the file `remove-exchangepay.sql`. It is in the folder `docs` of the plugin's
[repository](https://github.com/riovent/btcpayserver-exchangepay-plugin).

{: .important }
Use the script only when the plugin's files are gone. On a server where the plugin is still
installed, the plugin would go on working against tables that are no longer there, and would set
them up again at the next start.

1. **Make a backup** of BTCPay Server's database, the way the server is usually backed up.
2. **Stop BTCPay Server.** A running server keeps stores and settings in memory and writes the old
   values back with its next save. If the server cannot be stopped, restart it right after the
   script.
3. Optionally, look at what the script will meet. These two statements read only:

   ```sql
   SELECT "State", count(*) FROM "Payouts"
   WHERE "PayoutMethodId" ILIKE '%-EXCHANGEPAY' GROUP BY "State";

   SELECT "Status", count(*) FROM "Invoices"
   WHERE jsonb_path_exists("Blob2", '$.prompts.keyvalue() ? (@.key like_regex "-EXCHANGEPAY$" flag "i")')
   GROUP BY "Status";
   ```

   Payouts in the states `AwaitingApproval` and `AwaitingPayment` will be cancelled.
4. **Run the script** on the database BTCPay Server itself uses, as the database user BTCPay
   Server itself uses. Both are named in the server's `postgres` setting (environment variable
   `BTCPAY_POSTGRES`).

   ```
   psql --set ON_ERROR_STOP=1 --file remove-exchangepay.sql
   ```

   Give `psql` the host, the port, the database and the user through its own environment variables
   (`PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`) or a service file, and the password through its
   prompt or a password file. Do not write a password or a whole connection string on the command
   line: other users of the machine can read it there, and the shell keeps it in its history.
5. **Start BTCPay Server** again.

What to know about the script:

- It is one transaction: all of it happens or none of it.
- It waits at most 30 seconds for a table that something else holds, and stops without a change
  when it cannot get it.
- It prints one line for each statement. The four lines that start with `UPDATE` say how many
  stores, settings rows, payouts and invoices were changed.
- It can be run a second time. The second run changes nothing and says `UPDATE 0` four times.
- Any client that can send a file of SQL can run it; it uses nothing that only `psql` understands.

### How the script differs from the page

- It edits BTCPay Server's rows in place, where the page saves through BTCPay Server's own code.
  The rows that result are the same.
- It cancels the waiting payouts without BTCPay Server's own event for a cancelled payout. Nothing
  that listens for that event, such as a webhook of a store, hears of it.
- It asks nothing and counts nothing first.
- It does not look for stores whose own rate script names a rate source of the plugin.

## After the removal

Whichever way you took, these are left for you:

1. Restart BTCPay Server, if you have not yet.
2. Delete the API keys at the exchanges, on each exchange's site.
3. Remove a webhook that was set up at an exchange for the plugin.
4. Take `exchangepay-assets` out of the server's configuration, if it was set.
5. In stores that wrote a rate script of their own, take the plugin's rate sources out of the
   script.
6. Look at the exchanges for payouts that were being paid when the removal ran.

## What was not tried

- Both ways were tried against rows written by BTCPay Server 2.5.0, on PostgreSQL 16, with made-up
  stores, invoices and payouts. They were not run on a real server with real data.
- The removal page was rendered and driven by tests. It was not looked at in a browser.
- Which of BTCPay Server's own pages show a payment or a payout of a method whose plugin is gone,
  and how they name it, was not tried page by page.
