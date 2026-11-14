'use strict';
// Public documentation contracts; standard libraries only, with no server or credentials.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const root = path.resolve(__dirname, '../..');
const read = file => fs.readFileSync(path.join(root, file), 'utf8').replace(/\r\n/g, '\n');
const readme = read('README.md');
const contributing = read('CONTRIBUTING.md');
const install = read('docs/INSTALL.md');
const dataDoc = read('docs/DATA-AND-REMOVAL.md');
const settingsDoc = read('docs/SETTINGS.md');
const adminDoc = read('docs/ADMIN.md');
const appsDoc = read('docs/APPS.md');
// Pages written for people who install and use Babelfin; the release script rewrites only README.md and docs/INSTALL.md.
const newPages = ['docs/SETTINGS.md', 'docs/ADMIN.md', 'docs/APPS.md'];
const releasing = read('docs/RELEASING.md');
const notice = read('NOTICE');
const changelog = read('CHANGELOG.md');
const release = JSON.parse(read('release-config.json'));
const workflow = read('.github/workflows/verify.yml');
const native = read('tools/native-policy-check/README.md');
// The project file holds the version; release-config.json's source_url names the tag.
const projectVersion = /<Version>(\d+\.\d+\.\d+\.0)<\/Version>/.exec(read('plugin/src/Jellyfin.Plugin.Babelfin/Jellyfin.Plugin.Babelfin.csproj'));
const releaseTag = /\/releases\/download\/(v\d+\.\d+\.\d+(?:-beta\.[1-9]\d*)?)\/Babelfin-/.exec(release.source_url);
const escapeRegExp = text => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

function section(document, title) {
    const heading = '## ' + title + '\n';
    assert.equal(document.split(heading).length, 2, 'Expected exactly one ' + title + ' section');
    return document.split(heading)[1].split('\n## ')[0];
}

function subsection(document, title) {
    const heading = '\n### ' + title + '\n';
    assert.equal(document.split(heading).length, 2, 'Expected exactly one ' + title + ' subsection');
    return document.split(heading)[1].split(/\n##+ /)[0];
}

const slug = line => line.replace(/^#+ /, '').toLowerCase().replace(/[^\w\s-]/g, '').trim().replace(/\s+/g, '-');
const headingSlugs = text => text.replace(/\r\n/g, '\n').split('\n').filter(line => /^#{1,6} /.test(line)).map(slug);

// Every relative link and #anchor in a Markdown file names an existing file and heading.
function assertLinksResolve(file) {
    const text = read(file);
    for (const match of text.matchAll(/\]\(([^)\s]+)\)/g)) {
        const target = match[1];
        if (/^[a-z][a-z0-9+.-]*:/i.test(target)) continue;
        const [relative, anchor] = target.split('#');
        const resolved = relative ? path.resolve(root, path.dirname(file), relative) : path.join(root, file);
        assert.ok(fs.existsSync(resolved), file + ' links to missing ' + target);
        if (anchor && resolved.endsWith('.md')) {
            assert.ok(headingSlugs(fs.readFileSync(resolved, 'utf8')).includes(anchor), file + ' links to missing anchor ' + target);
        }
    }
}

test('README and CONTRIBUTING share one complete AI disclosure and bounded verification claims', () => {
    const disclosures = document => document.split(/\n\s*\n/).filter(p => /^AI tools are used for development\b/.test(p));
    const a = disclosures(readme), b = disclosures(contributing);
    assert.equal(a.length, 1, 'README needs one AI disclosure');
    assert.equal(b.length, 1, 'CONTRIBUTING needs the same disclosure');
    assert.equal(a[0], b[0]);
    assert.equal(a[0], disclosures(notice)[0]);
    assert.match(a[0], /AI tools are used for development, review and all translations/);
    assert.match(a[0], /Automated integration tests use Jellyfin Web on a disposable Jellyfin 12\.2 test instance/);
    assert.match(a[0], /Tested with Jellyfin 12\.4 and the Jellyfin Android app on Google Pixel 11 Pro XL/);
    assert.match(a[0], /Android TV, Swiftfin, Streamyfin and physical TVs have not been tested/);
    assert.equal((readme.match(/\ball translations\b/g) || []).length, 1, 'Do not repeat the disclosure near development instructions');
    for (const document of [readme, contributing]) assert.doesNotMatch(document, /Much of the code|This project was primarily developed|\*\*AI-developed project:/);
});

test('public prose avoids observer and maintainer narrative', () => {
    const files = ['README.md', 'CONTRIBUTING.md', 'NOTICE', 'CHANGELOG.md', 'SECURITY.md',
        'docs/API.md', 'docs/TESTING-COVERAGE.md', ...newPages, 'tools/native-policy-check/README.md',
        'tools/tests/ui-smoke/README.md', '.github/ISSUE_TEMPLATE/bug_report.yml',
        '.github/ISSUE_TEMPLATE/feature_request.yml', '.github/ISSUE_TEMPLATE/config.yml',
        'release-config.json', 'tools/package.py'];
    const observerVoice = /the owner reports|owner-reported|without reported issues|(?:app|Babelfin|server) versions? (?:were|was) not recorded|app version, player mode and Babelfin version were not recorded|WizardBal maintains the project|verified by (?:the )?owner|\bI (?:use|build|maintain|haven.t tested)\b/i;
    for (const file of files) assert.doesNotMatch(read(file), observerVoice, file);
});

test('release notes describe the current release, keep the first beta as history and prescribe no upgrade from private releases', () => {
    assert.ok(releaseTag, 'release-config.json names the release tag');
    const tag = releaseTag[1];
    const current = section(changelog, tag + ' — Jellyfin settings left intact and a sturdier server hook');
    assert.match(release.changelog, /^Jellyfin settings left intact and a sturdier server hook\./);
    assert.match(changelog, /^## v0\.19\.0-beta\.1 — First public beta$/m, 'Keep the first public beta as history');
    assert.ok(changelog.indexOf('## ' + tag) < changelog.indexOf('## v0.19.0-beta.1'), 'List the newest release first');
    for (const notes of [changelog, release.changelog]) {
        assert.doesNotMatch(notes, /Existing installations|previous (?:beta|release)|upgrade from|phase[ -]?b|\bM4\b|0\.14\.0\.0/i);
    }
    for (const notes of [current, release.changelog]) {
        assert.doesNotMatch(notes, /\b(?:I|we|our|you|your)\b|\bpreviously\b|\bthis fix\b/i);
        assert.match(notes, /Android TV, Swiftfin, Streamyfin and physical TVs have not been tested/);
        assert.match(notes, /disposable Jellyfin 12\.2 test instance/);
        assert.match(notes, /download all settings before installing/i);
    }
    // Only what was checked for this release is claimed; app and device tests are named once they have been repeated.
    for (const notes of [current, release.changelog]) {
        assert.match(notes, /binding checks against Jellyfin 12\.2 and 12\.4/);
        assert.match(notes, /The Jellyfin Android app and Jellyfin Desktop have not been retested with this release\./);
        assert.doesNotMatch(notes, /Tested with Jellyfin 12\.4/);
    }
    // The release before this one stays as history, with the devices it was tested on.
    const earlier = changelog.match(/^## (v0\.20\.0-beta\.1 — Track choices across autoplay and native players)$/m);
    assert.ok(earlier, 'Keep the release before this one as history');
    assert.match(section(changelog, earlier[1]), /Tested with Jellyfin 12\.4, the Jellyfin Android app 2\.7\.3 on Google Pixel 11 Pro XL and Jellyfin Desktop 2\.0\.0 on Linux/);
    assert.match(section(changelog, 'v0.19.0-beta.1 — First public beta'), /Tested with Jellyfin 12\.4 and the Jellyfin Android app on Google Pixel 11 Pro XL/);
    assert.match(readme, /New catalog installations allow automatic plugin updates/);
    assert.match(readme, /Manual installation/);
});

test('release version, tag and file names agree across the project, README, release config and workflow', () => {
    const version = projectVersion;
    assert.ok(version, 'The project needs a literal four-part version ending in .0');
    assert.ok(releaseTag, 'release-config.json source_url needs a vX.Y.Z or vX.Y.Z-beta.N tag');
    const tag = releaseTag[1];
    assert.match(tag, new RegExp('^v' + escapeRegExp(version[1].replace(/\.0$/, '')) + '(?:-beta\\.[1-9]\\d*)?$'), 'The tag names the project version');
    assert.ok(read('plugin/src/Jellyfin.Plugin.Babelfin/Assets/client.js').includes("FALLBACK_VERSION = '" + version[1] + "';"), 'client.js fallback version');
    assert.ok(readme.includes('**' + version[1] + ' — ' + (tag.includes('-beta.') ? 'Beta' : 'Release') + ' (`' + tag + '`)**'), 'README version header');
    assert.equal(release.source_url, 'https://github.com/WizardBal/Babelfin/releases/download/' + tag + '/Babelfin-' + version[1] + '.zip');
    assert.ok(readme.includes('/releases/tag/' + tag + ')') && releasing.includes('--tag ' + tag + ' '), 'README release links');
    assert.ok(changelog.startsWith('# Changelog\n\n## ' + tag + ' — '), 'The newest CHANGELOG section is the current tag');
    assert.ok(install.includes('Babelfin-' + version[1] + '.zip'), 'Current ZIP name');
    for (const document of [readme, install, releasing]) assert.doesNotMatch(document, new RegExp('Babelfin[-_](?!' + escapeRegExp(version[1]) + '(?![\\d]))\\d+\\.\\d+\\.\\d+\\.\\d+'), 'No other version in file names');
    // The workflow reads the version and tag at run time instead of repeating them.
    assert.ok(!workflow.includes(version[1]) && !workflow.includes(tag), 'Workflow repeats the version or tag');
    assert.doesNotMatch(workflow, /Babelfin[-_]\d+\.\d+/, 'Workflow file names use the computed version');
    const reader = workflow.split(/^      - name: /m).find(step => step.startsWith('Read release version and tag\n'));
    assert.ok(reader, 'Compute the version and tag once');
    assert.match(reader, /^\s+id: release$/m);
    assert.match(reader, /package\.read_version\(\)/);
    assert.match(reader, /\['source_url'\]/);
    assert.match(reader, /GITHUB_OUTPUT/);
    assert.ok(workflow.indexOf('Read release version and tag') < workflow.indexOf('Auth and UI regressions'), 'Read the version early');
});

test('the source archive accepts numbered beta tags and plain stable tags', () => {
    const archive = read('tools/source_archive.py');
    assert.match(archive, /re\.escape\(stable_tag\) \+ r'\(\?:-beta\\\.\[1-9\]\[0-9\]\*\)\?'/);
});

test('version bumps use one documented tool', () => {
    const tool = read('tools/bump_version.py');
    assert.match(tool, /--check/);
    assert.match(tool, /--tag/);
    const releases = section(contributing, 'Releases');
    assert.match(releases, /python tools\/bump_version\.py OLD NEW --tag NEWTAG/);
    assert.match(releases, /--check/);
});

test('API documentation belongs to development, with screenshot content kept together', () => {
    const screenshots = section(readme, 'Screenshots');
    assert.equal((screenshots.match(/!\[/g) || []).length, 3);
    assert.doesNotMatch(screenshots, /docs\/API\.md/);
    assert.match(section(readme, 'Development and testing'), /\[HTTP API\]\(docs\/API\.md\)/);
});

test('GPLv3 license and immutable upstream notices accompany the project copyright', () => {
    const notice = section(readme, 'License');
    assert.match(notice, /Copyright \(c\) 2026 WizardBal\./);
    assert.match(notice, /`GPL-3\.0-only`/);
    for (const file of ['LICENSE', 'NOTICE']) assert.ok(notice.includes('[' + file + '](' + file + ')'));
    assert.match(notice, /use, modification, forks and commercial use/);
    assert.match(notice, /corresponding source/);
    assert.match(notice, /No paid commercial license is required/);
    assert.match(notice, /do not claim legal clearance/);
    const license = read('LICENSE');
    assert.match(license, /^\s*GNU GENERAL PUBLIC LICENSE\n\s+Version 3, 29 June 2007/);
    assert.match(license, /Copyright \(C\) 2007 Free Software Foundation/);
    assert.match(license, /Everyone is permitted to copy and distribute verbatim copies/);
    assert.doesNotMatch(license, /Copyright \(c\) 2026 WizardBal/);
    const upstream = read('NOTICE');
    assert.match(upstream, /Jellyfin Project contributors/);
    assert.match(upstream, /blob\/[0-9a-f]{40}\/Emby\.Server\.Implementations\/Library\/MediaStreamSelector\.cs/);
    assert.match(upstream, /iso6392\.txt/);
    assert.match(upstream, /Local modifications/);
    assert.match(upstream, /GPL-3\.0-only/);
});

test('required installation-method field allows catalog, manual and uncertain reports', () => {
    const form = read('.github/ISSUE_TEMPLATE/bug_report.yml');
    const fields = form.split(/^  - type: /m).slice(1);
    const methods = fields.filter(field => /^\s+id: installation_method$/m.test(field));
    assert.equal(methods.length, 1, 'Missing or duplicate installation-method field');
    assert.match(methods[0], /^dropdown\n/);
    assert.match(methods[0], /^\s+required: true$/m);
    for (const option of ['Plugin catalog', 'Manual file copy', 'Other / not sure']) {
        assert.ok(methods[0].includes('        - ' + option + '\n'), 'Missing installation option: ' + option);
    }
    const ids = fields.flatMap(field => [...field.matchAll(/^\s+id: (\S+)$/gm)].map(match => match[1]));
    assert.equal(new Set(ids).size, ids.length, 'GitHub form field IDs must be unique');
    for (const id of ['jellyfin_version', 'babelfin_version', 'app_version', 'player_mode', 'sanitized_logs']) {
        const field = fields.find(field => field.includes('    id: ' + id + '\n'));
        assert.ok(field, 'Keep the ' + id + ' field');
        assert.match(field, /^\s+required: true$/m);
    }
    assert.match(form, /Do not upload your full Jellyfin configuration or Babelfin settings export/);
});

test('benchmark instructions keep measurement scope without machine details or recorded results', () => {
    const machineDetails = /\b(?:AMD|Intel|Ryzen)\b|\bbuild\s+\d{4,}\b|\b\d+\s+(?:cores|logical processors)\b|\.NET\s+\d+\.\d+\.\d+/i;
    assert.doesNotMatch(native, machineDetails, 'Public instructions must not disclose recorded host details');
    assert.doesNotMatch(native, /^## Recorded performance$/m);
    assert.doesNotMatch(native, /^\|[^|\n]+\|(?:\s*[\d,.]+\s*\|){2,}/m, 'Do not publish the old timing/allocation table');
    // Catch model/build/core/runtime variants without rejecting software prerequisites or oracle identity.
    for (const detail of ['AMD Sample Processor', 'Intel Sample Processor', 'Windows build 12345', 'build 12345', '8 cores', '12 logical processors', '.NET 1.2.3']) assert.match(detail, machineDetails);
    for (const prerequisite of ['.NET 10 SDK', 'Jellyfin 12.2 runtime', 'Emby.Server.Implementations 12.2.0.0']) assert.doesNotMatch(prerequisite, machineDetails);
    const performance = section(native, 'Benchmark measurements');
    assert.equal((performance.match(/--benchmark-only/g) || []).length, 2, 'Document both Release benchmark invocations');
    assert.equal((performance.match(/--configuration Release/g) || []).length, 2);
    assert.match(performance, /\$env:DOTNET_TieredCompilation = '0'/);
    assert.match(performance, /finally\s*\{/);
    assert.match(performance, /Remove-Item Env:DOTNET_TieredCompilation/);
    assert.match(performance, /\$env:DOTNET_TieredCompilation = \$previousTiering/);
    assert.match(performance, /15 tracks/);
    assert.match(performance, /at least 500 ms.*seven samples/);
    assert.match(performance, /20,000 decisions.*5,000/);
    assert.match(performance, /medians of sample means, not individual-request percentiles/);
    assert.match(performance, /excludes resolver cache misses, server\/network I\/O and full playback workload/);
    assert.match(performance, /not a production playback latency guarantee/);
    assert.match(performance, /Keep raw output in private artifacts and remove machine details before sharing/);
});

test('both CI platforms gate feature regressions with pinned actions and read-only permissions', () => {
    assert.match(workflow, /os: \[ubuntu-latest, windows-latest\]/);
    const sharedSteps = workflow.split(/^      - name: /m).slice(1).filter(step => step.startsWith('Auth and UI regressions\n'));
    assert.equal(sharedSteps.length, 1, 'Expected one shared Auth and UI step');
    const commands = [...sharedSteps[0].matchAll(/^\s+run: (node --test .+)$/gm)].map(match => match[1].split(/\s+/).slice(2));
    assert.equal(commands.length, 1, 'Expected one shared Node gate for both matrix platforms');
    for (const testFile of ['admin-regression', 'docs', 'auth-regression', 'browser-driver', 'preference-ui', 'release-ui', 'web-lifecycle', 'web-regression']) {
        assert.ok(commands[0].includes('tools/tests/' + testFile + '.test.js'), 'Keep gate: ' + testFile);
    }
    const actions = [...workflow.matchAll(/^\s+(?:- )?uses: (\S+)/gm)].map(match => match[1]);
    assert.ok(actions.length >= 4);
    for (const action of actions) assert.match(action, /^actions\/[\w-]+@[a-f0-9]{40}$/);
    assert.match(workflow, /^permissions:\n  contents: read\n/m);
    assert.doesNotMatch(workflow, /^\s*permissions:\s*(?:write-all|read-all|\{)/m);
    // Only the tag-only draft-release job may write, and only repository contents.
    const [beforeRelease, releaseJob] = workflow.split(/^  release:\n/m);
    assert.ok(releaseJob, 'Expected the draft-release job last');
    assert.doesNotMatch(beforeRelease, /^\s*[\w-]+:\s*write\b/m);
    assert.deepEqual([...workflow.matchAll(/^\s*([\w-]+):\s*write\b/gm)].map(match => match[1]), ['contents']);
    assert.match(releaseJob, /^    permissions:\n      contents: write\n/m);
    assert.doesNotMatch(workflow, /\bpull_request_target\b/);
    assert.match(workflow, /persist-credentials: false/);
});

test('CI builds main, version tags and pull requests once each, within bounded time', () => {
    assert.match(workflow, /^on:\n(?:  #.*\n)?  push:\n    branches: \[main\]\n    tags: \['v\[0-9\]\*'\]\n  pull_request:\n  workflow_dispatch:\n/m);
    for (const minutes of [...workflow.matchAll(/^    timeout-minutes: (\d+)$/gm)].map(match => Number(match[1]))) {
        assert.ok(minutes <= 30, 'Job timeouts stay close to the measured run time');
    }
    const steps = workflow.split(/^      - name: /m).slice(1);
    const dotnet = steps.filter(step => /^\s+run: dotnet /m.test(step));
    assert.equal(dotnet.length, 6);
    for (const step of dotnet) assert.match(step, /^\s+timeout-minutes: \d+$/m, step.split('\n')[0]);
});

test('the binding check runs against Jellyfin 12.2 and 12.4 and the native TV browser tests run in CI', () => {
    const steps = workflow.split(/^      - name: /m).slice(1);
    for (const version of ['12.2', '12.4']) {
        const step = steps.find(item => item.startsWith('Jellyfin ' + version + ' binding and JIT\n'));
        assert.ok(step, 'Bind against Jellyfin ' + version);
        assert.match(step, new RegExp('^\\s+BABELFIN_BINDTEST_JELLYFIN: ' + escapeRegExp(version) + '\\.0$', 'm'));
        assert.match(step, /--property:JellyfinVersion="\$BABELFIN_BINDTEST_JELLYFIN"/);
    }
    const app = read('plugin/bindtest/app/App.csproj');
    assert.match(app, /<JellyfinVersion Condition="'\$\(JellyfinVersion\)' == ''">12\.2\.0<\/JellyfinVersion>/);
    assert.equal((app.match(/Version="\$\(JellyfinVersion\)"/g) || []).length, 5, 'Every Jellyfin package follows JellyfinVersion');
    const shared = steps.find(step => step.startsWith('Auth and UI regressions\n'));
    assert.match(shared, /^\s+BF_TV_BROWSER: '1'/m);
});

test('the Jellyfin integration workflow runs only on demand and on a schedule, read-only, with pinned actions and images', () => {
    const integration = read('.github/workflows/integration.yml');
    const triggers = integration.split(/^on:\n/m)[1].split(/^\S/m)[0];
    assert.match(triggers, /^  workflow_dispatch:$/m);
    assert.match(triggers, /^  schedule:$/m);
    assert.deepEqual([...triggers.matchAll(/^  ([\w-]+):/gm)].map(match => match[1]), ['workflow_dispatch', 'schedule'], 'No push or pull_request trigger');
    assert.doesNotMatch(integration, /\bpull_request(?:_target)?\b|^\s+push:/m);
    assert.match(integration, /^permissions:\n  contents: read\n/m);
    assert.doesNotMatch(integration, /^\s*[\w-]+:\s*write\b/m);
    assert.doesNotMatch(integration, /\bsecrets\./);
    const actions = [...integration.matchAll(/^\s+(?:- )?uses: (\S+)/gm)].map(match => match[1]);
    assert.ok(actions.length >= 4);
    for (const action of actions) {
        assert.match(action, /^actions\/[\w-]+@[a-f0-9]{40}$/);
        assert.ok(workflow.includes('uses: ' + action + ' '), 'Reuse an action pin from verify.yml: ' + action);
    }
    assert.match(integration, /persist-credentials: false/);
    const images = [...integration.matchAll(/^\s+image: (\S+)$/gm)].map(match => match[1]);
    assert.deepEqual(images.map(image => image.split('@')[0]), ['ghcr.io/jellyfin/jellyfin:12.2', 'ghcr.io/jellyfin/jellyfin:12.4']);
    for (const image of images) assert.match(image, /@sha256:[a-f0-9]{64}$/);
    assert.match(integration, /tools\/rig\/rig\.py \\\n\s+--docker-image "\$JELLYFIN_IMAGE"/);
    assert.match(integration, /v3-flatcontainer\/jellyfin\.controller\/index\.json/);
});

test('a pushed release tag gets a draft release with the exact files CI built and tested', () => {
    const releaseJob = workflow.split(/^  release:\n/m)[1];
    assert.ok(releaseJob);
    assert.match(releaseJob, /^    needs: \[verify, reproducibility\]$/m);
    assert.match(releaseJob, /github\.event_name == 'push' && github\.ref_type == 'tag' && github\.ref_name == needs\.verify\.outputs\.tag/);
    assert.match(workflow, /^      tag: \$\{\{ steps\.release\.outputs\.tag \}\}$/m);
    assert.match(releaseJob, /name: babelfin-linux-release-package-\$\{\{ github\.run_id \}\}-\$\{\{ github\.run_attempt \}\}/);
    assert.match(releaseJob, /tested-release\.sha256/);
    assert.match(releaseJob, /if current != recorded:/);
    assert.match(releaseJob, /release\["checksum"\] != md5/);
    assert.match(releaseJob, /gh release create "\$RELEASE_TAG" --draft --verify-tag/);
    assert.match(releaseJob, /GH_TOKEN: \$\{\{ secrets\.GITHUB_TOKEN \}\}/);
    assert.doesNotMatch(releaseJob, /actions\/checkout|--draft=false|gh release edit|catalog/);
    const contributingReleases = section(contributing, 'Releases');
    assert.match(contributingReleases, /draft/i);
    assert.match(contributingReleases, /catalog/);
});

test('owned documentation comments contain no internal phase or private-version labels', () => {
    for (const file of ['README.md', 'CONTRIBUTING.md', 'CHANGELOG.md', 'tools/native-policy-check/README.md']) {
        for (const match of read(file).matchAll(/<!--[\s\S]*?-->/g)) {
            assert.doesNotMatch(match[0], /phase[ _-]?b|\bM4\b|private[ -]?version|\b0\.(?:[0-9]|1[0-4])\.0\.0\b/i, file);
        }
    }
});

test('activity is session memory and legacy activity files remain untouched', () => {
    const history = section(dataDoc, 'Activity history and retained data');
    assert.match(history, /newest \*\*5,000\*\* activity entries in memory, newest first/);
    assert.match(history, /empties when Jellyfin restarts/);
    assert.match(history, /creates no activity files when recording or viewing/);
    assert.match(history, /Deleting an account removes that person's entries/);
    for (const name of ['babelfin/activity.jsonl', 'babelfin/activity-recovery/', 'babelfin/deleted-users/']) assert.ok(history.includes(name));
    assert.match(history, /Babelfin does not read or write legacy/);
    assert.match(history, /Existing files are left untouched and can be removed manually/);
    assert.match(history, /person settings file with a `\.deleted-\*` suffix/);
    assert.match(history, /Repaired-file backups/);
    assert.match(history, /copy backups/);
    assert.doesNotMatch(history, /16 MiB|64 MiB|quarantin|retention|compaction|back.off/i);
});

test('missing-item scheduled reports preserve settings and retained recovery exports', () => {
    assert.match(section(readme, 'Administrator setup'), /\[administrator guide\]\(docs\/ADMIN\.md\)/);
    const setup = section(adminDoc, 'Find overrides for shows and movies that no longer exist');
    assert.match(setup, /\*\*Babelfin: report missing-item overrides\*\*/);
    assert.match(setup, /\*\*Dashboard → Scheduled Tasks\*\*/);
    assert.match(setup, /runs on a daily interval and does not run at startup/);
    assert.match(setup, /run it manually from that page/);
    assert.match(setup, /reports references to missing items without removing overrides or burned-in subtitle flags/);
    assert.match(setup, /scheduled task and manual report endpoints leave saved settings and recovery files unchanged/);
    assert.match(setup, /skips active library scans and an empty or unavailable library/);
    assert.doesNotMatch(setup, /removes overrides.*after saving a per-person recovery export/);
    const history = section(dataDoc, 'Activity history and retained data');
    const recovery = history.split(/\n\s*\n/).find(paragraph => paragraph.includes('`babelfin/pruned-overrides/`'));
    assert.ok(recovery, 'Document the private recovery exports in the activity and data section');
    assert.match(recovery, /can contain account names and IDs, preferences and references to deleted titles/);
    assert.match(recovery, /do not expire automatically/);
    assert.match(recovery, /Preview a recovery export/);
    assert.match(recovery, /report-only task does not create or remove these files/);
    assert.match(section(dataDoc, 'Updates, disabling and removal') + section(dataDoc, 'Remove all Babelfin data'), /The entire `babelfin` directory/);
});

test('partial export and reset reports identify accounts and reasons without promising a full backup', () => {
    const setup = section(adminDoc, 'Back up, restore and reset settings');
    assert.match(setup, /Download all settings\*\* exports readable settings and reports any skipped accounts by name and reason/);
    assert.match(setup, /An export with skipped accounts is incomplete/);
    const reset = subsection(adminDoc, 'Reset all settings');
    assert.ok(reset.trim().startsWith('**Reset all settings** first saves a recovery export'), 'Explain the reset report and its recovery export');
    assert.match(reset, /report for skipped or failed accounts, their names and reasons, and whether server settings were reset/);
    assert.match(reset, /Skipped accounts are omitted from the backup and left unchanged/);
    assert.match(reset, /failed Jellyfin remember-flag restoration can be reported after that person's settings have already been reset/);
    assert.match(reset, /Do not treat a partial export or reset backup as a full backup/);
});

test('public support and contribution instructions use recorded scope and concrete evidence', () => {
    assert.match(section(readme, 'App support'), /\[App support and limits\]\(docs\/APPS\.md\)/);
    const support = appsDoc;
    assert.match(support, /Automated integration tests use Jellyfin Web on a disposable Jellyfin 12\.2 test instance/);
    assert.match(support, /Android TV, Swiftfin, Streamyfin and physical TVs have not been tested/);
    assert.match(support, /Tested with Jellyfin 12\.4 and the Jellyfin Android app on Google Pixel 11 Pro XL/);
    assert.match(support, /^## Tracks the app can play without converting$/m);
    assert.match(support, /another automatic track selector[\s\S]*disabled first/);
    assert.match(support, /Without a device ID, choices made before playback are not remembered/);
    for (const text of [support, readme]) assert.doesNotMatch(text, /Some players accept server choices|Configuring settings in a browser does not establish support/);
    assert.match(support, /do not verify a physical remote, native decoder or native app/);
    assert.match(contributing, /For playback changes, include the app and version, player mode, expected and actual tracks, and results from a disposable Jellyfin server/);
    assert.doesNotMatch(contributing, /simulated services alone do not establish native-app support/);
});

test('native policy documentation explains repeatable checks without historical lab results', () => {
    assert.match(native, /^## Policy parity and normalization$/m);
    assert.match(native, /loaded assembly identity, MVID and SHA256/);
    assert.match(native, /source revision and runtime being evaluated/);
    assert.doesNotMatch(native, /\b\d{4}-\d{2}-\d{2}\b|^[- ]*MVID:|^[- ]*SHA256:|All [\d,]+ comparisons matched|^## Recorded oracle/m);
    assert.match(native, /all five subtitle modes/);
    assert.match(native, /do not measure application-wide test coverage/);
    for (const option of ['--parity-only', '--inspect-normalization', '--benchmark-only']) assert.ok(native.includes(option));
});

test('packaging and rig module instructions describe reusable workflows without personal publication assumptions', () => {
    const packageDoc = read('tools/package.py').split('"""')[1];
    const rigDoc = read('tools/rig/rig.py').split('"""')[1];
    assert.match(packageDoc, /Check repository and release-asset access before sharing their URLs/);
    assert.doesNotMatch(packageDoc, /A private repository/);
    assert.match(rigDoc, /disposable Jellyfin 12\.2 Windows instance/);
    assert.doesNotMatch(rigDoc, new RegExp(['on this ' + 'PC', 'Every build ' + 'passes this'].join('|')));
    assert.match(rigDoc, /--jellyfin/);
});

test('migration test names describe preserved behavior and remain uniquely discoverable', () => {
    const source = read('plugin/tests/Babelfin.Engine.Tests/Regression/GenreMigrationTests.cs');
    const methods = [...source.matchAll(/public void (\w+)\(\)/g)].map(match => match[1]);
    assert.deepEqual(methods, [
        'DirectLegacyOrderSurvivesClassification_AndSplitArchivesStateTheirAmbiguity',
        'LegacyForeignTitlesMaterialisesAudioAtGenrePrecedence_WithoutChangingArchives',
        'DisablingPlaybackDoesNotEraseSavedPreferencesStatus',
        'AdminStatusIgnoresDeletedLibraryRows_InLogicAndEndpoint'
    ]);
    assert.equal(new Set(methods).size, 4);
    assert.equal((source.match(/\[Fact\]/g) || []).length, 4);
});

test('native policy source comments retain attribution and point to reproducible verification', () => {
    const header = read('plugin/src/Jellyfin.Plugin.Babelfin/Engine/Selection/VideoSubtitleSelector.cs').split('\n\n')[0];
    assert.match(header, /Policy verification: tools\/native-policy-check\/NativePolicyCheck\.csproj/);
    assert.match(header, /https:\/\/github\.com\/jellyfin\/jellyfin\/blob\/(?:master|[0-9a-f]{40})\/Emby\.Server\.Implementations\/Library\/MediaStreamSelector\.cs/);
    assert.match(header, /Jellyfin Project contributors/);
    assert.match(read('NOTICE'), /Adapted subtitle policy/);
    assert.match(read('LICENSE'), /Version 3, 29 June 2007/);
    assert.doesNotMatch(header, /Oracle binary SHA256:|Policy oracle: \.rig\//);
});

test('package fallback and catalog share a plain feature summary of the current release', () => {
    const packager = read('tools/package.py');
    assert.doesNotMatch(packager, /DEFAULT_CHANGELOG/, 'release-config.json is the only copy of the release summary');
    assert.match(packager, /def default_changelog\(/);
    assert.ok(!packager.includes(release.changelog.slice(0, 60)), 'Do not repeat the release summary in the packager');
    const fallback = release.changelog;
    assert.match(fallback, /^Jellyfin settings left intact and a sturdier server hook\./);
    assert.match(fallback, /Set audio track based on previous item/);
    assert.match(fallback, /starts from Jellyfin's own copy of the person's settings and changes nothing else/);
    assert.match(fallback, /Set subtitle track based on previous item/);
    assert.match(fallback, /A subtitle track picked during playback is remembered when the file's subtitle tracks have no language tag/);
    assert.match(fallback, /Android TV, Swiftfin, Streamyfin and physical TVs have not been tested/);
    assert.doesNotMatch(fallback, /\b(?:fixed|safer|previous release|internal|checkpoint)\b/i);
});

test('README links the measured coverage report without inventing percentages', () => {
    assert.match(section(readme, 'Development and testing'), /\[testing and coverage\]\(docs\/TESTING-COVERAGE\.md\)/);
    const report = read('docs/TESTING-COVERAGE.md');
    assert.match(report, /^# Testing Babelfin/m);
    assert.match(report, /Line and branch coverage measure code reached by a particular run/);
    assert.doesNotMatch(readme, /\b\d+(?:\.\d+)?%\s+(?:line|branch|method|function|test|coverage)/i);
});

test('problem reports use Jellyfin logs and title-check output', () => {
    assert.match(section(readme, 'Troubleshooting'), /\[Report a problem\]\(docs\/SETTINGS\.md#report-a-problem\)/);
    const help = section(settingsDoc, 'Report a problem');
    assert.match(help, /Dashboard → Logs/);
    assert.match(help, /lines containing `\[Babelfin\]`/);
    assert.match(help, /Check a title/);
    const history = section(dataDoc, 'Activity history and retained data');
    assert.match(history, /Per-title compatibility writes are Debug messages/);
    assert.match(history, /undo summary is logged at Information/);
});

test('manual installation verifies downloads and keeps versioned plugin folders', () => {
    assert.match(readme, /### Manual installation/);
    assert.match(install, /sha256sum -c Babelfin-/);
    assert.match(install, /shasum -a 256 -c Babelfin-/);
    assert.match(install, /Get-FileHash/);
    assert.match(install, /Dashboard → Paths → Data/);
    assert.match(install, /config\/plugins/);
    assert.match(install, /config\/data\/plugins/);
    assert.match(install, /568:568/);
    assert.match(install, /ZIP's five files/);
    for (const document of [readme, install]) assert.doesNotMatch(document, /install-babelfin|Manual container installation/);
});

test('Linux release package and upload preserve seven verified files and their snapshot', () => {
    const steps = workflow.split(/^      - name: /m).slice(1);
    const build = steps.find(step => step.startsWith('Build the release package (Linux)\n'));
    const verify = steps.find(step => step.startsWith('Verify release bytes\n'));
    const upload = steps.find(step => step.startsWith('Upload Linux release package\n'));
    assert.ok(build && verify && upload);
    assert.match(build, /python tools\/package\.py/);
    assert.match(build, /python tools\/source_archive\.py/);
    assert.match(build, /RELEASE_TAG: \$\{\{ steps\.release\.outputs\.tag \}\}/);
    assert.match(build, /--tag "\$RELEASE_TAG"/);
    assert.match(build, /cp NOTICE/);
    assert.match(build, /sha256sum -c "Babelfin-\$RELEASE_VERSION\.zip\.sha256" "Babelfin-\$RELEASE_VERSION-source\.zip\.sha256"/);
    assert.match(build, /sha256sum --binary/);
    assert.match(build, /NOTICE > tested-release\.sha256/);
    assert.match(verify, /if current != recorded:/);
    assert.match(verify, /len\(rows\) != len\(files\)/);
    const paths = upload.split('          path: |\n')[1].split(/\n(?=\S| {0,10}\S)/)[0].trim().split('\n').map(line => line.trim());
    const version = '${{ steps.release.outputs.version }}';
    assert.deepEqual(paths, ['Babelfin-' + version + '.zip', 'Babelfin-' + version + '.zip.md5', 'Babelfin-' + version + '.zip.sha256', 'manifest.json', 'Babelfin-' + version + '-source.zip', 'Babelfin-' + version + '-source.zip.sha256', 'NOTICE', 'tested-release.sha256'].map(name => '${{ runner.temp }}/babelfin-real-package/' + name));
    assert.match(upload, /steps\.verify_release_bytes\.outcome == 'success'/);
    assert.doesNotMatch(workflow, /install-babelfin|integration_installer_docker|test_plugins_inventory/);
});

test('README support, troubleshooting, subtitle and reproducibility notes stay accurate', () => {
    const support = section(appsDoc, 'What has been tested');
    assert.match(support, /Jellyfin Desktop 2\.0\.0 was also tested on Linux\./);
    for (const text of [appsDoc, readme]) assert.doesNotMatch(text, /Jellyfin Desktop, MPV Shim/);
    assert.match(section(readme, 'Troubleshooting'), /\[If the wrong track plays\]\(docs\/SETTINGS\.md#if-the-wrong-track-plays\)/);
    assert.match(section(settingsDoc, 'If the wrong track plays'), /Check \*\*Activity\*\* and \[App support and limits\]\(APPS\.md\)\./);
    assert.doesNotMatch(readme, /app-support table/);
    const subtitles = section(settingsDoc, 'Subtitle choices');
    assert.match(subtitles, /\*\*When the audio isn't in my languages\*\*, \*\*Signs and songs only\*\*, and \*\*Always show subtitles\*\*\./);
    assert.match(subtitles, /Sometimes no track is labelled with a wanted language, but the file has subtitle tracks with no language tag\. If an option then asks for full subtitles, Babelfin leaves the subtitle choice to Jellyfin\. It does not turn subtitles off\./);
    assert.match(releasing, /store ZIP members uncompressed/);
    assert.match(releasing, /does not depend on the operating system or on the zlib build/);
    assert.match(releasing, /\[releases\]\(\.\.\/CONTRIBUTING\.md#releases\)/);
    assert.match(section(readme, 'Development and testing'), /\[Building and releasing Babelfin\]\(docs\/RELEASING\.md\)/);
    for (const file of ['tools/package.py', 'tools/source_archive.py']) {
        assert.match(read(file), /ZIP_STORED/, file);
        assert.doesNotMatch(read(file), /ZIP_DEFLATED|compresslevel/, file);
    }
});

test('README leads with screenshots and a quick start, and the moved detail lives in linked documents', () => {
    const headings = readme.split(/\n/).filter(line => /^## /.test(line)).slice(0, 3);
    assert.deepEqual(headings, ['## Screenshots', '## Quick start', '## Install']);
    for (const file of ['docs/INSTALL.md', 'docs/DATA-AND-REMOVAL.md', 'docs/RELEASING.md', ...newPages]) {
        assert.ok(fs.existsSync(path.join(root, file)), file + ' exists');
        assert.ok(readme.includes('(' + file + ')') || readme.includes('(' + file + '#'), 'README links ' + file);
    }
    assert.ok(readme.split(/\s+/).filter(Boolean).length <= 1100, 'README stays at most 1,100 words');
    assert.match(readme, /^### Manual installation$/m);
    // Other pages link to these anchors.
    assert.deepEqual(readme.split(/\n/).filter(line => /^## /.test(line)), ['## Screenshots', '## Quick start', '## Install',
        '## Set your preferences', '## Administrator setup', '## App support', '## Troubleshooting',
        '## Activity history and retained data', '## Updates, disabling and removal', '## Development and testing', '## License']);
    for (const title of ['Plugin catalog', 'Manual installation', 'Use settings from another app', 'Remove all Babelfin data']) {
        assert.match(readme, new RegExp('^### ' + escapeRegExp(title) + '$', 'm'));
    }
    assert.equal(section(readme, 'Quick start').split('\n').filter(line => /^\d+\. /.test(line)).length, 6, 'Quick start keeps six steps');
});

test('new documentation pages name neither the release version nor the tag', () => {
    assert.ok(projectVersion && releaseTag);
    for (const file of newPages) {
        const text = read(file);
        assert.ok(!text.includes(projectVersion[1]), file + ' names the version');
        assert.ok(!text.includes(releaseTag[1]), file + ' names the tag');
    }
});

test('choosing tracks the app can play is documented with its limits, its switch and its test scope', () => {
    const files = ['README.md', 'CONTRIBUTING.md', ...fs.readdirSync(path.join(root, 'docs')).filter(name => name.endsWith('.md')).map(name => 'docs/' + name)];
    for (const file of files) {
        assert.doesNotMatch(read(file), /device-profile-note|does not evaluate a device's direct-play audio compatibility/, file + ' still describes the old limitation');
    }
    // The documents name the switch by the label the dashboard shows.
    const label = JSON.parse(read('plugin/src/Jellyfin.Plugin.Babelfin/Assets/i18n-admin/en.json'))['option.preferPlayable'];
    assert.equal(label, 'Prefer tracks the app can play without converting');
    const note = section(appsDoc, 'Tracks the app can play without converting');
    assert.match(note, /choose between tracks that match your preferences equally/);
    assert.match(note, /among tracks of the same language and kind, Babelfin picks one the app can play as it is/);
    assert.match(note, /among equally preferred subtitle tracks, Babelfin picks one the app can show without burning it into the picture/);
    assert.match(note, /A track you change by hand, a remembered change, your language order, avoided tracks and your subtitle preferences are never overridden\./);
    assert.match(note, /Leaving or re-selecting the track the item page already shows is not a change by hand\./);
    assert.match(note, /When the app could pick another audio track, \*\*Why\*\* in \*\*Check a title\*\* says "checked against the app when playback starts"\. There is no such note for subtitles\./);
    assert.match(note, /Babelfin changes the audio track only when the app could then play the file as it is, with Babelfin's subtitle choice\. Jellyfin can still convert the file/);
    assert.match(note, /Jellyfin then records the track that plays\./);
    assert.match(note, /Web browsers can usually play only a file's first audio track without converting\./);
    assert.ok(note.includes('**Advanced → Apps → ' + label + '**. It is on by default.'), 'Name the switch and its default');
    assert.match(note, /It has not been checked with the Jellyfin Android app, Jellyfin Desktop or other apps with their own player\./);
    assert.ok(section(adminDoc, 'What each part of the administrator page does').includes('**' + label + '**'), 'The administrator guide names the switch');
    assert.match(section(readme, 'App support'), /\[play without converting\]\(docs\/APPS\.md#tracks-the-app-can-play-without-converting\)/);
    assert.match(section(settingsDoc, 'If the wrong track plays'), /If the track that plays differs from the one shown there, see \[Tracks the app can play without converting\]\(APPS\.md#tracks-the-app-can-play-without-converting\)/);
    const current = section(changelog, releaseTag[1] + ' — Jellyfin settings left intact and a sturdier server hook');
    assert.ok(current.includes('**Advanced → Apps → ' + label + '** turns it off; it is on by default.'), 'The release notes name the switch');
    for (const notes of [current, release.changelog]) {
        assert.match(notes, /When tracks match a person's preferences equally, Babelfin picks one the app can play without converting, judged from the device profile the app sends when playback starts/);
    }
    const api = read('docs/API.md');
    assert.match(api, /`PreferPlayableTracks` \(default `true`\)/);
    assert.match(api, /or else the profile the app registered with Jellyfin/);
    assert.match(api, /Compatibility mode writes the device-free choice when playback starts; while the person's Jellyfin setting to remember tracks is on, Jellyfin then records the track the app plays\./);
    assert.match(current, /or the one it registered with Jellyfin/);
    assert.match(current, /A track changed by hand, a remembered change, the language order and avoided tracks are never overridden\./);
});

test('relative links and anchors in the README, CONTRIBUTING and the user documents resolve', () => {
    for (const file of ['README.md', 'CONTRIBUTING.md', 'docs/INSTALL.md', 'docs/DATA-AND-REMOVAL.md', 'docs/RELEASING.md', ...newPages]) {
        assertLinksResolve(file);
    }
});

test('build and test commands live in CONTRIBUTING, linked from the README', () => {
    const build = section(contributing, 'Build and test');
    for (const command of [
        'dotnet build plugin/src/Jellyfin.Plugin.Babelfin/Jellyfin.Plugin.Babelfin.csproj -c Release --warnaserror',
        'dotnet test plugin/tests/Babelfin.Engine.Tests/Babelfin.Engine.Tests.csproj -c Release',
        'dotnet run --project plugin/bindtest/app/App.csproj -c Release',
        'python -X utf8 tools/tests/ui-smoke/run.py']) {
        assert.ok(build.includes('\n' + command + '\n'), 'CONTRIBUTING runs ' + command);
        assert.ok(!readme.includes(command), 'README links to the commands instead of repeating ' + command);
    }
    assert.match(build, /\*\*\.NET 10 SDK pinned in \[global\.json\]\(global\.json\)\*\*/);
    assert.match(build, /\*\*Node\.js 24\*\*/);
    assert.match(build, /\*\*Python 3\.9\+\*\*/);
    assert.match(build, /These commands do not install anything on a server\./);
    assert.match(section(readme, 'Development and testing'), /\[Build and test\]\(CONTRIBUTING\.md#build-and-test\)/);
    assert.match(contributing, /run the relevant checks listed under \[Build and test\]\(#build-and-test\)/);
});
