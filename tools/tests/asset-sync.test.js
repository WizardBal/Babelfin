'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');
const {
    DEFAULT_ASSETS,
    UI_SCRIPTS,
    APP_SCRIPTS,
    DASHBOARD_SCRIPTS,
    ALL_SCRIPTS
} = require('./asset-loader');

const ROOT = path.resolve(__dirname, '../..');

function evalJsArray(text, name) {
    const m = new RegExp(`(?:var|const)\\s+${name}\\s*=\\s*(\\[[\\s\\S]*?\\])\\s*;`).exec(text);
    assert.ok(m, `Expected array declaration for ${name}`);
    return Array.from(vm.runInNewContext(m[1]));
}

function listJsUnder(dirRel) {
    const dir = path.join(DEFAULT_ASSETS, dirRel);
    return fs.readdirSync(dir)
        .filter(f => f.endsWith('.js'))
        .sort()
        .map(f => `${dirRel}/${f}`);
}

test('script manifests across HTML loaders, client.js, asset-loader.js, checks_playback.py, and Assets/ on disk stay synchronized', () => {
    const configHtml = fs.readFileSync(path.join(ROOT, 'plugin/src/Jellyfin.Plugin.Babelfin/Configuration/configPage.html'), 'utf8');
    const clientJs = fs.readFileSync(path.join(DEFAULT_ASSETS, 'client.js'), 'utf8');
    const appHtml = fs.readFileSync(path.join(DEFAULT_ASSETS, 'app.html'), 'utf8');
    const checksPlayback = fs.readFileSync(path.join(ROOT, 'tools/rig/checks_playback.py'), 'utf8');

    assert.deepEqual(evalJsArray(configHtml, 'UI_SCRIPTS'), UI_SCRIPTS, 'configPage.html UI_SCRIPTS matches asset-loader.js');
    assert.deepEqual(evalJsArray(configHtml, 'DASHBOARD_SCRIPTS'), DASHBOARD_SCRIPTS, 'configPage.html DASHBOARD_SCRIPTS matches asset-loader.js');
    assert.deepEqual(evalJsArray(clientJs, 'UI_SCRIPTS'), UI_SCRIPTS, 'client.js UI_SCRIPTS matches asset-loader.js');

    const appHtmlMatch = /(\['i18n\.js'[\s\S]*?'\])\s*\.forEach/.exec(appHtml);
    assert.ok(appHtmlMatch, 'app.html inline script array exists');
    const appHtmlScripts = Array.from(vm.runInNewContext(appHtmlMatch[1]));
    assert.deepEqual(appHtmlScripts, ['i18n.js', ...UI_SCRIPTS, ...APP_SCRIPTS], 'app.html script list matches asset-loader.js');

    const onDiskUiModules = listJsUnder('ui');
    const onDiskAppModules = listJsUnder('app');
    const onDiskDashboardModules = listJsUnder('dashboard');

    assert.deepEqual([...onDiskUiModules].sort(), UI_SCRIPTS.filter(s => s !== 'ui.js').sort(), 'No orphaned or unlisted files under Assets/ui/');
    assert.deepEqual([...onDiskAppModules].sort(), APP_SCRIPTS.filter(s => s !== 'app.js').sort(), 'No orphaned or unlisted files under Assets/app/');
    assert.deepEqual([...onDiskDashboardModules].sort(), DASHBOARD_SCRIPTS.filter(s => s !== 'dashboard.js').sort(), 'No orphaned or unlisted files under Assets/dashboard/');

    for (const rel of ALL_SCRIPTS) {
        assert.ok(checksPlayback.includes(`"${rel}"`) || checksPlayback.includes(`'${rel}'`), `tools/rig/checks_playback.py verifies asset ${rel}`);
    }
});
