# Removing ExchangePay

This page is for the person who runs the BTCPay Server. It says how the plugin is taken off a server
together with its data, what is removed, what stays and why, and what was not tried.

BTCPay Server's own "Uninstall" on the plugins page only takes the plugin's files away at the next
start. It calls nothing in the plugin, and the plugin's data stays in the database: its own tables
with the API keys of the exchange accounts, and its names in the stores, the invoices and the
payouts. So there are two ways to remove the data, one for each situation:

- **The plugin is still installed:** its own page "Remove ExchangePay from this server". This is the
  way to prefer. It works through BTCPay Server itself, shows first what it will do, and ends by
  telling BTCPay Server to uninstall the plugin.
- **The plugin is already uninstalled** and its data is still there: the script
  [remove-exchangepay.sql](remove-exchangepay.sql), run on the database by hand.

Both leave the same rows in BTCPay Server's tables, and a database that looks like the database of
a server that never had the plugin, but for the records named under "What stays". Tests hold both.

Neither can be undone. Make a backup of the database first.

## What the plugin keeps on a server

- **Its own tables**, in the schema `BTCPayServer.Plugins.ExchangePay` of BTCPay Server's database:
  the exchange accounts with their encrypted API keys, the deposits it read, the reservations, the
  settlement ledger, the withdrawals for payouts and every setting of every store. Beside the schema
  there is one table in the public schema, `__EFMigrationsHistory_ExchangePay`, that says which
  version of these tables is in place.
- **Its names in BTCPay Server's own tables:**
  - in a store: the payment methods ending in `-EXCHANGEPAY`, their limits ("enable only when the
    invoice is above or below"), their place among the excluded methods, the default payment method
    when it is one of them, and a rate source of the plugin the store prefers;
  - in the settings new stores start with: the same, when the server's default store template was
    saved from a store that used the plugin;
  - in an invoice: one prompt for every asset the invoice could be paid with through the plugin;
  - payments that came in through the plugin, and payouts made or asked for through it.

The plugin keeps no files of its own and writes none of BTCPay Server's server settings. The API
keys are encrypted with the server's own data-protection keys; the plugin adds no key of its own.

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
  records of money received, and a store's accounting rests on them. Each payment keeps what it was
  recorded with: the name of the exchange and of the exchange account, the deposit's number at the
  exchange and the transaction it came with.
- **The prompt of the plugin on an invoice that was paid through it.** BTCPay Server works out what
  an invoice received from its prompts and its payments together; without the prompt a settled
  invoice would not add up. The prompt loses what only the store's owner could read (the exchange,
  the account, its label, the reservation and the exchanges whose gift cards the store took). Where
  such an invoice also has prompts of other
  payment methods, the kept prompt becomes the invoice's default method, so that BTCPay Server's
  checkout page shows the receipt for it.
- **Payouts that were paid through the plugin, with their proofs,** and the rows of the cancelled
  ones.
- **Payouts that were being paid** at that moment. They stay "in progress", and nobody marks them
  as paid afterwards. Look at the exchange to see whether the withdrawal went out. The store's
  payouts page in BTCPay Server has tabs only for the payout methods that are installed, so such a
  payout is not on a tab there any more; better let these payouts end before the removal.
- **Pull payments** that list a payout method of the plugin still list it.
- **What the invoices' own logs say** about the plugin, and the addresses and transaction numbers an
  invoice can be searched by.
- **A rate script a store wrote itself** that names a rate source of the plugin. A script is the
  store's own text and is not changed. Take the source out of it by hand, or the store gets no rate
  from that rule. The removal page counts such stores; the script does not look for them.
- **The server's own configuration.** If the setting `exchangepay-assets` (environment variable
  `BTCPAY_EXCHANGEPAY_ASSETS`) was set, take it out of the server's configuration by hand.
- **Everything at the exchanges.** Nothing is called there. The API keys still exist at the
  exchange: delete them on the exchange's site. A webhook that was set up at an exchange for the
  plugin still points at the server: remove it there. Deposit addresses and balances stay as they
  are.

## Before either way

Some things are cut off by a removal. The removal page counts them and asks for a tick before it
goes on; with the script nobody asks. Better let them end first:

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
  where an entry waits for you on the page "Gift cards", say there what the exchange did.

## With the plugin installed: the removal page

Only someone who may change the server's settings can open the page.

1. Open a store's "ExchangePay" entry, then "Settings". At the bottom, "Remove the plugin" leads to
   "Remove ExchangePay from this server". The page's address is `/plugins/exchangepay/remove`.
2. Read what the page lists: what is removed, what stays, and what is still under way, each with
   its count for this server.
3. If something is still under way, tick "Remove anyway, and cut off what is still under way". The
   page counts again when the form is sent, so the tick is asked for whenever something is in the
   way at that moment.
4. Type `REMOVE EXCHANGEPAY`, in capitals, and send the form.
5. The page now shows six steps and how far the removal is. It can be left and opened again.
   1. The plugin stops working. Its workers end; its pages, the webhook address, the page of its
      rate source `cex` and the checkout's address answer "not found". Work that is under way gets
      up to 30 seconds to end and is cut off after that.
   2. The stores stop naming the plugin. They are saved through BTCPay Server, so the running
      server knows the change at once.
   3. Payouts that wait are cancelled, through BTCPay Server's own payout service.
   4. The invoices lose the plugin's part.
   5. The plugin's own tables are dropped.
   6. BTCPay Server is told to uninstall the plugin at its next start.
6. **Restart BTCPay Server.** At its next start it takes the plugin's files away.

Things that can happen on the way:

- **The removal stops with an error.** The page says at which step and names the kind of error; the
  server's log has the rest. What was done stays done, and the plugin does no work any more. "Go on
  with the removal" takes it up again; every step can be run a second time.
- **BTCPay Server could not be told to uninstall.** The last step then reads "by hand". Uninstall
  the plugin on the server's plugins page before the next restart.
- **The server restarts before the plugin is uninstalled**, or the pending uninstall is cancelled
  on the plugins page. A start that still finds the plugin sets its tables up again, empty, and the
  plugin works again. Nothing that was removed comes back. Open the removal page once more, or
  uninstall the plugin and use the script.
- **While the removal runs**, a store whose only payment methods are the plugin's cannot create
  invoices, and an invoice that is created gets no prompt of the plugin.

## With the plugin already uninstalled: the script

Use [remove-exchangepay.sql](remove-exchangepay.sql) only when the plugin's files are gone. On a
server where the plugin is still installed, the plugin would go on working against tables that are
no longer there, and would set them up again at the next start.

1. **Make a backup** of BTCPay Server's database, the way the server is usually backed up.
2. **Stop BTCPay Server.** A running server keeps stores and settings in memory and writes the old
   values back with its next save. If the server cannot be stopped, restart it right after the
   script.
3. Optionally, look at what the script will meet. These read only:

   ```sql
   SELECT "State", count(*) FROM "Payouts"
   WHERE "PayoutMethodId" ILIKE '%-EXCHANGEPAY' GROUP BY "State";

   SELECT "Status", count(*) FROM "Invoices"
   WHERE jsonb_path_exists("Blob2", '$.prompts.keyvalue() ? (@.key like_regex "-EXCHANGEPAY$" flag "i")')
   GROUP BY "Status";
   ```

   Payouts in the states `AwaitingApproval` and `AwaitingPayment` will be cancelled.
4. **Run the script** on the database BTCPay Server itself uses, as the database user BTCPay Server
   itself uses. Both are named in the server's `postgres` setting (environment variable
   `BTCPAY_POSTGRES`).

   ```
   psql --set ON_ERROR_STOP=1 --file remove-exchangepay.sql
   ```

   Give `psql` the host, the port, the database and the user through its own environment variables
   (`PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`) or a service file, and the password through its
   prompt or a password file. Do not write a password or a whole connection string on the command
   line: other users of the machine can read it there, and the shell keeps it in its history.
5. **Start BTCPay Server** again.

The script is one transaction: all of it happens or none of it. It waits at most 30 seconds for a
table that something else holds, and stops without a change when it cannot get it. It prints one
line for each statement; the four lines that start with `UPDATE` say how many stores, settings
rows, payouts and invoices were changed. It can be run a second time; the second run changes
nothing and says `UPDATE 0` four times. Any client that can send a file of SQL can run it; it uses
nothing that only `psql` understands.

How the script differs from the page:

- It edits BTCPay Server's rows in place, where the page saves through BTCPay Server's own code.
  The rows that result are the same; a test compares them.
- It cancels the waiting payouts without BTCPay Server's own event for a cancelled payout. Nothing
  that listens for that event, such as a webhook of a store, hears of it.
- It asks nothing and counts nothing first.
- It names the plugin's rate sources in a list of its own. A test holds the list equal to the
  plugin's.

## What was not tried

- Both ways were tried against rows written by BTCPay Server 2.5.0, on PostgreSQL 16, with made-up
  stores, invoices and payouts. They were not run on a real server with real data.
- The removal page was rendered and driven by tests. It was not looked at in a browser.
- Which of BTCPay Server's own pages show a payment or a payout of a method whose plugin is gone,
  and how they name it, was not tried page by page. BTCPay Server's checkout page was read in its
  source: for an invoice whose default method has no plugin behind it, it shows the receipt. An
  address of the checkout that names another payment method of such an invoice explicitly was not
  tried.
