/* Babelfin person settings state and core helpers. ES2017 classic script. */
(function () {
    'use strict';

    const A = window._bfApp || (window._bfApp = {});

    const UI = window.BabelfinUI;
    const I18n = window.BabelfinI18n;
    const h = UI.h;
    const ADVANCED_KEY = 'babelfin-app-advanced';
    const GROUP_KEY = 'babelfin-app-group-';
    // The engine's built-in defaults, including RestOfShow for track changes: used only for a field the server's
    // AdvancedDefaults doesn't carry (Memory) or when an older server sends no AdvancedDefaults.
    const BUILTIN = Object.freeze({
        UsesAudioDescription: false, PrefersSdh: false, AvoidCommentary: true, UnknownAudioCountsAsUnderstood: false,
        Sdh: 'Neutral', Format: 'PreferText', Embedded: 'Neutral', IfNothingMatches: 'ShowNothing', Memory: 'RestOfShow'
    });
    // What "Restore defaults" clears: every option of the Subtitles, Audio and Track changes groups (HandleNextEpisode goes
    // back to its default, on, too), and a person-level UnlabelledAudio left from before it became an admin-only setting.
    // My languages, Languages for subtitles, the on/off switch, the table and shows and movies are left alone.
    const RESTORED_FIELDS = Object.freeze(['IfNothingMatches', 'Format', 'Embedded', 'Sdh', 'PrefersSdh', 'UnlabelledAudio', 'UsesAudioDescription', 'AvoidCommentary',
        'UnknownAudioCountsAsUnderstood', 'Memory']);

    // Shown in a frame inside jellyfin-web (or asked to look that way with ?embedded=1).
    const embedded = (function () {
        try {
            return window.top !== window || /[?&]embedded=1(?:&|$)/.test(location.search);
        } catch (e) {
            return true;
        }
    })();

    const baseUrl = (function () {
        const path = location.pathname;
        const at = path.toLowerCase().lastIndexOf('/babelfin/app');
        return at >= 0 ? path.slice(0, at) : '';
    })();

    const state = {
        credentials: null,
        version: null,
        ping: null,
        uiLanguage: 'en',
        languages: [],
        doc: null,
        base: null,
        inherited: null,
        advancedDefaults: null,
        defaults: null,
        advancedOpen: null,
        groupsOpen: {},
        libraries: [],
        assumed: [],
        initiallySet: new Set(),
        saving: false,
        resetting: false,
        keepSaveFocus: false,
        burnedRemoving: new Set(),
        burnedFailures: new Map(),
        needsSignIn: false,
        errors: [],
        overrides: null,
        itemNames: new Map(),
        itemTypes: new Map(),
        targets: [],
        clearers: [],
        checks: []
    };

    A.UI = UI;
    A.I18n = I18n;
    A.h = h;
    A.ADVANCED_KEY = ADVANCED_KEY;
    A.GROUP_KEY = GROUP_KEY;
    A.BUILTIN = BUILTIN;
    A.RESTORED_FIELDS = RESTORED_FIELDS;
    A.embedded = embedded;
    A.baseUrl = baseUrl;
    A.state = state;
    A.t = function (key, values) {
        return values ? String(key) : key;
    };
    A.root = null;
    A.saveBar = null;
    A.table = null;
    A.genres = null;
    A.overridesGroup = null;
    A.overridesView = null;
    A.paintBurnedIn = null;
    A.burnedGroup = null;
    A.paintStatus = null;
    A.parentClient = null;
    A.setTranslator = function (fn) {
        A.t = fn;
    };
    A.readyFrameClient = readyFrameClient;
    A.authHeader = authHeader;

    function t(key, values) {
        return A.t(key, values);
    }

    function trimTrailingSlashes(text) {
        let end = text.length;
        while (end > 0 && text.charAt(end - 1) === '/') { end--; }
        return text.slice(0, end);
    }

    function tryParseUrl(value) {
        try { return new URL(value); } catch (e) { return null; }
    }

    function serverAddress(value) {
        const url = tryParseUrl(value);
        if (!url || !/^https?:$/.test(url.protocol) || url.username || url.password || url.search || url.hash) {
            return null;
        }
        return url.origin + trimTrailingSlashes(url.pathname);
    }

    function parentOriginMatches() {
        try {
            return window.parent && window.parent !== window && (!window.parent.location || window.parent.location.origin === location.origin);
        } catch (e) {
            return false;
        }
    }

    function frameClient() {
        try {
            if (window.parent !== window) {
                const client = window.parent.ApiClient;
                if (client && typeof client.getUrl === 'function' && typeof client.ajax === 'function' && typeof client.getCurrentUserId === 'function'
                    && new URL(client.getUrl('Babelfin/Ping')).href === location.origin + baseUrl + '/Babelfin/Ping') {
                    return client;
                }
            }
        } catch (e) {
            // A cross-origin parent cannot share its ApiClient.
        }
        return null;
    }

    async function readyFrameClient() {
        if (!parentOriginMatches()) return null;
        let client = frameClient();
        if (client && client.getCurrentUserId()) return client;
        // Reloading jellyfin-web can load the frame before its connection/user state is ready.
        // Only wait for a known same-origin parent; never use a different server's client.
        if (!window.parent.location || window.parent.location.origin !== location.origin) return client;
        const deadline = Date.now() + 10000;
        while (Date.now() < deadline) {
            await new Promise(function (resolve) { setTimeout(resolve, 50); });
            client = frameClient();
            if (client && client.getCurrentUserId()) return client;
        }
        return null;
    }

    function storedDeviceId() {
        try { return localStorage.getItem('_deviceId2'); } catch (e) { return null; }
    }

    function readStoredCredentialsJson() {
        try { return localStorage.getItem('jellyfin_credentials'); } catch (e) { return null; }
    }

    async function fetchPublicSystemInfo() {
        try { return await UI.api(baseUrl).getJSON('/System/Info/Public'); } catch (e) { return null; }
    }

    async function readCredentials() {
        const raw = readStoredCredentialsJson();
        const saved = responseData(raw) || {};
        const servers = Array.isArray(saved.Servers) ? saved.Servers.filter(function (s) { return s && s.AccessToken; }) : [];
        const address = location.origin + baseUrl;
        let matches = servers.filter(function (s) {
            return ['ManualAddress', 'LocalAddress', 'RemoteAddress', 'LastConnectionAddress'].some(function (key) {
                return typeof s[key] === 'string' && serverAddress(s[key]) === address;
            });
        });
        if (!matches.length && servers.length) {
            // Public server identity resolves alternate addresses without trying any stored token.
            const info = await fetchPublicSystemInfo();
            if (!info) { return null; }
            const id = info.Id || info.id;
            matches = id ? servers.filter(function (s) { return s.Id === id; }) : [];
        }
        matches.sort(function (a, b) { return (b.DateLastAccessed || 0) - (a.DateLastAccessed || 0); });
        const server = matches[0];
        if (!server) {
            return null;
        }
        return {
            token: server.AccessToken, userId: server.UserId || null,
            client: server.AppName, deviceName: server.DeviceName,
            deviceId: server.DeviceId || storedDeviceId(), version: server.AppVersion
        };
    }

    function authHeader() {
        if (!state.credentials || !state.credentials.token) {
            return null;
        }
        // Never repair identity strings by changing their contents: omit unsafe/missing values so Jellyfin
        // inherits the original token identity (AuthorizationContext, Jellyfin 12.2).
        /* eslint-disable-next-line no-control-regex */
        function safe(value) { return typeof value === 'string' && value && !/["\\,\x00-\x1f\x7f]/.test(value); }
        if (!safe(state.credentials.token)) {
            return null;
        }
        const values = ['Token="' + state.credentials.token + '"'];
        [['Client', 'client'], ['Device', 'deviceName'], ['DeviceId', 'deviceId'], ['Version', 'version']].forEach(function (pair) {
            const value = state.credentials[pair[1]];
            if (safe(value)) {
                values.push(pair[0] + '="' + value + '"');
            }
        });
        return 'MediaBrowser ' + values.join(', ');
    }

    const standaloneApi = UI.api(baseUrl, authHeader);

    function responseData(value) {
        if (value === '' || value === undefined || value === null) { return null; }
        if (typeof value !== 'string') { return value; }
        try { return JSON.parse(value); } catch (e) { return value; }
    }

    async function readAjaxErrorData(e) {
        if (!e) { return null; }
        try {
            if (typeof e.text === 'function') { return responseData(await e.text()); }
            if (typeof e.json === 'function') { return responseData(await e.json()); }
            return responseData(e.responseJSON || e.responseText || e.body);
        } catch (ignored) { /* No readable response body. */ }
        return null;
    }

    function raceAbortSignal(pending, signal, assignHandler) {
        if (!signal) { return pending; }
        return new Promise(function (resolve, reject) {
            const onAbort = function () { reject(new DOMException('The request was aborted.', 'AbortError')); };
            assignHandler(onAbort);
            signal.addEventListener('abort', onAbort, { once: true });
            Promise.resolve(pending).then(resolve, reject);
            if (signal.aborted) { onAbort(); }
        });
    }

    function buildParentAjaxOptions(method, path, body, query, init) {
        const options = { headers: init && init.headers, type: method, url: A.parentClient.getUrl(path.replace(/^\//, ''), query), dataType: 'text' };
        if (body !== undefined) {
            options.data = JSON.stringify(body);
            options.contentType = 'application/json';
        }
        return options;
    }

    async function toParentApiError(e) {
        if (e && e.name === 'AbortError') { return e; }
        const data = await readAjaxErrorData(e);
        const status = e && typeof e.status === 'number' ? e.status : 0;
        const message = data && typeof data === 'object' && (data.Message || data.message || data.title);
        // The same error the standalone helper throws (status, body, errors, itemIds).
        return UI.apiError(status, data, message || (status === 0 && e && e.message));
    }

    async function request(method, path, body, query, init) {
        if (!A.parentClient) {
            return standaloneApi.request(method, path, body, query, init);
        }
        const signal = init && init.signal;
        if (signal && signal.aborted) {
            throw new DOMException('The request was aborted.', 'AbortError');
        }
        const options = buildParentAjaxOptions(method, path, body, query, init);
        let onAbort = null;
        try {
            // Text also handles successful 204s and text responses; JSON-only ApiClient calls do not.
            const answer = raceAbortSignal(A.parentClient.ajax(options), signal, function (fn) { onAbort = fn; });
            return responseData(await answer);
        } catch (e) {
            throw await toParentApiError(e);
        } finally {
            if (signal && onAbort) { signal.removeEventListener('abort', onAbort); }
        }
    }

    const api = {
        url: function (path, query) { return A.parentClient ? A.parentClient.getUrl(path.replace(/^\//, ''), query) : standaloneApi.url(path, query); },
        request: request,
        getJSON: function (path, query, init) { return request('GET', path, undefined, query, init); },
        putJSON: function (path, body, query, init) { return request('PUT', path, body === undefined ? null : body, query, init); },
        postJSON: function (path, body, query) { return request('POST', path, body === undefined ? null : body, query); },
        deleteJSON: function (path, query) { return request('DELETE', path, undefined, query); }
    };

    // Canonical casing ("pt-br" → "pt-BR"), and the script form when a region implies a non-default script ("zh-TW" → "zh-Hant"),
    // so the translation files named by BCP-47 tags are found. Generic Intl.Locale logic; no language is named here.
    function translationTag(raw) {
        let tag = String(raw || 'en').replace(/_/g, '-');
        try {
            tag = Intl.getCanonicalLocales(tag)[0] || tag;
            const max = new Intl.Locale(tag).maximize();
            if (max.script && max.script !== new Intl.Locale(max.language).maximize().script) {
                return max.language + '-' + max.script;
            }
        } catch (e) {
            // an unknown tag: use it as given
        }
        return tag;
    }

    function ctx() {
        return { t: A.t, languages: state.languages, uiLanguage: state.uiLanguage };
    }

    const compactId = UI.compactId;
    const deepCopy = UI.deepCopy;

    function pick(obj, name) {
        if (!obj) {
            return undefined;
        }
        return obj[name] !== undefined ? obj[name] : obj[name.charAt(0).toLowerCase() + name.slice(1)];
    }

    function camel(name) {
        return name.charAt(0).toLowerCase() + name.slice(1);
    }

    function compareStrings(a, b) {
        if (a < b) { return -1; }
        return a > b ? 1 : 0;
    }

    // A stable text form of the document: keys sorted, null and missing treated alike (decides whether there is anything to save).
    function canonical(value) {
        if (Array.isArray(value)) {
            return '[' + value.map(canonical).join(',') + ']';
        }
        if (value && typeof value === 'object') {
            return '{' + Object.keys(value).filter(function (k) { return value[k] !== null && value[k] !== undefined; }).sort(compareStrings)
                .map(function (k) { return JSON.stringify(k) + ':' + canonical(value[k]); }).join(',') + '}';
        }
        return JSON.stringify(value === undefined ? null : value);
    }

    function listText(items) {
        try {
            if (typeof Intl !== 'undefined' && typeof Intl.ListFormat === 'function') {
                return new Intl.ListFormat(state.uiLanguage, { style: 'short', type: 'unit' }).format(items);
            }
        } catch (e) {
            // fall through
        }
        return items.join(', ');
    }

    function languageNames(codes) {
        return listText((codes || []).map(function (code) { return UI.languageName(code, ctx()).name; }));
    }

    /** A translation that may be missing (help texts): empty when the files lack the key. */
    function optional(key) {
        return typeof A.t.has === 'function' && !A.t.has(key) ? '' : t(key);
    }

    function inheritedProfile() {
        return pick(state.inherited, 'Profile') || null;
    }

    function advancedProfile() {
        return pick(state.advancedDefaults, 'Profile') || null;
    }

    /**
     * The value an everyday field has when the person doesn't set it (null when unknown): AdvancedDefaults (resolved without the person's own
     * everyday fields), else the resolved profile for a field the person didn't set when the page loaded, else the built-in value.
     * A field missing from the server's JSON counts as not sent.
     */
    function defaultValue(name) {
        const advanced = advancedProfile();
        const own = pick(advanced, name);
        if (own !== undefined && own !== null) {
            return own;
        }
        const inherited = inheritedProfile();
        const resolved = pick(inherited, name);
        if (!advanced && resolved !== undefined && resolved !== null && !state.initiallySet.has(name)) {
            return resolved;
        }
        return BUILTIN[name] === undefined ? null : BUILTIN[name];
    }

    /** The value a field has on the page now: the admin's lock, else the person's own, else the default. */
    function fieldValue(name) {
        const holder = isLocked(name) ? state.doc.Locks : state.doc.Everyday;
        return UI.isFieldSet(holder, name) ? holder[name] : defaultValue(name);
    }

    function textOf(value) {
        return value === null || value === undefined ? null : String(value);
    }

    function isLocked(name) {
        return UI.isFieldSet(state.doc.Locks, name);
    }

    function fieldInfo(name) {
        return UI.FIELDS.find(function (f) { return f.name === name; });
    }

    // ----- Boot -----

    function tvLayout() {
        try { return embedded && window.parent.document.documentElement.classList.contains('layout-tv'); }
        catch (e) { return false; }
    }

    function tvControls() {
        const dialogs = document.querySelectorAll('.bfui-dialog');
        const scope = dialogs[dialogs.length - 1] || A.root;
        return Array.from(scope.querySelectorAll('a[href], button, input, select, textarea, summary, [tabindex]')).filter(function (node) {
            if (node.disabled || node.tabIndex < 0 || node.type === 'hidden') { return false; }
            for (let at = node; at && at !== document; at = at.parentElement) {
                if (at.hidden || at.classList.contains('hide')) { return false; }
                if (at.tagName === 'DETAILS' && !at.open && node !== at.querySelector('summary')) { return false; }
                if (window.getComputedStyle) {
                    const style = window.getComputedStyle(at);
                    if (style.display === 'none' || style.visibility === 'hidden') { return false; }
                }
            }
            return true;
        }).sort(function (a, b) {
            const aSave = !!a.closest('.bf-savebar'), bSave = !!b.closest('.bf-savebar');
            if (aSave !== bSave) { return aSave ? 1 : -1; }
            const ar = a.getBoundingClientRect(), br = b.getBoundingClientRect();
            return Math.abs(ar.top - br.top) > 3 ? ar.top - br.top : ar.left - br.left;
        });
    }

    function focusFirst() {
        if (!tvLayout()) { return; }
        document.documentElement.classList.add('bf-tv');
        const controls = tvControls();
        if (controls.length) { controls[0].focus(); }
    }

    function isTvBackKey(key, code) {
        return code === 27 || key === 'Escape' || key === 'Esc' || key === 'BrowserBack' || key === 'GoBack' || code === 461 || code === 10009;
    }

    function isTextControl(node) {
        return !!node && (node.tagName === 'TEXTAREA' || (node.tagName === 'INPUT' && (node.type === 'text' || node.type === 'search' || node.type === 'number')));
    }

    function moveTvHorizontal(controls, active, step) {
        if (isTextControl(active)) { return null; }
        if (active && active.tagName === 'SELECT') {
            const options = Array.from(active.options).filter(function (option) { return !option.disabled && !(option.parentElement && option.parentElement.disabled); });
            const index = options.findIndex(function (option) { return option.value === active.value; });
            const option = options[Math.max(0, Math.min(options.length - 1, index + step))];
            if (option && option.value !== active.value) { active.value = option.value; active.dispatchEvent(new Event('change', { bubbles: true })); }
            return active;
        }
        if (active && active.getAttribute('role') === 'radio' && active.closest('[role="radiogroup"]')) {
            const radios = Array.from(active.closest('[role="radiogroup"]').querySelectorAll('[role="radio"]')).filter(function (radio) { return !radio.disabled && !radio.hidden; });
            const next = radios[(radios.indexOf(active) + step + radios.length) % radios.length];
            if (next && next !== active) { next.click(); }
            return next;
        }
        if (!active) { return null; }
        const rect = active.getBoundingClientRect();
        const row = controls.filter(function (node) { return Math.abs(node.getBoundingClientRect().top - rect.top) < 4; });
        const index = row.indexOf(active);
        return index >= 0 ? row[index + step] : null;
    }

    function nextTvControl(key, controls, active) {
        if (key === 'ArrowDown' || key === 'ArrowUp') {
            const index = controls.indexOf(active), step = key === 'ArrowDown' ? 1 : -1;
            return controls[Math.max(0, Math.min(controls.length - 1, index + step))];
        }
        if (key === 'ArrowLeft' || key === 'ArrowRight') {
            return moveTvHorizontal(controls, active, key === 'ArrowRight' ? 1 : -1);
        }
        return null;
    }

    function tvKey(e) {
        if (!tvLayout() || e.defaultPrevented) { return; }
        const key = e.key || '', code = e.keyCode || 0;
        document.documentElement.classList.add('bf-tv');
        if (UI.handleLanguagePickerKey(e)) {
            if (e.defaultPrevented) { e.stopPropagation(); }
            return;
        }
        if (isTvBackKey(key, code) && !document.querySelector('.bfui-dialog')) {
            e.preventDefault(); e.stopPropagation();
            if (window.parent.Babelfin && window.parent.Babelfin.closeSettings) { window.parent.Babelfin.closeSettings(); }
            return;
        }
        const controls = tvControls(), active = document.activeElement;
        if ((key === 'Enter' || key === 'OK' || code === 13) && active && active.tagName !== 'SELECT' && !isTextControl(active)) {
            e.preventDefault(); e.stopPropagation(); active.click(); return;
        }
        const next = nextTvControl(key, controls, active);
        if (next) {
            e.preventDefault(); e.stopPropagation(); next.focus();
            if (next.scrollIntoView) { next.scrollIntoView({ block: 'nearest' }); }
        }
    }


    function isDirty() {
        return !!state.doc && canonical(state.doc) !== canonical(state.base);
    }

    function changed() {
        A.paintSaveBar();
    }


    // ----- Whole-page states -----

    function renderMessage(text, actions, busy) {
        A.saveBar = null;
        document.body.classList.remove('bf-has-savebar');
        UI.clear(A.root);
        A.root.appendChild(header());
        A.root.appendChild(h('main', { class: 'bf-main' }, h('div', { class: 'bf-section bf-message', role: busy ? 'status' : 'alert', 'aria-busy': busy ? 'true' : null },
            h('p', { text: text }), actions ? h('div', { class: 'bf-actions' }, actions) : null)));
    }

    function renderSignIn() {
        state.needsSignIn = true;
        A.saveBar = null;
        document.body.classList.remove('bf-has-savebar');
        const retainDraft = isDirty();
        let signInTarget = embedded ? '_top' : null;
        if (retainDraft) { signInTarget = '_blank'; }
        UI.clear(A.root);
        A.root.appendChild(header());
        A.root.appendChild(h('main', { class: 'bf-main' }, h('div', { class: 'bf-section bf-message', role: 'alert', 'aria-atomic': 'true' },
            h('h2', { id: 'bf-signin-title', class: 'bf-section-title', text: t('app.signIn.title') }),
            h('p', { id: 'bf-signin-text', text: t('app.signIn.text') }),
            h('div', { class: 'bf-actions' },
                h('a', { class: 'bfui-btn bfui-btn-primary bf-link-button', href: baseUrl + '/web/', target: signInTarget, rel: retainDraft ? 'noopener' : null, 'aria-describedby': 'bf-signin-title bf-signin-text', text: t('app.signIn.link') }),
                state.doc ? h('button', { type: 'button', class: 'bfui-btn', text: t('app.retry'), 'aria-describedby': 'bf-signin-title bf-signin-text', onclick: A.retrySignIn }) : null))));
        A.root.querySelector('.bf-message a').focus();
    }

    function renderFailure(error, retry) {
        const status = error && error.status;
        let text;
        if (status === 503) {
            text = t('app.unavailable');
        } else if (status === 0) {
            text = t('app.offline');
        } else {
            text = t('app.loadError', { status: status || '?' });
        }
        // A schema conflict explains how the person can recover (for example, upgrade the plugin).
        // Use text nodes so server-provided detail can never become page markup.
        const known = UI.problemMessage(A.t, error && error.body);
        if (known) { text = known; }
        else if (status === 409 && error && error.message) {
            text += ' ' + error.message;
        }
        renderMessage(text, h('button', { type: 'button', class: 'bfui-btn bfui-btn-primary', text: t('app.retry'), onclick: function () { retry(); } }));
    }

    function goBack(e) {
        const web = location.origin + baseUrl + '/web';
        if (document.referrer && document.referrer.indexOf(web) === 0 && history.length > 1) {
            e.preventDefault();
            history.back();
        }
    }

    function header(withStatus) {
        const status = h('div', { class: 'bf-status' });
        const choiceStatus = withStatus ? UI.choiceStatus({
            className: 'bf-note', text: t('app.noChoices'),
            load: function () { return api.getJSON('/Babelfin/Me/ChoiceStatus'); }
        }) : null;
        A.paintStatus = function () {
            UI.clear(status);
            if (!withStatus || !state.doc) {
                return;
            }
            if (state.ping && state.ping.enabled === false) {
                status.appendChild(h('p', { class: 'bf-note', text: t('app.serverOff') }));
            }
            if (state.doc.Enabled === false) {
                status.appendChild(h('p', { class: 'bf-note', text: t('app.personOff') }));
            }
            if (choiceStatus) { status.appendChild(choiceStatus.element); }
        };
        state.choiceStatus = choiceStatus;
        A.paintStatus();
        return h('header', { class: 'bf-header' },
            embedded ? null : h('a', { class: 'bf-back', href: baseUrl + '/web/', text: t('app.back'), onclick: goBack }),
            h('div', { class: 'bf-heading' },
                h('h1', { text: t('app.title') }),
                h('p', { class: 'bf-subtitle', text: t('app.subtitle') }),
                A.t.machineTranslated ? h('a', { class: 'bf-translation-notice', href: 'https://github.com/WizardBal/Babelfin/blob/main/CONTRIBUTING.md#translations', target: '_blank', rel: 'noopener', text: t('common.machineTranslated') }) : null,
                status));
    }


    // ----- Error targets -----

    function matchesPrefix(path, prefix) {
        const p = String(path || '').toLowerCase();
        const q = prefix.toLowerCase();
        return p === q || p.indexOf(q + '.') === 0 || p.indexOf(q + '[') === 0;
    }

    /** Shows errors whose path starts with one of the prefixes ("everyday.memory") next to a control with showError/clearError. */
    function addFieldTarget(prefixes, control) {
        state.targets.push(function (errors) {
            return errors.filter(function (e) {
                if (prefixes.some(function (p) { return matchesPrefix(e.path, p); })) {
                    control.showError(e.message);
                    return false;
                }
                return true;
            });
        });
        state.clearers.push(control.clearError);
    }

    function errorLine() {
        const box = h('div', { class: 'bfui-field-error', role: 'alert', hidden: true });
        return {
            element: box,
            showError: function (message) {
                box.hidden = false;
                box.textContent = box.textContent ? box.textContent + ' · ' + message : String(message);
            },
            clearError: function () {
                box.hidden = true;
                box.textContent = '';
            }
        };
    }

    // Opens Advanced and the group around a node, so an error inside them can be seen.
    function revealNode(node) {
        UI.reveal(node);
    }

    Object.assign(A, {
        trimTrailingSlashes: trimTrailingSlashes,
        tryParseUrl: tryParseUrl,
        serverAddress: serverAddress,
        parentOriginMatches: parentOriginMatches,
        frameClient: frameClient,
        readyFrameClient: readyFrameClient,
        storedDeviceId: storedDeviceId,
        readStoredCredentialsJson: readStoredCredentialsJson,
        fetchPublicSystemInfo: fetchPublicSystemInfo,
        readCredentials: readCredentials,
        authHeader: authHeader,
        standaloneApi: standaloneApi,
        responseData: responseData,
        readAjaxErrorData: readAjaxErrorData,
        raceAbortSignal: raceAbortSignal,
        buildParentAjaxOptions: buildParentAjaxOptions,
        toParentApiError: toParentApiError,
        request: request,
        api: api,
        translationTag: translationTag,
        ctx: ctx,
        compactId: compactId,
        deepCopy: deepCopy,
        pick: pick,
        camel: camel,
        compareStrings: compareStrings,
        canonical: canonical,
        listText: listText,
        languageNames: languageNames,
        optional: optional,
        inheritedProfile: inheritedProfile,
        advancedProfile: advancedProfile,
        defaultValue: defaultValue,
        fieldValue: fieldValue,
        textOf: textOf,
        isLocked: isLocked,
        fieldInfo: fieldInfo,
        tvLayout: tvLayout,
        tvControls: tvControls,
        focusFirst: focusFirst,
        isTvBackKey: isTvBackKey,
        isTextControl: isTextControl,
        moveTvHorizontal: moveTvHorizontal,
        nextTvControl: nextTvControl,
        tvKey: tvKey,
        isDirty: isDirty,
        changed: changed,
        renderMessage: renderMessage,
        renderSignIn: renderSignIn,
        renderFailure: renderFailure,
        goBack: goBack,
        header: header,
        matchesPrefix: matchesPrefix,
        addFieldTarget: addFieldTarget,
        errorLine: errorLine,
        revealNode: revealNode
    });
})();
