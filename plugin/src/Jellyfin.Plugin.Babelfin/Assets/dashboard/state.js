/* Babelfin admin dashboard state and helpers. ES2017 classic script. */
(function () {
    'use strict';

    const D = window._bfDash || (window._bfDash = {});
    D.S = null;
    D.getState = function () { return D.S; };
    D.setState = function (v) { D.S = v; };

    const CHECK_POLL_MS = 1000;
    const CHECK_ROWS = 50;
    const CHECK_TYPES = ['Series', 'Season', 'Episode', 'Movie'];
    const ACTIVITY_PAGE = 50;
    const ACTIVITY_MAX = 5000;
    const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';
    const PICK = '__pick';
    // Request deadlines: a read, and a save (imports, resets and the backup download have none).
    const READ_TIMEOUT_MS = 30000;
    const SAVE_TIMEOUT_MS = 60000;
    const FOLD_KEY = 'babelfin.admin.open.';
    const KEYWORD_LISTS = ['PartialWords', 'SdhWords', 'FullWords', 'CommentaryWords', 'AudioDescriptionWords'];
    const APP_MODES = ['Trust', 'ReplaceOnAutoplay', 'ReplaceUnlessManual'];
    // The engine's built-in rule for audio tracks without a language, used when the shipped settings leave it unset (they do).
    const BUILTIN_UNLABELLED = 'OriginalWhenOnlyTrack';

    // Enum names in declaration order (a number from an older server maps by position).
    const ENUMS = {
        UnlabelledAudioRule: ['Unknown', 'OriginalLanguage', 'LibraryUsualOriginalLanguage', 'SpecificLanguage', 'OriginalWhenOnlyTrack'],
        AppModeKind: ['Trust', 'ReplaceOnAutoplay', 'ReplaceUnlessManual'],
        CorrectAfterStartMode: ['Auto', 'On', 'Off']
    };

    /* ---------- small helpers ---------- */

    function t(key, params) {
        return D.S && D.S.t ? D.S.t(key, params) : key;
    }

    function ui() {
        return window.BabelfinUI || null;
    }

    /**
     * The UI language as a tag the browser's Intl accepts (Jellyfin Web stores some languages as "es_419", which Intl refuses):
     * BabelfinI18n.uiLocale, or the same steps here with an older i18n.js. A tag that is still not valid gives the served file's language.
     */
    function isSimpleLocaleTag(tag) {
        const parts = tag.split('-');
        if (!/^[A-Za-z]{2,8}$/.test(parts[0])) { return false; }
        for (let i = 1; i < parts.length; i++) {
            if (!/^[A-Za-z0-9]{1,8}$/.test(parts[i])) { return false; }
        }
        return true;
    }

    function uiLocale(raw, served) {
        const I18n = window.BabelfinI18n;
        if (I18n && typeof I18n.uiLocale === 'function') {
            return I18n.uiLocale(raw, served);
        }
        const valid = function (value) {
            const tag = String(value || '').replace(/_/g, '-').trim();
            if (!tag) { return null; }
            try {
                if (typeof Intl !== 'undefined' && typeof Intl.getCanonicalLocales === 'function') { return Intl.getCanonicalLocales(tag)[0] || null; }
            } catch (e) {
                return null;
            }
            return isSimpleLocaleTag(tag) ? tag : null;
        };
        return valid(raw) || valid(served) || 'en';
    }

    function identityT() {
        const fn = function (key) { return key; };
        fn.has = function () { return false; };
        return fn;
    }

    /** Combines translation functions: the first that has a key wins (the admin strings, then the person's page strings ui.js asks for). */
    function combineT(first, second) {
        const list = [first, second].filter(function (f) { return typeof f === 'function'; });
        const fn = function (key, params) {
            for (let i = 0; i < list.length; i++) {
                if (typeof list[i].has !== 'function' || list[i].has(key)) {
                    return list[i](key, params);
                }
            }
            return key;
        };
        fn.has = function (key) { return list.some(function (f) { return typeof f.has === 'function' && f.has(key); }); };
        fn.machineTranslated = list.some(function (f) { return f.machineTranslated; });
        fn.language = first && first.language;
        return fn;
    }

    /**
     * Creates an element, customised (is="emby-button") when asked. jellyfin-web replaces document.createElement with an old
     * web-components polyfill that only accepts the extension name as a plain string (the options form throws inside it), while
     * browsers without the polyfill want the options form; try both, then fall back to a plain element with the is attribute.
     */
    function createElement(tag, is) {
        if (!is) {
            return document.createElement(tag);
        }
        try {
            return document.createElement(tag, is);
        } catch (e) {
            // not the polyfill's signature
        }
        try {
            return document.createElement(tag, { is: is });
        } catch (e) {
            // neither form: a plain element below
        }
        const plain = document.createElement(tag);
        plain.setAttribute('is', is);
        return plain;
    }

    function h(tag, props, children) {
        const node = createElement(tag, props && props.is);
        if (props) {
            Object.keys(props).forEach(function (k) {
                const v = props[k];
                if (v === null || v === undefined || v === false || k === 'is') {
                    return;
                }
                if (k === 'class') {
                    // Added, not assigned: a customised element (emby-button) gets its own class when it is created, and assigning
                    // className would remove it, and with it Jellyfin's button styling.
                    String(v).split(/\s+/).filter(Boolean).forEach(function (c) { node.classList.add(c); });
                } else if (k === 'text') {
                    node.textContent = String(v);
                } else if (k.indexOf('on') === 0 && typeof v === 'function') {
                    node.addEventListener(k.slice(2), v);
                } else if (k === 'value' || k === 'checked' || k === 'selected' || k === 'disabled' || k === 'multiple') {
                    node[k] = v;
                } else {
                    node.setAttribute(k, v === true ? '' : String(v));
                }
            });
        }
        append(node, children);
        if (props && props.is) {
            node.setAttribute('is', props.is);
        }
        return node;
    }

    function append(node, children) {
        if (children === null || children === undefined) {
            return node;
        }
        (Array.isArray(children) ? children : [children]).forEach(function (c) {
            if (c === null || c === undefined || c === false) {
                return;
            }
            if (Array.isArray(c)) {
                append(node, c);
                return;
            }
            node.appendChild(typeof c === 'string' || typeof c === 'number' ? document.createTextNode(String(c)) : c);
        });
        return node;
    }

    function clear(node) {
        while (node && node.firstChild) {
            node.removeChild(node.firstChild);
        }
        return node;
    }

    let idCounter = 0;
    function uid() {
        idCounter += 1;
        return 'bf-' + idCounter;
    }

    function q(selector) {
        return D.S.page.querySelector(selector);
    }

    function clone(value) {
        return value === undefined ? undefined : JSON.parse(JSON.stringify(value));
    }

    function compareStrings(a, b) {
        if (a < b) { return -1; }
        return a > b ? 1 : 0;
    }

    /** A copy without null, undefined or empty-object members, keys sorted: two settings mean the same when these match. */
    function normalized(value) {
        if (Array.isArray(value)) {
            return value.map(normalized);
        }
        if (value && typeof value === 'object') {
            const out = {};
            Object.keys(value).sort(compareStrings).forEach(function (k) {
                const v = normalized(value[k]);
                if (v !== null && v !== undefined && !(typeof v === 'object' && !Array.isArray(v) && Object.keys(v).length === 0)) {
                    out[k] = v;
                }
            });
            return out;
        }
        return value === undefined ? null : value;
    }

    function sameValue(a, b) {
        return JSON.stringify(normalized(a)) === JSON.stringify(normalized(b));
    }

    function indexLibraryRows(list, baseline) {
        const byId = {};
        const arr = list || [];
        for (let i = 0; i < arr.length; i++) {
            const row = arr[i];
            const id = row && normId(row.LibraryId);
            const duplicate = id && arr.filter(function (entry) { return entry && normId(entry.LibraryId) === id; }).length > 1;
            const validId = row && typeof row.LibraryId === 'string' && /^(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i.test(row.LibraryId) && !/^0+$/.test(id);
            if (!validId || duplicate) {
                if (!baseline || baseline.some(function (stored) { return sameValue(stored, row); })) { continue; }
                throw userError(t('common.invalidLibrary'));
            }
            byId[id] = row;
        }
        return byId;
    }

    /** Field intent names settings leaves and stable-id library leaves; the other arrays are atomic. */
    function editedFields(before, after) {
        const fields = [];
        const camel = function (key) { return key.charAt(0).toLowerCase() + key.slice(1); };
        const keys = function (a, b) { return Object.keys(Object.assign({}, a, b)); };
        keys(before, after).forEach(function (key) {
            const was = before && before[key], now = after && after[key];
            if (sameValue(was, now)) { return; }
            if (key === 'NewUserTemplate') {
                // This editor changes only My languages; null clears that leaf, never the hidden template fields.
                if (!sameValue(was && was.Everyday && was.Everyday.Understood, now && now.Everyday && now.Everyday.Understood)) {
                    fields.push('newUserTemplate.everyday.understood');
                }
            } else if (key === 'Libraries') {
                const previous = indexLibraryRows(was), next = indexLibraryRows(now, was || []);
                keys(previous, next).forEach(function (id) {
                    if (!/^[0-9a-f]{32}$/.test(id) || /^0+$/.test(id)) { throw userError(t('common.invalidLibrary')); }
                    const oldRow = previous[id] || {}, row = next[id] || {};
                    keys(oldRow.Settings, row.Settings).forEach(function (leaf) {
                        if (!sameValue(oldRow.Settings && oldRow.Settings[leaf], row.Settings && row.Settings[leaf])) {
                            fields.push('libraries.' + id + '.settings.' + camel(leaf));
                        }
                    });
                    if (!sameValue(oldRow.OriginalAudio || 'Auto', row.OriginalAudio || 'Auto')) {
                        fields.push('libraries.' + id + '.originalAudio');
                    }
                });
            } else if (['Everyday', 'Locks', 'Seed', 'Keywords', 'Starter'].indexOf(key) >= 0) {
                keys(was, now).forEach(function (leaf) {
                    if (!sameValue(was && was[leaf], now && now[leaf])) { fields.push(camel(key) + '.' + camel(leaf)); }
                });
            } else {
                fields.push(camel(key));
            }
        });
        return fields;
    }

    function applyEditedFields(target, source, fields) {
        fields.forEach(function (field) {
            const parts = field.split('.');
            let to = target, from = source;
            if (parts[0] === 'libraries') {
                const id = parts[1];
                from = (source.Libraries || []).find(function (row) { return normId(row.LibraryId) === id; }) || {};
                target.Libraries = target.Libraries || [];
                to = target.Libraries.find(function (row) { return normId(row.LibraryId) === id; });
                if (!to) { to = { LibraryId: id, Settings: {} }; target.Libraries.push(to); }
                parts.splice(0, 2);
            }
            parts.forEach(function (part, index) {
                const key = part.charAt(0).toUpperCase() + part.slice(1);
                if (index === parts.length - 1) {
                    if (from && Object.prototype.hasOwnProperty.call(from, key)) { to[key] = clone(from[key]); }
                    else { delete to[key]; }
                } else {
                    to[key] = to[key] || {};
                    to = to[key]; from = from && from[key];
                }
            });
        });
    }

    function replaceDocument(target, source) {
        Object.keys(target).forEach(function (key) { delete target[key]; });
        Object.assign(target, clone(source));
    }

    // Genre controls close over their rule object. Keep surviving objects, even when the response assigns a new row its id.
    function retainGenreRules(previous, incoming) {
        const UI = ui(), before = previous || [], used = new Set();
        if (!UI) { return { rows: incoming || [], redraw: true }; }
        const genre = function (rule) { return UI.isGenreRow(rule) ? rule.Conditions[0].Values[0].trim().toLowerCase() : null; };
        const visible = before.filter(UI.isGenreRow);
        const displayed = function (list) { return list.map(function (rule) { return { name: rule.Conditions[0].Values[0], fields: D.tableFields(rule.Settings) }; }); };
        const priorDisplay = displayed(visible);
        const rows = (incoming || []).map(function (rule) {
            let match = before.find(function (old) { return !used.has(old) && old.Id && rule.Id && String(old.Id).toLowerCase() === String(rule.Id).toLowerCase(); });
            if (!match && genre(rule)) {
                const candidates = before.filter(function (old) { return !used.has(old) && !old.Id && genre(old) === genre(rule); });
                if (candidates.length === 1) { match = candidates[0]; }
            }
            if (!match) { return rule; }
            used.add(match);
            replaceDocument(match, rule);
            return match;
        });
        const nextVisible = rows.filter(UI.isGenreRow);
        const redraw = visible.length !== nextVisible.length || visible.some(function (rule, index) { return rule !== nextVisible[index]; })
            || !sameValue(priorDisplay, displayed(nextVisible));
        return { rows: rows, redraw: redraw };
    }

    function normId(id) {
        return String(id || '').replace(/-/g, '').toLowerCase();
    }

    function sameId(a, b) {
        return normId(a) === normId(b) && normId(a).length > 0;
    }

    function enumName(group, value) {
        if (typeof value === 'number') {
            return ENUMS[group][value] || null;
        }
        return value === undefined || value === '' ? null : value;
    }

    function fmtDate(value) {
        if (!value) {
            return '';
        }
        const d = new Date(value);
        if (isNaN(d.getTime())) {
            return String(value);
        }
        try {
            return d.toLocaleString(D.S.lang || undefined);
        } catch (e) {
            return d.toLocaleString();
        }
    }

    function langName(code) {
        if (!code) {
            return t('common.unknownLanguage');
        }
        const UI = ui();
        if (UI) {
            try {
                const name = UI.languageName(code, { languages: D.S.languageList || [], uiLanguage: D.S.lang });
                if (name && name.name) {
                    return name.name;
                }
            } catch (e) {
                // the code itself below
            }
        }
        return String(code);
    }

    function languagesText(codes) {
        return Array.isArray(codes) && codes.length ? codes.map(langName).join(', ') : '—';
    }

    function langOf(value) {
        return typeof value === 'string' && value.indexOf('lang:') === 0 ? value.slice(5) : null;
    }

    function itemLabel(item) {
        if (!item) {
            return '';
        }
        let label = item.Name || '';
        if (item.Type === 'Episode' && item.SeriesName) {
            const number = item.ParentIndexNumber !== undefined && item.ParentIndexNumber !== null && item.IndexNumber !== undefined && item.IndexNumber !== null
                ? ' S' + String(item.ParentIndexNumber).padStart(2, '0') + 'E' + String(item.IndexNumber).padStart(2, '0')
                : '';
            label = item.SeriesName + number + ' · ' + label;
        } else if (item.Type === 'Season' && item.SeriesName) {
            label = item.SeriesName + ' · ' + label;
        }
        if (item.ProductionYear && item.Type !== 'Episode' && item.Type !== 'Season') {
            label += ' (' + item.ProductionYear + ')';
        }
        return label;
    }

    function toast(message, kind) {
        const UI = ui();
        if (UI) {
            try {
                UI.toast(message, { kind: kind || 'info' });
                return;
            } catch (e) {
                // the page's own toast below
            }
        }
        const node = h('div', { class: 'bf-toast' + (kind === 'error' ? ' bf-toast-error' : ''), role: 'status', text: message });
        D.S.page.appendChild(node);
        setTimeout(function () {
            if (node.parentNode) {
                node.parentNode.removeChild(node);
            }
        }, 3500);
    }

    function confirmAsync(message, options) {
        const o = options || {};
        const UI = ui();
        if (UI) {
            try {
                const state = D.S;
                const previousDialogs = Array.from(document.querySelectorAll('.bfui-dialog'));
                const r = UI.confirm({
                    t: D.S.uiT, title: o.title || t('common.confirmTitle'), message: message, okText: o.okText || t('common.ok'), cancelText: t('common.cancel'), danger: !!o.danger
                });
                if (r && typeof r.then === 'function') {
                    const dialog = Array.from(document.querySelectorAll('.bfui-dialog')).find(function (node) { return previousDialogs.indexOf(node) < 0; });
                    const closeOnHide = function () {
                        if (dialog && dialog.isConnected) { const cancel = dialog.querySelector('button'); if (cancel) { cancel.click(); } }
                    };
                    if (state.cleanups) { state.cleanups.push(closeOnHide); }
                    const answered = function (value) {
                        const index = state.cleanups ? state.cleanups.indexOf(closeOnHide) : -1;
                        if (index >= 0) { state.cleanups.splice(index, 1); }
                        return !!value;
                    };
                    return r.then(answered, function () { return answered(false); });
                }
            } catch (e) {
                // the browser's dialog below
            }
        }
        return Promise.resolve(window.confirm(message));
    }

    function saveBlob(blob, name) {
        const url = URL.createObjectURL(blob);
        const a = h('a', { href: url, download: name || 'babelfin.json', class: 'hide' });
        document.body.appendChild(a);
        a.click();
        setTimeout(function () {
            URL.revokeObjectURL(url);
            if (a.parentNode) {
                a.parentNode.removeChild(a);
            }
        }, 1000);
    }

    function busy(button, on) {
        if (button) {
            button.disabled = !!on;
            button.classList.toggle('bf-busy', !!on);
        }
    }

    function readStore(key) {
        try {
            return window.localStorage.getItem(key);
        } catch (e) {
            return null;
        }
    }

    function writeStore(key, value) {
        try {
            window.localStorage.setItem(key, value);
        } catch (e) {
            // storage blocked: the open section just isn't remembered
        }
    }

    /* ---------- API ---------- */

    function authHeaders(json) {
        const headers = {};
        try {
            if (typeof ApiClient.setRequestHeaders === 'function') {
                ApiClient.setRequestHeaders(headers);
            }
        } catch (e) {
            // use the token below
        }
        if (!headers.Authorization && !headers['X-Emby-Authorization']) {
            const token = typeof ApiClient.accessToken === 'function' ? ApiClient.accessToken() : null;
            if (token) {
                headers.Authorization = 'MediaBrowser Token="' + token + '"';
            }
        }
        if (json) {
            headers['Content-Type'] = 'application/json';
        }
        headers.Accept = 'application/json, text/csv;q=0.9, */*;q=0.5';
        return headers;
    }

    function cleanQuery(query) {
        if (!query) {
            return undefined;
        }
        const out = {};
        Object.keys(query).forEach(function (k) {
            if (query[k] !== null && query[k] !== undefined && query[k] !== '') {
                out[k] = query[k];
            }
        });
        return out;
    }

    function fileNameOf(response, fallback) {
        const header = (response.headers && typeof response.headers.get === 'function' && response.headers.get('Content-Disposition')) || '';
        const star = /filename\*=UTF-8''([^;]+)/i.exec(header);
        if (star) {
            try {
                return decodeURIComponent(star[1]);
            } catch (e) {
                // the plain name below
            }
        }
        const plain = /filename="?([^";]+)"?/i.exec(header);
        return plain ? plain[1] : fallback;
    }

    /** The warning codes of an answer's X-Babelfin-Warning header (a save that succeeded with something to say). */
    function warningCodes(response) {
        let header;
        try {
            header = response.headers && typeof response.headers.get === 'function' ? response.headers.get('X-Babelfin-Warning') : null;
        } catch (e) {
            header = null;
        }
        return String(header || '').split(',').map(function (code) { return code.trim(); }).filter(Boolean);
    }

    /**
     * The page's own request helper. It is deliberately not ui.js's BabelfinUI.api (tools/tests/admin-regression.test.js pins the
     * differences), because:
     * - the first ui.js loaded into a window is the one that stays, and this page must still work with an older or missing one;
     * - URLs and queries go through ApiClient.getUrl (the server address Jellyfin Web uses, and its query encoding: dryRun=false must stay
     *   in the query, the server's default is a preview);
     * - the auth headers are Jellyfin Web's own (ApiClient.setRequestHeaders), with the token as the fallback;
     * - no body is sent when options.body is undefined (ui.js's putJSON and postJSON send "null");
     * - options.blob reads a file and its name from Content-Disposition (the backup download);
     * - a failure is an Error with .status and .problem (the parsed problem body, or null), which problemOf and the conflict handling read;
     * - options.timeoutMs gives up after that long (the network-error message, status 0), so a stalled server can't keep the page frozen;
     * - options.onWarning(codes) gets the X-Babelfin-Warning codes of a successful answer.
     */
    function createAbortController() {
        if (typeof AbortController !== 'function') { return null; }
        try { return new AbortController(); } catch (e) { return null; }
    }

    function request(method, path, options) {
        options = options || {};
        const hasBody = options.body !== undefined;
        const url = ApiClient.getUrl(path, cleanQuery(options.query));
        const init = {
            method: method,
            headers: Object.assign(authHeaders(hasBody), options.headers),
            body: hasBody ? JSON.stringify(options.body) : undefined,
            credentials: 'same-origin'
        };
        const controller = options.timeoutMs ? createAbortController() : null;
        if (controller) { init.signal = controller.signal; }
        const sent = fetch(url, init).then(function (response) {
            if (response.ok && typeof options.onWarning === 'function') {
                const codes = warningCodes(response);
                if (codes.length) {
                    try { options.onWarning(codes); } catch (e) { console.warn('[Babelfin] a save warning could not be shown', e); }
                }
            }
            if (options.blob && response.ok) {
                return response.blob().then(function (blob) {
                    return { blob: blob, name: fileNameOf(response, options.fileName) };
                });
            }
            return response.text().then(function (text) {
                let data = null;
                if (text) {
                    try {
                        data = JSON.parse(text);
                    } catch (e) {
                        data = text;
                    }
                }
                if (!response.ok) {
                    const err = new Error('HTTP ' + response.status);
                    err.status = response.status;
                    err.problem = data && typeof data === 'object' ? data : null;
                    throw err;
                }
                return data;
            });
        });
        if (!options.timeoutMs) {
            return sent;
        }
        // The deadline races the request (an engine without AbortController, or a fetch that ignores the signal, is covered too).
        return new Promise(function (resolve, reject) {
            let timedOut = false;
            const timer = setTimeout(function () {
                timedOut = true;
                if (controller) {
                    try { controller.abort(); } catch (e) { /* already settled */ }
                }
                reject(timeoutError());
            }, options.timeoutMs);
            sent.then(function (value) {
                clearTimeout(timer);
                if (!timedOut) { resolve(value); }
            }, function (err) {
                clearTimeout(timer);
                if (!timedOut) { reject(err); }
            });
        });
    }

    function timeoutError() {
        const err = userError(t('common.networkError'));
        err.status = 0;
        err.timedOut = true;
        return err;
    }

    // Saves get a deadline too, except an import and a reset, which can take long on a big server.
    const UNTIMED_POSTS = ['Babelfin/Admin/Import', 'Babelfin/Admin/ResetAll'];

    const api = {
        get: function (path, query) { return request('GET', path, { query: query, timeoutMs: READ_TIMEOUT_MS }); },
        put: function (path, body, query, headers, extra) {
            return request('PUT', path, { body: body, query: query, headers: headers, timeoutMs: SAVE_TIMEOUT_MS, onWarning: extra && extra.onWarning });
        },
        post: function (path, body, query) {
            return request('POST', path, { body: body, query: query, timeoutMs: UNTIMED_POSTS.indexOf(path) >= 0 ? 0 : SAVE_TIMEOUT_MS });
        },
        del: function (path, query) { return request('DELETE', path, { query: query, timeoutMs: SAVE_TIMEOUT_MS }); },
        blob: function (path, query, fileName) { return request('GET', path, { query: query, blob: true, fileName: fileName }); }
    };

    function userError(message, path) {
        const err = new Error(message);
        err.userMessage = message;
        err.fieldPath = path || null;
        return err;
    }

    function pushProblemErrors(errors, outErrors) {
        if (Array.isArray(errors)) {
            errors.forEach(function (e) {
                outErrors.push({ path: (e && (e.Path || e.path)) || '', message: (e && (e.Message || e.message)) || '' });
            });
            return;
        }
        if (errors && typeof errors === 'object') {
            Object.keys(errors).forEach(function (k) {
                [].concat(errors[k]).forEach(function (m) {
                    outErrors.push({ path: k.replace(/^\$\.?/, ''), message: String(m) });
                });
            });
        }
    }

    function fallbackProblemMessage(err) {
        if (err && err.userMessage) { return err.userMessage; }
        if (err && err.status === 404) { return t('common.notAvailable'); }
        return err && err.status ? t('common.httpError', { status: err.status }) : t('common.networkError');
    }

    function problemOf(err) {
        const out = { message: '', errors: [], itemIds: [] };
        const p = err && err.problem;
        if (p && typeof p === 'object') {
            out.message = ui() && ui().problemMessage ? ui().problemMessage(t, p) : p.Message || p.message || p.title || p.Title || '';
            pushProblemErrors(p.Errors || p.errors, out.errors);
            out.itemIds = p.ItemIds || p.itemIds || [];
        }
        if (err && err.fieldPath && !out.errors.length) {
            out.errors.push({ path: err.fieldPath, message: err.userMessage || '' });
        }
        if (!out.message) {
            out.message = fallbackProblemMessage(err);
        }
        return out;
    }

    function errorBox() {
        return h('div', { class: 'bf-alert bf-alert-error hide', role: 'alert' });
    }

    function fieldErrorBox() {
        return h('div', { class: 'bf-field-error hide', role: 'alert' });
    }

    function clearProblem(box) {
        if (box) {
            clear(box);
            box.classList.add('hide');
        }
    }

    function isConnected(node) {
        if (!node) {
            return false;
        }
        if (typeof node.isConnected === 'boolean') {
            return node.isConnected;
        }
        let n = node;
        while (n && n !== document) {
            n = n.parentNode;
        }
        return n === document;
    }

    /** The node that claimed the longest path the error's path starts with ("libraries[2]" for "libraries[2].settings.audioChain"). */
    function claimFor(claims, path) {
        const p = String(path || '').toLowerCase();
        let best = null;
        (claims || []).forEach(function (c) {
            const next = p.charAt(c.path.length);
            if (p.indexOf(c.path) === 0 && (next === '' || next === '.' || next === '[') && (!best || c.path.length > best.path.length) && isConnected(c.node)) {
                best = c;
            }
        });
        return best ? best.node : null;
    }

    function addFieldError(node, message) {
        let box = node.querySelector('.bf-field-error');
        if (!box) {
            box = fieldErrorBox();
            node.appendChild(box);
        }
        box.textContent = box.textContent ? box.textContent + ' · ' + message : message;
        box.classList.remove('hide');
        const UI = ui();
        if (UI) {
            UI.reveal(node);
        }
    }

    function clearFieldErrors(root) {
        if (!root) {
            return;
        }
        root.querySelectorAll('.bf-field-error').forEach(function (box) {
            box.textContent = '';
            box.classList.add('hide');
        });
    }

    /** Shows a failure: each validation error next to the control that claimed its path, the rest (or the summary) in the box. */
    function showErrors(err, box, claims) {
        const p = problemOf(err);
        const rest = [];
        p.errors.forEach(function (e) {
            const node = claimFor(claims, e.path);
            if (node) {
                addFieldError(node, e.message);
            } else {
                rest.push(e);
            }
        });
        if (!box) {
            return;
        }
        clear(box);
        if (!p.errors.length || rest.length) {
            append(box, h('div', { class: 'bf-problem-title', text: p.message }));
        }
        if (rest.length) {
            append(box, h('ul', { class: 'bf-problem-list' }, rest.map(function (e) { return h('li', { text: e.message }); })));
        }
        if (p.itemIds && p.itemIds.length) {
            append(box, h('div', { class: 'bf-problem-ids', text: t('common.itemIds', { ids: p.itemIds.join(', ') }) }));
        }
        box.classList.toggle('hide', !box.firstChild);
    }

    function showLoadError(container, err) {
        const box = errorBox();
        append(clear(container), box);
        showErrors(err, box, []);
    }

    function loading(container) {
        append(clear(container), h('p', { class: 'bf-hint', text: t('common.loading') }));
    }

    /* ---------- shared data (cached while the page is shown) ---------- */

    function current(state, revision) {
        return D.S === state && state.shown !== false && (revision === undefined || state.revision === revision);
    }

    function cached(key, load) {
        const state = D.S, cache = state.cache;
        if (!cache[key]) {
            const pending = load().then(null, function (err) {
                // A late rejection must not evict a newer request for the same key.
                if (cache[key] === pending) { delete cache[key]; }
                throw err;
            });
            cache[key] = pending;
        }
        return cache[key];
    }

    function invalidate(key) {
        delete D.S.cache[key];
    }

    function users() {
        const state = D.S, cache = state.cache;
        return cached('users', function () {
            return api.get('Babelfin/Admin/Users').then(function (list) {
                if (current(state) && state.cache === cache) { state.userList = list || []; }
                return list || [];
            });
        });
    }

    function libraries() {
        return cached('libraries', function () {
            return api.get('Babelfin/Admin/Libraries').then(function (list) { return list || []; });
        });
    }

    function languages() {
        const state = D.S, cache = state.cache;
        return cached('languages', function () {
            return api.get('Babelfin/Languages').then(function (list) {
                const result = Array.isArray(list) ? list : [];
                if (current(state) && state.cache === cache) { state.languageList = result; }
                return result;
            }, function () {
                if (current(state) && state.cache === cache) { state.languageList = []; }
                return [];
            });
        });
    }

    /**
     * The shipped settings (GET Admin/Defaults, a fresh configuration): what a dropdown shows when nothing is stored, and what "Restore
     * defaults" puts back. Fields the server leaves out of the JSON count as null.
     */
    function shippedSettings() {
        const state = D.S, cache = state.cache;
        return cached('shipped', function () {
            return api.get('Babelfin/Admin/Defaults').then(function (shipped) {
                const result = shipped && typeof shipped === 'object' ? shipped : null;
                if (current(state) && state.cache === cache) { state.shipped = result; }
                return result;
            });
        });
    }

    /**
     * "Audio tracks without a language" as a dropdown value from a settings layer: the rule, 'lang:<code>' for a specific language, '' when
     * nothing is stored (a specific language without its language counts as nothing).
     */
    function unlabelledValue(layer) {
        const ev = layer || {};
        const rule = enumName('UnlabelledAudioRule', ev.UnlabelledAudio);
        if (!rule) {
            return '';
        }
        if (rule === 'SpecificLanguage') {
            return ev.UnlabelledAudioLanguage ? 'lang:' + ev.UnlabelledAudioLanguage : '';
        }
        return rule;
    }

    /** What the shipped settings store for audio tracks without a language ('' = nothing: the engine's built-in rule applies). */
    function shippedUnlabelledStored() {
        return unlabelledValue(D.S.shipped && D.S.shipped.Everyday);
    }

    /** The rule that applies with the shipped settings, as a dropdown value. */
    function shippedUnlabelled() {
        return shippedUnlabelledStored() || BUILTIN_UNLABELLED;
    }

    function userPath(userId) {
        return 'Babelfin/Admin/Users/' + encodeURIComponent(userId) + '/Settings';
    }

    /**
     * The person's show and movie overrides: the list, or with an override the one DELETE removes (add ?scope=). An override
     * whose id isn't 32 hex digits is refused (it throws). Removing every override uses the separate ".../Overrides/All" route.
     */
    function overridesPath(userId, row) {
        const base = 'Babelfin/Admin/Users/' + encodeURIComponent(userId) + '/Overrides';
        if (!row) {
            return base;
        }
        const id = normId(row.ItemId);
        if (!/^[0-9a-f]{32}$/.test(id)) {
            throw new Error('the override has no valid id');
        }
        return base + '/' + id;
    }

    /** The person's document from an Admin/Users/{id}/Settings answer: the document itself, or the Settings of { Settings, Defaults, Libraries }. */
    function personDoc(answer) {
        if (answer && answer.Settings && typeof answer.Settings === 'object' && !Array.isArray(answer.Settings)) {
            return answer.Settings;
        }
        return answer;
    }

    function isLibraryList(list) {
        return Array.isArray(list) && list.length > 0 && list.every(function (l) { return l && l.Id && l.Name !== undefined && l.Settings === undefined; });
    }

    function userName(id) {
        const u = (D.S.userList || []).find(function (x) { return sameId(x.UserId, id); });
        return u ? u.Name : '';
    }

    /** The library ids a person can see (their Jellyfin views), or null when Jellyfin doesn't say. */
    function userViews(userId) {
        return ApiClient.getJSON(ApiClient.getUrl('UserViews', { userId: userId })).then(function (res) {
            return ((res && res.Items) || []).map(function (i) { return normId(i.Id); });
        }, function () {
            return null;
        });
    }

    function ensureDatalist() {
        if (D.S.page.querySelector('#bfLangList')) {
            return;
        }
        const list = h('datalist', { id: 'bfLangList' });
        (D.S.languageList || []).forEach(function (l) {
            const code = l.Code || l.code;
            append(list, h('option', { value: code, label: langName(code) }));
        });
        D.S.page.appendChild(list);
    }

    /* ---------- pending changes to the server settings, and the Save bar ---------- */

    /** Records a change (or forgets it when the value is back where it started); apply(fresh) writes it into a freshly read configuration. */
    function track(key, initial, current, apply) {
        if (!D.S.expectedBase && sameValue(initial, current)) {
            delete D.S.pending[key];
        } else {
            D.S.pending[key] = apply;
        }
        paintSaveBar();
    }

    function paintSaveBar() {
        const bar = q('#bfSaveBar');
        if (bar) {
            bar.classList.toggle('hide', Object.keys(D.S.pending).length === 0);
        }
    }

    function claim(path, node) {
        D.S.claims.push({ path: String(path).toLowerCase(), node: node });
    }

    /** Reads settings fresh and changes only explicit edits, preserving hidden and unknown fields. */
    function saveStructured(mutate, box, btn, force) {
        const state = D.S, revision = state.revision;
        const original = clone(state.expectedBase || state.config);
        clearProblem(box);
        state.saving = true;
        const operation = state.saveOperation = {};
        // Freeze the draft while its callbacks are being saved. Failure restores the same controls and edits.
        const controls = Array.from(state.page.querySelectorAll('input, select, textarea, button')).filter(function (node) { return !node.disabled; });
        controls.forEach(function (node) { node.disabled = true; });
        busy(btn, true);
        const restoreControls = function () { controls.forEach(function (node) { node.disabled = false; }); busy(btn, false); };
        function finish() {
            if (state.saveOperation !== operation) { return; }
            state.saveOperation = null;
            state.saving = false;
            restoreControls();
            const index = state.cleanups.indexOf(finish);
            if (index >= 0) { state.cleanups.splice(index, 1); }
        }
        operation.finish = finish;
        state.cleanups.push(finish);
        return Promise.resolve().then(function () { return api.get('Babelfin/Admin/Settings'); }).then(function (fresh) {
            if (!current(state, revision)) { return; }
            const changed = clone(fresh);
            mutate(changed);
            const intended = clone(original);
            mutate(intended);
            const fields = editedFields(original, intended);
            return fields.length ? api.put('Babelfin/Admin/Settings', intentBodyFor(changed, original, fields, force), { fields: fields.join(',') }) : fresh;
        }).then(function (saved) {
            if (!current(state, revision)) { return; }
            state.config = saved;
            state.expectedBase = null;
            finish();
            toast(t('common.saved'));
            return saved;
        }, function (err) {
            if (current(state, revision)) {
                finish();
                if (fieldConflict(err)) {
                    serverConflict(err.problem, box);
                } else { showErrors(err, box, state.claims); }
            }
            throw err;
        }).finally(finish);
    }

    /**
     * The body of a field-intent save: BabelfinUI.intentPayload when this window's ui.js has it. The first ui.js loaded into a window is the
     * one that stays (Jellyfin Web's tab may hold an earlier release's copy, BabelfinUI version 2, after an upgrade without a reload), so an older
     * one sends the same request through withExpected, as that release did; with neither, the page says its files are out of date.
     */
    function intentBodyFor(body, original, fields, force) {
        const UI = ui();
        if (UI && typeof UI.intentPayload === 'function') {
            return UI.intentPayload(body, original, fields, force);
        }
        if (force === true) {
            return body;
        }
        if (UI && typeof UI.withExpected === 'function') {
            return UI.withExpected(body, original, fields);
        }
        throw userError(t('people.needsUpdate'));
    }

    /**
     * Whether a failed save is the field-conflict answer (BabelfinUI.isFieldConflict; never with no ui.js to draw the conflict panel, nor with
     * an older one that lacks the conflict helpers: the answer then shows as a plain error).
     */
    function fieldConflict(err) {
        const UI = ui();
        return !!UI && typeof UI.isFieldConflict === 'function' && typeof UI.conflictPaths === 'function' && typeof UI.rebaseFields === 'function'
            && typeof UI.conflictPanel === 'function' && UI.isFieldConflict(err.status, err.problem);
    }

    function conflictActor(problem) {
        const actor = String(problem.LastChangedBy || problem.lastChangedBy || '').replace(/^admin:/, '');
        const person = (D.S.userList || []).find(function (person) { return sameId(person.UserId, actor); });
        return person && person.Name;
    }

    function conflictLabel(path) {
        if (/understood$/.test(path)) { return D.uiWord('languages.title'); }
        if (/reads$|subtitle/i.test(path)) { return t('libraries.subtitles'); }
        if (/audio/i.test(path)) { return t('libraries.audio'); }
        if (path === 'enabled') { return t('people.enabled'); }
        return t('conflict.settings');
    }

    function serverConflict(problem, box) {
        const state = D.S, revision = state.revision, UI = ui();
        const paths = UI.conflictPaths(problem);
        const panel = UI.conflictPanel({ t: t, problem: problem, actor: conflictActor(problem), label: conflictLabel,
            reload: function () {
                return api.get('Babelfin/Admin/Settings').then(function (fresh) {
                    if (!current(state, revision)) { if (panel.parentNode) { panel.parentNode.removeChild(panel); } return; }
                    const baseline = clone(state.expectedBase || state.config), draft = clone(state.config);
                    Object.keys(state.pending).forEach(function (key) { state.pending[key](draft); });
                    UI.rebaseFields(fresh, paths, [baseline, draft]);
                    const remaining = editedFields(baseline, draft);
                    state.config = draft; state.expectedBase = baseline;
                    state.pending = remaining.length ? { retained: function (target) { applyEditedFields(target, draft, remaining); } } : {};
                    clearProblem(box); renderSettings();
                });
            },
            keep: function () { if (!Object.keys(state.pending).length) { clearProblem(box); return Promise.resolve(); } return savePage(true); },
            error: function (err) { showErrors(err, box, []); }
        });
        clear(box); box.classList.remove('hide'); box.appendChild(panel); panel.focus();
    }

    function savePage(force) {
        const state = D.S, revision = state.revision;
        if (state.saving) { return Promise.resolve(); }
        const applies = Object.keys(state.pending).map(function (k) { return state.pending[k]; });
        if (!applies.length) {
            return Promise.resolve();
        }
        clearFieldErrors(state.page);
        return saveStructured(function (fresh) {
            applies.forEach(function (apply) { apply(fresh); });
        }, q('#bfSaveError'), q('#bfSave'), force).then(function () {
            if (!current(state, revision)) { return; }
            state.pending = {};
            invalidate('libraries');
            renderSettings();
        }, function () { /* shown next to the fields, retaining the draft */ });
    }

    function discardPage() {
        if (D.S.expectedBase) { D.S.config = D.S.expectedBase; D.S.expectedBase = null; }
        D.S.pending = {};
        clearProblem(q('#bfSaveError'));
        renderSettings();
    }

    /** Renders every part of the page that shows server settings (on load, and after a save, a discard or a restore). */
    function renderSettings() {
        D.S.claims = [];
        paintSaveBar();
        D.renderHeader();
        D.renderMigrationNotice();
        const done = D.renderLibraries();
        if (D.S.rendered.advanced) {
            D.renderAdvanced();
        }
        return done;
    }
    Object.assign(D, {
        CHECK_POLL_MS: CHECK_POLL_MS,
        CHECK_ROWS: CHECK_ROWS,
        CHECK_TYPES: CHECK_TYPES,
        ACTIVITY_PAGE: ACTIVITY_PAGE,
        ACTIVITY_MAX: ACTIVITY_MAX,
        EMPTY_GUID: EMPTY_GUID,
        PICK: PICK,
        READ_TIMEOUT_MS: READ_TIMEOUT_MS,
        SAVE_TIMEOUT_MS: SAVE_TIMEOUT_MS,
        FOLD_KEY: FOLD_KEY,
        KEYWORD_LISTS: KEYWORD_LISTS,
        APP_MODES: APP_MODES,
        BUILTIN_UNLABELLED: BUILTIN_UNLABELLED,
        ENUMS: ENUMS,
        t: t,
        ui: ui,
        isSimpleLocaleTag: isSimpleLocaleTag,
        uiLocale: uiLocale,
        identityT: identityT,
        combineT: combineT,
        createElement: createElement,
        h: h,
        append: append,
        clear: clear,
        uid: uid,
        q: q,
        clone: clone,
        compareStrings: compareStrings,
        normalized: normalized,
        sameValue: sameValue,
        indexLibraryRows: indexLibraryRows,
        editedFields: editedFields,
        applyEditedFields: applyEditedFields,
        replaceDocument: replaceDocument,
        retainGenreRules: retainGenreRules,
        normId: normId,
        sameId: sameId,
        enumName: enumName,
        fmtDate: fmtDate,
        langName: langName,
        languagesText: languagesText,
        langOf: langOf,
        itemLabel: itemLabel,
        toast: toast,
        confirmAsync: confirmAsync,
        saveBlob: saveBlob,
        busy: busy,
        readStore: readStore,
        writeStore: writeStore,
        authHeaders: authHeaders,
        cleanQuery: cleanQuery,
        fileNameOf: fileNameOf,
        warningCodes: warningCodes,
        createAbortController: createAbortController,
        request: request,
        timeoutError: timeoutError,
        UNTIMED_POSTS: UNTIMED_POSTS,
        api: api,
        userError: userError,
        pushProblemErrors: pushProblemErrors,
        fallbackProblemMessage: fallbackProblemMessage,
        problemOf: problemOf,
        errorBox: errorBox,
        fieldErrorBox: fieldErrorBox,
        clearProblem: clearProblem,
        isConnected: isConnected,
        claimFor: claimFor,
        addFieldError: addFieldError,
        clearFieldErrors: clearFieldErrors,
        showErrors: showErrors,
        showLoadError: showLoadError,
        loading: loading,
        current: current,
        cached: cached,
        invalidate: invalidate,
        users: users,
        libraries: libraries,
        languages: languages,
        shippedSettings: shippedSettings,
        unlabelledValue: unlabelledValue,
        shippedUnlabelledStored: shippedUnlabelledStored,
        shippedUnlabelled: shippedUnlabelled,
        userPath: userPath,
        overridesPath: overridesPath,
        personDoc: personDoc,
        isLibraryList: isLibraryList,
        userName: userName,
        userViews: userViews,
        ensureDatalist: ensureDatalist,
        track: track,
        paintSaveBar: paintSaveBar,
        claim: claim,
        saveStructured: saveStructured,
        intentBodyFor: intentBodyFor,
        fieldConflict: fieldConflict,
        conflictActor: conflictActor,
        conflictLabel: conflictLabel,
        serverConflict: serverConflict,
        savePage: savePage,
        discardPage: discardPage,
        renderSettings: renderSettings
    });
})();
