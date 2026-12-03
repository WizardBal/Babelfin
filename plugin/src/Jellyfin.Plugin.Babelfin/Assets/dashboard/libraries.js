/* Babelfin admin dashboard module. ES2017 classic script. */
(function () {
    'use strict';

    const D = window._bfDash;
    const t = D.t;
    const ui = D.ui;
    const h = D.h;
    const append = D.append;
    const clear = D.clear;
    const q = D.q;
    const clone = D.clone;
    const sameValue = D.sameValue;
    const normId = D.normId;
    const sameId = D.sameId;
    const api = D.api;
    const showLoadError = D.showLoadError;
    const loading = D.loading;
    const libraries = D.libraries;
    const languages = D.languages;
    const track = D.track;
    const claim = D.claim;
    const smallButton = D.smallButton;
    const info = D.info;
    const describe = D.describe;
    const everyday = D.everyday;

    function attachStaticHeaderTips(box) {
        const label = box.parentNode;
        if (label && label.parentNode && !label.parentNode.querySelector('.bf-enabled-info')) {
            const tip = info(t('page.enabled'), t('page.enabled.info'));
            if (tip) {
                describe(box, tip);
                tip.element.classList.add('bf-enabled-info');
                const line = h('div', { class: 'bf-check-line' });
                label.parentNode.insertBefore(line, label);
                append(line, [label, tip.element]);
            }
        }
        const title = q('#bfDefaultsTitle');
        if (title && title.parentNode && !title.parentNode.classList.contains('bf-title-line')) {
            const tip = info(t('defaults.title'), t('defaults.info'));
            if (tip) {
                const line = h('div', { class: 'bf-title-line bf-section-title-line' });
                title.parentNode.insertBefore(line, title);
                append(line, [title, tip.element]);
            }
        }
    }

    function renderHeader() {
        const priorNotice = q('.bf-translation-notice');
        if (priorNotice) { priorNotice.remove(); }
        if (D.S.uiT && D.S.uiT.machineTranslated) {
            append(q('.bf-head'), h('a', { class: 'bf-translation-notice', href: 'https://github.com/WizardBal/Babelfin/blob/main/CONTRIBUTING.md#translations', target: '_blank', rel: 'noopener', text: D.S.uiT('common.machineTranslated') }));
        }
        const priorStatus = q('#bfChoiceStatus');
        if (priorStatus && priorStatus.parentNode) { priorStatus.parentNode.removeChild(priorStatus); }
        const UI = ui();
        if (UI) {
            D.S.choiceStatus = UI.choiceStatus({
                className: 'bf-hint', text: t('page.noChoices'),
                load: function () { return api.get('Babelfin/Admin/ChoiceStatus'); }
            });
            D.S.choiceStatus.element.id = 'bfChoiceStatus';
            const header = q('.bf-head');
            if (header) { append(header, D.S.choiceStatus.element); }
        }
        const box = q('#bfEnabled');
        D.S.enabledInitial = D.S.config.Enabled !== false;
        box.checked = D.S.enabledInitial;
        box.disabled = false;
        claim('enabled', box.parentNode);
        // The page's static header gets its infoTips once.
        attachStaticHeaderTips(box);
    }

    function renderMigrationNotice() {
        const state = D.S;
        api.get('Babelfin/Admin/Migrations').then(function (notices) {
            if (D.S !== state) return;
            const prior = q('#bfMigrationNotice');
            if (prior && prior.parentNode) prior.parentNode.removeChild(prior);
            if (!notices || !notices.length) return;
            const panel = h('section', { id: 'bfMigrationNotice', class: 'bf-alert bf-alert-info' }, h('h3', { text: t('migration.title') }));
            notices.forEach(function (n) {
                append(panel, [h('strong', { text: n.Name }), h('ul', null, (n.Changes || []).map(function (c) { return h('li', { text: c }); }))]);
            });
            append(panel, smallButton(t('migration.dismiss'), function () {
                api.post('Babelfin/Admin/Migrations/Acknowledge', {}).then(function () {
                    if (panel.parentNode) panel.parentNode.removeChild(panel);
                }, function (err) { showLoadError(panel, err); });
            }));
            const header = q('.bf-head');
            if (header) append(header, panel);
        }, function () { /* An older server has no migration report. */ });
    }

    /* ---------- Libraries: the same choice for every library, or one per library ---------- */

    // The fields the "Audio and subtitles" table edits in a settings layer.
    const TABLE_FIELDS = ['AudioChain', 'ForeignTitles', 'WhenAudioUnderstood', 'WhenAudioNotUnderstood', 'SubtitleLanguages'];

    /** The Default of every row of the admin's own tables: the server's built-in defaults leave audio and subtitles to the video. */
    function neutralDefaults() {
        return {
            AllLibraries: {
                AudioChain: [{ Kind: 'VideoDefault' }],
                WhenAudioUnderstood: 'VideoDefault',
                WhenAudioNotUnderstood: 'VideoDefault',
                SubtitleLanguages: [],
                Understood: [],
                Reads: []
            },
            Libraries: {}
        };
    }

    /** The table fields of a layer, each null when unset. */
    function tableFields(layer) {
        const out = {};
        TABLE_FIELDS.forEach(function (f) {
            out[f] = layer && layer[f] !== undefined ? clone(layer[f]) : null;
        });
        return out;
    }

    /** What the Libraries table edits: { Mode (PerLibraryDefaults: true, false or null), Everyday: fields, Libraries: { id: fields } }. */
    function tableState(doc) {
        const libs = {};
        ((doc && doc.Libraries) || []).forEach(function (l) {
            if (l && l.LibraryId) {
                libs[normId(l.LibraryId)] = tableFields(l.Settings);
            }
        });
        const mode = doc ? doc.PerLibraryDefaults : null;
        return { Mode: mode === true || mode === false ? mode : null, Everyday: tableFields(doc && doc.Everyday), Libraries: libs };
    }

    function findLibrary(config, id) {
        return ((config && config.Libraries) || []).find(function (l) { return l && sameId(l.LibraryId, id); }) || null;
    }

    /** The heading cell of a row of the Libraries table ('all' or a library id), where a save error for that row is shown. */
    function tableRowHead(host, key) {
        const row = Array.prototype.find.call(host.querySelectorAll('tr.bfui-table-row'), function (r) { return r.getAttribute('data-row') === key; });
        return row ? row.querySelector('th') : host;
    }

    /**
     * Records the Libraries table as one pending change: on save it writes PerLibraryDefaults when the mode was picked, and only the table
     * fields that differ from what was loaded, into Everyday and into each library's entry (an entry is created when a library has none;
     * nothing else in an entry is touched).
     */
    function trackLibrariesTable(initial, work, host) {
        const before = tableState(initial);
        const now = tableState(work);
        const names = {};
        (work.Libraries || []).concat(initial.Libraries || []).forEach(function (l) {
            if (l && l.LibraryId && l.Name && !names[normId(l.LibraryId)]) {
                names[normId(l.LibraryId)] = l.Name;
            }
        });
        track('LibrariesTable', before, now, function (fresh) {
            if (before.Mode !== now.Mode) {
                fresh.PerLibraryDefaults = now.Mode;
                claim('perLibraryDefaults', host);
            }
            const changedEveryday = TABLE_FIELDS.filter(function (f) { return !sameValue(before.Everyday[f], now.Everyday[f]); });
            if (changedEveryday.length) {
                const ev = everyday(fresh);
                changedEveryday.forEach(function (f) { ev[f] = clone(now.Everyday[f]); });
                claim('everyday', tableRowHead(host, 'all'));
            }
            const ids = Object.keys(before.Libraries).concat(Object.keys(now.Libraries).filter(function (id) { return !(id in before.Libraries); }));
            ids.forEach(function (id) {
                const was = before.Libraries[id] || tableFields(null);
                const is = now.Libraries[id] || tableFields(null);
                const changed = TABLE_FIELDS.filter(function (f) { return !sameValue(was[f], is[f]); });
                if (!changed.length) {
                    return;
                }
                fresh.Libraries = fresh.Libraries || [];
                let entry = findLibrary(fresh, id);
                if (!entry) {
                    entry = { LibraryId: id, Name: names[id] || null, OriginalAudio: 'Auto', Settings: {} };
                    fresh.Libraries.push(entry);
                }
                entry.Settings = entry.Settings || {};
                changed.forEach(function (f) { entry.Settings[f] = clone(is[f]); });
                claim('libraries[' + fresh.Libraries.indexOf(entry) + ']', tableRowHead(host, id));
            });
        });
    }

    function renderLibraries() {
        const state = D.S, revision = D.S.revision;
        const body = q('#bfLibraries');
        loading(body);
        return Promise.all([libraries(), languages()]).then(function (res) {
            if (D.S !== state || state.revision !== revision || state.shown === false) { return; }
            clear(body);
            // The table edits a copy; the Save bar writes only what changed into the settings read fresh at save time.
            const initial = {
                PerLibraryDefaults: D.S.config.PerLibraryDefaults === true || D.S.config.PerLibraryDefaults === false ? D.S.config.PerLibraryDefaults : null,
                Everyday: clone(D.S.config.Everyday || {}),
                Libraries: clone(D.S.config.Libraries || []),
                SmartRules: clone(D.S.config.SmartRules || [])
            };
            const work = clone(initial);
            const host = h('div', { class: 'bf-lib-table' });
            append(body, host);
            D.mountLibraryTable(host, {
                settings: work,
                modeField: 'PerLibraryDefaults',
                defaults: neutralDefaults(),
                libraries: res[0].map(function (l) { return { Id: l.Id, Name: l.Name }; }),
                audience: 'admin',
                onChange: function () {
                    trackLibrariesTable(initial, work, host);
                    const UI = ui();
                    track('GenreRows', initial.SmartRules, work.SmartRules, function (fresh) {
                        fresh.SmartRules = UI.mergeGenreRows(initial.SmartRules, work.SmartRules, fresh.SmartRules || []);
                        claim('smartRules', host);
                    });
                }
            });
        }, function (err) {
            if (D.S !== state || state.revision !== revision || state.shown === false) { return; }
            showLoadError(body, err);
        });
    }

    Object.assign(D, {
        attachStaticHeaderTips: attachStaticHeaderTips,
        renderHeader: renderHeader,
        renderMigrationNotice: renderMigrationNotice,
        TABLE_FIELDS: TABLE_FIELDS,
        neutralDefaults: neutralDefaults,
        tableFields: tableFields,
        tableState: tableState,
        findLibrary: findLibrary,
        tableRowHead: tableRowHead,
        trackLibrariesTable: trackLibrariesTable,
        renderLibraries: renderLibraries
    });
})();
