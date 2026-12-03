#!/usr/bin/env python3
"""Put back Jellyfin's two "based on previous item" settings when Babelfin can no longer run.

Babelfin turns off "Set audio track based on previous item" and "Set subtitle track based on previous item"
(RememberAudioSelections / RememberSubtitleSelections) for each person whose next-episode switch is on, and records the
original values in the person's settings file (``users/<id>.json``, property ``jellyfinChanges``). Babelfin puts them
back itself while it runs. When it cannot load (for example after a Jellyfin upgrade marks it "Not supported"), this
script reads those records and restores them through Jellyfin's own API.

Usage:
    python3 tools/restore_remember_flags.py BABELFIN_DATA_FOLDER
    JELLYFIN_API_KEY=... python3 tools/restore_remember_flags.py BABELFIN_DATA_FOLDER --server URL --apply

BABELFIN_DATA_FOLDER is the ``babelfin`` folder inside Jellyfin's data directory (the one holding ``users``).
Without --apply the script only prints what it would restore and contacts nothing. With --apply it reads each person's
current configuration (GET /Users/{id}) and posts it back (POST /Users/Configuration?userId={id}) with only the recorded
settings turned on. It never turns a setting off and never changes anything else; the cast receiver is left out of the
post so Jellyfin keeps the stored one. The records stay in the files.

The administrator API key (Dashboard -> API Keys) is read only from the JELLYFIN_API_KEY environment variable, is sent
only in the Authorization header and is never printed. Plain http:// is refused unless the host is a literal loopback
address (127.0.0.1 or ::1). Run it only while Babelfin is not loaded. Standard library only.
"""

import argparse
import ipaddress
import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

KEY_VARIABLE = 'JELLYFIN_API_KEY'
FLAGS = (('RememberAudioSelections', 'audio'), ('RememberSubtitleSelections', 'subtitles'))
_PERSON_FILE = re.compile(r'^[0-9a-fA-F]{32}\.json$')
TIMEOUT_SECONDS = 30


class Refused(Exception):
    """A request the script will not make; the message is safe to print."""


def _get(mapping, name):
    """Value of a property matched case-insensitively (Jellyfin and Babelfin accept any casing)."""
    if not isinstance(mapping, dict):
        return None
    for key, value in mapping.items():
        if isinstance(key, str) and key.lower() == name.lower():
            return value
    return None


def _key_of(mapping, name):
    for key in mapping:
        if isinstance(key, str) and key.lower() == name.lower():
            return key
    return name


def read_records(folder):
    """Each person file's remember-flags record: a list of (user id, name, {flag: True}) with only recorded True values."""
    users = Path(folder) / 'users'
    if not users.is_dir():
        raise Refused(f'{folder} has no users folder; pass the babelfin folder inside Jellyfin\'s data directory')
    records, problems = [], []
    for path in sorted(users.iterdir()):
        if not path.is_file() or not _PERSON_FILE.match(path.name):
            continue
        try:
            document = json.loads(path.read_text(encoding='utf-8-sig'))
        except (OSError, UnicodeDecodeError, ValueError):
            problems.append(f'{path.name}: could not be read as JSON; check this person\'s two Jellyfin settings by hand')
            continue
        changes = _get(document, 'jellyfinChanges')
        if not isinstance(changes, dict):
            continue
        turn_on = {flag: True for flag, _ in FLAGS if _get(changes, flag) is True}
        name = _get(document, 'userName')
        records.append((str(uuid.UUID(path.stem)), name if isinstance(name, str) else '', turn_on))
    return records, problems


def check_server(url):
    """The server's base URL without a trailing slash; refuses anything but https or plain http to a literal loopback address."""
    parsed = urllib.parse.urlsplit(url or '')
    if parsed.scheme not in ('http', 'https') or not parsed.hostname:
        raise Refused('--server must be an http(s) URL such as https://jellyfin.example')
    if parsed.username or parsed.password or parsed.query or parsed.fragment:
        raise Refused('--server must not contain credentials, a query or a fragment')
    if parsed.scheme == 'http':
        try:
            loopback = ipaddress.ip_address(parsed.hostname).is_loopback
        except ValueError:
            loopback = False
        if not loopback:
            raise Refused('plain http:// would send the API key unencrypted; use https:// or a literal loopback address (127.0.0.1 or ::1)')
    return url.rstrip('/')


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        # A redirect would carry the Authorization header to wherever it points.
        raise urllib.error.HTTPError(req.full_url, code, 'redirects are not followed', headers, fp)


def urllib_http(method, url, headers, body):
    """Makes one request without following redirects; returns (status, body bytes)."""
    request = urllib.request.Request(url, data=body, headers=headers, method=method)
    opener = urllib.request.build_opener(_NoRedirect)
    try:
        with opener.open(request, timeout=TIMEOUT_SECONDS) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as error:
        return error.code, b''


def restore(server, key, records, http, out):
    """Restores each record through Jellyfin's API; returns the number of failures."""
    headers = {'Authorization': f'MediaBrowser Token="{key}"', 'Accept': 'application/json'}
    failures = 0
    for user_id, name, turn_on in records:
        label = f'{name} ({user_id})' if name else user_id
        if not turn_on:
            print(f'{label}: nothing recorded as on; left as it is', file=out)
            continue
        quoted = urllib.parse.quote(user_id, safe='')
        try:
            status, body = http('GET', f'{server}/Users/{quoted}', headers, None)
        except OSError as error:
            print(f'{label}: could not reach Jellyfin ({type(error).__name__})', file=out)
            failures += 1
            continue
        if status == 404:
            print(f'{label}: no such Jellyfin user; skipped', file=out)
            continue
        if status != 200:
            print(f'{label}: reading the user failed with HTTP {status}', file=out)
            failures += 1
            continue
        try:
            config = _get(json.loads(body.decode('utf-8-sig')), 'Configuration')
        except (UnicodeDecodeError, ValueError):
            config = None
        if not isinstance(config, dict):
            print(f'{label}: Jellyfin returned no configuration; skipped', file=out)
            failures += 1
            continue
        changed = []
        for flag, word in FLAGS:
            key_name = _key_of(config, flag)
            if turn_on.get(flag) and config.get(key_name) is not True:
                config[key_name] = True
                changed.append(word)
        if not changed:
            print(f'{label}: already on; nothing to do', file=out)
            continue
        # Jellyfin shows its first cast receiver when none is chosen; posting that back would store it.
        config.pop(_key_of(config, 'CastReceiverId'), None)
        post_headers = dict(headers, **{'Content-Type': 'application/json'})
        try:
            status, _ = http('POST', f'{server}/Users/Configuration?userId={quoted}', post_headers, json.dumps(config).encode('utf-8'))
        except OSError as error:
            print(f'{label}: could not reach Jellyfin ({type(error).__name__})', file=out)
            failures += 1
            continue
        if status in (200, 204):
            print(f'{label}: turned on {" and ".join(changed)}', file=out)
        else:
            print(f'{label}: saving failed with HTTP {status}', file=out)
            failures += 1
    return failures


def main(argv=None, environ=None, http=urllib_http, out=None, err=None):
    http = http or urllib_http
    out = out or sys.stdout
    err = err or sys.stderr
    environ = os.environ if environ is None else environ
    parser = argparse.ArgumentParser(description='Put back the Jellyfin "based on previous item" settings Babelfin recorded.')
    parser.add_argument('folder', help="the babelfin folder inside Jellyfin's data directory")
    parser.add_argument('--server', help='Jellyfin\'s address, for example https://jellyfin.example (needed with --apply)')
    parser.add_argument('--apply', action='store_true', help='restore through Jellyfin\'s API (default: only print what would change)')
    args = parser.parse_args(argv)
    try:
        records, problems = read_records(args.folder)
        for problem in problems:
            print(problem, file=err)
        if not args.apply:
            if not records:
                print('No recorded settings found.', file=out)
            for user_id, name, turn_on in records:
                label = f'{name} ({user_id})' if name else user_id
                words = [word for flag, word in FLAGS if turn_on.get(flag)]
                print(f'{label}: would turn on {" and ".join(words)}' if words else f'{label}: nothing recorded as on', file=out)
            print('Dry run: nothing was changed. Add --server URL --apply to restore.', file=out)
            return 1 if problems else 0
        server = check_server(args.server)
        key = environ.get(KEY_VARIABLE, '').strip()
        if not key:
            raise Refused(f'set the {KEY_VARIABLE} environment variable to an administrator API key')
        failures = restore(server, key, records, http, out)
        return 1 if failures or problems else 0
    except Refused as refused:
        print(f'Refused: {refused}', file=err)
        return 2


if __name__ == '__main__':
    sys.exit(main())
