import js from '@eslint/js';
import compat from 'eslint-plugin-compat';
import security from 'eslint-plugin-security';
import sonarjs from 'eslint-plugin-sonarjs';
import unicorn from 'eslint-plugin-unicorn';

const ASSET_GLOB = 'plugin/src/Jellyfin.Plugin.Babelfin/Assets/**/*.js';
const MODERN_ASSET_GLOBS = [
    'plugin/src/Jellyfin.Plugin.Babelfin/Assets/{app,dashboard,i18n,ui}.js',
    'plugin/src/Jellyfin.Plugin.Babelfin/Assets/{app,dashboard,i18n,ui}/**/*.js',
];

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
    _bfUi: 'writable',
    _bfApp: 'writable',
    _bfDash: 'writable',
};

function asErrors(rules) {
    const out = {};
    for (const [name, entry] of Object.entries(rules || {})) {
        if (entry === 'warn' || entry === 1) {
            out[name] = 'error';
        } else if (Array.isArray(entry) && (entry[0] === 'warn' || entry[0] === 1)) {
            out[name] = ['error', ...entry.slice(1)];
        } else if (entry === 'off' || entry === 0) {
            out[name] = 'off';
        } else if (entry === 'error' || entry === 2) {
            out[name] = 'error';
        } else {
            out[name] = entry;
        }
    }
    return out;
}

const MODERN_UNICORN_RULES = {
    'unicorn/require-array-sort-compare': 'error',
    'unicorn/no-invalid-remove-event-listener': 'error',
    'unicorn/throw-new-error': 'error',
    'unicorn/no-thenable': 'error',
    'unicorn/no-instanceof-builtins': 'error',
};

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
            ...asErrors(security.configs.recommended.rules),
            'security/detect-object-injection': 'off',
            'security/detect-possible-timing-attacks': 'off',
            ...asErrors(sonarjs.configs.recommended.rules),
            'sonarjs/cognitive-complexity': ['error', 15],
            'sonarjs/no-nested-functions': ['error', { threshold: 5 }],
            'compat/compat': 'error',
        },
    },
    {
        files: MODERN_ASSET_GLOBS,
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
            ...MODERN_UNICORN_RULES,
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
    },
];
