'use strict';

const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const DEFAULT_ASSETS = path.resolve(__dirname, '../../plugin/src/Jellyfin.Plugin.Babelfin/Assets');

const UI_SCRIPTS = [
    'ui/core.js',
    'ui/api.js',
    'ui/controls.js',
    'ui/tables.js',
    'ui/dialogs.js',
    'ui/styles.js',
    'ui.js'
];

const APP_SCRIPTS = [
    'app/state.js',
    'app/languages.js',
    'app/libraries.js',
    'app/overrides.js',
    'app.js'
];

const DASHBOARD_SCRIPTS = [
    'dashboard/state.js',
    'dashboard/controls.js',
    'dashboard/libraries.js',
    'dashboard/people.js',
    'dashboard/advanced.js',
    'dashboard/tools.js',
    'dashboard/backup.js',
    'dashboard.js'
];

const ALL_SCRIPTS = UI_SCRIPTS.concat(APP_SCRIPTS, DASHBOARD_SCRIPTS);

function readBundle(scripts, assetsDir = DEFAULT_ASSETS) {
    return scripts.map(rel => fs.readFileSync(path.join(assetsDir, rel), 'utf8')).join('\n');
}

function loadScripts(context, scripts, opts = {}) {
    const assetsDir = opts.assetsDir || DEFAULT_ASSETS;
    for (const rel of scripts) {
        let src = fs.readFileSync(path.join(assetsDir, rel), 'utf8');
        if (opts.transform) {
            src = opts.transform(rel, src);
        }
        if (opts.beforeScript) {
            opts.beforeScript(rel, context);
        }
        vm.runInContext(src, context, { filename: rel });
        if (opts.afterScript) {
            opts.afterScript(rel, context);
        }
    }
}

function loadUi(context, opts = {}) {
    loadScripts(context, UI_SCRIPTS, opts);
    return context.BabelfinUI || (context.window && context.window.BabelfinUI);
}

function loadApp(context, opts = {}) {
    let captured = null;
    loadScripts(context, APP_SCRIPTS, Object.assign({}, opts, {
        beforeScript(rel, ctx) {
            if (rel === 'app.js') {
                captured = ctx._bfApp || (ctx.window && ctx.window._bfApp) || null;
            }
            if (opts.beforeScript) {
                opts.beforeScript(rel, ctx);
            }
        }
    }));
    return captured;
}

function loadDashboard(context, opts = {}) {
    let captured = null;
    loadScripts(context, DASHBOARD_SCRIPTS, Object.assign({}, opts, {
        beforeScript(rel, ctx) {
            if (rel === 'dashboard.js') {
                captured = ctx._bfDash || (ctx.window && ctx.window._bfDash) || null;
            }
            if (opts.beforeScript) {
                opts.beforeScript(rel, ctx);
            }
        }
    }));
    return captured;
}

module.exports = {
    DEFAULT_ASSETS,
    UI_SCRIPTS,
    APP_SCRIPTS,
    DASHBOARD_SCRIPTS,
    ALL_SCRIPTS,
    readBundle,
    loadScripts,
    loadUi,
    loadApp,
    loadDashboard
};
