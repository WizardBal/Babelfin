import js from '@eslint/js';
import compat from 'eslint-plugin-compat';
import security from 'eslint-plugin-security';
import sonarjs from 'eslint-plugin-sonarjs';
import unicorn from 'eslint-plugin-unicorn';

const ASSET_GLOB = 'plugin/src/Jellyfin.Plugin.Babelfin/Assets/*.js';
const MODERN_ASSET_GLOB = 'plugin/src/Jellyfin.Plugin.Babelfin/Assets/{app,dashboard,i18n,ui}.js';

const BROWSER_JELLYFIN_GLOBALS = {
    window: 'readonly',
    document: 'readonly',
    location: 'readonly',
    navigator: 'readonly',
    history: 'readonly',
    localStorage: 'readonly',
    sessionStorage: 'readonly',
    fetch: 'readonly',
    console: 'readonly',
    setTimeout: 'readonly',
    clearTimeout: 'readonly',
    setInterval: 'readonly',
    clearInterval: 'readonly',
    requestAnimationFrame: 'readonly',
    cancelAnimationFrame: 'readonly',
    MutationObserver: 'readonly',
    CustomEvent: 'readonly',
    Event: 'readonly',
    KeyboardEvent: 'readonly',
    MouseEvent: 'readonly',
    URL: 'readonly',
    URLSearchParams: 'readonly',
    Intl: 'readonly',
    Promise: 'readonly',
    Element: 'readonly',
    HTMLElement: 'readonly',
    Node: 'readonly',
    NodeList: 'readonly',
    AbortController: 'readonly',
    Blob: 'readonly',
    File: 'readonly',
    FileReader: 'readonly',
    FormData: 'readonly',
    XMLHttpRequest: 'readonly',
    atob: 'readonly',
    btoa: 'readonly',
    performance: 'readonly',
    getComputedStyle: 'readonly',
    DOMException: 'readonly',
    PopStateEvent: 'readonly',
    ApiClient: 'readonly',
    Dashboard: 'readonly',
    Emby: 'readonly',
};

const BABELFIN_GLOBALS = {
    BabelfinI18n: 'writable',
    BabelfinUI: 'writable',
    BabelfinApp: 'writable',
    BabelfinDashboard: 'writable',
};

function asWarnings(rules) {
    const out = {};
    for (const [name, entry] of Object.entries(rules || {})) {
        if (entry === 'error' || entry === 2) {
            out[name] = 'warn';
        } else if (Array.isArray(entry) && (entry[0] === 'error' || entry[0] === 2)) {
            out[name] = ['warn', ...entry.slice(1)];
        } else {
            out[name] = entry;
        }
    }
    return out;
}

const unicornRules = asWarnings(unicorn.configs.recommended.rules);
const es5UnicornDisable = Object.fromEntries(Object.keys(unicornRules).map(rule => [rule, 'off']));

export default [
    {
        ignores: ['node_modules/**', 'plugin/**/bin/**', 'plugin/**/obj/**', '.rig/**'],
    },
    {
        files: [ASSET_GLOB],
        languageOptions: {
            ecmaVersion: 5,
            sourceType: 'script',
            globals: BROWSER_JELLYFIN_GLOBALS,
        },
        plugins: {
            security,
            sonarjs,
            compat,
        },
        rules: {
            ...js.configs.recommended.rules,
            'no-unused-vars': ['error', { caughtErrors: 'none' }],
            ...asWarnings(security.configs.recommended.rules),
            ...asWarnings(sonarjs.configs.recommended.rules),
            'sonarjs/cognitive-complexity': ['warn', 15],
            'compat/compat': 'warn',
        },
    },
    {
        files: [MODERN_ASSET_GLOB],
        languageOptions: {
            ecmaVersion: 2017,
            sourceType: 'script',
            globals: {
                ...BROWSER_JELLYFIN_GLOBALS,
                ...BABELFIN_GLOBALS,
            },
        },
        plugins: {
            unicorn,
        },
        rules: {
            ...unicornRules,
        },
    },
    {
        files: ['**/client.js'],
        languageOptions: {
            ecmaVersion: 5,
            sourceType: 'script',
            globals: {
                ...BROWSER_JELLYFIN_GLOBALS,
                BabelfinI18n: 'readonly',
            },
        },
        plugins: {
            unicorn,
        },
        rules: {
            ...es5UnicornDisable,
        },
    },
];
