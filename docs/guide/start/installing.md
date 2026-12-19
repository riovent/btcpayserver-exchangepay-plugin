---
title: Installing the plugin
parent: Getting started
nav_order: 2
---

# Installing the plugin

ExchangePay is installed like every BTCPay Server plugin, on the server's plugin page. You need the
right to change the server's settings.

## From the plugin directory

1. Open **Manage Plugins** in BTCPay Server's menu.
2. Find **ExchangePay** in the list of available plugins and press **Install**.
3. Restart the server when it asks you to.

## From a package file

A release of the plugin is also a file, `BTCPayServer.Plugins.ExchangePay.btcpay`, on the
[releases page](https://github.com/riovent/btcpayserver-exchangepay-plugin/releases).

1. Download the file. [Checking a download]({% link download.md %}) shows how to make sure it is
   the file the release workflow signed.
2. Open **Manage Plugins**, choose **Upload Plugin** and upload the file.
3. Restart the server.

## After the restart

- The menu of every store has a new entry, **ExchangePay**, under the plugins, for the people who
  may change the store's settings.
- The **Wallets** part of the menu has a grey line **Exchange accounts**. It leads to the page
  where the first account is added, and it turns into one line for each account once the store has
  accounts ([The accounts in the Wallets menu]({% link accounts/menu.md %})).
- The store's dashboard shows a line **Connect an exchange account** in its list of things to set
  up.

When the plugin starts, BTCPay Server brings the plugin's tables up to date by itself. Nothing has
to be done in the database.

## Updating

A new version is installed the same way: **Manage Plugins** offers the update, or you upload the
new package file. The server has to be restarted. The store's accounts, settings and deposits stay
as they are.

## Removing

BTCPay Server's "Uninstall" takes the plugin's files away and leaves its data in the database. To
take the data away too, use the plugin's own removal page before you uninstall.
[Removing the plugin]({% link removing.md %}) has the steps.
