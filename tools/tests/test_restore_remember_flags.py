import contextlib
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('restore_remember_flags', ROOT / 'tools/restore_remember_flags.py')
tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(tool)

KEY = 'synthetic-admin-key-0123456789'
ALICE = '11111111111141118111111111111111'
BOB = '22222222222242228222222222222222'
CAROL = '33333333333343338333333333333333'


def dashed(n):
    return f'{n[:8]}-{n[8:12]}-{n[12:16]}-{n[16:20]}-{n[20:]}'


class FakeJellyfin:
    """Jellyfin's user endpoints in memory: GET /Users/{id} and POST /Users/Configuration?userId={id}."""

    def __init__(self, users):
        self.users = users
        self.requests = []

    def __call__(self, method, url, headers, body):
        self.requests.append((method, url, dict(headers), body))
        path, _, query = url.partition('?')
        if method == 'GET':
            user_id = path.rsplit('/', 1)[1]
            if user_id not in self.users:
                return 404, b''
            return 200, json.dumps({'Id': user_id, 'Name': 'x', 'Configuration': self.users[user_id]}).encode('utf-8')
        if method == 'POST' and path.endswith('/Users/Configuration'):
            user_id = query.split('=', 1)[1]
            self.users[user_id] = json.loads(body.decode('utf-8'))
            return 204, b''
        return 500, b''

    def posts(self):
        return [r for r in self.requests if r[0] == 'POST']


def configuration(audio=False, subtitles=False):
    return {
        'AudioLanguagePreference': 'jpn', 'PlayDefaultAudioTrack': False, 'SubtitleLanguagePreference': 'eng',
        'DisplayMissingEpisodes': True, 'GroupedFolders': [], 'SubtitleMode': 'Smart', 'DisplayCollectionsView': True,
        'EnableLocalPassword': False, 'OrderedViews': ['9f8e7d6c5b4a39281706f5e4d3c2b1a0'], 'LatestItemsExcludes': [],
        'MyMediaExcludes': [], 'HidePlayedInLatest': False, 'RememberAudioSelections': audio,
        'RememberSubtitleSelections': subtitles, 'EnableNextEpisodeAutoPlay': False, 'CastReceiverId': 'F007D354',
    }


class RestoreRememberFlagsTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='babelfin-restore-flags-')
        self.folder = Path(self.temp.name) / 'babelfin'
        users = self.folder / 'users'
        users.mkdir(parents=True)
        self.write(ALICE, {'userId': ALICE, 'userName': 'Alice', 'jellyfinChanges': {
            'rememberAudioSelections': True, 'rememberSubtitleSelections': True, 'changedAt': '2026-10-19T20:00:00Z'}})
        self.write(BOB, {'userId': BOB, 'userName': 'Bob', 'jellyfinChanges': {
            'rememberAudioSelections': True, 'rememberSubtitleSelections': False, 'changedAt': '2026-10-19T20:00:00Z'}})
        self.write(CAROL, {'userId': CAROL, 'userName': 'Carol'})
        (users / (ALICE + '.json.corrupt-638000000000000000')).write_text('{"jellyfinChanges":{"rememberAudioSelections":false}', encoding='utf-8')

    def tearDown(self):
        self.temp.cleanup()

    def write(self, user_id, document):
        (self.folder / 'users' / (user_id + '.json')).write_text(json.dumps(document), encoding='utf-8')

    def run_tool(self, *args, environ=None, http=None):
        out, err = io.StringIO(), io.StringIO()
        code = tool.main([str(self.folder), *args], environ=environ if environ is not None else {}, http=http, out=out, err=err)
        return code, out.getvalue(), err.getvalue()

    def jellyfin(self):
        return FakeJellyfin({dashed(ALICE): configuration(), dashed(BOB): configuration(), dashed(CAROL): configuration()})

    def test_dry_run_prints_what_it_would_restore_and_contacts_nothing(self):
        server = self.jellyfin()
        code, out, err = self.run_tool(environ={'JELLYFIN_API_KEY': KEY}, http=server)
        self.assertEqual(0, code, err)
        self.assertEqual([], server.requests)
        self.assertIn('Alice', out)
        self.assertIn('would turn on audio and subtitles', out)
        self.assertIn('Bob', out)
        self.assertRegex(out, r'Bob .*would turn on audio\n')
        self.assertNotIn('Carol', out)
        self.assertIn('nothing was changed', out)

    def test_apply_posts_once_per_person_with_only_the_recorded_flags_turned_on(self):
        server = self.jellyfin()
        before = {user: dict(config) for user, config in server.users.items()}
        code, out, err = self.run_tool('--server', 'https://jellyfin.example', '--apply', environ={'JELLYFIN_API_KEY': KEY}, http=server)
        self.assertEqual(0, code, out + err)
        posts = server.posts()
        self.assertEqual(['https://jellyfin.example/Users/Configuration?userId=' + dashed(ALICE),
                          'https://jellyfin.example/Users/Configuration?userId=' + dashed(BOB)], [p[1] for p in posts])
        for user_id, audio, subtitles in ((dashed(ALICE), True, True), (dashed(BOB), True, False)):
            posted = server.users[user_id]
            expected = dict(before[user_id], RememberAudioSelections=audio, RememberSubtitleSelections=subtitles)
            del expected['CastReceiverId']
            self.assertEqual(expected, posted)
        self.assertEqual(before[dashed(CAROL)], server.users[dashed(CAROL)])
        for _, _, headers, _ in server.requests:
            self.assertEqual(f'MediaBrowser Token="{KEY}"', headers['Authorization'])
        self.assertIn('turned on audio and subtitles', out)

    def test_apply_never_turns_a_setting_off_and_skips_people_already_on(self):
        server = FakeJellyfin({dashed(ALICE): configuration(audio=True, subtitles=True), dashed(BOB): configuration(audio=True, subtitles=True)})
        code, out, err = self.run_tool('--server', 'https://jellyfin.example', '--apply', environ={'JELLYFIN_API_KEY': KEY}, http=server)
        self.assertEqual(0, code, out + err)
        self.assertEqual([], server.posts())
        self.assertIn('already on', out)

    def test_apply_reports_a_missing_user_and_a_failed_save(self):
        server = FakeJellyfin({dashed(ALICE): configuration()})
        code, out, _ = self.run_tool('--server', 'https://jellyfin.example', '--apply', environ={'JELLYFIN_API_KEY': KEY}, http=server)
        self.assertEqual(0, code)
        self.assertIn('no such Jellyfin user', out)

        server = FakeJellyfin({dashed(ALICE): configuration()})
        failing = lambda method, url, headers, body: (500, b'') if method == 'POST' else server(method, url, headers, body)
        code, out, _ = self.run_tool('--server', 'https://jellyfin.example', '--apply', environ={'JELLYFIN_API_KEY': KEY}, http=failing)
        self.assertEqual(1, code)
        self.assertIn('saving failed with HTTP 500', out)

    def test_a_missing_key_is_refused(self):
        server = self.jellyfin()
        for environ in ({}, {'JELLYFIN_API_KEY': '  '}):
            code, out, err = self.run_tool('--server', 'https://jellyfin.example', '--apply', environ=environ, http=server)
            self.assertEqual(2, code)
            self.assertIn('JELLYFIN_API_KEY', err)
        self.assertEqual([], server.requests)

    def test_an_insecure_url_is_refused(self):
        server = self.jellyfin()
        for url in ('http://jellyfin.example', 'http://localhost:8096', 'http://192.168.1.20:8096', 'ftp://jellyfin.example',
                    'https://user:pw@jellyfin.example', 'jellyfin.example', None):
            args = ('--apply',) if url is None else ('--server', url, '--apply')
            code, out, err = self.run_tool(*args, environ={'JELLYFIN_API_KEY': KEY}, http=server)
            self.assertEqual(2, code, url)
            self.assertIn('Refused', err)
        self.assertEqual([], server.requests)

    def test_plain_http_to_a_literal_loopback_address_is_allowed(self):
        for url in ('http://127.0.0.1:8096', 'http://[::1]:8096/'):
            server = self.jellyfin()
            code, out, err = self.run_tool('--server', url, '--apply', environ={'JELLYFIN_API_KEY': KEY}, http=server)
            self.assertEqual(0, code, out + err)
            self.assertEqual(2, len(server.posts()))
            self.assertTrue(server.posts()[0][1].startswith(url.rstrip('/') + '/Users/Configuration?userId='))

    def test_the_key_never_appears_in_the_output(self):
        def unreachable(method, url, headers, body):
            raise OSError(f'connection refused while sending {headers["Authorization"]}')

        runs = [
            self.run_tool(environ={'JELLYFIN_API_KEY': KEY}, http=self.jellyfin()),
            self.run_tool('--server', 'https://jellyfin.example', '--apply', environ={'JELLYFIN_API_KEY': KEY}, http=self.jellyfin()),
            self.run_tool('--server', 'http://jellyfin.example', '--apply', environ={'JELLYFIN_API_KEY': KEY}, http=self.jellyfin()),
            self.run_tool('--server', 'https://jellyfin.example', '--apply', environ={'JELLYFIN_API_KEY': KEY}, http=unreachable),
        ]
        for code, out, err in runs:
            self.assertNotIn(KEY, out + err)
        self.assertEqual(1, runs[-1][0])

    def test_an_unreadable_person_file_is_reported_and_the_rest_continue(self):
        (self.folder / 'users' / (CAROL + '.json')).write_text('{"jellyfinChanges": {', encoding='utf-8')
        server = self.jellyfin()
        code, out, err = self.run_tool('--server', 'https://jellyfin.example', '--apply', environ={'JELLYFIN_API_KEY': KEY}, http=server)
        self.assertEqual(1, code)
        self.assertIn(CAROL + '.json', err)
        self.assertEqual(2, len(server.posts()))

    def test_a_folder_without_person_files_is_refused(self):
        with contextlib.redirect_stdout(io.StringIO()):
            out, err = io.StringIO(), io.StringIO()
            code = tool.main([self.temp.name], environ={}, http=self.jellyfin(), out=out, err=err)
        self.assertEqual(2, code)
        self.assertIn('users', err.getvalue())


if __name__ == '__main__':
    unittest.main()
