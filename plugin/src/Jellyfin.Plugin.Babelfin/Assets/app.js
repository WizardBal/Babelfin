/* Babelfin: the person's own settings page, served at {BaseUrl}/Babelfin/app.
   It uses the parent ApiClient in jellyfin-web, or this server's stored token and original device identity standalone, loads the person's
   document (GET Babelfin/Me/Settings) and the language table (GET Babelfin/Languages), and edits the whole document in memory;
   Save sends changed leaf intent with PUT Babelfin/Me/Settings?keepOverrides=true&fields=… and shows validation problems next to the controls they concern.
   The main view is the languages line, the "Audio and subtitles" table (BabelfinUI.libraryTable: the same choice for every library,
   or a choice per library, stored in PerLibrary) and the collapsed "Show and movie overrides (N)" section
   (BabelfinUI.overridesTable over GET Babelfin/Me/Overrides; a removal acts at once, with DELETE, and is made in the page's copy of the
   document and its saved baseline too, so it never shows as an unsaved change and a Save can't bring it back); everything else sits in
   the collapsed Advanced section, in collapsible groups, followed by "Restore defaults". Settings without
   a control on this page are kept and saved unchanged.
   Advanced's dropdowns list plain option names (no "Default (…)" entry): the selected one is the stored value, else the value that applies
   without it (AdvancedDefaults from the server); picking that value clears the stored field, so later changes to the defaults still apply.
   Inside jellyfin-web (client.js shows this page in a frame under Jellyfin's own header at #/babelfin) the page drops
   its own "back to Jellyfin" link, opens links to Jellyfin in the top window, and offers window.BabelfinApp for the unsaved-changes check.
   Strings come from Assets/i18n/<lang>.json. */
(function () {
    'use strict';

    const REQUIRED_APP = ['UI', 'I18n', 'state', 'api', 'languagesSection', 'tableSection', 'overridesSection', 'advancedSection', 'renderFailure'];
    function isCompleteApp(app) {
        return Boolean(app) && typeof app === 'object' && REQUIRED_APP.every(function (key) { return app[key] !== undefined; });
    }

    const A = window._bfApp;
    if (!isCompleteApp(A)) {
        delete window._bfApp;
        return;
    }

    const UI = A.UI;
    const I18n = A.I18n;
    const h = A.h;
    const embedded = A.embedded;
    const baseUrl = A.baseUrl;
    const state = A.state;
    const api = A.api;
    const compactId = A.compactId;
    const deepCopy = A.deepCopy;
    const pick = A.pick;
    const camel = A.camel;
    const compareStrings = A.compareStrings;
    const canonical = A.canonical;
    const translationTag = A.translationTag;
    const inheritedProfile = A.inheritedProfile;
    const frameClient = A.frameClient;
    const readyFrameClient = A.readyFrameClient;
    const readCredentials = A.readCredentials;
    const isDirty = A.isDirty;
    const renderMessage = A.renderMessage;
    const renderSignIn = A.renderSignIn;
    const renderFailure = A.renderFailure;
    const header = A.header;
    const revealNode = A.revealNode;
    const languagesSection = A.languagesSection;
    const tableSection = A.tableSection;
    const overridesSection = A.overridesSection;
    const advancedSection = A.advancedSection;
    const fetchOverrides = A.fetchOverrides;
    const lookupNames = A.lookupNames;
    const reloadOverrides = A.reloadOverrides;
    const tvLayout = A.tvLayout;
    const tvControls = A.tvControls;
    const focusFirst = A.focusFirst;
    const tvKey = A.tvKey;
    function t(key, values) {
        return A.t(key, values);
    }

    function parentCredentials() {
        const userId = A.parentClient.getCurrentUserId();
        return userId ? { userId: userId } : null;
    }

    async function boot() {
        A.root = document.getElementById('bf-app');
        A.root.classList.add('bfui'); // the shared components' colours and spacing apply to the whole page
        if (embedded) {
            document.documentElement.classList.add('bf-embedded');
        }
        // For client.js: whether there is something unsaved, and asking before the page is left.
        window.BabelfinApp = Object.freeze({
            hasChanges: function () { return isDirty(); },
            focusFirst: focusFirst,
            confirmLeave: function () {
                return isDirty()
                    ? UI.confirm({ t: A.t, title: t('app.discardConfirm.title'), message: t('app.discardConfirm.text'), okText: t('app.discard'), danger: true })
                    : Promise.resolve(true);
            }
        });
        A.parentClient = await readyFrameClient();
        state.credentials = A.parentClient ? parentCredentials() : await readCredentials();
        let pingError = null;
        if (state.credentials) {
            try {
                state.ping = await api.getJSON('/Babelfin/Ping');
                state.version = state.ping && (state.ping.version || state.ping.Version) || null;
            } catch (e) {
                pingError = e;
            }
        }
        state.uiLanguage = translationTag(I18n.detectLanguage(state.credentials && state.credentials.userId));
        A.t = await I18n.load(baseUrl, state.uiLanguage, 'i18n', state.version);
        UI.setTranslator(A.t);
        // The language of the text actually shown (a file that failed to load falls back, to English at the end), not the one asked for.
        document.documentElement.lang = (typeof A.t.served === 'string' && A.t.served) || state.uiLanguage;
        document.title = t('app.title');
        if (!state.credentials || (pingError && (pingError.status === 401 || pingError.status === 403))) {
            renderSignIn();
            return;
        }
        if (pingError) {
            renderFailure(pingError, boot);
            return;
        }
        await load();
        focusFirst();
    }

    async function load() {
        renderMessage(t('app.loading'), null, true);
        try {
            const answers = await Promise.all([
                api.getJSON('/Babelfin/Me/Settings'),
                state.languages.length ? Promise.resolve(state.languages) : api.getJSON('/Babelfin/Languages'),
                // The overrides list is secondary: a failure other than a lost sign-in leaves the rest of the page usable (null = not loaded).
                fetchOverrides().then(null, function (e) {
                    if (e && (e.status === 401 || e.status === 403)) {
                        throw e;
                    }
                    return null;
                })
            ]);
            state.languages = Array.isArray(answers[1]) ? answers[1] : [];
            state.overrides = answers[2];
            state.keepSaveFocus = false;
            applyResponse(answers[0]);
            renderPage();
        } catch (e) {
            handleFailure(e, load);
        }
    }

    // Until the server sends Defaults, every row of the table falls back to the resolved everyday profile.
    function fallbackDefaults() {
        const p = inheritedProfile();
        if (!p) {
            return null;
        }
        return {
            AllLibraries: {
                AudioChain: p.AudioChain || [],
                WhenAudioUnderstood: p.WhenAudioUnderstood,
                WhenAudioNotUnderstood: p.WhenAudioNotUnderstood,
                SubtitleLanguages: p.SubtitleLanguages || [],
                Understood: p.Understood || [],
                Reads: p.Reads || [],
                AudioFromLibrary: false,
                SubtitlesFromLibrary: false
            },
            Libraries: {}
        };
    }

    function applyResponse(response) {
        const doc = deepCopy(pick(response, 'Settings')) || {};
        doc.Everyday = doc.Everyday || {};
        ['Libraries', 'SmartRules', 'Overrides', 'CollectionOrder', 'BurnedIn'].forEach(function (key) {
            doc[key] = Array.isArray(doc[key]) ? doc[key] : [];
        });
        doc.Locks = doc.Locks || {};
        doc.Overrides.forEach(function (o) { o.Settings = o.Settings || {}; });
        doc.Libraries.forEach(function (l) { l.Settings = l.Settings || {}; });
        state.doc = doc;
        state.base = deepCopy(doc);
        state.inherited = pick(response, 'Inherited') || null;
        state.advancedDefaults = pick(response, 'AdvancedDefaults') || null;
        state.libraries = pick(response, 'Libraries') || [];
        state.assumed = pick(response, 'Assumed') || [];
        const defaults = pick(response, 'Defaults');
        state.defaults = defaults || fallbackDefaults();
        state.initiallySet = new Set(UI.setFields(doc.Everyday));
        state.errors = [];
    }

    function handleFailure(error, retry) {
        if (error && (error.status === 401 || error.status === 403)) {
            renderSignIn();
        } else {
            renderFailure(error, retry);
        }
    }


    async function fetchPingWithFallback(credentials) {
        try {
            state.ping = await api.getJSON('/Babelfin/Ping');
            return true;
        } catch (e) {
            if (!A.parentClient || !e || e.status !== 401) { throw e; }
            // Signing in in another tab may leave this frame's ApiClient holding the expired token.
            const saved = await readCredentials();
            if (!saved || compactId(saved.userId) !== compactId(credentials.userId)) { throw e; }
            A.parentClient = null;
            state.credentials = saved;
            state.ping = await api.getJSON('/Babelfin/Ping');
            return true;
        }
    }

    function restoreRetryFocus() {
        const focus = A.root.querySelector('.bf-message button') || A.root.querySelector('.bf-savebar .bfui-btn-primary')
            || A.root.querySelector('.bf-languages-line button:not([disabled])') || A.root.querySelector('.bf-advanced-summary');
        if (focus) { focus.focus(); }
    }

    async function retrySignIn() {
        if (state.saving) { return; }
        state.saving = true;
        const retryButton = A.root.querySelector('.bf-message button');
        if (retryButton) { retryButton.disabled = true; retryButton.setAttribute('aria-busy', 'true'); }
        try {
            const draftUserId = state.doc && (state.doc.UserId || (state.credentials && state.credentials.userId));
            // The initial frame wait belongs to boot; an explicit retry uses what is available now.
            A.parentClient = frameClient();
            if (A.parentClient && !A.parentClient.getCurrentUserId()) { A.parentClient = null; }
            const credentials = A.parentClient ? parentCredentials() : await readCredentials();
            // An in-memory draft belongs to the person who loaded it, even if another person signs in.
            if (!credentials || (state.doc && (!draftUserId || compactId(credentials.userId) !== compactId(draftUserId)))) {
                renderSignIn();
                return;
            }
            state.credentials = credentials;
            await fetchPingWithFallback(credentials);
            state.needsSignIn = false;
            if (state.doc) {
                renderPage();
            } else {
                await load();
            }
        } catch (e) {
            handleFailure(e, retrySignIn);
        } finally {
            state.saving = false;
            if (retryButton) { retryButton.disabled = false; retryButton.removeAttribute('aria-busy'); }
            paintSaveBar();
            restoreRetryFocus();
        }
    }

    function renderPage() {
        const scroll = window.scrollY;
        UI.clear(A.root);
        state.targets = [];
        state.clearers = [];
        state.checks = [];
        A.burnedGroup = null;
        A.root.appendChild(header(true));
        const main = h('main', { class: 'bf-main' });
        main.appendChild(languagesSection());
        main.appendChild(tableSection());
        main.appendChild(overridesSection());
        main.appendChild(advancedSection());
        A.root.appendChild(main);
        A.saveBar = h('div', { class: 'bf-savebar', role: 'region', 'aria-label': t('app.saveBar') });
        A.saveBar.addEventListener('focusout', function (event) {
            if (state.keepSaveFocus && !A.saveBar.contains(event.relatedTarget)) {
                state.keepSaveFocus = false;
                paintSaveBar();
            }
        });
        A.root.appendChild(A.saveBar);
        paintSaveBar();
        window.scrollTo(0, scroll);
        lookupNames();
    }


    // ----- Saving -----

    function paintSaveBar() {
        if (!A.saveBar) {
            return;
        }
        const dirty = isDirty();
        const keepFocus = tvLayout() && state.keepSaveFocus;
        const visible = dirty || state.saving || state.errors.length > 0 || keepFocus;
        A.saveBar.hidden = !visible;
        document.body.classList.toggle('bf-has-savebar', visible);
        if (!visible) {
            UI.clear(A.saveBar);
            return;
        }
        // Updated in place: the buttons stay the same nodes, so a focused Save or Discard keeps its focus.
        const oldErrors = A.saveBar.querySelector('.bf-savebar-errors');
        if (oldErrors) {
            A.saveBar.removeChild(oldErrors);
        }
        if (state.errors.length) {
            A.saveBar.insertBefore(h('div', { class: 'bf-savebar-errors', role: 'alert' },
                h('p', { text: t('app.validation') }),
                h('ul', null, state.errors.map(function (e) { return h('li', { text: e.message }); }))), A.saveBar.firstChild);
        }
        let row = A.saveBar.querySelector('.bf-savebar-row');
        if (!row) {
            row = h('div', { class: 'bf-savebar-row' },
                h('span', { class: 'bf-savebar-status', role: 'status' }),
                h('div', { class: 'bf-actions' },
                    h('button', { type: 'button', class: 'bfui-btn', text: t('app.discard'), onclick: discard }),
                    h('button', { type: 'button', class: 'bfui-btn bfui-btn-primary', text: t('app.save'), onclick: save })));
            A.saveBar.appendChild(row);
        }
        const status = row.querySelector('.bf-savebar-status');
        let text = '';
        if (state.saving) { text = t('app.saving'); }
        else if (dirty) { text = t('app.unsaved'); }
        else if (keepFocus) { text = t('app.saved'); }
        if (status.textContent !== text) {
            status.textContent = text;
        }
        const buttons = row.querySelectorAll('.bf-actions button');
        buttons[0].disabled = state.saving || state.burnedRemoving.size > 0 || !dirty;
        buttons[1].disabled = state.saving || state.burnedRemoving.size > 0 || (!dirty && !keepFocus);
        buttons[1].setAttribute('aria-disabled', !dirty ? 'true' : 'false');
    }

    // Where focus is, when it is on one of the page's controls outside the save bar, so that the page drawn again can put it back.
    const PAGE_CONTROLS = 'a[href], button, input, select, textarea, summary';

    function focusSpot() {
        const node = document.activeElement;
        if (!node || node === document.body || !A.root.contains(node) || (A.saveBar && A.saveBar.contains(node))) {
            return null;
        }
        return { id: node.id || null, tag: node.tagName, at: Array.prototype.indexOf.call(A.root.querySelectorAll(PAGE_CONTROLS), node) };
    }

    function indexedRestoreTarget(spot) {
        if (!spot) { return null; }
        if (spot.id) {
            const byId = document.getElementById(spot.id);
            if (byId) { return byId; }
        }
        if (spot.at >= 0) {
            const same = A.root.querySelectorAll(PAGE_CONTROLS)[spot.at];
            if (same && same.tagName === spot.tag) { return same; }
        }
        return null;
    }

    // After Save or Discard has drawn the page again (outside the TV layout): focus goes back to the control it was on (the same id, else
    // the same place among the page's controls), else to the page's heading, which stays where it is; never left on the body. Focus the
    // person has moved meanwhile to another live control is left alone.
    function restoreFocus(spot) {
        const active = document.activeElement;
        if (active && active !== document.body && active.isConnected && !(A.saveBar && A.saveBar.contains(active))) {
            return;
        }
        let target = indexedRestoreTarget(spot);
        if (!target || !A.root.contains(target) || target.disabled || target.closest('[hidden]')) {
            // Edits made while saving leave the save bar up: its Save button, else the heading.
            target = A.saveBar && !A.saveBar.hidden ? A.saveBar.querySelector('.bfui-btn-primary:not([disabled])') : null;
        }
        if (!target) {
            target = A.root.querySelector('.bf-header h1');
            if (target) {
                target.setAttribute('tabindex', '-1');
            }
        }
        if (target) {
            target.focus();
        }
    }

    async function discard() {
        if (state.saving || state.burnedRemoving.size > 0) { return; }
        const spot = focusSpot();
        const ok = await UI.confirm({ t: A.t, title: t('app.discardConfirm.title'), message: t('app.discardConfirm.text'), okText: t('app.discard'), danger: true });
        if (ok) {
            state.doc = deepCopy(state.base);
            renderPage();
            if (!tvLayout()) {
                restoreFocus(spot);
            }
        }
    }

    function reportError(e) {
        if (e && e.status === 401) {
            renderSignIn();
            return;
        }
        let message;
        const known = e && e.body && (e.body.Code || e.body.code) ? UI.problemMessage(A.t, e.body) : '';
        if (known) {
            message = known;
        } else if (e && e.status === 503) {
            message = t('app.unavailable');
        } else if (e && e.status === 0) {
            message = t('app.offline');
        } else {
            message = t('app.requestFailed', { message: (e && e.message) || '?' });
        }
        UI.toast(message, { kind: 'error' });
    }

    // A save that succeeded can come back with warnings ([{ Code, Message }]): each shows as a toast, in this page's words when the code is
    // known, else in the server's.
    function showWarnings(list) {
        (Array.isArray(list) ? list : []).forEach(function (warning) {
            const code = pick(warning, 'Code');
            const key = 'warning.' + code;
            const known = !!code && (typeof A.t.has === 'function' ? A.t.has(key) : t(key) !== key);
            const text = known ? t(key) : (pick(warning, 'Message') || '');
            if (text) { UI.toast(text); }
        });
    }

    function clearErrors() {
        state.errors = [];
        state.clearers.forEach(function (fn) { fn(); });
    }

    function firstError() {
        const marked = A.root.querySelector('.bfui-has-error');
        if (marked) {
            return marked;
        }
        return Array.prototype.find.call(A.root.querySelectorAll('.bfui-field-error'), function (box) { return !box.hidden && box.textContent; }) || null;
    }

    function showErrors(errors, itemIds) {
        let rest = errors.slice();
        state.targets.forEach(function (target) { rest = target(rest); });
        if (itemIds && itemIds.length) {
            rest.unshift({ path: '', message: t('app.inaccessibleItems') });
        }
        state.errors = rest;
        paintSaveBar();
        A.root.querySelectorAll('.bfui-has-error, .bfui-field-error').forEach(function (node) {
            if (!node.hidden && (node.classList.contains('bfui-has-error') || node.textContent)) {
                revealNode(node);
            }
        });
        const target = firstError();
        if (target) {
            if (typeof target.scrollIntoView === 'function') {
                target.scrollIntoView({ behavior: 'smooth', block: 'center' });
            }
        }
    }

    // Only editable paths that differ from the saved baseline express write intent.
    // The backend accepts everyday leaves, never the whole everyday object.
    const PERSON_FIELDS = ['Enabled', 'UseEverydayEverywhere', 'PerLibrary', 'HandleNextEpisode', 'Libraries', 'SmartRules', 'CollectionOrder'];
    const LAYER_FIELDS = UI.FIELDS.map(function (field) { return field.name; }).concat(['UnlabelledAudioLanguage']);
    function changedFields(base, work) {
        const fields = [];
        PERSON_FIELDS.filter(function (key) { return key !== 'Libraries'; }).forEach(function (key) {
            if (canonical(base[key]) !== canonical(work[key])) { fields.push(camel(key)); }
        });
        const before = base.Libraries || [], after = work.Libraries || [];
        new Set(before.concat(after).map(function (row) { return compactId(row.LibraryId); })).forEach(function (id) {
            if (!/^[0-9a-f]{32}$/.test(id) || id === '00000000000000000000000000000000') { return; }
            const old = before.find(function (row) { return compactId(row.LibraryId) === id; });
            const draft = after.find(function (row) { return compactId(row.LibraryId) === id; });
            LAYER_FIELDS.forEach(function (fieldName) {
                const previous = old && old.Settings && old.Settings[fieldName];
                const value = draft && draft.Settings && draft.Settings[fieldName];
                if (canonical(previous) !== canonical(value)) { fields.push('libraries.' + id + '.settings.' + camel(fieldName)); }
            });
        });
        LAYER_FIELDS.forEach(function (fieldName) {
            if (canonical((base.Everyday || {})[fieldName]) !== canonical((work.Everyday || {})[fieldName])) {
                fields.push('everyday.' + camel(fieldName));
            }
        });
        if (canonical((base.Seed || {}).Confirmed) !== canonical((work.Seed || {}).Confirmed)) { fields.push('seed.confirmed'); }
        return fields.sort(compareStrings);
    }

    // Reapply just a local object delta onto a fresh copy. Missing leaves mean clear;
    // arrays express replacement intent, and unchanged/unknown leaves stay fresh.
    function mergeEdits(base, work, fresh) {
        const result = deepCopy(fresh || {});
        const before = base || {}, after = work || {};
        new Set(Object.keys(before).concat(Object.keys(after))).forEach(function (key) {
            if (canonical(before[key]) === canonical(after[key])) { return; }
            const value = after[key];
            if (value && typeof value === 'object' && !Array.isArray(value)) {
                result[key] = mergeEdits(before[key], value, result[key]);
            } else if (value === undefined) {
                delete result[key];
            } else {
                result[key] = deepCopy(value);
            }
        });
        return result;
    }

    // Reapply newer in-flight draft edits by stable row identity after a successful Save.
    // The outgoing request uses backend library leaves, so other rows/options stay server-owned.
    function mergeLibraries(base, work, fresh) {
        const result = deepCopy(fresh || []);
        const before = base || [], after = work || [];
        const idOf = function (row) { return compactId(row.LibraryId); };
        const ids = new Set(before.concat(after).map(idOf));
        ids.forEach(function (id) {
            const old = before.find(function (row) { return idOf(row) === id; });
            const draft = after.find(function (row) { return idOf(row) === id; });
            if (canonical(old) === canonical(draft)) { return; }
            const at = result.findIndex(function (row) { return idOf(row) === id; });
            if (!draft && at < 0) { return; }
            // A removed row needs its identity back only when a newer choice recreates it.
            // Existing row metadata and hidden settings always come from the response.
            const latest = at < 0 ? { LibraryId: draft.LibraryId, Name: draft.Name } : result[at];
            const settings = deepCopy(latest.Settings || {});
            LAYER_FIELDS.forEach(function (fieldName) {
                const previous = old && old.Settings && old.Settings[fieldName];
                const value = draft && draft.Settings && draft.Settings[fieldName];
                if (canonical(previous) === canonical(value)) { return; }
                if (value === undefined) { delete settings[fieldName]; }
                else { settings[fieldName] = deepCopy(value); }
            });
            // Clearing an already-removed row is satisfied; an existing empty row keeps
            // its identity, so null/missing defaults cannot leave an unwritable dirty draft.
            if (at < 0 && !Object.keys(settings).some(function (key) { return settings[key] !== null && settings[key] !== undefined; })) { return; }
            const row = Object.assign({}, latest, { Settings: settings });
            if (at < 0) { result.push(row); }
            else { result[at] = row; }
        });
        return result;
    }

    function applyDraftEdits(base, work, fresh) {
        const result = deepCopy(fresh);
        PERSON_FIELDS.forEach(function (key) {
            if (canonical(base[key]) === canonical(work[key])) { return; }
            if (key === 'Libraries') { result[key] = mergeLibraries(base[key], work[key], result[key]); }
            else if (key === 'SmartRules') {
                const before = deepCopy(base.SmartRules || []);
                const edited = deepCopy(work.SmartRules || []);
                const freshRules = result.SmartRules || [];
                before.forEach(function (rule) {
                    if (rule.Id || !UI.isGenreRow(rule)) { return; }
                    const genre = rule.Conditions[0].Values[0].trim().toLowerCase();
                    const sameGenre = function (row) { return UI.isGenreRow(row) && row.Conditions[0].Values[0].trim().toLowerCase() === genre; };
                    const matches = freshRules.filter(sameGenre);
                    if (matches.length !== 1 || !matches[0].Id) { return; }
                    [before, edited].forEach(function (list) {
                        list.filter(function (row) { return !row.Id && sameGenre(row); }).forEach(function (row) { row.Id = matches[0].Id; });
                    });
                });
                result.SmartRules = UI.mergeGenreRows(before, edited, freshRules);
            }
            else if (work[key] === undefined) { delete result[key]; }
            else { result[key] = deepCopy(work[key]); }
        });
        result.Everyday = mergeEdits(base.Everyday, work.Everyday, result.Everyday);
        if (canonical((base.Seed || {}).Confirmed) !== canonical((work.Seed || {}).Confirmed)) {
            result.Seed = Object.assign({}, result.Seed, { Confirmed: (work.Seed || {}).Confirmed });
        }
        return result;
    }

    function intentBody(work, fields) {
        const body = deepCopy(work);
        fields.forEach(function (path) {
            if (path.indexOf('libraries.') === 0) {
                const parts = path.split('.');
                const row = body.Libraries.find(function (entry) { return compactId(entry.LibraryId) === parts[1]; });
                // An absent row is the backend's explicit clear for this named leaf.
                if (row) {
                    row.Settings = row.Settings || {};
                    const key = parts[3].charAt(0).toUpperCase() + parts[3].slice(1);
                    if (row.Settings[key] === undefined) { row.Settings[key] = null; }
                }
                return;
            }
            const keys = path.split('.').map(function (key) { return key.charAt(0).toUpperCase() + key.slice(1); });
            let holder = body;
            keys.slice(0, -1).forEach(function (key) { holder[key] = holder[key] || {}; holder = holder[key]; });
            const key = keys[keys.length - 1];
            if (holder[key] === undefined) { holder[key] = null; }
        });
        return body;
    }

    function showConflict(problem) {
        const old = A.root.querySelector('.bf-conflict');
        if (old) { old.parentNode.removeChild(old); }
        const paths = UI.conflictPaths(problem);
        const panel = UI.conflictPanel({ t: A.t, problem: problem,
            label: function (path) {
                if (/understood$/.test(path)) { return t('languages.title'); }
                if (/reads$|subtitle/i.test(path)) { return t('ui.table.subtitles'); }
                if (/audio/i.test(path)) { return t('ui.table.audio'); }
                return t('conflict.settings');
            },
            reload: async function () {
                const response = await api.getJSON('/Babelfin/Me/Settings');
                const fresh = response.Settings || response.settings || response;
                UI.rebaseFields(fresh, paths, [state.doc, state.base]);
                renderPage();
            },
            keep: function () { panel.parentNode.removeChild(panel); return save(true); },
            error: reportError
        });
        A.root.appendChild(panel); panel.focus();
    }

    function handleSaveError(e) {
        if (UI.isFieldConflict(e.status, e.body)) {
            paintSaveBar();
            showConflict(e.body);
            return;
        }
        if (e.status === 401) {
            renderSignIn();
            return;
        }
        if (A.paintBurnedIn) { A.paintBurnedIn(); }
        if (e.status === 400 || e.status === 403) {
            showErrors(e.errors && e.errors.length ? e.errors : [{ path: '', message: UI.problemMessage(A.t, e.body, e.message) }], e.itemIds);
            refocusAfterFailedSave();
            return;
        }
        paintSaveBar();
        reportError(e);
        refocusAfterFailedSave();
    }

    function firstValidationFailure() {
        const blocked = state.checks.map(function (check) { return check(); }).filter(Boolean);
        if (!blocked.length) { return false; }
        revealNode(blocked[0]);
        if (typeof blocked[0].scrollIntoView === 'function') {
            blocked[0].scrollIntoView({ behavior: 'smooth', block: 'center' });
        }
        paintSaveBar();
        return true;
    }

    async function save(force) {
        if (state.saving || state.resetting || state.needsSignIn || state.burnedRemoving.size > 0) {
            return;
        }
        if (tvLayout() && state.keepSaveFocus && !isDirty()) { return; }
        clearErrors();
        if (firstValidationFailure()) { return; }
        const baseline = deepCopy(state.base), work = deepCopy(state.doc);
        const fields = changedFields(baseline, work);
        if (!fields.length) { return; }
        const spot = focusSpot();
        state.saving = true;
        if (A.paintBurnedIn) { A.paintBurnedIn(); }
        paintSaveBar();
        try {
            const body = intentBody(work, fields);
            // Field intent preserves server changes outside the edited paths. keepOverrides
            // also protects the stored overrides and burned-in flags from this page's copy.
            const response = await api.putJSON('/Babelfin/Me/Settings', UI.intentPayload(body, baseline, fields, force), { keepOverrides: true, fields: fields.join(',') });
            const later = deepCopy(state.doc);
            state.saving = false;
            applyResponse(response);
            state.doc = applyDraftEdits(work, later, state.doc);
            state.keepSaveFocus = tvLayout();
            renderPage();
            UI.toast(t('app.saved'));
            showWarnings(pick(response, 'Warnings'));
            if (state.keepSaveFocus) { const button = A.root.querySelector('.bf-savebar .bfui-btn-primary'); if (button) { button.focus(); } } else { restoreFocus(spot); }
            reloadOverrides();
        } catch (e) {
            state.saving = false;
            handleSaveError(e);
        }
    }

    // The Save button is disabled while saving, and a browser then moves focus off it to the body, where a TV remote can't move from. After
    // a failed save in the TV layout focus goes to Save again (enabled: the edits are still there), else to the page's first control.
    function refocusAfterFailedSave() {
        if (!tvLayout()) { return; }
        const active = document.activeElement;
        if (active && active !== document.body && active.isConnected && !active.disabled) { return; }
        const button = A.saveBar && !A.saveBar.hidden ? A.saveBar.querySelector('.bfui-btn-primary') : null;
        const target = button && !button.disabled ? button : tvControls()[0];
        if (target) { target.focus(); }
    }

        window.addEventListener('beforeunload', function (e) {
            if (isDirty()) {
                e.preventDefault();
                e.returnValue = '';
            }
        });
        document.addEventListener('keydown', function (e) {
            tvKey(e);
            if ((e.ctrlKey || e.metaKey) && (e.key === 's' || e.key === 'S') && isDirty()) {
                e.preventDefault();
                save();
            }
        }, true);


    Object.assign(A, {
        parentCredentials: parentCredentials,
        boot: boot,
        load: load,
        fallbackDefaults: fallbackDefaults,
        applyResponse: applyResponse,
        handleFailure: handleFailure,
        fetchPingWithFallback: fetchPingWithFallback,
        restoreRetryFocus: restoreRetryFocus,
        retrySignIn: retrySignIn,
        renderPage: renderPage,
        paintSaveBar: paintSaveBar,
        focusSpot: focusSpot,
        indexedRestoreTarget: indexedRestoreTarget,
        restoreFocus: restoreFocus,
        discard: discard,
        reportError: reportError,
        showWarnings: showWarnings,
        clearErrors: clearErrors,
        firstError: firstError,
        showErrors: showErrors,
        changedFields: changedFields,
        mergeEdits: mergeEdits,
        mergeLibraries: mergeLibraries,
        applyDraftEdits: applyDraftEdits,
        intentBody: intentBody,
        showConflict: showConflict,
        handleSaveError: handleSaveError,
        firstValidationFailure: firstValidationFailure,
        save: save,
        refocusAfterFailedSave: refocusAfterFailedSave
    });

    function start() {
        boot().catch(function (e) {
            if (!A.root) {
                A.root = document.getElementById('bf-app') || document.body;
            }
            renderFailure(e, start);
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }

    A.start = start;
    window._bfAppBooted = true;
    delete window._bfApp;
})();
