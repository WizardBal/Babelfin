import contextlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('bump_version', ROOT / 'tools/bump_version.py')
bump = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(bump)

# Sample files in a temporary Git repository; the real repository is never touched.
SAMPLES = {
    'project.csproj': '<Project><PropertyGroup><Version>1.4.0.0</Version><AssemblyVersion>1.4.0.0</AssemblyVersion></PropertyGroup></Project>\n',
    'README.md': ('**1.4.0.0 — Beta (`v1.4.0-beta.2`)**\n\n'
                  'Download `Babelfin-1.4.0.0.zip` from https://example.invalid/releases/tag/v1.4.0-beta.2).\n'
                  'Create `Babelfin_1.4.0.0`. Unrelated: 11.4.0.0, 1.4.0.01, v1.4.0-beta.21 and 1.4.0.0.5 stay.\n'),
    'docs/INSTALL.md': 'The [beta release](https://example.invalid/releases/tag/v1.4.0-beta.2) contains `Babelfin-1.4.0.0.zip`.\n',
    '.github/ISSUE_TEMPLATE/bug_report.yml': '      placeholder: "For example, 1.4.0.0 beta"\n',
    'CHANGELOG.md': '# Changelog\n\n## v1.4.0-beta.2 — Second beta\n\n- Notes for 1.4.0.0.\n\n## v1.3.0-beta.1 — First beta\n',
    'release-config.json': json.dumps({
        'source_url': 'https://example.invalid/releases/download/v1.4.0-beta.2/Babelfin-1.4.0.0.zip',
        'changelog': 'Second beta.'}, indent=2) + '\n',
    'client.js': "var FALLBACK_VERSION = '1.4.0.0';\n",
    'logo.png': '',
}
FILES = ['project.csproj', 'README.md', 'docs/INSTALL.md', '.github/ISSUE_TEMPLATE/bug_report.yml', 'CHANGELOG.md', 'release-config.json', 'client.js']


class BumpVersionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='babelfin-bump-')
        self.root = Path(self.temp.name)
        for name, text in SAMPLES.items():
            target = self.root / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(text.encode('utf-8'))
        (self.root / 'logo.png').write_bytes(b'\x89PNG\r\n\x00 1.4.0.0 binary')
        self.git('init', '-q')
        self.git('config', 'user.name', 'Fixture')
        self.git('config', 'user.email', 'fixture@example.invalid')
        self.git('config', 'core.autocrlf', 'false')
        self.git('add', '.')
        self.git('commit', '-qm', 'Sample release files')

    def tearDown(self):
        self.temp.cleanup()

    def git(self, *args):
        return subprocess.check_output(['git', '-C', str(self.root), *args], text=True, encoding='utf-8')

    def text(self, name):
        return (self.root / name).read_bytes().decode('utf-8')

    def snapshot(self):
        return {name: (self.root / name).read_bytes() for name in SAMPLES}

    def run_bump(self, new='1.5.0.0', tag='v1.5.0', files=FILES):
        out = io.StringIO()
        counts = bump.bump(self.root, '1.4.0.0', new, tag, files=files, out=out)
        return counts, out.getvalue()

    def test_bump_rewrites_each_listed_file_and_reports_counts(self):
        counts, report = self.run_bump()
        self.assertEqual({
            'project.csproj': 2,
            'README.md': 5,
            'docs/INSTALL.md': 2,
            '.github/ISSUE_TEMPLATE/bug_report.yml': 1,
            'CHANGELOG.md': 1,
            'release-config.json': 2,
            'client.js': 1,
        }, counts)
        for name, count in counts.items():
            self.assertIn(f'{name}: {count}\n', report)
        self.assertIn('<Version>1.5.0.0</Version><AssemblyVersion>1.5.0.0</AssemblyVersion>', self.text('project.csproj'))
        readme = self.text('README.md')
        self.assertIn('**1.5.0.0 — Release (`v1.5.0`)**', readme)
        self.assertIn('`Babelfin-1.5.0.0.zip`', readme)
        self.assertIn('/releases/tag/v1.5.0)', readme)
        self.assertIn('`Babelfin_1.5.0.0`', readme)
        self.assertIn('Unrelated: 11.4.0.0, 1.4.0.01, v1.4.0-beta.21 and 1.4.0.0.5 stay.', readme)
        self.assertIn('The [release](https://example.invalid/releases/tag/v1.5.0) contains `Babelfin-1.5.0.0.zip`.', self.text('docs/INSTALL.md'))
        self.assertIn('placeholder: "For example, 1.5.0.0"', self.text('.github/ISSUE_TEMPLATE/bug_report.yml'))
        config = json.loads(self.text('release-config.json'))
        self.assertEqual('https://example.invalid/releases/download/v1.5.0/Babelfin-1.5.0.0.zip', config['source_url'])
        self.assertEqual('Second beta.', config['changelog'])
        self.assertEqual("var FALLBACK_VERSION = '1.5.0.0';\n", self.text('client.js'))
        changelog = self.text('CHANGELOG.md')
        self.assertTrue(changelog.startswith('# Changelog\n\n## v1.5.0 — '))
        self.assertIn('## v1.4.0-beta.2 — Second beta\n\n- Notes for 1.4.0.0.\n', changelog, 'History is kept')
        self.assertLess(changelog.index('## v1.5.0'), changelog.index('## v1.4.0-beta.2'))

    def test_dirty_tree_is_refused_without_changes(self):
        (self.root / 'untracked.txt').write_text('pending', encoding='utf-8')
        before = self.snapshot()
        with self.assertRaisesRegex(bump.BumpError, 'uncommitted'):
            self.run_bump()
        self.assertEqual(before, self.snapshot())

    def test_listed_file_without_an_occurrence_fails_without_changes(self):
        (self.root / 'NOTES.md').write_text('No version here.\n', encoding='utf-8')
        self.git('add', 'NOTES.md')
        self.git('commit', '-qm', 'Notes')
        before = self.snapshot()
        with self.assertRaisesRegex(bump.BumpError, 'NOTES.md'):
            self.run_bump(files=FILES + ['NOTES.md'])
        self.assertEqual(before, self.snapshot())
        with self.assertRaisesRegex(bump.BumpError, 'missing.txt'):
            self.run_bump(files=FILES + ['missing.txt'])
        self.assertEqual(before, self.snapshot())

    def test_invalid_versions_and_tags_are_refused(self):
        for new, tag in (('1.5.0.0', 'v1.6.0'), ('1.5.0.0', '1.5.0'), ('1.5.0.0', 'v1.5.0-beta.0'),
                         ('1.5.0.0', 'v1.5.0-rc.1'), ('1.5.0.1', 'v1.5.0'), ('1.4.0.0', 'v1.4.0-beta.3'),
                         ('1.05.0.0', 'v1.05.0')):
            with self.subTest(new=new, tag=tag), self.assertRaises(bump.BumpError):
                self.run_bump(new=new, tag=tag)
        self.assertIn("'1.4.0.0'", self.text('client.js'))
        counts, _ = self.run_bump(tag='v1.5.0-beta.1')
        self.assertEqual(1, counts['client.js'])
        self.assertIn('**1.5.0.0 — Beta (`v1.5.0-beta.1`)**', self.text('README.md'))
        self.assertIn('The [beta release](https://example.invalid/releases/tag/v1.5.0-beta.1)', self.text('docs/INSTALL.md'))
        self.assertIn('placeholder: "For example, 1.5.0.0 beta"', self.text('.github/ISSUE_TEMPLATE/bug_report.yml'))

    def test_check_reports_tracked_text_files_until_the_bump(self):
        out = io.StringIO()
        self.assertFalse(bump.check(self.root, '1.4.0.0', 'v1.4.0-beta.2', out=out))
        for name in ('README.md', 'project.csproj', 'release-config.json', 'client.js'):
            self.assertIn(name + ':', out.getvalue())
        self.assertNotIn('CHANGELOG.md', out.getvalue(), 'History may name old releases')
        self.assertNotIn('logo.png', out.getvalue(), 'Binary files are skipped')
        self.run_bump()
        out = io.StringIO()
        self.assertTrue(bump.check(self.root, '1.4.0.0', 'v1.4.0-beta.2', out=out), out.getvalue())

    def test_cli_check_uses_the_configured_tag_and_exit_codes(self):
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(1, bump.main(['1.4.0.0', '--check', '--root', str(self.root)]))
            self.run_bump()
            self.assertEqual(0, bump.main(['1.4.0.0', '--check', '--old-tag', 'v1.4.0-beta.2', '--root', str(self.root)]))

    def test_repository_file_list_names_files_that_exist(self):
        for name in bump.FILES:
            self.assertTrue((ROOT / name).is_file(), name)
        self.assertNotIn('.github/workflows/verify.yml', bump.FILES, 'The workflow reads the version at run time')


if __name__ == '__main__':
    unittest.main()
