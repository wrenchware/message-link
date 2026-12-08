#!/usr/bin/env python3
# Copyright (c) 2026 Wrenchware. MIT License; see LICENSE.
"""Sets up Message Link reports for one Hermes profile, or adds Hermes profiles to Message Link, where Hermes runs.

Run by the command the Message Link server's page shows (through install.sh on Linux and macOS, or directly on
Windows), with the Python Hermes itself uses:

    MLSETUP=<setup code> python3 -I install.py [--hermes <path>] [--no-shared-network] [--container] <profile> <sha256> <address>...
    MLSETUP=<setup code> python3 -I install.py [--hermes <path>] [--no-shared-network] [--container]
        --add [--reach <host:port>]... [--published <port>] [--choice <answer>] <sha256> <address>...

``<sha256>`` is the SHA-256 of the server's certificate, which every connection pins before it sends a byte, and each
``<address>`` (host:port) is one the server may be reached at. The setup code is read from the environment only, so it
never shows in a process list, and works once.

What it does, in order, stopping at the first problem:

1. Checks the profile's folder and its ``config.yaml`` can be changed safely. Nothing has changed yet.
2. Tries each address (the one the profile's current code names first) until the server answers from one.
3. Makes the profile's report token here and sends the server only its hash, with the address that worked. The token
   never travels; the setup code is then used up.
4. Puts ml-report, its skill and the messagelink plugin in the profile, sets the code in its ``.env`` (as
   ``MESSAGELINK_CODE`` for the plugin and ``MESSAGE_LINK_REPORTS`` for commands), enables the plugin, lets commands
   see the code and turns Hermes's restart notices off for Message Link in
   ``config.yaml`` (keeping its comments), then checks the new code once.
5. Restarts Hermes's gateway, which commands need before they see the code, unless a chat or job is running in it.

With --add (add assistants in one command) it names no profile: it lists the profiles Hermes serves here (its home and
every folder under profiles/) that the server doesn't have yet, adds the one left without asking, or asks which ones
(numbers, or all). Before step 3 it gives each chosen profile an API key when it has none Hermes can use (one it has is
kept), checks the keys with Hermes's API server here, and sends them with the setup code; the server adds the profiles
once Hermes takes every key at an address the server reaches, and otherwise changes nothing. When Hermes runs outside a
container and its API server listens on this computer only, it sets API_SERVER_HOST=0.0.0.0 in Hermes's .env and
restarts Hermes first. Steps 4 and 5 then run for each profile, with one restart at the end. Run from standard input
(install.sh), it can't ask: it lists the profiles and exits 3, and install.sh asks in the terminal and runs it again
with --choice.

Running it again with a new setup code replaces the code and changes nothing else. Standard library only.
"""

import base64
import contextlib
import hashlib
import hmac
import http.client
import io
import json
import os
import re
import secrets
import socket
import ssl
import subprocess
import sys
import tempfile
import time
import urllib.parse
import zipfile

# The server puts the files in here, as a base64 zip, when it serves this installer; the command checks the whole.
BUNDLE = None

SETUP_ENV = "MLSETUP"
# The same code under two names. The plugin's manifest declares CODE_ENV as a password, so Hermes counts it as a
# platform secret and never passes it to commands (local_env_policy._home_adapter_secret_env, v0.23.1). Commands, and
# so ml-report, get COMMAND_ENV through terminal.env_passthrough instead.
CODE_ENV = "MESSAGELINK_CODE"
COMMAND_ENV = "MESSAGE_LINK_REPORTS"
PROBE_PATH = "/v1/reports/setup/probe"
REDEEM_PATH = "/v1/reports/setup/redeem"
CHECK_PATH = "/v1/reports/check"
REPORT_PATH = "/v1/reports"
PENDING = ".messagelink-setup"
TIMEOUT = 10.0

_SETUP = re.compile(r"mls1_[A-Za-z0-9_-]{43}")
_SHA256 = re.compile(r"[0-9a-f]{64}")
_PROFILE = re.compile(r"[a-z0-9][a-z0-9_-]{0,63}")
_NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")

# Where each file of the bundle goes in the profile's folder, and whether it is run directly.
PLACES = {
    "ml-report": ["scripts/ml-report"],
    "mlreport_client.py": ["scripts/mlreport_client.py", "plugins/messagelink/mlreport_client.py"],
    "SKILL.md": ["skills/message-link-reports/SKILL.md"],
    "plugin.yaml": ["plugins/messagelink/plugin.yaml"],
    "__init__.py": ["plugins/messagelink/__init__.py"],
    "adapter.py": ["plugins/messagelink/adapter.py"],
    "README.md": ["plugins/messagelink/README.md"],
    "LICENSE": ["plugins/messagelink/LICENSE"],
}
EXECUTABLE = {"ml-report"}


class Stop(Exception):
    """A problem to tell the person, in their words. ``exit_code`` 2 is something to fix in the setup; CHOOSE asks
    install.sh to ask which profiles, with nothing to print."""

    def __init__(self, message, exit_code=1):
        super().__init__(message)
        self.exit_code = exit_code


class Unsure(Stop):
    """The server's answer was lost: the setup may or may not have been taken, and the same command finishes it."""


class Refused(Stop):
    """The server answered that it added nothing (422): the next run of the command asks again."""


CHOOSE = 3
PROMPT = "Enter one or more numbers, or all: "


def say(line=""):
    sys.stdout.write(line + "\n")
    sys.stdout.flush()


# ---- Talking to the server ----


class Unreachable(Exception):
    pass


class OtherServer(Exception):
    pass


class NoAnswer(Exception):
    pass


def split_address(address):
    """(host, port) of a host:port the page wrote, or None when it isn't one."""
    if not isinstance(address, str) or not address or not address.isascii() or any(c in address for c in "/?#@ \t\\"):
        return None
    try:
        parts = urllib.parse.urlsplit("https://" + address)
        host, port = parts.hostname, parts.port
    except ValueError:
        return None
    if not host or not port or parts.netloc != address:
        return None
    return host, port


class _Pinned(http.client.HTTPSConnection):
    """HTTPS to exactly one certificate, compared before any request byte is written (as mlreport_client.py does)."""

    def __init__(self, host, port, pin):
        # Trust comes from the pin alone, so no store of authorities is loaded.
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.minimum_version = ssl.TLSVersion.TLSv1_2
        context.check_hostname = False
        context.verify_mode = ssl.CERT_NONE
        super().__init__(host, port, timeout=TIMEOUT, context=context)
        self._pin_context = context
        self._pin = pin

    def connect(self):
        try:
            raw = socket.create_connection((self.host, self.port), self.timeout)
        except OSError as error:
            raise Unreachable(_reason(error)) from None
        try:
            tls = self._pin_context.wrap_socket(raw, server_hostname=self.host)
        except (OSError, ssl.SSLError) as error:
            raw.close()
            raise Unreachable(_reason(error)) from None
        der = tls.getpeercert(binary_form=True)
        if not der or not hmac.compare_digest(hashlib.sha256(der).hexdigest(), self._pin):
            tls.close()
            raise OtherServer()
        self.sock = tls


def _reason(error):
    if isinstance(error, socket.timeout):
        return "timed out"
    if isinstance(error, ConnectionRefusedError):
        return "connection refused"
    if isinstance(error, socket.gaierror):
        return "unknown name"
    if isinstance(error, ssl.SSLError):
        return "secure connection failed"
    return error.strerror or type(error).__name__


def exchange(address, pin, secret, method, path, body=None, timeout=None):
    """One request on a fresh pinned connection: (status, headers, body). Never follows a redirect."""
    host, port = split_address(address)
    connection = _Pinned(host, port, pin)
    if timeout:
        connection.timeout = timeout
    headers = {"Host": address, "Authorization": "Bearer " + secret, "Connection": "close"}
    if body is not None:
        headers["Content-Type"] = "application/json"
    try:
        connection.connect()
        try:
            connection.request(method, path, body=body, headers=headers)
            response = connection.getresponse()
            return response.status, response, response.read(16 * 1024)
        except (OSError, http.client.HTTPException):
            raise NoAnswer() from None
    finally:
        connection.close()


# ---- The profile ----


def hermes_home():
    """Hermes's home as Hermes resolves it: HERMES_HOME, else ~/.hermes, or hermes in %LOCALAPPDATA% on Windows."""
    home = os.environ.get("HERMES_HOME", "").strip()
    if home:
        return os.path.expanduser(home)
    if os.name == "nt":
        base = os.environ.get("LOCALAPPDATA", "").strip() or os.path.join(os.path.expanduser("~"), "AppData", "Local")
        return os.path.join(base, "hermes")
    return os.path.join(os.path.expanduser("~"), ".hermes")


def profile_folder(profile):
    home = hermes_home()
    return home if profile == "default" else os.path.join(home, "profiles", profile)


def owner_check(folder):
    if not hasattr(os, "geteuid"):
        return
    owner = os.stat(folder).st_uid
    if owner != os.geteuid():
        raise Stop("The profile's folder belongs to another user (id %d). Run this as that user." % owner, 2)


def plain_file(path):
    """A file this setup rewrites must be a plain file or not there yet: rewriting a link would replace it with a file."""
    if os.path.islink(path) or (os.path.lexists(path) and not os.path.isfile(path)):
        raise Stop("%s is a link or not a plain file, so nothing was changed. Make it a plain file, then run the command "
                   "again." % os.path.basename(path), 2)


def read_text(path):
    try:
        with open(path, "rb") as file:
            data = file.read()
    except FileNotFoundError:
        return None
    try:
        return data.decode("utf-8")
    except UnicodeDecodeError:
        raise Stop("%s isn't UTF-8 text, so it wasn't changed." % os.path.basename(path), 2) from None


def write_atomic(path, data, mode):
    """Writes the whole file or nothing: a temporary file beside it (private from the start), flushed to disk, then
    renamed over it."""
    folder = os.path.dirname(path)
    os.makedirs(folder, exist_ok=True)
    handle, temporary = tempfile.mkstemp(prefix="." + os.path.basename(path) + ".", suffix=".tmp", dir=folder)
    try:
        with os.fdopen(handle, "wb") as file:
            file.write(data)
            file.flush()
            os.fsync(file.fileno())
        os.chmod(temporary, mode)
        os.replace(temporary, path)
    except BaseException:
        try:
            os.unlink(temporary)
        except OSError:
            pass
        raise


def mode_of(path, default):
    try:
        return os.stat(path).st_mode & 0o7777
    except FileNotFoundError:
        return default


def private_mode(path):
    """The mode .env keeps, without anything for other users: it holds the profile's code."""
    return mode_of(path, 0o600) & 0o700 | 0o600


# A dotenv assignment, as python-dotenv (Hermes's reader) takes it: optional export, a name, =, the value.
_ASSIGN = re.compile(r"[ \t]*(?:export[ \t]+)?([A-Za-z_][A-Za-z0-9_.]*)[ \t]*=[ \t]*(.*)$")
OURS = (CODE_ENV, COMMAND_ENV)


def _closes(text, quote, start):
    """Whether a quoted value ends on this line, as python-dotenv reads it ('((?:\\\\.|[^'\\\\])*)' and the same for
    double quotes): in either kind, a backslash takes the next character into the value."""
    index = start
    while index < len(text):
        if text[index] == "\\":
            index += 2
            continue
        if text[index] == quote:
            return True
        index += 1
    return False


def env_lines(text):
    """[(line, name or None, opens)] for .env: the name a line assigns, or None for any other line, including the
    inside of a quoted value that runs over several lines, which is never taken for an assignment."""
    lines = []
    quote = None
    for line in (text or "").splitlines():
        if quote:
            lines.append((line, None, False))
            if _closes(line, quote, 0):
                quote = None
            continue
        match = _ASSIGN.match(line)
        if not match or line.lstrip().startswith("#"):
            lines.append((line, None, False))
            continue
        value = match.group(2)
        opens = value[:1] in ("'", '"') and not _closes(value, value[0], 1)
        if opens:
            quote = value[0]
        lines.append((line, match.group(1), opens))
    if quote:
        raise Stop(".env has a quoted value that isn't closed, so nothing was changed.", 2)
    for _, name, opens in lines:
        if (name in OURS or name == KEY_ENV) and opens:
            raise Stop(".env has a %s value over several lines, so nothing was changed. Remove it, then run the "
                       "command again." % name, 2)
    return lines


def env_code(text):
    """The connection code the profile's .env holds now (the plugin's name first), or None."""
    found = {}
    for line, name, _ in env_lines(text):
        if name in OURS:
            value = _ASSIGN.match(line).group(2).strip()
            if len(value) >= 2 and value[0] == value[-1] and value[0] in "'\"":
                value = value[1:-1]
            found[name] = value
    return found.get(CODE_ENV) or found.get(COMMAND_ENV)


def code_address(code):
    """The host:port a connection code names, or None."""
    if not code or not code.startswith("mlrc1."):
        return None
    payload = code[len("mlrc1."):]
    try:
        data = json.loads(base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4)).decode("utf-8"))
        parts = urllib.parse.urlsplit(data["url"])
    except (ValueError, KeyError, TypeError, AttributeError):
        return None
    return parts.netloc if parts.scheme == "https" and parts.path == REPORT_PATH and split_address(parts.netloc) else None


def env_with_code(text, code):
    """.env with this code under both names, every other byte of every other line as it was."""
    newline = "\r\n" if text and "\r\n" in text else "\n"
    lines = [line for line, name, _ in env_lines(text) if name not in OURS]
    while lines and not lines[-1].strip():
        lines.pop()
    lines += ["%s=%s" % (name, code) for name in OURS]
    return newline.join(lines) + newline


def build_code(address, pin, token):
    data = json.dumps({"v": 1, "url": "https://%s%s" % (address, REPORT_PATH), "sha256": pin, "token": token},
                      separators=(",", ":")).encode("utf-8")
    return "mlrc1." + base64.urlsafe_b64encode(data).decode("ascii").rstrip("=")


_ESCAPES = {"\\": "\\", "'": "'", '"': '"', "a": "\a", "b": "\b", "f": "\f", "n": "\n", "r": "\r", "t": "\t", "v": "\v"}


def env_value(text, name):
    """The value .env gives ``name`` (the last assignment, as python-dotenv takes it), or None."""
    found = None
    for line, assigned, _ in env_lines(text):
        if assigned == name:
            value = _ASSIGN.match(line).group(2)
            quoted = re.match(r"""'((?:\\.|[^'\\])*)'|"((?:\\.|[^"\\])*)\"""", value)
            if quoted:
                # A quoted value ends at its closing quote; whatever follows is a comment. Its escapes are decoded as
                # python-dotenv decodes them: \\ and \' in single quotes, those and \" \a \b \f \n \r \t \v in double.
                if quoted.group(1) is not None:
                    value = re.sub(r"\\([\\'])", r"\1", quoted.group(1))
                else:
                    value = re.sub(r"\\([\\'\"abfnrtv])", lambda m: _ESCAPES[m.group(1)], quoted.group(2))
            else:
                # Unquoted: a # after whitespace starts a comment, a tab before it too.
                value = re.sub(r"\s+#.*", "", value).strip()
            found = value
    return found


def env_with(text, name, value):
    """.env with ``name`` set to ``value`` once, every other line as it was."""
    newline = "\r\n" if text and "\r\n" in text else "\n"
    lines = [line for line, assigned, _ in env_lines(text) if assigned != name]
    while lines and not lines[-1].strip():
        lines.pop()
    lines.append("%s=%s" % (name, value))
    return newline.join(lines) + newline


# ---- Adding an assistant: the profile's API key ----
#
# Read in Hermes v0.23.1's source: a named profile's /p/<profile>/ key is API_SERVER_KEY from that profile's
# own .env, read again on every request, never the process environment; the default profile's key is read once when the
# gateway starts, from $HERMES_HOME/.env over the environment. A key Hermes can use has 16 characters or more and isn't a
# placeholder (has_usable_secret). API_SERVER_HOST and API_SERVER_PORT are Hermes-wide: the environment, over which the
# default profile's .env wins when the gateway starts. The API server runs only while the default profile has a usable key.

KEY_ENV = "API_SERVER_KEY"
DEFAULT_API_PORT = 8642
_PLACEHOLDERS = {"*", "**", "***", "changeme", "your_api_key", "your_api_key_here", "your-api-key", "placeholder", "example",
                 "dummy", "null", "none"}


def usable_key(key):
    """Whether Hermes would take this key (has_usable_secret, min_length=16). Whether it can travel to Message Link is
    sendable_key's question: a key Hermes takes is never replaced, since other clients may use it."""
    if not key:
        return False
    key = key.strip()
    if len(key) < 16 or key.lower() in _PLACEHOLDERS:
        return False
    if re.fullmatch(r"your_.*_here", key.lower()) or re.fullmatch(r"(sk-|ghp_|hf_)x+", key.lower()):
        return False
    return set(re.sub(r"[\s_-]", "", key.lower())) != {"x"}


def sendable_key(key):
    """Whether Message Link can send this key as a bearer token: printable ASCII with no spaces, at most 512 characters."""
    return 0 < len(key) <= 512 and all("!" <= c <= "~" for c in key)


def hermes_wide(name):
    """A Hermes-wide setting as the running gateway took it: the default profile's .env over the environment."""
    value = env_value(read_text(os.path.join(hermes_home(), ".env")), name)
    return (value if value is not None else os.environ.get(name, "")).strip()


def api_listen():
    """(host to connect to here, port, whether it listens on this computer only)."""
    port = hermes_wide("API_SERVER_PORT")
    port = int(port) if port.isdigit() and 0 < int(port) < 65536 else DEFAULT_API_PORT
    host = hermes_wide("API_SERVER_HOST") or "127.0.0.1"
    loopback = host.lower() in ("127.0.0.1", "localhost", "::1")
    connect = "127.0.0.1" if host in ("0.0.0.0", "::", "") or loopback else host.strip("[]")
    return connect, port, loopback


def api_route(profile, path):
    return ("" if profile == "default" else "/p/%s" % profile) + "/v1/" + path


def ask_api(host, port, profile, key):
    """Hermes's answer to the profile's /v1/models with this key, as an HTTP status, or None when nothing answers."""
    connection = http.client.HTTPConnection(host, port, timeout=TIMEOUT)
    try:
        connection.request("GET", api_route(profile, "models"), headers={"Authorization": "Bearer " + key, "Connection": "close"})
        response = connection.getresponse()
        response.read(16 * 1024)
        return response.status
    except (OSError, http.client.HTTPException):
        return None
    finally:
        connection.close()


def profile_key(profile, env_text):
    """The profile's key as Hermes reads it: its own .env, and for the default profile the environment too."""
    key = env_value(env_text, KEY_ENV)
    if key is None and profile == "default":
        key = os.environ.get(KEY_ENV)
    return (key or "").strip()


def wait_for_api(host, port, profile, key, seconds):
    """Asks every few seconds until Hermes answers something other than nothing (or, for a named profile, 404, while
    Hermes picks up a profile made since it started), for up to ``seconds``; the last answer."""
    deadline = time.monotonic() + seconds
    while True:
        status = ask_api(host, port, profile, key)
        if status not in (None, 404) or time.monotonic() >= deadline:
            return status
        time.sleep(3)


def plan_key(profile, env_path):
    """The profile's API key when Hermes can use it (kept: other clients of the profile keep working), or None when it
    gets a new one. Nothing is written: it stops first when Message Link can't send the key it has, or when Hermes runs
    with a default key this command can't see."""
    host, port, _ = api_listen()
    key = profile_key(profile, read_text(env_path))
    if usable_key(key) and not sendable_key(key):
        # Hermes takes it, so other clients may use it: never replaced, and nothing is changed.
        raise Stop("The API key of %s has spaces or other characters Message Link can't send. Change it in the "
                   "profile's .env to letters, digits and punctuation only (16 or more), update any other app that uses "
                   "it, then run the command again." % profile, 2)
    if usable_key(key):
        return key
    if profile == "default" and ask_api(host, port, profile, "") is not None:
        # Hermes's API server runs, so the default profile has a key, one this command can't see (from the environment of
        # the service that starts Hermes, say). A new one in .env would win over it at the next start and break whatever uses it.
        raise Stop("Hermes's API server is running with an API key this command can't see. Put that key in Hermes's own "
                   ".env file (%s) as API_SERVER_KEY, then run the command again." % os.path.join(hermes_home(), ".env"), 2)
    return None


def write_key(profile, env_path, planned):
    """The profile's key: the one planned, or a new one written to its .env; and whether it is new."""
    if planned:
        say("%s: it already has an API key; it is kept." % profile)
        return planned, False
    if profile_key(profile, read_text(env_path)):
        say("%s: its API key is one Hermes can't use (it needs 16 characters or more), so it gets a new one." % profile)
    key = secrets.token_hex(32)
    write_atomic(env_path, env_with(read_text(env_path), KEY_ENV, key).encode("utf-8"), private_mode(env_path))
    say("%s: .env: %s set to a new key." % (profile, KEY_ENV))
    return key, True


HOST_ENV = "API_SERVER_HOST"


def open_listen(local_server, container):
    """Whether this run set API_SERVER_HOST=0.0.0.0 in Hermes's own .env, because Hermes's API server listens on this
    computer only and Message Link's server is elsewhere. Only outside a container: in one, the listen address belongs to
    the container's settings, so it stops, with nothing changed, saying what to change there. Hermes reads it when it
    starts, its .env over the environment."""
    _, _, loopback = api_listen()
    if not loopback or local_server:
        return False
    if container:
        # Hermes's own .env wins over the container's settings, so the fix goes where the setting is.
        if env_value(read_text(os.path.join(hermes_home(), ".env")), HOST_ENV) is not None:
            raise Stop("Hermes's API server only listens inside its container, so Message Link can't reach it. Set "
                       "API_SERVER_HOST=0.0.0.0 in Hermes's .env (%s in the container), restart the container, then run "
                       "the command again." % os.path.join(hermes_home(), ".env"), 2)
        raise Stop("Hermes's API server only listens inside its container, so Message Link can't reach it. Set "
                   "API_SERVER_HOST=0.0.0.0 in the container's settings, restart the container, then run the command "
                   "again.", 2)
    path = os.path.join(hermes_home(), ".env")
    plain_file(path)
    write_atomic(path, env_with(read_text(path), HOST_ENV, "0.0.0.0").encode("utf-8"), private_mode(path))
    say("Hermes's API server listened on this computer only. Hermes's .env: %s set to 0.0.0.0, so Message Link's "
        "server can reach it from your network." % HOST_ENV)
    return True


def check_keys(keys, made, hermes, opened):
    """Checks each profile's key with Hermes on this computer, restarting Hermes once first when it must: for a listen
    address this run set, or for the default profile's key, which Hermes reads when it starts (without a usable one the
    API server doesn't run at all). Stops with what to change when Hermes's API server can't be reached or won't take a
    key; Hermes's API port."""
    host, port, _ = api_listen()
    status = {profile: ask_api(host, port, profile, key) for profile, key in keys.items()}
    key_restart = "default" in keys and (made["default"] or status["default"] == 401)
    restarted = False
    if opened or key_restart:
        say("Restarting Hermes so its API server %s." % " and ".join(
            ([HOST_ENV + " takes effect"] if opened else []) + (["uses the default profile's key"] if key_restart else [])))
        if not restart_hermes(hermes):
            raise Stop("%s, but Hermes needs a restart to use %s. Restart Hermes when nothing is running in it, or "
                       "restart its container, then run the command again." % (
                           "The key and API_SERVER_HOST are in place" if opened and key_restart
                           else "API_SERVER_HOST is set" if opened else "The key is in place", "them" if opened and key_restart else "it"), 2)
        restarted = True
    for profile, key in keys.items():
        answer = status[profile]
        if restarted:
            answer = wait_for_api(host, port, profile, key, 90)
        elif answer == 404:
            # A profile made since Hermes started is picked up within about 30 seconds.
            answer = wait_for_api(host, port, profile, key, 40)
        if answer is None:
            if profile == "default" or restarted:
                raise Stop("Hermes's API server isn't answering on port %d here. Check Hermes's log for why it didn't "
                           "start, then run the command again." % port, 2)
            raise Stop("Hermes's API server isn't answering on port %d here. Check that Hermes is running and that its "
                       "API server is on: it starts only when Hermes's own .env (%s) has an API_SERVER_KEY, which adding "
                       "the profile named default sets up. Then run the command again." % (port, os.path.join(hermes_home(), ".env")), 2)
        if answer == 404:
            raise Stop("Hermes doesn't serve the profile %s through its API server yet. Restart Hermes, then run the "
                       "command again. A profile set to run its own gateway (gateway.standalone) can't be added." % profile, 2)
        if answer in (401, 403):
            raise Stop("Hermes refused the API key of %s. If the profile's API key comes from somewhere other than its "
                       ".env file, remove it there, then run the command again." % profile, 2)
        if answer != 200:
            raise Stop("Hermes's API server answered %d. Run the command again in a minute." % answer)
        say("%s: Hermes's API server took the key." % profile)
    return port


# ---- config.yaml, edited as text so its comments and layout stay ----


class Ambiguous(Exception):
    pass


_KEY = re.compile(r"([A-Za-z_][A-Za-z0-9_.-]*)[ \t]*:(?:[ \t]+(.*)|)$")
_ITEM = re.compile(r"(\s*)-[ \t]+(.*)$")
_FALSE_WORDS = {"false", "False", "FALSE", "no", "No", "NO", "off", "Off", "OFF"}
_BOOL_WORDS = _FALSE_WORDS | {"true", "True", "TRUE", "yes", "Yes", "YES", "on", "On", "ON"}


def _content(line):
    stripped = line.strip()
    return bool(stripped) and not stripped.startswith("#")


def _indent(line):
    return len(line) - len(line.lstrip(" "))


def _value_and_comment(rest):
    """A plain value and its trailing comment (with the space before it), as written. A # starts a comment only outside
    quotes and after a space, as YAML reads it."""
    rest = rest or ""
    quote = None
    for index, character in enumerate(rest):
        if quote:
            if character == quote:
                quote = None
        elif character in "'\"":
            quote = character
        elif character == "#" and (index == 0 or rest[index - 1] in " 	"):
            start = index
            while start > 0 and rest[start - 1] in " 	":
                start -= 1
            return rest[:start].strip(), " " + rest[index:] if start == index else rest[start:]
    return rest.strip(), ""


def _scalar_name(value):
    """An environment variable's name written as a plain or simply quoted scalar, or None."""
    if len(value) >= 2 and value[0] == value[-1] and value[0] in "'\"":
        value = value[1:-1]
    return value if _NAME.fullmatch(value) else None


def _one_line(rest, where):
    """A value must end on its own line: a quoted or flow value running onto the next lines could hold text that reads
    as a key."""
    value, _ = _value_and_comment(rest)
    if value[:1] in ("'", '"') and not (len(value) >= 2 and value.endswith(value[0])):
        raise Ambiguous("a value under %s runs over several lines" % where)
    if value[:1] in ("[", "{") and not value.endswith("]" if value[0] == "[" else "}"):
        raise Ambiguous("a value under %s runs over several lines" % where)


def _top_level(lines):
    """{key: line index} of the top-level mapping, refusing what a text edit can't read with certainty."""
    keys = {}
    seen_content = False
    for index, line in enumerate(lines):
        indentation = line[:len(line) - len(line.lstrip(" \t"))]
        if "\t" in indentation and _content(line):
            raise Ambiguous("it uses tabs for indentation")
        if not _content(line):
            continue
        stripped = line.rstrip()
        if stripped.startswith("%"):
            raise Ambiguous("it has a YAML directive")
        if re.fullmatch(r"(---|\.\.\.)(\s+#.*)?", stripped) or stripped.startswith("--- "):
            if seen_content or stripped.startswith("..."):
                raise Ambiguous("it holds more than one YAML document")
            seen_content = True
            continue
        seen_content = True
        if _indent(line) == 0:
            match = _KEY.fullmatch(stripped)
            if not match:
                raise Ambiguous("a top-level line isn't a plain key (line %d)" % (index + 1))
            if match.group(1) in keys:
                raise Ambiguous("the key %s appears twice at the top level" % match.group(1))
            _one_line(match.group(2), "the top level")
            keys[match.group(1)] = index
    return keys


def _block_end(lines, start):
    """The index after the last content line of the block that starts at ``start``."""
    end = start + 1
    for index in range(start + 1, len(lines)):
        if _content(lines[index]):
            if _indent(lines[index]) == 0:
                break
            end = index + 1
    return end


def _children(lines, start, end, parent):
    """(child indent or None, {child key: index}) of a block mapping, refusing anything else at the child level."""
    indent = None
    keys = {}
    empty_value = False
    for index in range(start + 1, end):
        line = lines[index]
        if not _content(line):
            continue
        if indent is None:
            indent = _indent(line)
        if _indent(line) < indent:
            raise Ambiguous("%s's lines aren't evenly indented" % parent)
        if _indent(line) == indent:
            # A list may sit at its key's own indentation ("key:" then "- item"): its items belong to that key.
            if line.lstrip().startswith("- ") and empty_value:
                continue
            match = _KEY.fullmatch(line.strip())
            if not match:
                raise Ambiguous("%s holds something other than plain keys (line %d)" % (parent, index + 1))
            if match.group(1) in keys:
                raise Ambiguous("%s.%s appears twice" % (parent, match.group(1)))
            _one_line(match.group(2), parent)
            keys[match.group(1)] = index
            empty_value = not _value_and_comment(match.group(2))[0]
    return indent, keys


def _check_inline(line, key):
    value, _ = _value_and_comment(_KEY.fullmatch(line.strip()).group(2))
    if value:
        raise Ambiguous("%s: has a value on its own line, not a block under it" % key)


def plan_config(text, newline):
    """The config.yaml text with the two settings in place, and what changed; raises Ambiguous to refuse."""
    lines = (text or "").splitlines()
    keys = _top_level(lines)
    changes = []
    unit = 2

    def add_block(block):
        while lines and not lines[-1].strip():
            lines.pop()
        if lines:
            lines.append("")
        lines.extend(block)

    # terminal.env_passthrough gets MESSAGE_LINK_REPORTS, and loses MESSAGELINK_CODE: an earlier setup listed it, and
    # Hermes refuses it there (a platform secret), with a warning in its log.
    if "terminal" not in keys:
        add_block(["terminal:", " " * unit + "env_passthrough:", " " * unit * 2 + "- " + COMMAND_ENV])
        changes.append("passthrough")
    else:
        start = keys["terminal"]
        _check_inline(lines[start], "terminal")
        end = _block_end(lines, start)
        indent, children = _children(lines, start, end, "terminal")
        if indent is None:
            indent = unit
        if "env_passthrough" not in children:
            lines[start + 1:start + 1] = [" " * indent + "env_passthrough:", " " * (indent + unit) + "- " + COMMAND_ENV]
            changes.append("passthrough")
        else:
            at = children["env_passthrough"]
            value, comment = _value_and_comment(_KEY.fullmatch(lines[at].strip()).group(2))
            if value.startswith("["):
                if not value.endswith("]") or any(c in value[1:-1] for c in "[]{}#"):
                    raise Ambiguous("terminal.env_passthrough is a list this setup can't read")
                inner = value[1:-1].strip()
                items = [item.strip() for item in inner.split(",")] if inner else []
                names = [_scalar_name(item) for item in items]
                if any(name is None for name in names):
                    raise Ambiguous("terminal.env_passthrough holds something other than names")
                kept = [item for item, name in zip(items, names) if name != CODE_ENV]
                if COMMAND_ENV not in names:
                    kept.append(COMMAND_ENV)
                if kept != items:
                    lines[at] = " " * indent + "env_passthrough: [" + ", ".join(kept) + "]" + comment
                    changes.append("passthrough")
            elif value:
                raise Ambiguous("terminal.env_passthrough isn't a list")
            else:
                # A block list under it, at its own indentation or deeper.
                item_indent = None
                last = at
                names = []
                stale = []
                for index in range(at + 1, end):
                    line = lines[index]
                    if not _content(line):
                        continue
                    if _indent(line) < indent or (_indent(line) == indent and not line.lstrip().startswith("-")):
                        break
                    match = _ITEM.fullmatch(line.rstrip())
                    if not match or (item_indent is not None and len(match.group(1)) != item_indent):
                        raise Ambiguous("terminal.env_passthrough holds something other than a list of names")
                    item_indent = len(match.group(1))
                    item, _ = _value_and_comment(match.group(2))
                    name = _scalar_name(item)
                    if name is None:
                        raise Ambiguous("terminal.env_passthrough holds something other than names")
                    names.append(name)
                    if name == CODE_ENV:
                        stale.append(index)
                    last = index
                if COMMAND_ENV not in names:
                    lines.insert(last + 1, " " * (item_indent if item_indent is not None else indent + unit) + "- " + COMMAND_ENV)
                    changes.append("passthrough")
                # After the insert, which comes below every item: these indexes are still the items'.
                for index in reversed(stale):
                    del lines[index]
                if stale and "passthrough" not in changes:
                    changes.append("passthrough")

    # messagelink.gateway_restart_notification: false.
    keys = _top_level(lines)
    if "messagelink" not in keys:
        add_block(["messagelink:", " " * unit + "gateway_restart_notification: false"])
        changes.append("notices")
    else:
        start = keys["messagelink"]
        _check_inline(lines[start], "messagelink")
        end = _block_end(lines, start)
        indent, children = _children(lines, start, end, "messagelink")
        if indent is None:
            indent = unit
        if "gateway_restart_notification" not in children:
            lines.insert(start + 1, " " * indent + "gateway_restart_notification: false")
            changes.append("notices")
        else:
            at = children["gateway_restart_notification"]
            value, comment = _value_and_comment(_KEY.fullmatch(lines[at].strip()).group(2))
            if value not in _BOOL_WORDS:
                raise Ambiguous("messagelink.gateway_restart_notification isn't true or false")
            if value not in _FALSE_WORDS:
                lines[at] = " " * indent + "gateway_restart_notification: false" + comment
                changes.append("notices")

    return newline.join(lines) + newline, changes


def verify_with_yaml(before, after):
    """With PyYAML (Hermes's own), the edit must read back as the old settings plus the two changes, nothing else."""
    try:
        import yaml
    except ImportError:
        return
    try:
        old = yaml.safe_load(before) if before and before.strip() else {}
        new = yaml.safe_load(after)
    except yaml.YAMLError:
        raise Ambiguous("it isn't valid YAML") from None
    if old is None:
        old = {}
    if not isinstance(old, dict):
        raise Ambiguous("it isn't a mapping of settings")
    expected = json.loads(json.dumps(old, default=str))
    terminal = expected.get("terminal") or {}
    passthrough = [name for name in terminal.get("env_passthrough") or [] if name != CODE_ENV]
    if COMMAND_ENV not in passthrough:
        passthrough.append(COMMAND_ENV)
    terminal["env_passthrough"] = passthrough
    expected["terminal"] = terminal
    messagelink = expected.get("messagelink") or {}
    messagelink["gateway_restart_notification"] = False
    expected["messagelink"] = messagelink
    if json.loads(json.dumps(new, default=str)) != expected:
        raise Ambiguous("a text edit would change more than the two settings")


def config_edit(path):
    """(new text or None when nothing changes, what changed, the old text); Stop when it can't be done safely."""
    text = read_text(path)
    newline = "\r\n" if text and "\r\n" in text else "\n"
    try:
        new, changes = plan_config(text or "", newline)
        if changes:
            verify_with_yaml(text or "", new)
    except Ambiguous as reason:
        raise Stop("config.yaml wasn't changed: %s. Add these to it by hand (and take %s out of env_passthrough), "
                   "then run the command again:\n"
                   "  terminal:\n    env_passthrough:\n      - %s\n"
                   "  messagelink:\n    gateway_restart_notification: false" % (reason, CODE_ENV, COMMAND_ENV), 2) from None
    return (new if changes else None), changes, text


# ---- Hermes's command ----


def hermes_command(given):
    if given:
        return given
    beside = os.path.dirname(sys.executable)
    for name in ("hermes.exe", "hermes") if os.name == "nt" else ("hermes",):
        candidate = os.path.join(beside, name)
        if os.path.isfile(candidate) and os.access(candidate, os.X_OK):
            return candidate
    import shutil
    found = shutil.which("hermes")
    if not found:
        raise Stop("Hermes's own command, hermes, isn't found here. Run this where Hermes runs.", 2)
    return found


def enable_plugin(hermes, profile):
    # Always named, default too: without -p, Hermes uses the profile last chosen with "hermes profile use".
    args = [hermes, "-p", profile, "plugins", "enable", "messagelink"]
    try:
        result = subprocess.run(args, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                timeout=120)
    except (OSError, subprocess.SubprocessError) as error:
        raise Stop("Hermes couldn't enable the plugin (%s)." % type(error).__name__) from None
    if result.returncode != 0:
        said = result.stdout.decode("utf-8", "replace").strip().splitlines()[-5:]
        raise Stop("Hermes couldn't enable the plugin (exit %d)%s" % (result.returncode,
                   (":\n  " + "\n  ".join(said)) if said else "."))


def restart_hermes(hermes):
    """Restarts Hermes's gateway, so commands see the code; whether it restarted.

    Hermes (v0.23.1, tools/env_passthrough.py) reads a profile's terminal.env_passthrough once per process and keeps
    it: a profile that ran a command before setup never passes MESSAGE_LINK_REPORTS to ml-report until the gateway
    restarts. No reload clears that list. ``--all`` restarts the one host gateway that serves every profile when
    Hermes multiplexes them (in Docker, through s6, without stopping the container). Without ``--yes``, Hermes refuses
    while a chat or job is running, so nothing is interrupted. ``--detach`` keeps a gateway with no service manager
    from starting in this process.

    Hermes's own words are never shown: its refusal names the running work (a task's goal, a scheduled job's name).
    Under s6 it reports a gateway it couldn't restart, or none registered, on a line marked U+2717 and still exits 0,
    so that mark anywhere counts as not restarted."""
    args = [hermes, "-p", "default", "gateway", "restart", "--all", "--detach"]
    try:
        result = subprocess.run(args, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                timeout=180)
    except (OSError, subprocess.SubprocessError) as error:
        say("Hermes didn't restart (%s)." % type(error).__name__)
        return False
    said = re.sub(r"\x1b\[[0-9;]*m", "", result.stdout.decode("utf-8", "replace"))
    if "Refusing to restart the gateway" in said:
        say("Hermes didn't restart: a chat or job is running in it.")
        return False
    if result.returncode != 0 or chr(0x2717) in said:
        say("Hermes didn't restart (exit %d)." % result.returncode)
        return False
    return True


# ---- The steps ----


class Options:
    """--add and where Message Link's server might reach Hermes's API server: --reach host:port (Hermes's container name
    on a Docker network both share), --published <port> (the port Docker publishes it on, at the address the server sees
    the setup come from; 0 for none). --container: this runs in Hermes's container. --choice: the profiles chosen, as
    the person typed them in install.sh's terminal, and --offered: the profiles that list showed, in its order.
    ``asks``: whether this run can ask itself (run from a file, so standard input is the person's)."""
    add = False
    reach = ()
    published = None
    container = False
    choice = None
    offered = None
    asks = False


def parse(argv):
    hermes = None
    shared_network = True
    options = Options()
    words = []
    index = 0
    while index < len(argv):
        arg = argv[index]
        if arg == "--hermes" and index + 1 < len(argv):
            hermes = argv[index + 1]
            index += 1
        elif arg == "--no-shared-network":
            shared_network = False
        elif arg == "--container":
            options.container = True
        elif arg == "--add":
            options.add = True
        elif arg == "--reach" and index + 1 < len(argv):
            if split_address(argv[index + 1]) is None:
                raise Stop("Run the command the Message Link server's page shows (an address in it isn't valid).", 2)
            options.reach = options.reach + (argv[index + 1],)
            index += 1
        elif arg == "--published" and index + 1 < len(argv):
            if not argv[index + 1].isdigit() or int(argv[index + 1]) > 65535:
                raise Stop("Run the command the Message Link server's page shows.", 2)
            options.published = int(argv[index + 1])
            index += 1
        elif arg == "--choice" and index + 1 < len(argv):
            options.choice = argv[index + 1]
            index += 1
        elif arg == "--offered" and index + 1 < len(argv):
            offered = [name for name in argv[index + 1].split(",") if name]
            if not all(_PROFILE.fullmatch(name) for name in offered):
                raise Stop("Run the command the Message Link server's page shows.", 2)
            options.offered = offered or None
            index += 1
        elif arg.startswith("-"):
            raise Stop("Unknown option %s." % arg, 2)
        else:
            words.append(arg)
        index += 1
    # An add names no profile: it lists them.
    profile = None
    if not options.add:
        if not words:
            raise Stop("Run the command the Message Link server's page shows.", 2)
        profile = words.pop(0)
        if not _PROFILE.fullmatch(profile):
            raise Stop("That isn't a Hermes profile name.", 2)
    if len(words) < 2:
        raise Stop("Run the command the Message Link server's page shows.", 2)
    pin, addresses = words[0], words[1:]
    if not _SHA256.fullmatch(pin):
        raise Stop("Run the command the Message Link server's page shows (its certificate fingerprint is missing).", 2)
    if any(split_address(address) is None for address in addresses):
        raise Stop("Run the command the Message Link server's page shows (an address in it isn't valid).", 2)
    return profile, pin, addresses, hermes, shared_network, options


def bundle_files():
    if not BUNDLE:
        raise Stop("This copy of the installer has no files in it. Run the command the server's page shows.", 2)
    files = {}
    with zipfile.ZipFile(io.BytesIO(base64.b64decode(BUNDLE))) as archive:
        for entry in archive.infolist():
            if entry.filename not in PLACES or entry.filename in files:
                raise Stop("The installer's files aren't the expected ones. Nothing changed.", 2)
            files[entry.filename] = archive.read(entry)
    if set(files) != set(PLACES):
        raise Stop("The installer's files aren't the expected ones. Nothing changed.", 2)
    return files


def choose_address(candidates, pin, setup, shared_network):
    refused = []
    for address in candidates:
        try:
            status, _, body = exchange(address, pin, setup, "GET", PROBE_PATH)
        except Unreachable as error:
            say("  %s: can't connect (%s)." % (address, error))
            continue
        except OtherServer:
            say("  %s: another server answered." % address)
            continue
        except NoAnswer:
            say("  %s: no answer." % address)
            continue
        if status == 204:
            return address, None
        if status == 200:
            # A pending add code: the profiles the server has, and how many more fit.
            try:
                data = json.loads(body.decode("utf-8"))
                added, room = data["added"], data["room"]
                if isinstance(added, list) and all(isinstance(name, str) for name in added) and isinstance(room, int):
                    return address, (set(added), room)
            except (ValueError, KeyError, TypeError, AttributeError):
                pass
            say("  %s: the server's answer wasn't readable." % address)
            continue
        if status == 429:
            raise Stop("Too many tries with this command. Wait a minute, then run it again.")
        if status == 404:
            refused.append(address)
            say("  %s: the server answered but refused this connection." % address)
            continue
        say("  %s: the server answered %d." % (address, status))
    if refused:
        hint = ("The server refuses connections that don't come straight from the home network. A container that "
                "reaches it through a published port arrives from Docker's own address, which it refuses, or the "
                "command has expired or was replaced.")
    else:
        hint = "Hermes can't reach the server at any of these addresses."
    fix = ("If Hermes and Message Link run in Docker on the same computer, put both containers on one Docker network "
           "(not the default bridge), then run the command again.")
    if not shared_network:
        fix = "The Hermes and Message Link containers don't share a Docker network. " + fix
    raise Stop(hint + " " + fix, 2)


def pending_token(folder, setup):
    """The token a run of this same command already made in the profile (its answer was lost, or it stopped after the
    server took it), or None."""
    try:
        with open(os.path.join(folder, PENDING), "r", encoding="utf-8") as file:
            kept = json.load(file)
        if kept.get("setup") == hashlib.sha256(setup.encode("ascii")).hexdigest() and re.fullmatch(r"mlr1_[A-Za-z0-9_-]{43}", kept.get("token", "")):
            return kept["token"]
    except (OSError, ValueError, AttributeError):
        pass
    return None


def token_for(folder, setup):
    """This setup's token: the one a run of this same command already made (its answer was lost), else a new one."""
    path = os.path.join(folder, PENDING)
    token = pending_token(folder, setup)
    if token:
        return token, path
    token = "mlr1_" + base64.urlsafe_b64encode(secrets.token_bytes(32)).decode("ascii").rstrip("=")
    write_atomic(path, json.dumps({"setup": hashlib.sha256(setup.encode("ascii")).hexdigest(), "token": token}).encode("utf-8"), 0o600)
    return token, path


def token_sha256(token):
    return hashlib.sha256(token.encode("ascii")).hexdigest()


def redeem(address, pin, setup, fields, add=None):
    """Uses the setup code with ``fields``. ``add``: (reach, peer port) for an add code, whose redemption also hands the
    server each profile's API key; the server asks Hermes with them (at each address, for a few seconds) before it
    answers, and answers where it reaches Hermes. A lost answer raises Unsure; any other refusal changed nothing."""
    body = json.dumps(fields).encode()
    for attempt in range(3):
        try:
            status, _, answer = exchange(address, pin, setup, "POST", REDEEM_PATH, body, timeout=60 if add else TIMEOUT)
        except (Unreachable, OtherServer, NoAnswer):
            # The same tokens' hashes again are safe: the server finishes the same setup or says it was already done.
            if attempt < 2:
                time.sleep(1)
                continue
            raise Unsure("No answer from the server, so %s may or may not be on. Run the same command again within 10 "
                         "minutes to finish." % ("the assistants" if add else "reports")) from None
        if status == 200:
            try:
                return json.loads(answer.decode("utf-8")).get("hermes")
            except (ValueError, AttributeError):
                return None
        if status == 422 and add:
            raise Refused(hermes_refused(answer, add), 2)
        if status == 409:
            raise Stop("This command was already used. Make a new one on the server's page, which shows where it was "
                       "used.")
        if status == 404:
            raise Stop("The server doesn't know this command any more: it works for 10 minutes, and a newer one "
                       "replaces it. Make a new one on the server's page.")
        if status == 503:
            raise Stop("The server isn't ready. Run the command again in a minute.")
        raise Stop("The server answered %d.%s" % (status, "" if add else " Nothing in Hermes changed."))


# WSL 2: its kernel names Microsoft, and wslinfo (WSL 2.0 and later) names the networking mode. A container under Docker
# Desktop runs on that kernel too, but nothing outside reaches it the same way, so it doesn't count.
OSRELEASE = "/proc/sys/kernel/osrelease"
CONTAINER_MARKERS = ("/.dockerenv", "/run/.containerenv")
WSLINFO = ["wslinfo"]
WSL_MIRRORED = "In WSL, turn on mirrored networking: in WSL Settings, under Networking, choose Mirrored."


def wsl_nat():
    """Whether this runs directly in WSL with its default (NAT) networking, where nothing outside WSL reaches a server
    in it (mirrored networking is the supported fix). Without wslinfo the mode is unknown, and NAT
    is the default. A custom WSL kernel may not name Microsoft, but WSL still sets WSL_INTEROP (sudo drops it)."""
    try:
        with open(OSRELEASE, "r", encoding="ascii", errors="replace") as file:
            wsl = "microsoft" in file.read().lower()
    except OSError:
        return False
    if not (wsl or os.environ.get("WSL_INTEROP")) or any(os.path.exists(marker) for marker in CONTAINER_MARKERS):
        return False
    try:
        mode = subprocess.run(WSLINFO + ["--networking-mode"], capture_output=True, text=True, timeout=5).stdout
    except (OSError, subprocess.SubprocessError):
        mode = ""
    # Only NAT, or a mode wslinfo couldn't tell: mirrored, and any other mode, isn't what mirrored networking fixes.
    return mode.strip().lower() in ("", "nat")


def hermes_refused(answer, add):
    """What to change when the server didn't add the profiles: it reached no Hermes, Hermes refused a key there, or a
    profile can't be added. Nothing changed on the server, and the command still works."""
    try:
        data = json.loads(answer.decode("utf-8"))
        error, tried = data.get("error"), [t for t in data.get("tried") or [] if isinstance(t, str)]
        profile = data.get("profile") if isinstance(data.get("profile"), str) else None
    except (ValueError, AttributeError):
        error, tried, profile = None, [], None
    where = ", ".join(tried) or "the addresses it had"
    if error == "already_added":
        return ("%s is already in Message Link. Run the command again to choose again." % (profile or "A profile you chose"))
    if error == "too_many":
        return "Message Link can't take that many more assistants. Run the command again and choose fewer profiles."
    if error == "hermes_saved_unreachable":
        return ("Message Link's server couldn't reach Hermes at %s, where it reaches your other assistants. If Hermes is "
                "restarting, run the command again in a minute. If Hermes moved, change where it runs with Change "
                "assistants on the server's page first." % where)
    if error == "hermes_key_rejected":
        return ("Message Link reached Hermes at %s, but Hermes there refused the API key of %s. If Message Link's other "
                "assistants are on another Hermes, change where Hermes runs on the server's page. Then run the command "
                "again." % (where, profile or "a profile"))
    if error == "hermes_error":
        return ("Message Link reached Hermes at %s, but Hermes answered with an error. Run the command again in a minute."
                % where)
    if error == "hermes_no_profile":
        return ("Message Link reached Hermes at %s, but Hermes there doesn't have the profile %s. If Message Link's other "
                "assistants are on another Hermes, change where Hermes runs on the server's page. Then run the command "
                "again." % (where, profile or "you chose"))
    if wsl_nat():
        fix = WSL_MIRRORED
    elif add[0]:
        fix = ("Hermes's container is on a Docker network with Message Link's, so check that Hermes's API server listens "
               "on all addresses (API_SERVER_HOST=0.0.0.0) and restart Hermes.")
    elif add[1]:
        fix = ("Check that this computer lets Message Link's server connect to port %d, and that Hermes's API server "
               "listens on all addresses (API_SERVER_HOST=0.0.0.0)." % add[1])
    else:
        fix = ("Publish Hermes's API server port (8642) in its container's settings, or put the Hermes and Message Link "
               "containers on one Docker network.")
    return "Message Link's server couldn't reach Hermes's API server at %s. %s Then run the command again." % (where, fix)


def check(address, pin, token):
    try:
        status, _, _ = exchange(address, pin, token, "GET", CHECK_PATH)
    except (Unreachable, OtherServer, NoAnswer):
        raise Stop("Everything is in place, but the check couldn't reach the server. Run ml-report check from the "
                   "profile's terminal later.") from None
    if status != 204:
        raise Stop("Everything is in place, but the server refused the check (%d)." % status)


def run(argv):
    setup = os.environ.pop(SETUP_ENV, "").strip()
    profile, pin, addresses, hermes, shared_network, options = parse(argv)
    if not _SETUP.fullmatch(setup):
        raise Stop("The setup code is missing. Run the command the Message Link server's page shows.", 2)
    # Run from a file, standard input is the person's; from standard input (install.sh), install.sh asks.
    options.asks = bool(sys.argv) and sys.argv[0] not in ("-", "")
    if options.add:
        return add_profiles(setup, pin, addresses, hermes, shared_network, options)
    folder = profile_folder(profile)
    if not os.path.isdir(folder):
        # A profile is made in Hermes, never by this setup.
        raise Stop("Hermes has no profile named %s here (no folder %s).%s Make it in Hermes first (hermes profile create "
                   "%s), then run the command again." % (profile, folder, known_profiles(), profile), 2)
    owner_check(folder)
    say("Setting up Message Link reports for the Hermes profile %s." % profile)
    with ProfileLock(folder):
        install(folder, profile, setup, pin, addresses, hermes, shared_network)
    return 0


def discover_profiles():
    """The profiles Hermes serves here: its home (the profile named default) and every folder under profiles/ whose name
    Hermes would take. None without a home."""
    home = hermes_home()
    if not os.path.isdir(home):
        return []
    names = ["default"]
    try:
        names += sorted(name for name in os.listdir(os.path.join(home, "profiles"))
                        if _PROFILE.fullmatch(name) and name != "default" and os.path.isdir(os.path.join(home, "profiles", name)))
    except OSError:
        pass
    return names


def known_profiles():
    """" Its profiles are: ..." for a profile name that isn't one, so a typing slip shows."""
    return " Its profiles are: %s." % ", ".join(discover_profiles() or ["default"])


def together(names):
    """"a", "a and b", "a, b and c"."""
    return names[0] if len(names) == 1 else ", ".join(names[:-1]) + " and " + names[-1]


def pick(left, choice, asks, offered=None):
    """The profiles to add, of those left: the one there is, or those the person chose by number, or all. ``offered``:
    the list the numbers were chosen from, when another run showed it (install.sh asks between the two runs); a profile
    chosen there that is no longer left changes nothing."""
    if len(left) == 1 and choice is None:
        return list(left)
    if choice is None:
        say("Hermes has these profiles that aren't in Message Link yet:")
        for number, name in enumerate(left, 1):
            say("  %d. %s" % (number, name))
        if not asks:
            # Standard input is this installer: install.sh asks in the terminal, then runs it again with --choice and
            # this list as --offered.
            sys.stderr.write("ML_OFFER %s\n" % ",".join(left))
            sys.stderr.flush()
            raise Stop("", CHOOSE)
        sys.stdout.write(PROMPT)
        sys.stdout.flush()
        choice = sys.stdin.readline()
        if not choice:
            raise Stop("Run the command in a terminal to choose the profiles. Nothing changed.", 2)
    shown = offered or left
    words = [word for word in re.split(r"[\s,]+", choice.strip()) if word]
    if [word.lower() for word in words] == ["all"]:
        chosen = list(shown)
    elif words and all(word.isdigit() and 1 <= int(word) <= len(shown) for word in words):
        chosen = [shown[int(word) - 1] for word in words]
    else:
        raise Stop("That isn't one of the numbers. Nothing changed.", 2)
    if any(name not in left for name in chosen):
        raise Stop("The profiles changed while you chose. Run the command again. Nothing changed.", 2)
    return [name for name in left if name in chosen]


class ProfileLock:
    """One setup at a time for a profile: two at once could each make a token and leave the other's in .env."""

    def __init__(self, folder):
        self.path = os.path.join(folder, PENDING + ".lock")
        self.file = None

    def __enter__(self):
        self.file = open(self.path, "a+b")
        try:
            if os.name == "nt":
                import msvcrt
                self.file.seek(0)
                msvcrt.locking(self.file.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(self.file.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            self.file.close()
            raise Stop("Another setup is running for this profile. Wait for it to finish, then run the command again.")
        return self

    def __exit__(self, *details):
        # Closing the file lets go of the lock. The empty file stays: removing it could let a third run lock another.
        self.file.close()


def preflight(folder):
    """Everything in a profile that could refuse, before anything changes."""
    env_path = os.path.join(folder, ".env")
    config_path = os.path.join(folder, "config.yaml")
    for path in (env_path, config_path):
        plain_file(path)
    env_with_code(read_text(env_path), "")
    config_edit(config_path)


def place(folder, profile, files, address, pin, token, hermes):
    """Puts the files, the code and the settings in the profile, enables the plugin and checks the new code once."""
    env_path = os.path.join(folder, ".env")
    config_path = os.path.join(folder, "config.yaml")
    for name, places in PLACES.items():
        for spot in places:
            write_atomic(os.path.join(folder, *spot.split("/")), files[name], 0o755 if name in EXECUTABLE else 0o644)
    say("Files: scripts/ml-report, skills/message-link-reports/SKILL.md and plugins/messagelink/.")

    write_atomic(env_path, env_with_code(read_text(env_path), build_code(address, pin, token)).encode("utf-8"),
                 private_mode(env_path))
    say(".env: %s and %s set." % OURS)

    # The settings go in before the plugin is enabled, so it never runs without the restart notices off; enabling
    # may write config.yaml itself, so they are checked again after it.
    settled = configure(config_path)
    enable_plugin(hermes, profile)
    say("Plugin enabled.")
    settled = configure(config_path) or settled
    say("config.yaml: " + ("commands can see %s, and Hermes's restart notices stay out of Message Link." % COMMAND_ENV
                           if settled else "already set."))

    check(address, pin, token)
    say("Check passed.")


def finish(places, address, pin, hermes, files, again):
    """Steps 4 and 5 for each (folder, profile, token, pending file): the server already has their tokens, which wait in
    the profiles until the end, so running the same command again finishes with them."""
    try:
        for folder, profile, token, _ in places:
            if len(places) > 1:
                say("%s:" % profile)
            place(folder, profile, files, address, pin, token, hermes)
    except Stop as stop:
        raise Stop(str(stop) + " " + again, stop.exit_code) from None
    except OSError as error:
        raise Stop("Setup stopped: %s (%s). %s" % (error.strerror or type(error).__name__, os.path.basename(error.filename or ""),
                                                  again)) from None
    for _, _, _, pending in places:
        try:
            os.unlink(pending)
        except OSError:
            pass


def install(folder, profile, setup, pin, addresses, hermes, shared_network):
    # Everything that could refuse is checked before anything changes.
    files = bundle_files()
    preflight(folder)
    hermes = hermes_command(hermes)

    candidates = []
    for address in [code_address(env_code(read_text(os.path.join(folder, ".env"))))] + addresses:
        if address and address not in candidates:
            candidates.append(address)
    say("Looking for the server:")
    address, _ = choose_address(candidates, pin, setup, shared_network)
    say("  Hermes reaches the server at %s." % address)

    token, pending = token_for(folder, setup)
    redeem(address, pin, setup, {"token_sha256": token_sha256(token), "address": address})
    say("The server took the new code. Any earlier code for this profile stopped working.")
    finish([(folder, profile, token, pending)], address, pin, hermes, files,
           "The server already has this profile's new code: run the same command again to finish.")
    say("Restarting Hermes so %s can use the new settings." % profile)
    if restart_hermes(hermes):
        say("Hermes restarted.")
        say("Done. %s can now message you first." % profile)
    else:
        say("Setup is done. Restart Hermes when nothing is running in it, or restart its container. Until then, %s "
            "can't message you first." % profile)


def add_profiles(setup, pin, addresses, hermes, shared_network, options):
    """Adds the Hermes profiles chosen here to Message Link (--add)."""
    files = bundle_files()
    hermes = hermes_command(hermes)
    found = discover_profiles()
    if not found:
        raise Stop("Hermes has no profiles here (no folder %s). Run this on the computer that runs Hermes." % hermes_home(), 2)
    say("Looking for the server:")
    address, offer = choose_address(addresses, pin, setup, shared_network)
    say("  Hermes reaches the server at %s." % address)

    # A run of this same command that the server may have taken already is finished with the profiles it chose.
    chosen = [profile for profile in found if pending_token(profile_folder(profile), setup)]
    if chosen:
        say("Finishing this command's earlier run for %s." % together(chosen))
    elif offer is None:
        raise Stop("This command was already used. Make a new one on the server's page, which shows where it was used.")
    else:
        added, room = offer
        left = [profile for profile in found if profile not in added]
        if not left:
            say("Every Hermes profile here is already in Message Link. Nothing changed.")
            return 0
        if room <= 0:
            raise Stop("Message Link has as many assistants as it can take. Remove one on the server's page first. "
                       "Nothing changed.", 2)
        chosen = pick(left, options.choice, options.asks, options.offered)
        if len(chosen) > room:
            raise Stop("Message Link can add %d more assistant%s. Run the command again and choose fewer. Nothing changed."
                       % (room, "" if room == 1 else "s"), 2)
        say("Adding %s to Message Link." % together(chosen))

    folders = {profile: profile_folder(profile) for profile in chosen}
    env_paths = {profile: os.path.join(folders[profile], ".env") for profile in chosen}
    for profile in chosen:
        owner_check(folders[profile])
        preflight(folders[profile])
    with contextlib.ExitStack() as locks:
        for profile in chosen:
            locks.enter_context(ProfileLock(folders[profile]))
        # Nothing is written until every key is known to be one Message Link can send.
        planned = {profile: plan_key(profile, env_paths[profile]) for profile in chosen}
        # A server on this computer (the Windows server) reaches Hermes here too, even when its API server listens on
        # this computer only.
        opened = open_listen(split_address(address)[0] in ("127.0.0.1", "localhost", "::1"), options.container)
        keys, made = {}, {}
        for profile in chosen:
            keys[profile], made[profile] = write_key(profile, env_paths[profile], planned[profile])
        port = check_keys(keys, made, hermes, opened)
        # Where the server might reach Hermes: by name on a shared Docker network, or at the address it sees this setup
        # come from, on the port Docker publishes (in Docker) or Hermes's own (installed directly).
        peer = None if options.reach else (options.published if options.published is not None else port) or None

        tokens = {profile: token_for(folders[profile], setup) for profile in chosen}
        fields = {"address": address, "hermes": list(options.reach), "peer_port": peer,
                  "profiles": [{"name": profile, "api_key": keys[profile], "token_sha256": token_sha256(tokens[profile][0])}
                               for profile in chosen]}
        try:
            reached = redeem(address, pin, setup, fields, (options.reach, peer))
        except Refused:
            # The server took nothing: the next run of this command asks again. Any other failure keeps the tokens, so
            # the next run finishes these profiles: the server may have added them already.
            for _, pending in tokens.values():
                try:
                    os.unlink(pending)
                except OSError:
                    pass
            raise
        say("Message Link added %s%s." % (together(chosen), " and reaches Hermes at %s" % reached if reached else ""))
        finish([(folders[profile], profile, tokens[profile][0], tokens[profile][1]) for profile in chosen], address, pin, hermes,
               files, "The server already has the new codes: run the same command again to finish.")
    who = together(chosen)
    say("Restarting Hermes so %s can use the new settings." % who)
    if restart_hermes(hermes):
        say("Hermes restarted.")
        say("Done. %s %s ready in Message Link and can message you first." % (who, "is" if len(chosen) == 1 else "are"))
    else:
        say("Setup is done and you can chat with %s in Message Link. Restart Hermes when nothing is running in it, or "
            "restart its container. Until then, %s can't message you first." % (who, who))
    return 0


def configure(config_path):
    """Writes the two settings into config.yaml when they aren't there; whether it changed anything."""
    plain_file(config_path)
    new, changes, _ = config_edit(config_path)
    if new is not None:
        write_atomic(config_path, new.encode("utf-8"), mode_of(config_path, 0o644))
    return bool(changes)


def main(argv):
    try:
        return run(argv)
    except Stop as stop:
        if str(stop):
            say(str(stop))
        return stop.exit_code
    except KeyboardInterrupt:
        say("Stopped.")
        return 1
    except OSError as error:
        say("Setup stopped: %s (%s)." % (error.strerror or type(error).__name__, os.path.basename(error.filename or "")))
        return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
