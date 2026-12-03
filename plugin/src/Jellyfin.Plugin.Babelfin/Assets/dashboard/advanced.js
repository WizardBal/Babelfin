/* Babelfin admin dashboard module. ES2017 classic script. */
(function () {
    'use strict';

    const D = window._bfDash;
    const EMPTY_GUID = D.EMPTY_GUID;
    const KEYWORD_LISTS = D.KEYWORD_LISTS;
    const APP_MODES = D.APP_MODES;
    const BUILTIN_UNLABELLED = D.BUILTIN_UNLABELLED;
    const t = D.t;
    const ui = D.ui;
    const h = D.h;
    const append = D.append;
    const clear = D.clear;
    const q = D.q;
    const sameValue = D.sameValue;
    const enumName = D.enumName;
    const languagesText = D.languagesText;
    const langOf = D.langOf;
    const confirmAsync = D.confirmAsync;
    const busy = D.busy;
    const api = D.api;
    const errorBox = D.errorBox;
    const fieldErrorBox = D.fieldErrorBox;
    const clearProblem = D.clearProblem;
    const showErrors = D.showErrors;
    const showLoadError = D.showLoadError;
    const loading = D.loading;
    const current = D.current;
    const languages = D.languages;
    const shippedSettings = D.shippedSettings;
    const unlabelledValue = D.unlabelledValue;
    const shippedUnlabelledStored = D.shippedUnlabelledStored;
    const shippedUnlabelled = D.shippedUnlabelled;
    const ensureDatalist = D.ensureDatalist;
    const track = D.track;
    const paintSaveBar = D.paintSaveBar;
    const claim = D.claim;
    const smallButton = D.smallButton;
    const button = D.button;
    const hint = D.hint;
    const titleWithInfo = D.titleWithInfo;
    const table = D.table;
    const row = D.row;
    const dropdown = D.dropdown;
    const checkbox = D.checkbox;
    const languageDropdown = D.languageDropdown;
    const checkRow = D.checkRow;
    const linesRow = D.linesRow;
    const everyday = D.everyday;
    const foldGroup = D.foldGroup;
    const uiWord = D.uiWord;

    function renderAdvanced() {
        D.S.rendered.advanced = true;
        D.S.restorers = [];
        D.S.appsReady = null;
        const body = clear(q('#bfAdvanced'));
        foldGroup(body, 'apps', t('apps.title'), appsGroup);
        foldGroup(body, 'newUsers', t('template.group'), templateGroup);
        foldGroup(body, 'recognition', t('recognition.title'), recognitionGroup);
        append(body, restoreRow());
    }

    function applyShippedRestore(btn, box) {
        const state = D.S;
        const rev = state.revision;
        clearProblem(box);
        busy(btn, true);
        return Promise.all([shippedSettings(), state.appsReady]).then(function (res) {
            if (!current(state, rev)) { return; }
            busy(btn, false);
            const shipped = res[0] || {};
            (state.restorers || []).forEach(function (restore) { restore(shipped); });
            paintSaveBar();
        }, function (err) {
            if (!current(state, rev)) { return; }
            busy(btn, false);
            showErrors(err, box, []);
        });
    }

    /** Restore shipped Apps and Track recognition values after confirmation; Save applies them. */
    function restoreRow() {
        const box = errorBox();
        const btn = button(t('advanced.restore'), function () {
            const state = D.S;
            const rev = state.revision;
            confirmAsync(t('advanced.restoreConfirm')).then(function (ok) {
                return ok && current(state, rev) ? applyShippedRestore(btn, box) : null;
            });
        });
        btn.id = 'bfRestoreDefaults';
        return h('div', { class: 'bf-restore' }, [h('div', { class: 'bf-actions' }, btn), box]);
    }

    /** The shipped mode of an app: its row in the shipped list, else the shipped "Apps not listed" mode. */
    function shippedAppMode(shipped, client) {
        const name = String(client || '').trim().toLowerCase();
        const row = (shipped.AppModes || []).find(function (a) { return a && String(a.Client || '').trim().toLowerCase() === name; });
        return enumName('AppModeKind', row ? row.Mode : shipped.UnknownAppMode) || 'Trust';
    }

    /** Whether a client remembers pre-play choices by default when no explicit setting overrides it. */
    function shippedRememberPrePlay(client) {
        return /^(jellyfin web|jellyfin media player|jellyfin desktop|jellyfin android|jellyfin for android)$/i.test(String(client || '').trim());
    }

    function findAppModeEntry(list, client) {
        const target = String(client).trim().toLowerCase();
        return (list || []).find(function (a) { return a && String(a.Client || '').trim().toLowerCase() === target; });
    }

    function buildAppModeRow(app, modeChoices) {
        const initial = enumName('AppModeKind', app.Mode) || 'Trust';
        const sel = dropdown(modeChoices, initial, t('apps.mode') + ' · ' + app.Client);
        const rememberInitial = typeof app.RememberPrePlayChoices === 'boolean' ? app.RememberPrePlayChoices : shippedRememberPrePlay(app.Client);
        const remember = h('input', { type: 'checkbox', checked: rememberInitial, 'aria-label': t('apps.rememberPrePlay') + ' · ' + app.Client });
        const tr = h('tr', null, [h('th', { scope: 'row' }, [h('span', { text: app.Client }), fieldErrorBox()]), h('td', { 'data-label': t('apps.mode') }, sel), h('td', { 'data-label': t('apps.rememberPrePlay') }, remember)]);
        const rememberChanged = function () {
            const value = remember.checked;
            track('app.remember.' + String(app.Client).toLowerCase(), rememberInitial, value, function (fresh) {
                fresh.AppModes = fresh.AppModes || [];
                let row = findAppModeEntry(fresh.AppModes, app.Client);
                if (!row) { row = { Client: app.Client, Mode: initial }; fresh.AppModes.push(row); }
                row.RememberPrePlayChoices = value;
                row.SeenOnly = false;
            });
        };
        remember.addEventListener('change', rememberChanged);
        D.S.restorers.push(function (shipped) {
            const row = findAppModeEntry(shipped.AppModes, app.Client);
            remember.checked = row && typeof row.RememberPrePlayChoices === 'boolean' ? row.RememberPrePlayChoices : shippedRememberPrePlay(app.Client);
            rememberChanged();
        });
        const changed = function () {
            const v = sel.value;
            track('app.' + String(app.Client).toLowerCase(), initial, v, function (fresh) {
                fresh.AppModes = fresh.AppModes || [];
                let r = findAppModeEntry(fresh.AppModes, app.Client);
                if (!r) {
                    r = { Client: app.Client, Mode: v, Seen: !!app.Seen, LastSeen: app.LastSeen || null };
                    fresh.AppModes.push(r);
                }
                r.Mode = v;
                r.SeenOnly = false;
                claim('appModes[' + fresh.AppModes.indexOf(r) + ']', tr);
            });
        };
        sel.addEventListener('change', changed);
        D.S.restorers.push(function (shipped) {
            sel.value = shippedAppMode(shipped, app.Client);
            changed();
        });
        return tr;
    }

    /** The per-app table, "Apps not listed", and the three playback switches. */
    function appsGroup(host) {
        const state = D.S, revision = D.S.revision;
        const cfg = D.S.config;
        const list = h('div', { class: 'bf-apps' });
        loading(list);
        D.S.appsReady = api.get('Babelfin/Admin/Apps').then(null, function (err) {
            if (err && err.status === 404) {
                return (cfg.AppModes || []).slice();
            }
            throw err;
        }).then(function (apps) {
            if (D.S !== state || state.revision !== revision || state.shown === false) { return; }
            clear(list);
            const modeChoices = APP_MODES.map(function (m) { return [m, t('apps.mode.' + m)]; });
            const rows = (apps || []).map(function (app) { return buildAppModeRow(app, modeChoices); });
            append(list, rows.length ? table([t('apps.app'), [t('apps.mode'), t('apps.mode.info')], [t('apps.rememberPrePlay'), t('apps.rememberPrePlay.info')]], rows, 'bf-stack bf-apps-table') : hint(t('apps.none')));
        }, function (err) {
            if (!current(state, revision)) { return; }
            showLoadError(list, err);
        });
        const unknownInitial = enumName('AppModeKind', cfg.UnknownAppMode) || 'Trust';
        const unknown = dropdown(APP_MODES.map(function (m) { return [m, t('apps.mode.' + m)]; }), unknownInitial);
        const unknownChanged = function () {
            const v = unknown.value;
            track('UnknownAppMode', unknownInitial, v, function (fresh) { fresh.UnknownAppMode = v; });
        };
        unknown.addEventListener('change', unknownChanged);
        D.S.restorers.push(function (shipped) {
            unknown.value = enumName('AppModeKind', shipped.UnknownAppMode) || 'Trust';
            unknownChanged();
        });
        const unknownRow = row(t('apps.notListed'), unknown, null, t('apps.notListed.info'));
        claim('unknownAppMode', unknownRow);
        // Fix tracks after start: stored as Auto, On or Off; the box is ticked unless Off. Ticking it again keeps the last "on" value.
        const correctInitial = enumName('CorrectAfterStartMode', cfg.CorrectAfterStart) || 'Auto';
        let correctValue = correctInitial;
        let lastOn = correctInitial === 'Off' ? 'Auto' : correctInitial;
        const correctChanged = function () {
            const v = correctValue;
            track('CorrectAfterStart', correctInitial, v, function (fresh) { fresh.CorrectAfterStart = v; });
        };
        const correct = checkbox(t('option.correctAfterStart'), correctInitial !== 'Off', function (on) {
            correctValue = on ? lastOn : 'Off';
            correctChanged();
        }, t('option.correctAfterStart.info'));
        D.S.restorers.push(function (shipped) {
            correctValue = enumName('CorrectAfterStartMode', shipped.CorrectAfterStart) || 'Auto';
            if (correctValue !== 'Off') {
                lastOn = correctValue;
            }
            correct.input.checked = correctValue !== 'Off';
            correctChanged();
        });
        // A response without the field counts as on (the shipped value).
        const prefer = checkRow(t('option.preferPlayable'), cfg.PreferPlayableTracks !== false, 'PreferPlayableTracks', function (fresh, v) { fresh.PreferPlayableTracks = v; }, t('option.preferPlayable.info'));
        D.S.restorers.push(function (shipped) { prefer.set(shipped.PreferPlayableTracks !== false); });
        const compat = checkRow(t('option.compatibility'), cfg.CompatibilityMode, 'CompatibilityMode', function (fresh, v) { fresh.CompatibilityMode = v; }, t('option.compatibility.info'));
        D.S.restorers.push(function (shipped) { compat.set(!!shipped.CompatibilityMode); });
        append(host, [
            list,
            unknownRow,
            correct.node,
            prefer.node,
            compat.node
        ]);
    }

    function blankTemplate() {
        return {
            SchemaVersion: 1,
            UserId: EMPTY_GUID,
            Enabled: true,
            UseEverydayEverywhere: false,
            PerLibrary: null,
            HandleNextEpisode: true,
            Everyday: {},
            Libraries: [],
            SmartRules: [],
            Overrides: [],
            CollectionOrder: [],
            BurnedIn: [],
            Locks: {}
        };
    }

    function templateCore(doc) {
        return {
            Enabled: doc.Enabled !== false,
            UseEverydayEverywhere: !!doc.UseEverydayEverywhere,
            PerLibrary: doc.PerLibrary === true || doc.PerLibrary === false ? doc.PerLibrary : null,
            Everyday: doc.Everyday,
            Libraries: (doc.Libraries || []).filter(function (l) { return l && !sameValue(l.Settings, {}); }),
            SmartRules: doc.SmartRules || [],
            Overrides: doc.Overrides || [],
            CollectionOrder: doc.CollectionOrder || [],
            BurnedIn: doc.BurnedIn || [],
            Locks: doc.Locks
        };
    }

    /**
     * "New users start with": only "My languages" for new people; an empty list means they're detected from each person's
     * Jellyfin settings. The top table ("Defaults for everyone") already applies to new people. On save only the template's languages are
     * written into the settings read fresh; a template left with nothing in it is stored as none.
     */
    function templateGroup(host) {
        const state = D.S, revision = state.revision;
        loading(host);
        languages().then(function () {
            if (!current(state, revision)) { return; }
            clear(host);
            const existing = D.S.config.NewUserTemplate;
            const stored = existing && existing.Everyday && Array.isArray(existing.Everyday.Understood) ? existing.Everyday.Understood.slice() : [];
            const langHost = h('div', { class: 'bf-row-control' });
            const langRow = h('div', { class: 'bf-row' }, [h('div', { class: 'bf-row-label', text: uiWord('languages.title') }), langHost, fieldErrorBox()]);
            const UI = ui();
            if (UI) {
                UI.languageList(langHost, stored.slice(), {
                    t: D.S.uiT,
                    languages: D.S.languageList || [],
                    uiLanguage: D.S.lang,
                    label: uiWord('languages.title'),
                    emptyText: t('template.fromJellyfin'),
                    onChange: function (items) {
                        const value = items.slice();
                        track('NewUserTemplate', stored, value, function (fresh) {
                            const template = fresh.NewUserTemplate && typeof fresh.NewUserTemplate === 'object' ? fresh.NewUserTemplate : blankTemplate();
                            template.Everyday = template.Everyday || {};
                            template.Everyday.Understood = value.length ? value.slice() : null;
                            fresh.NewUserTemplate = sameValue(templateCore(template), templateCore(blankTemplate())) ? null : template;
                        });
                    }
                });
            } else {
                append(langHost, h('span', { text: stored.length ? languagesText(stored) : t('template.fromJellyfin') }));
            }
            append(host, [titleWithInfo('h5', 'bf-sub-title', t('template.title'), t('template.info')), langRow]);
            claim('newUserTemplate', langRow);
        }, function (err) {
            if (!current(state, revision)) { return; }
            showLoadError(host, err);
        });
    }

    /** Track recognition: the track-name words, the language codes and the server's default for audio tracks without a language. */
    function recognitionGroup(host) {
        append(host, h('h5', { class: 'bf-sub-title', text: t('tracknames.title') }));
        trackNamesGroup(host);
        append(host, [h('h5', { class: 'bf-sub-title', text: t('codes.title') }), hint(t('codes.help'))]);
        codesGroup(host);
        append(host, unlabelledRow());
    }

    function trackNamesGroup(host) {
        const kw = D.S.config.Keywords || {};
        append(host, [
            hint(t('tracknames.help')),
            h('div', { class: 'bf-kw-grid' }, KEYWORD_LISTS.map(function (k) {
                const lines = linesRow(t('tracknames.' + k), kw[k], 'Keywords.' + k, 'keywords.' + k, function (fresh, v) {
                    fresh.Keywords = fresh.Keywords || {};
                    fresh.Keywords[k] = v;
                });
                D.S.restorers.push(function (shipped) { lines.set(((shipped.Keywords || {})[k]) || []); });
                return lines.node;
            }))
        ]);
    }

    /** "Language codes": how a spelling found on tracks maps to a language (no language = not a language). */
    function codesGroup(host) {
        ensureDatalist();
        const initial = (D.S.config.LanguageAliases || []).map(function (a) { return { Raw: a.Raw || '', Code: a.Code || '' }; });
        const rows = [];
        const tbody = h('tbody');
        const box = h('div', { class: 'bf-codes' });
        const current = function () {
            return rows.filter(function (r) { return !r.removed && r.raw.value.trim(); }).map(function (r) {
                return { Raw: r.raw.value.trim(), Code: r.code.value.trim() };
            });
        };
        const changed = function () {
            const value = current();
            track('LanguageAliases', initial, value, function (fresh) {
                fresh.LanguageAliases = value;
                rows.filter(function (r) { return !r.removed && r.raw.value.trim(); }).forEach(function (r, i) { claim('languageAliases[' + i + ']', r.tr); });
            });
        };
        const removeRow = function (r) {
            r.removed = true;
            if (r.tr.parentNode) {
                r.tr.parentNode.removeChild(r.tr);
            }
        };
        const add = function (a) {
            const raw = h('input', { type: 'text', class: 'bf-input', 'aria-label': t('codes.raw') });
            raw.value = a.Raw || '';
            const code = h('input', { type: 'text', class: 'bf-input', list: 'bfLangList', placeholder: t('codes.notALanguage'), 'aria-label': t('codes.code') });
            code.value = a.Code || '';
            const r = { raw: raw, code: code, removed: false, tr: null };
            r.tr = h('tr', null, [
                h('td', { 'data-label': t('codes.raw') }, [raw, fieldErrorBox()]),
                h('td', { 'data-label': t('codes.code') }, code),
                h('td', { class: 'bf-cell-action' }, smallButton(t('common.remove'), function () {
                    removeRow(r);
                    changed();
                }))
            ]);
            raw.addEventListener('input', changed);
            code.addEventListener('input', changed);
            rows.push(r);
            append(tbody, r.tr);
        };
        initial.forEach(add);
        D.S.restorers.push(function (shipped) {
            rows.forEach(function (r) { if (!r.removed) { removeRow(r); } });
            (shipped.LanguageAliases || []).forEach(function (a) { add({ Raw: (a && a.Raw) || '', Code: (a && a.Code) || '' }); });
            changed();
        });
        append(box, [
            h('div', { class: 'bf-table-wrap' }, h('table', { class: 'bf-table bf-stack bf-codes-table' }, [
                h('thead', null, h('tr', null, [h('th', { text: t('codes.raw') }), h('th', { text: t('codes.code') }), h('th')])),
                tbody
            ])),
            h('div', { class: 'bf-actions' }, smallButton(t('codes.add'), function () { add({}); }))
        ]);
        append(host, box);
        claim('languageAliases', box);
    }

    /**
     * What audio tracks with no language are taken to be, for everyone (only the admin sets this): plain options, the stored rule selected, else the shipped one. Picking the shipped rule stores what the shipped settings store: nothing (they
     * leave it unset, so the engine's built-in rule applies).
     */
    function unlabelledRow() {
        // What is stored, as a dropdown value ('' when nothing is).
        const storedInitial = unlabelledValue(D.S.config.Everyday);
        const fallback = shippedUnlabelled();
        const shippedStored = shippedUnlabelledStored();
        const choices = [['Unknown', t('unlabelled.Unknown')], ['OriginalLanguage', t('unlabelled.OriginalLanguage')], ['OriginalWhenOnlyTrack', t('unlabelled.OriginalWhenOnlyTrack')]];
        if (storedInitial === 'LibraryUsualOriginalLanguage' || fallback === 'LibraryUsualOriginalLanguage') {
            choices.push(['LibraryUsualOriginalLanguage', t('unlabelled.LibraryUsualOriginalLanguage')]);
        }
        const same = function (a, b) { return String(a || '').toLowerCase() === String(b || '').toLowerCase(); };
        const changed = function (v) {
            const value = same(v, fallback) ? shippedStored : v;
            track('Everyday.UnlabelledAudio', storedInitial, value, function (fresh) {
                const code = langOf(value);
                everyday(fresh).UnlabelledAudio = code ? 'SpecificLanguage' : (value || null);
                everyday(fresh).UnlabelledAudioLanguage = code || null;
            });
        };
        const unlabelled = languageDropdown({
            choices: choices,
            common: [],
            value: storedInitial || fallback,
            label: t('field.UnlabelledAudio'),
            pickText: t('common.specificLanguage'),
            onChange: changed
        });
        D.S.restorers.push(function (shipped) {
            const value = unlabelledValue(shipped && shipped.Everyday) || BUILTIN_UNLABELLED;
            unlabelled.setValue(value);
            changed(value);
        });
        const r = row(t('field.UnlabelledAudio'), unlabelled.node, null, t('field.UnlabelledAudio.info'));
        claim('everyday.unlabelledAudio', r);
        return r;
    }
    Object.assign(D, {
        renderAdvanced: renderAdvanced,
        applyShippedRestore: applyShippedRestore,
        restoreRow: restoreRow,
        shippedAppMode: shippedAppMode,
        shippedRememberPrePlay: shippedRememberPrePlay,
        findAppModeEntry: findAppModeEntry,
        buildAppModeRow: buildAppModeRow,
        appsGroup: appsGroup,
        blankTemplate: blankTemplate,
        templateCore: templateCore,
        templateGroup: templateGroup,
        recognitionGroup: recognitionGroup,
        trackNamesGroup: trackNamesGroup,
        codesGroup: codesGroup,
        unlabelledRow: unlabelledRow
    });
})();
