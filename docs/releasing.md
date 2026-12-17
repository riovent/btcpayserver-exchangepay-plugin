# Releasing ExchangePay

This page is for the maintainer. It says how a release is built, signed and published, what has to
be set up once, and how to sign by hand when the workflow cannot be used.

## What a release is

A release goes to two places.

- **BTCPay Server's plugin directory.** The directory builds the plugin itself from this repository.
  With "Require GPG verification for plugin releases" switched on in the plugin's settings there, it
  releases a build only together with a signature of the build's manifest hash, made with the key
  saved in the maintainer's account.
- **A download for installing by hand**, on the repository's Releases page: the package
  `BTCPayServer.Plugins.ExchangePay.btcpay`, its manifest, the checksum file `SHA256SUMS`, the
  signature `SHA256SUMS.asc` and the public key `exchangepay-release-key.asc`.

Both signatures are made by the workflow "Release" (`.github/workflows/release.yml`). It runs only
when it is started by hand, and only on `main` or on a `v*` tag.

The workflow can also do the directory's steps itself: start the directory's build, wait for it and
release it with the signature. It does so only when it is asked to, and this part has never been
tried against the directory ("Releasing at the directory from the workflow" below). The same steps
can be done by hand at any time.

## The release key

Releases are signed with one key that is used for nothing else:

```
77A1952CFD8664DDE39F51940634BB28E3E87129
```

It is an RSA key of 4096 bits with no end date. Its private half exists on the maintainer's own
computer and in this repository's encrypted secrets on GitHub, and nowhere else. "Set up once" below
moves the secrets from the repository's secrets into the secrets of the `release` environment. The
private half is never put into a file of the repository, a message or a log.

The fingerprint is written in three places that have to agree: the release workflow
(`RELEASE_KEY_FINGERPRINT`), the README ("Checking a download") and this page. The workflow "CI"
fails when one of them names another key, when the README or this page does not name the key as one
unbroken row of 40 characters, or when the README has no section "Checking a download". The release
workflow refuses to sign with any other key.

## The directory's token

The workflow talks to the plugin directory with an API token, read from the secret
`PLUGIN_BUILDER_TOKEN`. The token can start builds of the plugin. While "Require GPG verification
for plugin releases" is switched on, it cannot release one alone: the directory also asks for the
signature. It is kept like the key all the same.

- It is made in the plugin directory, on the "API tokens" page of the account, limited to this
  plugin. Such a token starts with `pb_pub_`. It may be given a lifetime of 1 to 365 days, or none.
- It works only for an account that owns the plugin's entry and has a verified e-mail address and a
  verified GitHub account.
- A change of the account's password or of its two-factor settings ends every token of the account.
  Make a new one then and replace the secret.
- It is copied from that page straight into the secret on GitHub and is pasted nowhere else: not
  into a file, a message, a chat or a log.
- If it may have been seen by someone else, delete it on the "API tokens" page, make a new one and
  replace the secret.

## Set up once

### On GitHub

GitHub offers required reviewers for an environment in public repositories on every plan, and in
private repositories only on some plans. So this is set up when the repository is public. Until
then the three secrets are repository secrets (Settings, "Secrets and variables", Actions, "New
repository secret"), and the workflow reads them there.

1. Settings, Environments, "New environment". Name it `release`.
2. Tick "Required reviewers" and add yourself. Leave "Prevent self-review" unticked, or the person
   who starts the workflow cannot approve it.
3. Under "Deployment branches and tags" choose "Selected branches and tags" and add two rules: the
   branch `main` and the tag pattern `v*`.
4. Under "Environment secrets" add:
   - `RELEASE_GPG_PRIVATE_KEY`: the whole armoured private key block, from the
     `-----BEGIN PGP PRIVATE KEY BLOCK-----` line to the matching END line, as
     `gpg --armor --export-secret-keys 77A1952CFD8664DDE39F51940634BB28E3E87129` prints it.
   - `RELEASE_GPG_PASSPHRASE`: the key's passphrase.
   - `PLUGIN_BUILDER_TOKEN`: the API token of the plugin directory ("The directory's token" above).
     It is needed only for a release at the directory from the workflow.
5. Delete the repository secrets of the same three names, if there are any (Settings, "Secrets and
   variables", Actions, "Repository secrets"). A repository secret can be read by every workflow on
   every branch. An environment secret can be read only by a job of that environment, on the
   branches and tags named in step 3, after the approval of step 2.
6. Switch on private vulnerability reporting. In the repository's settings open the page for the
   security features (GitHub has called it "Code security" and "Advanced Security") and enable
   "Private vulnerability reporting". GitHub offers it for public repositories. `SECURITY.md` sends
   reports there: until it is switched on, a visitor finds no "Report a vulnerability" button on the
   Security tab, and the address `SECURITY.md` gives opens no report form.

### In the plugin directory

1. On the account page paste the public key into "GPG Public Key" and save. The public key is what
   `gpg --armor --export 77A1952CFD8664DDE39F51940634BB28E3E87129` prints. It is also in every
   signed run of the release workflow, as `exchangepay-release-key.asc`.
2. On the plugin's settings page switch on "Require GPG verification for plugin releases".
3. For a release at the directory from the workflow: the plugin's entry has to exist under the slug
   `exchangepay`. The workflow builds under that slug (`PLUGIN_DIRECTORY_SLUG` in the release
   workflow) and cannot create the entry. With each build it starts, the workflow names the
   repository, the ref, the folder of the plugin's project and the build configuration itself.
   The directory makes a finished build a version only when the entry owns the identifier in the
   plugin's manifest, `BTCPayServer.Plugins.ExchangePay`.
4. For a release at the directory from the workflow: make the token of "The directory's token"
   above and add it on GitHub as `PLUGIN_BUILDER_TOKEN`.

## Making a release

1. Set the new version in `src/BTCPayServer.Plugins.ExchangePay/BTCPayServer.Plugins.ExchangePay.csproj`
   (`<Version>`, three numbers such as `2.0.1`). The condition in `ExchangePayPlugin.cs` names the
   BTCPay Server versions the plugin runs with. Its lowest version is the version of the submodule
   the plugin is built and tested against; change both together. The plugin's tests check the
   version's form and that the condition and the submodule agree. Bring the change to `main`.
2. On GitHub open Actions, "Release", "Run workflow", and run it on `main`. Tick "Put the signed
   download into a draft release on GitHub" for a release that gets a download. Tick "Build and
   release this version at BTCPay Server's plugin directory" to have the workflow do step 6; without
   that tick the workflow changes nothing at the directory.
3. The job "Build, test and pack" builds the plugin, runs both test suites and packs the plugin the
   way the plugin directory does. It has no access to the key.
4. The job "Sign" then waits. Open the run, "Review deployments", tick `release` and approve. The
   job checks the packed files, signs, and checks its own signatures with the public key alone.
5. The run's summary names the version, the commit, the key and the manifest hash. Its artifact
   `exchangepay-signed` holds:
   - `BTCPayServer.Plugins.ExchangePay.btcpay`, `BTCPayServer.Plugins.ExchangePay.btcpay.json` and
     `SHA256SUMS`, as BTCPay Server's packer wrote them
   - `SHA256SUMS.asc`, the signature of `SHA256SUMS`
   - `manifest-<first 7 characters of the hash>.txt`, which holds the manifest hash, and its
     signature `manifest-<...>.txt.asc`
   - `exchangepay-release-key.asc`, the public key
6. In the plugin directory create a build of the same commit. When it has finished, its page shows
   the first characters of the commit it built. Choose "Sign and Release", upload
   `manifest-<...>.txt.asc` and press "Verify & Release". If the workflow was asked to release at
   the directory, its job "Release at the plugin directory" does this step instead, as the next
   section says.
7. If a draft release was asked for, open it on the repository's Releases page, write what changed
   and publish it. Publishing creates the tag `v<version>` on the commit that was built.

### Releasing at the directory from the workflow

With "Build and release this version at BTCPay Server's plugin directory" ticked, the job "Release
at the plugin directory" runs after "Sign". It is a job of the `release` environment, so it waits
for an approval of its own. It has the directory's token and not the key. Its calls are made by
`scripts/plugin-directory-release.py`.

1. It checks that the signed files hold the manifest hash of this build and its signature, and
   tries the script against a stand-in directory on the runner.
2. It starts the directory's build: this repository, the ref the workflow was started on (`main` or
   the tag), the folder `src/BTCPayServer.Plugins.ExchangePay`, the configuration `Release`.
3. It waits for the build, half an hour at most, and looks every 15 seconds.
4. It compares the commit the directory built with the commit this run built and signed for. The
   manifest hash covers six values of the manifest and not the code, so a build of another commit
   with the same version would pass the directory's own check. This comparison is what stops it.
   Only the whole id counts: the job also stops when the directory names the commit in part.
5. It makes sure the build is the one the release will release. The directory releases a version,
   not a build: a finished build becomes the pre-release of the version in its manifest, and the
   build's answer says so. The job stops when the directory built another version, when the build
   did not become its version's build, and when the build is released already.
6. It releases the version with `manifest-<...>.txt.asc`, the signature the job "Sign" made. The
   directory checks the signature with the key saved in the account, over its own manifest hash. If
   the directory built something else than the workflow did, or works out the hash in another way,
   the two hashes differ, the directory refuses, and the job stops.

A release at the directory is not a draft. When the job ends well, the version is out.

Where the job stops, and what is at the directory then:

| The job stops because | At the directory | What to do |
| --- | --- | --- |
| `PLUGIN_BUILDER_TOKEN` is empty or missing | nothing was started | add the secret and run again |
| the directory refuses the token | nothing was started | make a new token for this plugin and replace the secret |
| the directory does not start the build | nothing was started | read the message: the entry `exchangepay` may be missing, or the directory cannot read the repository |
| an answer is not understood | a build may be left, not released | "Never tried" below; correct the script, release the build by hand |
| the build fails | a failed build | read the build's log on its page |
| the build does not finish in time | the build goes on | when it has finished, check the commit its page shows and release it by hand (step 6) |
| the directory built another commit | a finished build, not released | do not release it; run the workflow on the commit that is to be released |
| the directory names the commit it built in part | a finished build, not released | compare the commit on the build's page with the run's commit, whole, then release by hand (step 6); "Never tried" below |
| the directory built another version | a finished build, not released | do not release it; the ref the directory built is not the one this run signed for |
| the build did not become its version's build | a finished build that no version points at | the version is released at the directory already (it never replaces a released version: raise the version), or the entry does not own the plugin's identifier |
| the directory refuses the release | a finished build, not released | "If the directory refuses the signature" below |

Every run with the tick starts a new build at the directory. After a stop, look at the plugin's
builds page before running again.

The way back is the same in every case: the artifact `exchangepay-signed` of the run holds the
signature, and step 6 releases by hand with it. "Signing by hand" below needs no workflow at all.

#### Never tried

The directory's API has never been called. What the script sends and expects was read in the
directory's source, the Plugin Builder's repository at commit `670723e`, and stands in one block at
the top of `scripts/plugin-directory-release.py`, "THE DIRECTORY'S API, AS ITS SOURCE HAS IT". Read
there:

- how the token is sent: the header `Authorization: Bearer <token>`
- the three calls: `POST /api/v1/plugins/exchangepay/builds` starts a build,
  `GET /api/v1/plugins/exchangepay/builds/<number>` returns it, and
  `POST /api/v1/plugins/exchangepay/versions/<version>/release` releases a version
- the fields of the call that starts a build: `gitRepository`, `gitRef`, `pluginDirectory`,
  `buildConfig`
- the fields read from the answers: `buildId` for the new build's number, `state` for a build's
  state, `buildInfo.gitCommit` for the commit that was built, `buildInfo.error` for a failed
  build's message, `manifestInfo.version` for the version that was built, `published` for whether a
  version points at the build, and `prerelease` for whether that version is not released yet
- the states: `queued`, `running`, `waiting-upload` and `uploading` for a build that goes on,
  `uploaded` for a finished one, `failed` and `removed` for one that failed
- that the signature is sent as base64 in the field `Signature`, that the directory checks it over
  the 64 characters of its manifest hash, and that it reads the armoured file the workflow writes

Still to be seen at the first real run:

- that the live directory, `https://plugin-builder.btcpayserver.org` (`PLUGIN_DIRECTORY_URL` in the
  release workflow; the script takes it as an argument), runs the source that was read
- that an answer with a status in the 200s means success, and 401 or 403 a refused token
- that the directory lets this account build: its source can switch builds off for accounts it has
  not admitted, and it asks for a verified e-mail address and a verified GitHub account
- that the directory can build this repository at all: that it reads the ref it is given and gets
  what the plugin's project needs to build
- that the manifest hash the workflow computes is the directory's; the first real build shows it
- that `buildInfo.gitCommit` holds the whole id of the commit and not its first characters: the
  script takes nothing shorter, so a directory that shortens it stops the job before the release

The script stops at the first answer that does not fit and names the fields that answer has, so a
wrong value costs one run and releases nothing. Correct the value in the block, and this list.
The script's self-test (`python3 scripts/plugin-directory-release.py --self-test`, also run by "CI")
uses a stand-in directory built from the same block: it proves what the script does with each
answer, not that the directory answers so.

### If the directory refuses the signature

The directory answers "Signature verification failed" when its own manifest hash is not the one that
was signed. Nothing is released then, and nothing is lost. The job "Release at the plugin directory"
stops with the directory's answer in that case.

The hash is the SHA-256 of six values of the build's manifest: Identifier, Name, Version,
Description, SystemPlugin and Dependencies. The file the "Sign and Release" window offers for
download holds the directory's hash, and the "Plugin manifest" tab of the build page shows the
values. Compare them with the workflow's: `manifest-<...>.txt` and
`BTCPayServer.Plugins.ExchangePay.btcpay.json` in the artifact. `scripts/plugin-manifest-hash.py`
is the script the workflow computes the hash with; `--text` prints the text it hashes.

If the directory built another commit, build the right one. If the values are the same and the
hashes still differ, the script no longer matches the directory: sign by hand, as below, and fix
the script.

## Signing by hand

Everything the workflow signs can be signed on the maintainer's own computer, where the key is.

For the plugin directory: download the file from the "Sign and Release" window and sign it exactly
as it was downloaded. The directory checks the signature over the bare 64 characters, so an added
space or line break makes it fail.

```
gpg --local-user 77A1952CFD8664DDE39F51940634BB28E3E87129 --armor --detach-sign manifest-1a2b3c4.txt
```

This writes `manifest-1a2b3c4.txt.asc`, the file to upload.

For the download: build and pack the plugin as the workflow does, then sign the checksum file.

```
git submodule update --init --recursive
dotnet restore src/BTCPayServer.Plugins.ExchangePay/BTCPayServer.Plugins.ExchangePay.csproj --property:Configuration=Release
dotnet publish src/BTCPayServer.Plugins.ExchangePay/BTCPayServer.Plugins.ExchangePay.csproj --configuration Release --output publish --no-restore
dotnet run --project submodules/btcpayserver/BTCPayServer.PluginPacker --configuration Release -- publish BTCPayServer.Plugins.ExchangePay packed
cd packed/BTCPayServer.Plugins.ExchangePay/<version>
gpg --local-user 77A1952CFD8664DDE39F51940634BB28E3E87129 --armor --detach-sign SHA256SUMS
```

## Trying the workflows

Both workflows can be started by hand from the Actions page once their files are on `main`.

- "CI" needs nothing else. While the repository is private it does its work only when it is started
  by hand.
- "Release" can be run with neither box ticked. Its artifact then holds the signed files, and
  nothing is published anywhere. Until the `release` environment has been set up as above, nothing
  holds the job "Sign" for an approval, and it reads the repository secrets.
- The job "Release at the plugin directory" cannot be tried without the directory. With its box
  ticked the run starts a real build there and, if everything fits, releases it. As the directory's
  source reads, the plugin's page there can be opened by anyone who has its address from the first
  finished build on, listed or not. So tick the box only for a version that is meant to go out.

## When the key changes

If the key is lost or may have been seen by someone else, make a new one and replace it everywhere:
the two secrets, the fingerprint in the release workflow, in the README and on this page, and the
public key in the plugin directory account. Tell users in the release notes that the key changed,
and why.
