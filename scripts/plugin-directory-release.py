#!/usr/bin/env python3
"""Builds and releases one version of the plugin at BTCPay Server's plugin directory, through its API.

The directory (the Plugin Builder) builds a plugin itself from the plugin's repository. With "Require
GPG verification for plugin releases" switched on it releases a build only together with a detached
signature of the build's manifest hash, made with the key saved in the releasing account. This script
does what a person otherwise does on the directory's pages:

1. It starts a build of one ref of the repository.
2. It waits for that build to finish. The wait is bounded.
3. It makes sure the directory built the commit and the version the signature was made for, and that
   the directory made this build the version's build.
4. It releases the version with the signature file it was given.

It fails closed. A missing or refused token, an answer it does not understand, a build that fails, a
build of another commit and a wait that runs out each end it before the release call, with one
message that says what happened and what is left at the directory. A release the directory refuses
ends it as well: the directory released nothing then.

The token is read from the environment variable PLUGIN_BUILDER_TOKEN and from nowhere else. It is
sent in one request header to the address given with --server alone (https only, and never to the
target of a redirect). It is never printed: every text of the directory that is shown is cleared of
it first.

Usage:
  plugin-directory-release.py --server URL --slug SLUG --repository URL --ref REF --commit SHA
                              --plugin-directory DIR --build-configuration NAME
                              --plugin-version VERSION --signature FILE
                              [--wait-seconds N] [--poll-seconds N]
  plugin-directory-release.py --self-test    try the script against a stand-in directory on 127.0.0.1
"""

import argparse
import base64
import http.client
import http.server
import io
import json
import os
import re
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request

# ==================================================================================================
# THE DIRECTORY'S API, AS ITS SOURCE HAS IT
#
# Every value in this block was read in the directory's source: the Plugin Builder's repository at
# commit 670723e (its API controller, its request models, its build states, its token handler and
# the description in its OpenAPI file). Read there:
#
# - A personal API token is sent as "Authorization: Bearer <token>". Such a token starts with
#   "pb_pub_", belongs to one account and is limited to one plugin or to all plugins of the account.
# - "POST /api/v1/plugins/{slug}/builds" starts a build and answers with its "buildId".
# - "GET /api/v1/plugins/{slug}/builds/{build}" answers with the build's "state", its "buildInfo"
#   (with "gitCommit" and "error"), its "manifestInfo" (with "version"), and with "published" and
#   "prerelease". "published" says that a version of the plugin points at this build, "prerelease"
#   that this version is not released yet.
# - A build that ends as "uploaded" becomes the pre-release of its manifest's version, in the same
#   step. Two things keep it from that: the version is released already (the directory never
#   replaces a released version), or the plugin's entry does not own the manifest's identifier.
# - "POST /api/v1/plugins/{slug}/versions/{version}/release" releases a version, not a build. Its
#   body holds the detached signature as base64 in "Signature". The directory checks it over the 64
#   characters of its own manifest hash, with the key saved in the account. It reads an armoured
#   signature and a binary one alike.
#
# NOT confirmed: the API has never been called by this script. Whether the live directory runs this
# source, which status its answers carry, and whether it lets this account build at all show at the
# first real run. The script stops at the first answer that does not fit and names the fields that
# answer has; a value that proves wrong is corrected here, and nowhere else. The self-test's
# stand-in directory is built from these same values: it proves what the script does with each
# answer, and nothing about the real directory. docs/releasing.md, "Never tried", has the list.
#
# Assumed in the code and not in a value: an answer with a status in the 200s means success, and 401
# and 403 mean a refused token.
# ==================================================================================================

# How the token is sent: one request header, "<TOKEN_HEADER>: <TOKEN_SCHEME> <token>".
TOKEN_HEADER = "Authorization"
TOKEN_SCHEME = "Bearer"

# The three calls. {slug}, {build} and {version} are filled in.
START_BUILD = ("POST", "/api/v1/plugins/{slug}/builds")
READ_BUILD = ("GET", "/api/v1/plugins/{slug}/builds/{build}")
RELEASE_VERSION = ("POST", "/api/v1/plugins/{slug}/versions/{version}/release")

# The fields of the call that starts a build.
FIELD_REPOSITORY = "gitRepository"
FIELD_REF = "gitRef"
FIELD_PLUGIN_DIRECTORY = "pluginDirectory"
FIELD_BUILD_CONFIGURATION = "buildConfig"

# Where the answers hold what the script reads: the new build's number, a build's state, the commit
# that was built, a failed build's message, the version in the build's manifest, and whether a
# version points at the build and is still a pre-release. Each is a path of field names.
ANSWER_BUILD_NUMBER = ("buildId",)
ANSWER_STATE = ("state",)
ANSWER_COMMIT = ("buildInfo", "gitCommit")
ANSWER_ERROR = ("buildInfo", "error")
ANSWER_VERSION = ("manifestInfo", "version")
ANSWER_PUBLISHED = ("published",)
ANSWER_PRERELEASE = ("prerelease",)

# The states of a build, in lower case. A state in none of the three rows stops the script.
STATES_GOING_ON = ("queued", "running", "waiting-upload", "uploading")
STATES_FINISHED = ("uploaded",)
STATES_FAILED = ("failed", "removed")

# The field of the release call that takes the signature as base64.
SIGNATURE_FIELD = "Signature"

# ==================================================================================================
# End of the directory's values.
# ==================================================================================================

TOKEN_VARIABLE = "PLUGIN_BUILDER_TOKEN"
USER_AGENT = "plugin-directory-release"
HTTP_TIMEOUT_SECONDS = 30
MAX_ANSWER_BYTES = 1024 * 1024
MAX_SIGNATURE_BYTES = 64 * 1024
# So many reads of a build may fail in a row (no connection, or a status in the 500s) before the
# script gives up. One lost answer should not end a wait of many minutes.
MAX_FAILED_READS = 5

# The form the directory asks of a slug: 4 to 30 characters.
SLUG = re.compile(r"[a-z][a-z0-9-]{2,28}[a-z0-9]")
COMMIT = re.compile(r"[0-9a-f]{40}(?:[0-9a-f]{24})?")
VERSION = re.compile(r"\d+(?:\.\d+){0,3}")
BUILD_CONFIGURATION = re.compile(r"[A-Za-z0-9_.-]{1,50}")

NOTHING_RELEASED = "Nothing was released."
LOOK_FIRST = "A build may be left at the directory: look at the plugin's builds page before this is run again."


class ReleaseError(Exception):
    """Ends the script with exit code 1 and this message."""


class _Unreachable(ReleaseError):
    """No answer came: the connection failed or ran out of time."""


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    # A redirect is never followed: its target would be sent the token.
    def redirect_request(self, request, fp, code, message, headers, new_url):
        return None


def _shown(text, token, limit=300):
    """A text of the directory, made fit to print: without the token, on one line, printable and short."""
    if isinstance(text, (bytes, bytearray)):
        text = bytes(text).decode("utf-8", "replace")
    text = str(text)
    if token:
        text = text.replace(token, "[token]")
    text = " ".join("".join(c if " " <= c <= "~" else " " for c in text).split())
    return text if len(text) <= limit else text[:limit] + "..."


def _object(raw, what, token):
    """The JSON object of an answer. Anything else is an answer that is not understood."""
    try:
        if len(raw) > MAX_ANSWER_BYTES:
            raise ValueError("too long")
        value = json.loads(raw.decode("utf-8"))
    except ValueError:
        value = None
    if not isinstance(value, dict):
        raise ReleaseError(f"{what} is not understood: it is not a JSON object "
                           f"({_shown(raw, token, 120) or 'it is empty'}). {NOTHING_RELEASED} {LOOK_FIRST}")
    return value


def _read(answer, field):
    """The value a path of field names leads to, or None. Upper and lower case count as the same."""
    value = answer
    for name in field:
        if not isinstance(value, dict):
            return None
        found = [item for key, item in value.items() if str(key).lower() == name.lower()]
        if len(found) != 1:
            return None
        value = found[0]
    return value


def _numbers(version):
    """A version as its numbers, without the zeros at its end: "2.0" and "2.0.0.0" are one version."""
    if not isinstance(version, str) or not VERSION.fullmatch(version.strip()):
        return None
    numbers = [int(part) for part in version.strip().split(".")]
    while numbers and numbers[-1] == 0:
        numbers.pop()
    return numbers


def _put(target, field, value):
    """Sets the value a path of field names leads to. The stand-in directory builds its answers with it."""
    for name in field[:-1]:
        target = target.setdefault(name, {})
    target[field[-1]] = value


class _Directory:
    """The directory's API at one address. Every call carries the token and goes to that address alone."""

    def __init__(self, server, token):
        try:
            parts = urllib.parse.urlsplit(server)
            host = parts.hostname or ""
        except ValueError:
            raise ReleaseError("--server is not an address. Nothing was started at the directory.") from None
        # A stand-in on this machine may be reached without TLS. Nothing else may: the token would
        # travel in the clear.
        local = host in ("127.0.0.1", "::1", "localhost")
        if not (parts.scheme == "https" or (parts.scheme == "http" and local)):
            raise ReleaseError("--server must be an https address. The token is never sent over a plain "
                               "connection. Nothing was started at the directory.")
        if not host or parts.username or parts.password or parts.query or parts.fragment:
            raise ReleaseError("--server must be a plain address such as https://host, without a user name, "
                               "a query or a fragment. Nothing was started at the directory.")
        self._base = server.rstrip("/")
        self._token = token
        handlers = [_NoRedirect()]
        if local:
            # The stand-in is reached directly, whatever proxy the environment names.
            handlers.append(urllib.request.ProxyHandler({}))
        self._opener = urllib.request.build_opener(*handlers)

    def call(self, call, names, body=None):
        """Makes one call. Returns the status and the bytes of the answer, of a refusal as well."""
        method, template = call
        try:
            path = template.format(**{name: urllib.parse.quote(str(value), safe="") for name, value in names.items()})
        except (KeyError, IndexError, ValueError):
            raise ReleaseError(f"The path '{template}' at the top of this script names a value the script "
                               "does not have.") from None
        data = None if body is None else json.dumps(body).encode("utf-8")
        request = urllib.request.Request(self._base + path, data=data, method=method)
        request.add_header(TOKEN_HEADER, f"{TOKEN_SCHEME} {self._token}")
        request.add_header("Accept", "application/json")
        request.add_header("User-Agent", USER_AGENT)
        if data is not None:
            request.add_header("Content-Type", "application/json")
        try:
            with self._opener.open(request, timeout=HTTP_TIMEOUT_SECONDS) as response:
                return response.status, response.read(MAX_ANSWER_BYTES + 1)
        except urllib.error.HTTPError as error:
            # A refusal is an answer too: its status and its text say why.
            try:
                return error.code, error.read(MAX_ANSWER_BYTES + 1)
            finally:
                error.close()
        except (urllib.error.URLError, http.client.HTTPException, OSError) as error:
            raise _Unreachable(_shown(getattr(error, "reason", None) or error, self._token)) from None


def release(options, signature, token, say, sleep=time.sleep, clock=time.monotonic):
    """Starts the build, waits for it, compares what was built and releases its version.

    Returns the build's number."""
    directory = _Directory(options.server, token)
    names = {"slug": options.slug, "version": options.plugin_version, "build": ""}

    def shown(text, limit=300):
        return _shown(text, token, limit)

    def answered(status, raw):
        text = shown(raw)
        return f"HTTP {status}: {text}" if text else f"HTTP {status}"

    def fields(answer):
        return shown(", ".join(sorted(str(name) for name in answer)) or "none")

    def refused_token(status, raw, rest):
        return ReleaseError(f"The directory refused the token ({answered(status, raw)}). {rest} "
                            f"{TOKEN_VARIABLE} has to be a token of the account that owns the plugin "
                            f"'{options.slug}', and the token has to be allowed for that plugin.")

    # 1. Start the build. The call is made once: a second try could start a second build.
    request = {
        FIELD_REPOSITORY: options.repository,
        FIELD_REF: options.ref,
        FIELD_PLUGIN_DIRECTORY: options.plugin_directory,
        FIELD_BUILD_CONFIGURATION: options.build_configuration,
    }
    try:
        status, raw = directory.call(START_BUILD, names, request)
    except _Unreachable as error:
        raise ReleaseError(f"The directory could not be reached to start the build ({error}). "
                           f"{NOTHING_RELEASED} {LOOK_FIRST}") from None
    if status in (401, 403):
        raise refused_token(status, raw, "Nothing was started at the directory.")
    if not 200 <= status < 300:
        raise ReleaseError(f"The directory did not start the build ({answered(status, raw)}). {NOTHING_RELEASED}")
    answer = _object(raw, "The directory's answer to the start of the build", token)
    build = _read(answer, ANSWER_BUILD_NUMBER)
    if isinstance(build, bool) or not isinstance(build, (int, str)) or not re.fullmatch(r"[0-9]{1,18}", str(build)):
        raise ReleaseError("The directory's answer to the start of the build is not understood: it does not name "
                           f"the new build (looked for '{'.'.join(ANSWER_BUILD_NUMBER)}'; the answer has the "
                           f"fields: {fields(answer)}). {NOTHING_RELEASED} {LOOK_FIRST}")
    build = str(build)
    names["build"] = build
    say(f"The directory started build {build} of '{options.ref}'.")

    # 2. Wait for the build. The wait is bounded, and so is the number of reads in a row that may fail.
    deadline = clock() + options.wait_seconds
    state, failed_reads = None, 0
    while True:
        trouble = None
        try:
            status, raw = directory.call(READ_BUILD, names)
        except _Unreachable as error:
            trouble = f"the directory could not be reached ({error})"
        else:
            if status in (401, 403):
                raise refused_token(status, raw, f"{NOTHING_RELEASED} Build {build} is left at the directory.")
            if status >= 500:
                trouble = f"the directory answered {answered(status, raw)}"
            elif not 200 <= status < 300:
                raise ReleaseError(f"The directory did not show build {build} ({answered(status, raw)}). "
                                   f"{NOTHING_RELEASED} {LOOK_FIRST}")
        if trouble:
            failed_reads += 1
            if failed_reads > MAX_FAILED_READS:
                raise ReleaseError(f"Build {build} could not be read {failed_reads} times in a row; the last time "
                                   f"{trouble}. {NOTHING_RELEASED} {LOOK_FIRST}")
        else:
            failed_reads = 0
            answer = _object(raw, f"The directory's answer about build {build}", token)
            value = _read(answer, ANSWER_STATE)
            if not isinstance(value, str) or not value.strip():
                raise ReleaseError(f"The directory's answer about build {build} is not understood: it does not name "
                                   f"the build's state (looked for '{'.'.join(ANSWER_STATE)}'; the answer has the "
                                   f"fields: {fields(answer)}). {NOTHING_RELEASED} {LOOK_FIRST}")
            seen = value.strip().lower()
            if seen != state:
                say(f"Build {build} is '{shown(seen, 40)}'.")
            state = seen
            if state in STATES_FINISHED:
                break
            if state in STATES_FAILED:
                reason = _read(answer, ANSWER_ERROR)
                reason = f": {shown(reason)}" if isinstance(reason, str) and reason.strip() else ""
                raise ReleaseError(f"The directory's build {build} ended as '{state}'{reason}. {NOTHING_RELEASED} "
                                   "The build's page at the directory has its log.")
            if state not in STATES_GOING_ON:
                raise ReleaseError(f"Build {build} is in a state this script does not know, '{shown(seen, 40)}'. "
                                   f"{NOTHING_RELEASED} {LOOK_FIRST}")
        if clock() + options.poll_seconds > deadline:
            last = f" It was last seen as '{state}'." if state else ""
            raise ReleaseError(f"Build {build} did not finish within {options.wait_seconds:g} seconds.{last} "
                               f"{NOTHING_RELEASED} The build goes on at the directory. When it has finished it "
                               "can be released there by hand with the signature of this run (docs/releasing.md). "
                               "Running this again would start another build.")
        sleep(options.poll_seconds)

    # 3. The directory must have built the commit the signature was made for. The manifest hash covers
    #    six values of the manifest and not the code: a build of another commit with the same version
    #    would pass the directory's own check of the signature. So the commit is compared here.
    built = _read(answer, ANSWER_COMMIT)
    if not isinstance(built, str) or not re.fullmatch(r"[0-9a-fA-F]{7,64}", built.strip()):
        raise ReleaseError(f"The directory's answer about build {build} is not understood: it does not name the "
                           f"commit that was built (looked for '{'.'.join(ANSWER_COMMIT)}'; the answer has the "
                           f"fields: {fields(answer)}). {NOTHING_RELEASED} Build {build} is finished at the "
                           "directory and not released.")
    built = built.strip().lower()
    # Only the whole id says which commit was built. Two commits can begin with the same digits, and
    # whoever can push to the repository can look for a second commit that begins like the signed one.
    if len(built) != len(options.commit):
        raise ReleaseError(f"The directory names the commit it built as {built}: {len(built)} digits, where the "
                           f"commit the signature was made for has {len(options.commit)} ({options.commit}). A "
                           f"part of an id does not say which commit was built. {NOTHING_RELEASED} Build {build} "
                           "is finished at the directory and not released: compare the commit on the build's "
                           "page with the signed one yourself before releasing it by hand (docs/releasing.md).")
    if built != options.commit:
        raise ReleaseError(f"The directory built commit {built}, and the signature was made for commit "
                           f"{options.commit}. {NOTHING_RELEASED} Build {build} is finished at the directory: "
                           "do not release it with this run's signature.")
    say(f"Build {build} is the directory's build of commit {options.commit}.")

    # 4. The release call names a version and not a build, so this build has to be that version's
    #    build. The directory makes a finished build the pre-release of its manifest's version, and
    #    says so in the build's answer. It does not when the version is released already, or when the
    #    plugin's entry does not own the manifest's identifier: the call would then release nothing,
    #    or another build.
    def left():
        return f"Build {build} is finished at the directory and not released."

    version = _read(answer, ANSWER_VERSION)
    if _numbers(version) is None:
        raise ReleaseError(f"The directory's answer about build {build} is not understood: it does not name the "
                           f"version that was built (looked for '{'.'.join(ANSWER_VERSION)}'; the answer has the "
                           f"fields: {fields(answer)}). {NOTHING_RELEASED} {left()}")
    if _numbers(version) != _numbers(options.plugin_version):
        raise ReleaseError(f"The directory built version {shown(version.strip(), 40)}, and the signature was made "
                           f"for version {options.plugin_version}. {NOTHING_RELEASED} {left()}")
    published, prerelease = _read(answer, ANSWER_PUBLISHED), _read(answer, ANSWER_PRERELEASE)
    if not isinstance(published, bool) or not isinstance(prerelease, bool):
        raise ReleaseError(f"The directory's answer about build {build} is not understood: it does not say whether "
                           f"the build is its version's build and a pre-release (looked for "
                           f"'{'.'.join(ANSWER_PUBLISHED)}' and '{'.'.join(ANSWER_PRERELEASE)}'; the answer has "
                           f"the fields: {fields(answer)}). {NOTHING_RELEASED} {left()}")
    if not published:
        raise ReleaseError(f"The directory finished build {build} and did not make it the build of version "
                           f"{options.plugin_version}. That happens when the version is released there already "
                           "(a released version is never replaced: raise the version for a new release), or when "
                           "the plugin's entry does not own the identifier in the manifest. "
                           f"{NOTHING_RELEASED} {left()}")
    if not prerelease:
        raise ReleaseError(f"The directory shows build {build} as released already. This run released nothing "
                           "and changed nothing there.")
    say(f"Build {build} is the pre-release of version {options.plugin_version} at the directory.")

    # 5. Release. The call is made once. The directory checks the signature itself.
    body = {SIGNATURE_FIELD: base64.b64encode(signature).decode("ascii")}
    try:
        status, raw = directory.call(RELEASE_VERSION, names, body)
    except _Unreachable as error:
        raise ReleaseError(f"No answer came to the release of version {options.plugin_version} ({error}). Whether "
                           f"it was released is not known: look at the page of build {build} at the directory "
                           "before this is run again.") from None
    if status in (401, 403):
        raise refused_token(status, raw, f"{NOTHING_RELEASED} Build {build} is finished at the directory "
                                         "and can be released there by hand.")
    if not 200 <= status < 300:
        raise ReleaseError(f"The directory refused to release version {options.plugin_version} "
                           f"({answered(status, raw)}). {NOTHING_RELEASED} Build {build} is finished there. "
                           "The directory checks the signature with the key saved in the "
                           "account, over its own manifest hash. If it built something else than this run did, "
                           "or works out the hash in another way than scripts/plugin-manifest-hash.py, the two "
                           "hashes differ and the signature is refused. docs/releasing.md, \"If the directory "
                           "refuses the signature\", says how to compare them.")
    say(f"The directory released version {options.plugin_version}: build {build}, commit {options.commit}.")
    return build


def _parser():
    parser = argparse.ArgumentParser(
        prog="plugin-directory-release.py", allow_abbrev=False,
        description="Builds and releases one version of the plugin at BTCPay Server's plugin directory. "
                    f"The token is read from the environment variable {TOKEN_VARIABLE}.")
    parser.add_argument("--server", required=True, help="the directory's address, such as https://host")
    parser.add_argument("--slug", required=True, help="the slug of the plugin's entry at the directory")
    parser.add_argument("--repository", required=True, help="the https address of the plugin's git repository")
    parser.add_argument("--ref", required=True, help="the branch or tag the directory is to build")
    parser.add_argument("--commit", required=True, help="the commit the signature was made for, in full")
    parser.add_argument("--plugin-directory", required=True, help="the folder of the plugin's project")
    parser.add_argument("--build-configuration", required=True, help="the dotnet build configuration")
    parser.add_argument("--plugin-version", required=True, help="the version that is released")
    parser.add_argument("--signature", required=True, help="the detached signature of the manifest hash")
    parser.add_argument("--wait-seconds", type=float, default=1800.0, help="the longest wait for the build")
    parser.add_argument("--poll-seconds", type=float, default=15.0, help="the time between two looks at the build")
    return parser


def _check(options):
    """Refuses arguments the directory could not use, before anything is sent."""
    def plain(value):
        return bool(value) and len(value) <= 200 and all(" " < c <= "~" for c in value)

    if not SLUG.fullmatch(options.slug):
        raise ReleaseError("--slug is not a slug of the directory: 4 to 30 lower-case letters, digits and dashes, "
                           "a letter first and no dash last.")
    if not (plain(options.repository) and options.repository.startswith("https://")):
        raise ReleaseError("--repository must be an https address of 200 characters at most.")
    if not plain(options.ref) or options.ref.startswith("-"):
        raise ReleaseError("--ref must name a branch or a tag.")
    if not COMMIT.fullmatch(options.commit):
        raise ReleaseError("--commit must be a whole commit id in lower-case hex.")
    folder = options.plugin_directory
    if not plain(folder) or folder.startswith("/") or ".." in folder.split("/"):
        raise ReleaseError("--plugin-directory must be a folder inside the repository.")
    if not BUILD_CONFIGURATION.fullmatch(options.build_configuration):
        raise ReleaseError("--build-configuration must be a plain name such as Release.")
    if not VERSION.fullmatch(options.plugin_version):
        raise ReleaseError("--plugin-version must be one to four numbers separated by dots.")
    if not 0 < options.poll_seconds <= options.wait_seconds <= 6 * 3600:
        raise ReleaseError("--wait-seconds must be six hours at most, and --poll-seconds between 0 and the wait.")


def _token(environment):
    token = environment.get(TOKEN_VARIABLE, "").strip()
    if not token:
        raise ReleaseError(f"The environment holds no {TOKEN_VARIABLE}. Nothing was started at the directory.")
    if any(not ("!" <= c <= "~") for c in token):
        raise ReleaseError(f"{TOKEN_VARIABLE} holds a space, a line break or another character a token cannot "
                           "have. Nothing was started at the directory.")
    return token


def _signature(path):
    with open(path, "rb") as file:
        signature = file.read(MAX_SIGNATURE_BYTES + 1)
    if not signature.strip():
        raise ReleaseError(f"The signature file {path} is empty. Nothing was started at the directory.")
    if len(signature) > MAX_SIGNATURE_BYTES:
        raise ReleaseError(f"The signature file {path} is larger than a detached signature. "
                           "Nothing was started at the directory.")
    if b"PRIVATE KEY" in signature:
        raise ReleaseError(f"The file {path} holds a private key and not a signature. It was not sent, and "
                           "nothing was started at the directory.")
    return signature


def main(arguments, environment, say):
    if arguments == ["--self-test"]:
        self_test()
        say("ok")
        return 0
    options = _parser().parse_args(arguments)
    _check(options)
    token = _token(environment)
    signature = _signature(options.signature)
    build = release(options, signature, token, say)
    summary = environment.get("GITHUB_STEP_SUMMARY")
    if summary:
        # On GitHub the run's page shows what was released, next to the summaries of the other jobs.
        with open(summary, "a", encoding="utf-8") as file:
            file.write("### Released at the plugin directory\n\n| | |\n| --- | --- |\n"
                       f"| Version | `{options.plugin_version}` |\n| Commit | `{options.commit}` |\n"
                       f"| Build at the directory | `{build}` |\n")
    return 0


def _command_line(arguments, environment, out, err):
    """Runs the script and turns an error into one message and the exit code 1."""
    def say(line):
        out.write(line + "\n")
        out.flush()

    try:
        return main(arguments, environment, say)
    except (ReleaseError, OSError) as error:
        # The message is cleared of the token once more, whatever built it.
        message = _shown(error, environment.get(TOKEN_VARIABLE, "").strip(), 2000)
        err.write(f"plugin-directory-release: {message}\n")
        err.flush()
        if environment.get("GITHUB_ACTIONS") == "true":
            # The same line as an annotation, so that the run's page says why the job stopped.
            say("::error title=Plugin directory::" + message.replace("%", "%25"))
        return 1


# The self-test. Its values belong to no real plugin, repository or account.
_TEST = {
    "token": "self-test-token",
    "slug": "example-plugin",
    "version": "1.2.3",
    "build": "7",
    "commit": "0123456789abcdef0123456789abcdef01234567",
    "repository": "https://git.example/owner/plugin",
    "ref": "v1.2.3",
    "plugin_directory": "src/Example.Plugin",
    "build_configuration": "Release",
}


def _plan(signature_file):
    """What the stand-in directory expects and answers when everything goes well."""
    with open(signature_file, "rb") as file:
        signature = base64.b64encode(file.read()).decode("ascii")
    start_answer = {}
    _put(start_answer, ANSWER_BUILD_NUMBER, int(_TEST["build"]))
    return {
        "token": _TEST["token"],
        "slug": _TEST["slug"],
        "version": _TEST["version"],
        "build": _TEST["build"],
        "commit": _TEST["commit"],
        "built_version": _TEST["version"] + ".0",
        "published": True,
        "prerelease": True,
        "signature": signature,
        "refuse_signature": False,
        "states": [STATES_GOING_ON[0], STATES_GOING_ON[-1], STATES_FINISHED[0]],
        "start_answer": start_answer,
        "build_request": {
            FIELD_REPOSITORY: _TEST["repository"],
            FIELD_REF: _TEST["ref"],
            FIELD_PLUGIN_DIRECTORY: _TEST["plugin_directory"],
            FIELD_BUILD_CONFIGURATION: _TEST["build_configuration"],
        },
        "calls": [],
        "reads": 0,
    }


def _calls(plan):
    """The three calls as the stand-in directory sees them: method and path."""
    names = {"slug": plan["slug"], "build": plan["build"], "version": plan["version"]}
    return tuple((call[0], call[1].format(**names)) for call in (START_BUILD, READ_BUILD, RELEASE_VERSION))


def _fake_directory(plan):
    """Starts the stand-in directory of the self-test on a free port of 127.0.0.1.

    It answers the three calls in the form the block at the top of this file assumes, and writes down
    every call it gets. Returns the server and its thread.
    """
    start, read, released = _calls(plan)

    class Handler(http.server.BaseHTTPRequestHandler):
        def log_message(self, *arguments):
            pass

        def answer(self, status, value):
            body = json.dumps(value).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def one_call(self):
            body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
            call = (self.command, self.path)
            plan["calls"].append(call)
            if self.headers.get(TOKEN_HEADER) != f"{TOKEN_SCHEME} {plan['token']}":
                self.answer(401, {"message": "This token is not known."})
            elif call == start:
                if plan.get("redirect_start"):
                    # A directory that sends the caller elsewhere. The script must not go there:
                    # the token would go along.
                    self.send_response(302)
                    self.send_header("Location", "/elsewhere")
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                elif json.loads(body) == plan["build_request"]:
                    self.answer(200, plan["start_answer"])
                else:
                    self.answer(400, {"message": "This is not the build that was expected."})
            elif call == read and plan.get("busy"):
                self.answer(503, {"message": "The directory is busy."})
            elif call == read:
                state = plan["states"][min(plan["reads"], len(plan["states"]) - 1)]
                plan["reads"] += 1
                build = {}
                _put(build, ANSWER_STATE, state)
                if plan["commit"]:
                    _put(build, ANSWER_COMMIT, plan["commit"])
                if state in STATES_FINISHED:
                    if plan["built_version"]:
                        _put(build, ANSWER_VERSION, plan["built_version"])
                    if plan["published"] is not None:
                        _put(build, ANSWER_PUBLISHED, plan["published"])
                        _put(build, ANSWER_PRERELEASE, plan["prerelease"])
                if state in STATES_FAILED:
                    _put(build, ANSWER_ERROR, "The project file could not be read.")
                self.answer(200, build)
            elif call == released:
                if plan["refuse_signature"] or json.loads(body).get(SIGNATURE_FIELD) != plan["signature"]:
                    # A real directory does not repeat the token. The stand-in does, so that the
                    # self-test sees the token being taken out of what is printed.
                    self.answer(400, {"message": f"Signature verification failed ({plan['token']})"})
                else:
                    self.answer(200, {})
            else:
                self.answer(404, {"message": "No such page."})

        do_GET = do_POST = one_call

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True)
    thread.start()
    return server, thread


def _scenario(signature_file, changes, token=_TEST["token"], server=None, wait="5", poll="0.01"):
    """Runs the command line once against a new stand-in directory.

    Returns the exit code, everything that was printed and the calls the stand-in got.
    """
    plan = _plan(signature_file)
    plan.update(changes)
    directory, thread = _fake_directory(plan)
    try:
        arguments = [
            "--server", server or f"http://127.0.0.1:{directory.server_address[1]}",
            "--slug", _TEST["slug"],
            "--repository", _TEST["repository"],
            "--ref", _TEST["ref"],
            "--commit", _TEST["commit"],
            "--plugin-directory", _TEST["plugin_directory"],
            "--build-configuration", _TEST["build_configuration"],
            "--plugin-version", _TEST["version"],
            "--signature", signature_file,
            "--wait-seconds", wait,
            "--poll-seconds", poll,
        ]
        printed = io.StringIO()
        code = _command_line(arguments, {} if token is None else {TOKEN_VARIABLE: token}, printed, printed)
    finally:
        directory.shutdown()
        directory.server_close()
        thread.join()
    return code, printed.getvalue(), plan["calls"]


def _cases():
    """Each way a release can go: what the stand-in does differently, how the script is run differently,
    the exit code, a part of what must be printed, and whether the release call is made."""
    going_on, failed = STATES_GOING_ON[0], STATES_FAILED[0]
    return (
        ("a good release", {}, {}, 0, f"released version {_TEST['version']}: build {_TEST['build']}", True),
        ("a missing token", {}, {"token": None}, 1, f"holds no {TOKEN_VARIABLE}", False),
        ("a refused token", {}, {"token": "another-token"}, 1, "refused the token", False),
        ("a build that fails", {"states": [going_on, failed]}, {}, 1, f"ended as '{failed}'", False),
        ("a wait that runs out", {"states": [going_on]}, {"wait": "0.2", "poll": "0.05"}, 1,
         "did not finish within", False),
        ("a release refused for its signature", {"refuse_signature": True}, {}, 1,
         "Signature verification failed", True),
        ("a build of another commit", {"commit": "f" * 40}, {}, 1, "The directory built commit", False),
        ("a build whose commit is named in part", {"commit": _TEST["commit"][:12]}, {}, 1,
         "does not say which commit was built", False),
        ("a build whose commit is not named", {"commit": ""}, {}, 1, "does not name the commit", False),
        ("a build of another version", {"built_version": "1.2.4"}, {}, 1, "The directory built version", False),
        ("a build whose version is not named", {"built_version": ""}, {}, 1, "does not name the version", False),
        ("a build that did not become its version's build", {"published": False}, {}, 1,
         "did not make it the build of version", False),
        ("a build that does not say whose build it is", {"published": None}, {}, 1,
         "does not say whether", False),
        ("a build that is released already", {"prerelease": False}, {}, 1, "as released already", False),
        ("a state that is not known", {"states": [going_on, "on-hold"]}, {}, 1, "does not know", False),
        ("a start that names no build", {"start_answer": {"done": True}}, {}, 1,
         "does not name the new build", False),
        ("an address without TLS", {}, {"server": "http://directory.invalid"}, 1,
         "must be an https address", False),
        ("a directory that sends the call elsewhere", {"redirect_start": True}, {}, 1,
         "did not start the build (HTTP 302", False),
        ("a directory that cannot be read", {"busy": True}, {}, 1,
         f"could not be read {MAX_FAILED_READS + 1} times in a row", False),
    )


def self_test():
    """Runs the command line against a stand-in directory on 127.0.0.1, once for each way a release can go."""
    def expect(condition, what):
        if not condition:
            raise ReleaseError(f"Self-test failed: {what}.")

    with tempfile.TemporaryDirectory() as folder:
        signature_file = os.path.join(folder, "manifest-1a2b3c4.txt.asc")
        with open(signature_file, "wb") as file:
            file.write(b"-----BEGIN PGP SIGNATURE-----\n\nc2VsZi10ZXN0\n-----END PGP SIGNATURE-----\n")
        start, read, released = _calls(_plan(signature_file))
        results = {}
        for what, changes, run, code, words, release_called in _cases():
            got, printed, calls = _scenario(signature_file, changes, **run)
            expect(got == code, f"{what} ended with the exit code {got}, not {code}: {printed!r}")
            expect(words in printed, f"{what} did not say '{words}': {printed!r}")
            expect((released in calls) == release_called,
                   f"{what} {'made no' if release_called else 'made a'} release call")
            for token in (_TEST["token"], run.get("token")):
                expect(not token or token not in printed, f"{what} printed the token")
            results[what] = (printed, calls)

        expect(results["a good release"][1] == [start, read, read, read, released],
               "a good release did not make the expected calls")
        expect(results["a missing token"][1] == [], "a call was made without a token")
        expect(results["a refused token"][1] == [start], "calls went on after the token was refused")
        printed, calls = results["a release refused for its signature"]
        expect(calls.count(released) == 1, "a refused release was tried again")
        expect("[token]" in printed, "the token was not taken out of the directory's text")
        expect("manifest hash" in printed, "a refused signature did not explain the manifest hash")


if __name__ == "__main__":
    sys.exit(_command_line(sys.argv[1:], os.environ, sys.stdout, sys.stderr))
