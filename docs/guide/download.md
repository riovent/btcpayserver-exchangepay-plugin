---
title: Checking a download
nav_order: 15
---

# Checking a download
{: .no_toc }

1. TOC
{:toc}

A release of the plugin can be downloaded as files and installed by hand. The files of a download
are signed when the release is made. This page shows how to check that signature before you upload
the package to your server.

## When you need this

A release of ExchangePay goes to two places:

- **BTCPay Server's plugin directory.** This is where **Manage Plugins** on your server gets the
  plugin from. The directory builds the plugin itself. Where the option "Require GPG verification
  for plugin releases" is switched on for a plugin there, the directory releases a build only
  together with a signature of the build's manifest hash.
- **A download for installing by hand**, on the plugin's
  [releases page](https://github.com/riovent/btcpayserver-exchangepay-plugin/releases). This is
  the download this page is about.

[Installing the plugin]({% link start/installing.md %}) describes both ways of installing.

## The release key

The files of a download are signed with one key that is used for nothing else. It is an RSA key of
4096 bits with no end date. Its fingerprint is:

```
77A1952CFD8664DDE39F51940634BB28E3E87129
```

The same fingerprint stands in the plugin's README, in the section "Checking a download".

## The files of a download

A download holds five files:

| File | What it is |
| --- | --- |
| `BTCPayServer.Plugins.ExchangePay.btcpay` | The package. This is the file you upload to your server. |
| `BTCPayServer.Plugins.ExchangePay.btcpay.json` | The manifest of the package. |
| `SHA256SUMS` | The checksum file, as BTCPay Server's packer wrote it. |
| `SHA256SUMS.asc` | The signature of `SHA256SUMS`, made with the release key. |
| `exchangepay-release-key.asc` | The public half of the release key. |

## The check

You need `gpg` and `sha256sum` on the computer you check on. Put the five files into one folder
and run there:

```
gpg --import exchangepay-release-key.asc
gpg --verify SHA256SUMS.asc SHA256SUMS
sha256sum --check SHA256SUMS
```

| Command | What it does | What has to come out |
| --- | --- | --- |
| `gpg --import exchangepay-release-key.asc` | Takes the public key from the download into your own key list. | The key is imported. |
| `gpg --verify SHA256SUMS.asc SHA256SUMS` | Checks that `SHA256SUMS` was signed with that key. | A good signature, and the fingerprint it prints is the one on this page. |
| `sha256sum --check SHA256SUMS` | Compares the files in the folder with the checksums in `SHA256SUMS`. The file lists the package and its manifest. | OK for each of the two files. |

`gpg --verify` has to report a good signature, and the fingerprint it prints has to be the one
above. `sha256sum` has to answer OK for each file.

{: .important }
Compare the fingerprint with this page, not with anything in the download. The key file comes from
the same download: a download that somebody changed could bring a key of its own, and its
signature would then be good too. Only the fingerprint tells the two apart.

## What the check tells you

The first two commands show that `SHA256SUMS` is the file that was signed with the release key.
The third shows that the package and its manifest are the files `SHA256SUMS` was written for. All
three together show that the package is the one that was signed, unchanged.

All three are needed. Without the third command you know only that the checksum file is right, not
that your package matches it.

## When the check fails

| What you see | What it means |
| --- | --- |
| The signature is good, but the fingerprint is another one | The files were signed with another key than the release key. |
| `sha256sum` does not answer OK for a file | That file is not the one the checksum file was written for. |

{: .warning }
Do not install a package that did not pass all three commands.

If the release key ever changes, the release notes say that it changed, and why.

## After the check

Upload `BTCPayServer.Plugins.ExchangePay.btcpay` on your server's plugin page and restart the
server. [Installing the plugin]({% link start/installing.md %}) has the steps.
