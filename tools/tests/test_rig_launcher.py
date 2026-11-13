"""The integration rig's launcher, crash handling and polling, without Docker, Jellyfin or a network."""
import contextlib
import importlib
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
with patch.object(sys, 'path', [str(ROOT / 'tools/rig'), *sys.path]):
    rig = importlib.import_module('rig')
    checks = importlib.import_module('checks')
    checks_playback = importlib.import_module('checks_playback')

IMAGE = 'ghcr.io/jellyfin/jellyfin:12.2@sha256:' + 'c' * 64


class FakeProcess:
    """A Popen stand-in: running until wait() or kill()."""

    def __init__(self, args, **kwargs):
        self.args, self.kwargs, self.pid, self.returncode, self.killed = args, kwargs, 4242, None, False

    def poll(self):
        return self.returncode

    def wait(self, timeout=None):
        self.returncode = 0
        return 0

    def terminate(self):
        self.returncode = 0

    def kill(self):
        self.killed = True
        self.returncode = -9


class ErrorApi:
    """Every request answers 500 with an empty body, like a server whose endpoints all fail."""

    def __init__(self, base='http://127.0.0.1:1'):
        self.base, self.token, self.user_id, self.calls = base, None, 'u', []

    def call(self, method, path, body=None, params=None, headers=None, raw=False, timeout=None):
        self.calls.append((method, path, body, params))
        return 500, None, {}

    def get(self, path, **params):
        return self.call('GET', path, params=params)

    def post(self, path, body=None, **params):
        return self.call('POST', path, body=body, params=params)

    def put(self, path, body=None, **params):
        return self.call('PUT', path, body=body, params=params)

    def delete(self, path, **params):
        return self.call('DELETE', path, params=params)


class Recorder:
    def __init__(self):
        self.lines = []

    def __call__(self, ok, what):
        self.lines.append(('PASS ' if ok else 'FAIL ') + what)


def plugin_folder(root):
    folder = Path(root) / 'plugin'
    folder.mkdir()
    (folder / 'Jellyfin.Plugin.Babelfin.dll').write_bytes(b'dll fixture')
    (folder / 'meta.json').write_text(json.dumps({'version': '9.8.7.6'}), encoding='utf-8')
    return folder


class RigLauncherTests(unittest.TestCase):
    def setUp(self):
        rig.failures = 0

    def tearDown(self):
        rig.failures = 0

    def test_docker_command_mounts_each_folder_at_the_same_path_and_uses_the_image_runtime(self):
        data = Path('/runner/rig/babelfin-rig/run-3')
        media = Path('/runner/rig/media')
        self.assertEqual(rig.docker_command(IMAGE, data, (media,), 'babelfin-rig-run-3-77'), [
            'docker', 'run', '--rm', '--init', '--name', 'babelfin-rig-run-3-77', '--network', 'host', '--no-healthcheck',
            '-v', f'{data}:{data}', '-v', f'{media}:{media}', IMAGE,
            '--datadir', str(data), '--configdir', str(data / 'config'), '--cachedir', str(data / 'cache'),
            '--logdir', str(data / 'log'), '--webdir', '/jellyfin/jellyfin-web', '--ffmpeg', '/usr/lib/jellyfin-ffmpeg/ffmpeg'])

    def test_container_launch_writes_the_port_and_records_a_unique_container_name(self):
        with tempfile.TemporaryDirectory(prefix='babelfin-rig-launch-') as folder:
            data = Path(folder) / 'run-1'
            media = Path(folder) / 'media'
            data.mkdir()
            started = []
            with patch.object(rig.subprocess, 'Popen', side_effect=lambda args, **kw: started.append(FakeProcess(args, **kw)) or started[-1]):
                proc = rig.start_jellyfin(None, data, 8123, image=IMAGE, mounts=(media,))
                proc.kwargs['stdout'].close()
            name = f'babelfin-rig-run-1-{os.getpid()}'
            self.assertEqual(proc.container, name)
            self.assertEqual(proc.args, rig.docker_command(IMAGE, data, (media,), name))
            self.assertIn('<InternalHttpPort>8123</InternalHttpPort>', (data / 'config' / 'network.xml').read_text(encoding='utf-8'))

    def test_portable_launch_is_unchanged(self):
        with tempfile.TemporaryDirectory(prefix='babelfin-rig-portable-') as folder:
            runtime = Path(folder) / 'jellyfin'
            (runtime / 'jellyfin-web').mkdir(parents=True)
            data = Path(folder) / 'run-1'
            data.mkdir()
            with patch.object(rig.subprocess, 'Popen', side_effect=FakeProcess):
                proc = rig.start_jellyfin(runtime, data, 8097)
                proc.kwargs['stdout'].close()
            self.assertEqual(proc.args, [str(runtime / 'jellyfin.exe'), '--datadir', str(data), '--configdir', str(data / 'config'),
                                         '--cachedir', str(data / 'cache'), '--logdir', str(data / 'log'), '--webdir', str(runtime / 'jellyfin-web')])
            self.assertEqual(proc.kwargs['cwd'], str(runtime))
            self.assertFalse(hasattr(proc, 'container'))

    def test_jellyfin_and_docker_image_are_mutually_exclusive_and_one_is_required(self):
        for argv in (['--jellyfin', 'x', '--docker-image', IMAGE], []):
            with self.subTest(argv=argv), contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                rig.parse_args(argv)
        self.assertEqual(rig.parse_args(['--docker-image', IMAGE]).docker_image, IMAGE)
        self.assertEqual(rig.parse_args(['--jellyfin', 'x']).jellyfin, 'x')

    def test_e2e_arguments_are_repeatable_and_passed_to_the_browser_tests(self):
        args = rig.parse_args(['--jellyfin', 'x', '--e2e', '--e2e-arg=--serial', '--e2e-arg=--skip', '--e2e-arg', '20,36'])
        self.assertEqual(args.e2e_arg, ['--serial', '--skip', '20,36'])
        runs = []
        with patch.object(rig.shutil, 'which', return_value='node'), \
                patch.object(rig.subprocess, 'run', side_effect=lambda cmd, **kw: runs.append(cmd) or subprocess.CompletedProcess(cmd, 0)), \
                contextlib.redirect_stdout(io.StringIO()):
            rig.run_e2e('http://127.0.0.1:8097', args.e2e_arg)
        self.assertEqual(runs, [['node', str(ROOT / 'tools/rig/e2e/run.js'), '--base', 'http://127.0.0.1:8097', '--serial', '--skip', '20,36']])

    def test_crashing_checks_are_a_failure_the_summary_still_runs_and_the_container_is_removed(self):
        with tempfile.TemporaryDirectory(prefix='babelfin-rig-crash-') as folder:
            media = Path(folder) / 'media'
            media.mkdir()
            plugin = plugin_folder(folder)
            docker_calls, started = [], []

            def popen(args, **kwargs):
                started.append(FakeProcess(args, **kwargs))
                return started[-1]

            def run(cmd, **kwargs):
                docker_calls.append(cmd)
                return subprocess.CompletedProcess(cmd, 0)

            out = io.StringIO()
            with patch.dict(os.environ, {'BABELFIN_RIG_TEMP': folder}), \
                    patch.object(rig.subprocess, 'Popen', side_effect=popen), \
                    patch.object(rig.subprocess, 'run', side_effect=run), \
                    patch.object(rig, 'wait_healthy', return_value=True), \
                    patch.object(rig, 'run_session', side_effect=RuntimeError('500 from Admin/Settings')), \
                    contextlib.redirect_stdout(out), contextlib.redirect_stderr(io.StringIO()):
                code = rig.main(['--docker-image', IMAGE, '--plugin', str(plugin), '--media', str(media)])
            started[0].kwargs['stdout'].close()
            text = out.getvalue()
            name = started[0].container
            self.assertEqual(code, 1)
            self.assertIn("FAIL rig checks crashed: RuntimeError('500 from Admin/Settings')", text)
            self.assertIn('PASS no Babelfin errors in the server log', text)
            self.assertTrue(text.rstrip().endswith('1 FAILURES'), text)
            self.assertIn(['docker', 'stop', '-t', '20', name], docker_calls)
            self.assertEqual(docker_calls[-1], ['docker', 'rm', '-f', name])
            self.assertLess(docker_calls.index(['docker', 'stop', '-t', '20', name]), docker_calls.index(['docker', 'rm', '-f', name]))

    def test_container_is_removed_when_the_run_is_interrupted(self):
        with tempfile.TemporaryDirectory(prefix='babelfin-rig-interrupt-') as folder:
            media = Path(folder) / 'media'
            media.mkdir()
            plugin = plugin_folder(folder)
            docker_calls, started = [], []
            with patch.dict(os.environ, {'BABELFIN_RIG_TEMP': folder}), \
                    patch.object(rig.subprocess, 'Popen', side_effect=lambda args, **kw: started.append(FakeProcess(args, **kw)) or started[-1]), \
                    patch.object(rig.subprocess, 'run', side_effect=lambda cmd, **kw: docker_calls.append(cmd) or subprocess.CompletedProcess(cmd, 0)), \
                    patch.object(rig, 'wait_healthy', side_effect=KeyboardInterrupt), \
                    contextlib.redirect_stdout(io.StringIO()), self.assertRaises(KeyboardInterrupt):
                rig.main(['--docker-image', IMAGE, '--plugin', str(plugin), '--media', str(media)])
            started[0].kwargs['stdout'].close()
            self.assertTrue(started[0].killed)
            self.assertEqual(docker_calls, [['docker', 'rm', '-f', started[0].container]])

    def test_server_errors_in_the_checks_become_failures_instead_of_a_crash(self):
        record = Recorder()
        checks.run_checks(ErrorApi(), record, None)
        failed = [line for line in record.lines if line.startswith('FAIL ')]
        self.assertIn("FAIL the 'Babelfin: refresh library facts' task is registered", failed)
        self.assertTrue(any('Admin/Settings could not be read' in line for line in failed), failed)
        # The run reached its last check instead of stopping at the first empty body.
        self.assertTrue(record.lines[-1].startswith('FAIL GET /Babelfin/Languages: 500'), record.lines[-1])

    def test_libraries_are_added_with_every_online_fetcher_off(self):
        api = ErrorApi()
        rig.add_library(api, 'Anime', 'tvshows', Path('/media/Anime'))
        options = api.calls[0][2]['LibraryOptions']['TypeOptions']
        self.assertEqual([o['Type'] for o in options], ['Series', 'Season', 'Episode', 'Movie'])
        for option in options:
            for key in ('MetadataFetchers', 'MetadataFetcherOrder', 'ImageFetchers', 'ImageFetcherOrder', 'ImageOptions'):
                self.assertEqual(option[key], [], (option['Type'], key))


class FakeClock:
    def __init__(self):
        self.now, self.sleeps = 100.0, []

    def clock(self):
        return self.now

    def sleep(self, seconds):
        self.sleeps.append(seconds)
        self.now += seconds


class PollingTests(unittest.TestCase):
    def test_returns_as_soon_as_the_condition_holds(self):
        clock, reads = FakeClock(), iter([1, 2, 3, 4])
        value = checks_playback.poll(lambda: next(reads), lambda v: v == 3, timeout=10, interval=0.5, clock=clock.clock, sleep=clock.sleep)
        self.assertEqual(value, 3)
        self.assertEqual(clock.sleeps, [0.5, 0.5])

    def test_no_sleep_when_the_first_read_holds(self):
        clock = FakeClock()
        self.assertEqual(checks_playback.poll(lambda: 'ok', lambda v: v == 'ok', timeout=10, clock=clock.clock, sleep=clock.sleep), 'ok')
        self.assertEqual(clock.sleeps, [])

    def test_raises_at_the_deadline_with_the_last_value_after_a_final_read(self):
        clock, reads = FakeClock(), []

        def read():
            reads.append(clock.now)
            return len(reads)

        with self.assertRaises(checks_playback.PollTimeout) as raised:
            checks_playback.poll(read, lambda v: False, timeout=2, interval=0.75, what='the write', clock=clock.clock, sleep=clock.sleep)
        self.assertEqual(clock.sleeps, [0.75, 0.75, 0.5])
        self.assertEqual(reads[-1], 102.0)
        self.assertEqual(raised.exception.last, len(reads))
        self.assertIn('the write did not hold within 2 s', str(raised.exception))
        self.assertIsInstance(raised.exception, TimeoutError)

    def test_settled_returns_the_last_value_instead_of_raising(self):
        clock, reads = FakeClock(), iter(range(100))
        value = checks_playback.settled(lambda: next(reads), lambda v: False, timeout=1, interval=0.5, clock=clock.clock, sleep=clock.sleep)
        self.assertEqual(value, 2)


if __name__ == '__main__':
    unittest.main()
