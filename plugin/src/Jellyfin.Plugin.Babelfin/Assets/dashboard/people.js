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
    const editedFields = D.editedFields;
    const applyEditedFields = D.applyEditedFields;
    const replaceDocument = D.replaceDocument;
    const retainGenreRules = D.retainGenreRules;
    const normId = D.normId;
    const sameId = D.sameId;
    const langName = D.langName;
    const languagesText = D.languagesText;
    const toast = D.toast;
    const confirmAsync = D.confirmAsync;
    const busy = D.busy;
    const api = D.api;
    const userError = D.userError;
    const errorBox = D.errorBox;
    const fieldErrorBox = D.fieldErrorBox;
    const clearProblem = D.clearProblem;
    const clearFieldErrors = D.clearFieldErrors;
    const showErrors = D.showErrors;
    const showLoadError = D.showLoadError;
    const loading = D.loading;
    const current = D.current;
    const invalidate = D.invalidate;
    const users = D.users;
    const libraries = D.libraries;
    const languages = D.languages;
    const userPath = D.userPath;
    const overridesPath = D.overridesPath;
    const personDoc = D.personDoc;
    const isLibraryList = D.isLibraryList;
    const userViews = D.userViews;
    const intentBodyFor = D.intentBodyFor;
    const fieldConflict = D.fieldConflict;
    const conflictActor = D.conflictActor;
    const conflictLabel = D.conflictLabel;
    const smallButton = D.smallButton;
    const button = D.button;
    const hint = D.hint;
    const groupTitle = D.groupTitle;
    const option = D.option;
    const checkbox = D.checkbox;
    const foldGroup = D.foldGroup;

    function uiWord(key) {
        return D.S.uiT(key);
    }

    /** Shows the warnings a successful save came back with (X-Babelfin-Warning codes), each in its own toast; an unknown code as itself. */
    function showSaveWarnings(codes) {
        (codes || []).forEach(function (code) {
            const key = 'warning.' + code;
            toast(D.S.uiT.has(key) ? D.S.uiT(key) : String(code), 'warning');
        });
    }

    /**
     * What a People row shows in its Audio or Subtitles column, from the GET Admin/Users row: "Default" without a Babelfin
     * file or without a choice, "Set per library" when the person chooses per library, else the "every library" choice in words through
     * ui.js's table readers (Video default, a language, Off, When the audio isn't in their languages, Signs and songs only, Custom). The
     * row's PerLibrary and Table may be missing from the JSON: missing counts as false and null.
     */
    function peopleCell(u, kind, names) {
        if (!u.HasSettings) {
            return uiWord('ui.default');
        }
        if (u.PerLibrary === true) {
            return t('people.perLibrary');
        }
        const UI = ui();
        const layer = u.Table && typeof u.Table === 'object' ? u.Table : null;
        if (!UI) {
            return layer ? uiWord('ui.table.custom') : uiWord('ui.default');
        }
        const value = kind === 'audio' ? UI.tableAudioValue(layer, []) : UI.tableSubtitleValue(layer, []);
        if (!value) {
            return uiWord('ui.default');
        }
        if (value.indexOf('lang:') === 0) {
            const code = value.slice(5);
            return names.get(code.toLowerCase()) || langName(code);
        }
        switch (value) {
            case 'mine':
                return uiWord('ui.table.audioMyLanguages');
            case 'original':
                return uiWord('ui.table.audioOriginal');
            case 'video':
                return uiWord('ui.table.videoDefault');
            case 'off':
                return uiWord('ui.table.off');
            case 'smart':
                return t('people.smart');
            case 'signs':
                return uiWord('ui.table.signs');
            default:
                return uiWord('ui.table.custom');
        }
    }

    /** Language names as the table's dropdowns show them (two codes the browser names alike keep apart). */
    function tableNames(list) {
        const UI = ui();
        const names = new Map();
        if (!UI) {
            return names;
        }
        const codes = [];
        list.forEach(function (u) {
            const layer = u && u.Table;
            ((layer && layer.AudioChain) || []).forEach(function (s) { if (s && s.Language) { codes.push(s.Language); } });
            ((layer && layer.SubtitleLanguages) || []).forEach(function (c) { if (c) { codes.push(c); } });
        });
        try {
            UI.tableLanguages({ languages: D.S.languageList || [], uiLanguage: D.S.lang }, codes).forEach(function (e) { names.set(e.code.toLowerCase(), e.name); });
        } catch (e) {
            // the plain names below
        }
        return names;
    }

    function renderPeople(openId) {
        const state = D.S, revision = D.S.revision;
        const body = q('#bfPeople');
        D.S.person = null;
        loading(body);
        return Promise.all([users(), languages()]).then(function (res) {
            if (D.S !== state || state.revision !== revision || state.shown === false) { return; }
            const list = res[0];
            clear(body);
            if (!list.length) {
                append(body, hint(t('people.none')));
                return;
            }
            const names = tableNames(list);
            const tbody = h('tbody');
            list.forEach(function (u) {
                const tr = h('tr', { 'data-user': normId(u.UserId) });
                append(tr, [
                    h('th', { scope: 'row', text: u.Name }),
                    h('td', { class: 'bf-people-audio', text: peopleCell(u, 'audio', names), 'data-label': t('libraries.audio') }),
                    h('td', { class: 'bf-people-subtitles', text: peopleCell(u, 'subtitles', names), 'data-label': t('libraries.subtitles') }),
                    h('td', { class: 'bf-cell-action' }, smallButton(t('common.edit'), function () { togglePerson(u, tr); }))
                ]);
                append(tbody, tr);
                if (openId && sameId(openId, u.UserId)) {
                    openPerson(u, tr);
                }
            });
            const head = h('thead', null, h('tr', null, [
                h('th', { scope: 'col', text: t('people.name') }),
                h('th', { scope: 'col', text: t('libraries.audio') }),
                h('th', { scope: 'col', text: t('libraries.subtitles') }),
                // The Edit column's header is for screen readers only: every row's button already reads "Edit".
                h('th', { scope: 'col', class: 'bf-cell-action' }, h('span', { class: 'bf-sr', text: t('common.edit') }))
            ]));
            body.insertBefore(h('div', { class: 'bf-table-wrap' }, h('table', { class: 'bf-table bf-people' }, [head, tbody])), body.firstChild);
        }, function (err) {
            if (D.S !== state || state.revision !== revision || state.shown === false) { return; }
            showLoadError(body, err);
        });
    }

    function closePerson() {
        if (D.S.person && D.S.person.row && D.S.person.row.parentNode) {
            D.S.person.row.parentNode.removeChild(D.S.person.row);
        }
        D.S.person = null;
    }

    function togglePerson(u, tr) {
        const same = D.S.person && sameId(D.S.person.id, u.UserId);
        const go = function () {
            if (same) {
                closePerson();
            } else {
                openPerson(u, tr);
            }
        };
        if (D.S.person && D.S.person.dirty) {
            confirmAsync(t('people.discard')).then(function (ok) {
                if (ok) {
                    go();
                }
            });
        } else {
            go();
        }
    }

    function openPerson(u, tr) {
        closePerson();
        const cell = h('td', { colspan: 4, class: 'bf-editor-cell' });
        const state = D.S;
        const editorRow = h('tr', { class: 'bf-editor-row' }, cell);
        tr.parentNode.insertBefore(editorRow, tr.nextSibling);
        state.person = { id: u.UserId, row: editorRow, dirty: false };
        loading(cell);
        // The table's "Default (…)" values come from Admin/Users/{id}/Defaults (what each row gives without the person's own choice).
        const defaultsCall = api.get('Babelfin/Admin/Users/' + encodeURIComponent(u.UserId) + '/Defaults').then(null, function (err) {
            console.warn('[Babelfin] the table defaults could not be loaded', err);
            return null;
        });
        // The person's show and movie overrides. They are secondary: a failure leaves the editor usable and is shown in its section.
        const overridesCall = api.get(overridesPath(u.UserId)).then(function (list) {
            return { rows: Array.isArray(list) ? list : [], error: null };
        }, function (err) {
            console.warn('[Babelfin] the show and movie overrides could not be loaded', err);
            return { rows: null, error: err };
        });
        Promise.all([api.get(userPath(u.UserId)), libraries(), userViews(u.UserId), users(), defaultsCall, overridesCall]).then(function (res) {
            if (!current(state) || !state.person || state.person.row !== editorRow) {
                return;
            }
            const answer = res[0];
            const views = res[2];
            const libs = isLibraryList(answer && answer.Libraries) && answer.Settings ? answer.Libraries
                : res[1].filter(function (l) { return !views || views.indexOf(normId(l.Id)) >= 0; });
            const defaults = res[4] || (answer && (answer.Defaults || (answer.Settings && answer.Settings.Defaults))) || null;
            personEditor(clear(cell), u, personDoc(answer), defaults, libs, res[5]);
        }, function (err) {
            if (!current(state) || !state.person || state.person.row !== editorRow) {
                return;
            }
            showLoadError(cell, err);
        });
    }

    /**
     * BabelfinUI.libraryTable (the "Audio and subtitles" table with its two modes), or a line saying the files are out of date.
     * o: { settings, modeField ('PerLibrary' or 'PerLibraryDefaults'), defaults, libraries, audience ('person' or 'admin' for the server's
     * wording), onChange }.
     */
    function mountLibraryTable(host, o) {
        const UI = ui();
        if (UI && typeof UI.libraryTable === 'function') {
            try {
                const table = UI.libraryTable(host, {
                    settings: o.settings,
                    modeField: o.modeField || 'PerLibrary',
                    defaults: o.defaults,
                    libraries: o.libraries,
                    languages: D.S.languageList || [],
                    translate: D.S.uiT,
                    t: D.S.uiT,
                    uiLanguage: D.S.lang,
                    audience: o.audience || 'person',
                    onChange: o.onChange
                });
                const genreOptions = {
                    settings: o.settings, t: D.S.uiT, languages: D.S.languageList || [], uiLanguage: D.S.lang,
                    audience: o.audience || 'person',
                    mine: function () {
                        return (o.settings.Everyday && o.settings.Everyday.Understood)
                            || (o.defaults && o.defaults.AllLibraries && o.defaults.AllLibraries.Understood) || [];
                    },
                    reads: function () {
                        return (o.settings.Everyday && o.settings.Everyday.Reads)
                            || (o.defaults && o.defaults.AllLibraries && o.defaults.AllLibraries.Reads) || [];
                    },
                    loadGenres: function () {
                        const viewerId = o.audience === 'admin' ? ApiClient.getCurrentUserId() : o.settings.UserId;
                        if (!viewerId) { return Promise.reject(new Error('No viewer')); }
                        return api.get('Genres', { UserId: viewerId });
                    },
                    onChange: o.onChange
                };
                let genres = UI.genreRows(host, genreOptions);
                function redrawGenres() {
                    const active = document.activeElement;
                    const restoreFocus = active && genres.element.contains(active);
                    const label = restoreFocus && active.getAttribute('aria-label');
                    const tag = restoreFocus && active.tagName;
                    genres.element.remove();
                    genres = UI.genreRows(host, genreOptions);
                    if (o.onMount) { o.onMount(table, genres, redrawGenres); }
                    if (restoreFocus) {
                        const controls = Array.from(genres.element.querySelectorAll('input, select, button'));
                        const control = controls.find(function (node) { return node.tagName === tag && label && node.getAttribute('aria-label') === label; });
                        const target = control || controls.find(function (node) { return !node.disabled; });
                        if (target) { target.focus(); }
                    }
                }
                if (o.onMount) { o.onMount(table, genres, redrawGenres); }
                return true;
            } catch (e) {
                console.warn('[Babelfin] the library table could not be shown', e);
                clear(host);
            }
        }
        append(host, hint(t('people.needsUpdate')));
        return false;
    }

    /**
     * The person's editor (opened under their row). overrides: { rows, error } from GET Admin/Users/{id}/Overrides (rows null when the list
     * couldn't be loaded). Under the "Audio and subtitles" table sits the collapsible "Show and movie overrides (N)" section;
     * removing an override acts at once, so the working document and its baseline drop it too (it never counts as an unsaved change), and the
     * save below keeps the stored overrides (keepOverrides), so it can't bring one back or drop one added meanwhile.
     */
    function personEditor(host, u, doc, defaults, libs, overrides, baseline) {
        const state = D.S, editor = state.person;
        const base = clone(doc) || {};
        delete base.Defaults;
        base.Everyday = base.Everyday || {};
        base.Libraries = base.Libraries || [];
        const original = clone(baseline || base);
        const work = clone(base);
        const revision = state.revision;
        let saving = false;
        const claims = [];
        const box = errorBox();
        const name = u.Name || work.UserName || '';
        const detected = !!(work.Seed && work.Seed.Confirmed === false && (work.Seed.Assumed || []).length);
        let overrideRows = overrides && Array.isArray(overrides.rows) ? overrides.rows : null;
        let overridesError = overrides ? overrides.error : null;
        let overridesGroup = null;
        let overridesView = null;
        let editorTable = null;
        let editorGenres = null;
        let redrawEditorGenres = null;

        const saveBtn = button(t('common.save'), save, 'button-submit');
        const copyBtn = smallButton(t('people.copyTo'), function () { copyHost.classList.toggle('hide'); });
        const copyHost = h('div', { class: 'bf-copy hide' });

        function changed() {
            const dirty = !sameValue(work, original);
            if (current(state) && state.person === editor) {
                editor.dirty = saving || dirty;
            }
            saveBtn.disabled = saving || !dirty;
            copyBtn.disabled = saving || dirty;
        }

        const enabled = checkbox(t('people.enabled'), work.Enabled !== false, function (on) {
            work.Enabled = on;
            changed();
        });

        const langHost = h('div', { class: 'bf-row-control' });
        const langRow = h('div', { class: 'bf-row' }, [h('div', { class: 'bf-row-label', text: uiWord('languages.title') }), langHost, fieldErrorBox()]);
        claims.push({ path: 'everyday.understood', node: langRow });
        const UI = ui();
        const codes = (work.Everyday.Understood || []).slice();
        if (UI) {
            UI.languageList(langHost, codes, {
                t: D.S.uiT,
                languages: D.S.languageList || [],
                uiLanguage: D.S.lang,
                label: uiWord('languages.title'),
                onChange: function (items) {
                    work.Everyday.Understood = items.slice();
                    if (work.Seed) {
                        work.Seed.Confirmed = true;
                    }
                    if (editorTable) { editorTable.refresh(); }
                    if (editorGenres) { editorGenres.refreshLanguages(); }
                    if (overridesView) {
                        overridesView.refresh();
                    }
                    changed();
                }
            });
        } else {
            append(langHost, h('span', { text: languagesText(codes) }));
        }

        const tableHost = h('div', { class: 'bf-person-table' });
        claims.push({ path: 'libraries', node: tableHost });
        claims.push({ path: 'smartRules', node: tableHost });

        // The target list for "Copy settings to…".
        const target = h('select', { class: 'bf-select', 'aria-label': t('people.copyTo') });
        (D.S.userList || []).filter(function (x) { return !sameId(x.UserId, u.UserId); }).forEach(function (x) {
            append(target, option(x.UserId, x.Name));
        });
        const copyGo = button(t('people.copy'), function () {
            const to = target.value;
            if (!to) {
                return;
            }
            const toName = target.options[target.selectedIndex].text;
            confirmAsync(t('people.copyConfirm', { from: name, to: toName })).then(function (ok) {
                if (!ok || !current(state, revision) || state.person !== editor) {
                    return;
                }
                clearProblem(box);
                busy(copyGo, true);
                api.post('Babelfin/Admin/Users/' + encodeURIComponent(u.UserId) + '/CopyTo/' + encodeURIComponent(to)).then(function (result) {
                    busy(copyGo, false);
                    invalidate('users');
                    if (D.S.choiceStatus) { D.S.choiceStatus.refresh(); }
                    if (!current(state, revision)) { return; }
                    const skipped = (result && (result.SkippedItemIds || result.skippedItemIds)) || [];
                    toast(skipped.length ? t('people.copiedSkipped', { count: skipped.length }) : t('people.copied'));
                    renderPeople(u.UserId);
                }, function (err) {
                    busy(copyGo, false);
                    if (!current(state, revision) || state.person !== editor) { return; }
                    showErrors(err, box, []);
                });
            });
        });
        append(copyHost, [target, copyGo]);

        // ----- Show and movie overrides -----

        function overridesTitle() {
            return overrideRows ? uiWord('overrides.title') + ' (' + overrideRows.length + ')' : uiWord('overrides.title');
        }

        function paintOverridesTitle() {
            const title = overridesGroup && overridesGroup.button.querySelector('.bfui-disclosure-title');
            if (title) {
                title.textContent = overridesTitle();
            }
        }

        function sameOverride(a, b) {
            return sameId(a.ItemId, b.ItemId) && String(a.Scope) === String(b.Scope);
        }

        // My languages and Languages for subtitles as they stand in the editor (unsaved edits first, else what applies), for the table's words.
        function personLanguages(field) {
            const own = work.Everyday[field];
            const row = defaults && defaults.AllLibraries;
            return Array.isArray(own) ? own : ((row && Array.isArray(row[field]) && row[field]) || []);
        }

        // The section's steps and its stale-answer guard come from ui.js (shared with the person page); the requests and the repainting are
        // this editor's. Without them (an older ui.js) the section says the files are out of date, like it does without ui.js.
        const overrideActions = UI && typeof UI.overridesActions === 'function' ? UI.overridesActions({
            beforeReload: function () { if (D.S.choiceStatus) { D.S.choiceStatus.refresh(); } },
            // The list again from the server (after a removal, so an override added meanwhile shows too); a failure keeps what is shown.
            // Only the answer to the latest request is shown: an earlier one that arrives after it is stale.
            load: function () { return api.get(overridesPath(u.UserId)); },
            loaded: function (rows) {
                if (!current(state, revision) || state.person !== editor) { return; }
                overrideRows = rows;
                overridesError = null;
                paintOverridesTitle();
                if (overridesView) {
                    overridesView.refresh(overrideRows);
                }
            },
            failed: function (err) {
                if (!current(state, revision) || state.person !== editor) { return; }
                overridesError = err;
            },
            beforeRemove: function () { clearProblem(box); },
            // DELETE Admin/Users/{id}/Overrides/{itemId}?scope=…: the explicit settings and the remembered track change go together.
            // Inside a promise, so a row overridesPath refuses (no real id) comes back as a rejection and nothing is sent. One gone
            // already (removed meanwhile) counts as removed: the list is brought up to date all the same.
            remove: function (row) {
                return Promise.resolve().then(function () {
                    return api.del(overridesPath(u.UserId, row), { scope: row.Scope });
                });
            },
            removed: function (row) {
                if (!current(state, revision) || state.person !== editor) { return; }
                [work, original].forEach(function (each) {
                    if (Array.isArray(each.Overrides)) {
                        each.Overrides = each.Overrides.filter(function (o) { return !sameOverride(o, row); });
                    }
                });
                overrideRows = (overrideRows || []).filter(function (o) { return !sameOverride(o, row); });
                paintOverridesTitle();
                toast(uiWord('overrides.removed'));
                changed();
            },
            removeAll: function () { return api.del(overridesPath(u.UserId) + '/All'); },
            removedAll: function () {
                if (!current(state, revision) || state.person !== editor) { return; }
                work.Overrides = [];
                original.Overrides = [];
                overrideRows = [];
                paintOverridesTitle();
                toast(uiWord('overrides.removeAll.done'));
                changed();
            }
        }) : null;

        function reloadOverrides() {
            return overrideActions.reload();
        }

        function removeOverride(row) {
            return overrideActions.remove(row);
        }

        function removeAllOverrides() {
            return overrideActions.removeAll();
        }

        // The section's body: the help line, then the table (or a message and "Refresh" when the list couldn't be loaded).
        function fillOverrides(body) {
            const UI = ui();
            const listHost = h('div', { class: 'bf-person-overrides-list' });
            overridesView = null;
            append(clear(body), [hint(uiWord('overrides.helpAdmin')), listHost]);
            if (!UI || !overrideActions) {
                append(listHost, hint(t('people.needsUpdate')));
                return;
            }
            if (!overrideRows) {
                showLoadError(listHost, overridesError);
                append(listHost, smallButton(t('common.refresh'), function () {
                    reloadOverrides().then(function () {
                        if (!current(state, revision) || state.person !== editor) { return; }
                        fillOverrides(body);
                    });
                }));
                return;
            }
            overridesView = UI.overridesTable(listHost, {
                t: D.S.uiT,
                rows: overrideRows,
                languages: D.S.languageList || [],
                uiLanguage: D.S.lang,
                audience: 'person',
                mine: function () { return personLanguages('Understood'); },
                reads: function () { return personLanguages('Reads'); },
                onRemove: removeOverride,
                onRemoveAll: removeAllOverrides,
                onError: function (err) { showErrors(err, box, []); },
                confirmText: D.S.uiT('overrides.removeAll.confirmTextFor', { name: name })
            });
        }

        const overridesHost = h('div', { class: 'bf-person-overrides' });
        overridesGroup = foldGroup(overridesHost, 'overrides', overridesTitle(), fillOverrides, true);

        function save(force) {
            if (saving || !current(state, revision) || state.person !== editor) { return; }
            clearFieldErrors(host);
            clearProblem(box);
            saving = true;
            busy(saveBtn, true);
            changed();
            const submitted = clone(work);
            let committed = false, committedDocument = null, warnings = [];
            // Both intent construction and the request run inside the chain: malformed rows fail visibly and release Save.
            Promise.resolve().then(function () {
                const fields = editedFields(original, submitted);
                if (!fields.length) { return null; }
                return api.put(userPath(u.UserId), intentBodyFor(submitted, original, fields, force), { keepOverrides: true, fields: fields.join(',') }, undefined,
                    { onWarning: function (codes) { warnings = codes; } });
            }).then(function (saved) {
                if (!saved) { return; }
                committed = true;
                committedDocument = clone(personDoc(saved));
                invalidate('users');
                if (!current(state, revision) || state.person !== editor) { return; }
                const later = editedFields(submitted, work);
                const rebased = clone(personDoc(saved));
                delete rebased.Defaults;
                rebased.Everyday = rebased.Everyday || {};
                rebased.Libraries = rebased.Libraries || [];
                rebased.SmartRules = rebased.SmartRules || [];
                replaceDocument(original, rebased);
                applyEditedFields(rebased, work, later.filter(function (field) { return field !== 'smartRules'; }));
                if (later.indexOf('smartRules') >= 0) {
                    // Only the visible genre edits are newer than the submission; keep returned hidden fields and concurrent rows.
                    const UI = ui(), before = clone(submitted.SmartRules || []), edited = clone(work.SmartRules || []);
                    backfillNewGenreIds(before, edited, rebased.SmartRules);
                    rebased.SmartRules = UI.mergeGenreRows(before, edited, rebased.SmartRules);
                }
                const genres = retainGenreRules(work.SmartRules, rebased.SmartRules);
                replaceDocument(work, rebased);
                work.SmartRules = genres.rows;
                if (genres.redraw && redrawEditorGenres) { redrawEditorGenres(); }
                // Keep the live controls, including text still being typed. Their callbacks read the rebased working document.
                toast(t('common.saved'));
                showSaveWarnings(warnings);
                invalidate('users');
                refreshSavedPersonRow(state, revision, editor, u, box);
                if (state.choiceStatus) { state.choiceStatus.refresh(); }
            }).catch(function (err) {
                if (!current(state, revision) || state.person !== editor) { return; }
                if (committed) {
                    state.person = { id: editor.id, row: editor.row, dirty: false };
                    clear(host);
                    personEditor(host, u, committedDocument, defaults, libs, { rows: overrideRows, error: overridesError });
                    append(host, hint(t('common.savedReload')));
                } else if (fieldConflict(err)) {
                    showPersonConflict({ u: u, host: host, defaults: defaults, libs: libs, original: original, work: work, state: state, revision: revision, editor: editor, box: box, claims: claims, overrideRows: overrideRows, overridesError: overridesError, save: save }, err);
                } else { showErrors(err, box, claims); }
            }).finally(function () {
                saving = false;
                if (!current(state, revision) || state.person !== editor) { return; }
                busy(saveBtn, false);
                changed();
            });
        }

        append(host, [
            h('div', { class: 'bf-person-head' }, [
                h('h4', { class: 'bf-person-name', text: name }),
                detected ? h('span', { class: 'bf-detected', text: t('people.detected') }) : null
            ]),
            enabled.node,
            langRow,
            groupTitle(t('people.audioAndSubtitles')),
            tableHost,
            overridesHost,
            box,
            h('div', { class: 'bf-actions' }, [
                saveBtn,
                smallButton(t('common.close'), function () { togglePerson(u, null); }),
                copyBtn
            ]),
            copyHost
        ]);
        mountLibraryTable(tableHost, {
            settings: work, modeField: 'PerLibrary', defaults: defaults, libraries: libs, audience: 'person', onChange: changed,
            onMount: function (table, genres, redrawGenres) { editorTable = table; editorGenres = genres; redrawEditorGenres = redrawGenres; }
        });
        changed();
    }


    function backfillNewGenreIds(before, edited, freshRules) {
        const UI = ui();
        before.forEach(function (rule) {
            if (rule.Id || !UI.isGenreRow(rule)) { return; }
            const genre = rule.Conditions[0].Values[0].trim().toLowerCase();
            const sameGenre = function (row) { return UI.isGenreRow(row) && row.Conditions[0].Values[0].trim().toLowerCase() === genre; };
            const matches = freshRules.filter(sameGenre);
            if (matches.length !== 1 || !matches[0].Id) { return; }
            // PrepareRules assigns ids to new rows. Use that identity for later edits and removals too.
            [before, edited].forEach(function (list) {
                for (let i = 0; i < list.length; i++) {
                    if (!list[i].Id && sameGenre(list[i])) { list[i].Id = matches[0].Id; }
                }
            });
        });
    }

    function refreshSavedPersonRow(state, revision, editor, u, box) {
        users().then(function (list) {
            if (!current(state, revision) || state.person !== editor) { return; }
            const savedRow = list.find(function (row) { return sameId(row.UserId, u.UserId); });
            const row = state.page.querySelector('[data-user="' + normId(u.UserId) + '"]');
            if (!savedRow || !row) { return; }
            const names = tableNames(list);
            row.querySelector('.bf-people-audio').textContent = peopleCell(savedRow, 'audio', names);
            row.querySelector('.bf-people-subtitles').textContent = peopleCell(savedRow, 'subtitles', names);
        }).catch(function () {
            if (current(state, revision) && state.person === editor) { showErrors(userError(t('common.savedReload')), box, []); }
        });
    }

    function showPersonConflict(ctx, err) {
        const problem = err.problem, UI = ui(), paths = UI.conflictPaths(problem);
        const panel = UI.conflictPanel({ t: t, problem: problem, actor: conflictActor(problem), label: conflictLabel,
            reload: function () {
                return api.get(userPath(ctx.u.UserId)).then(function (fresh) {
                    if (!current(ctx.state, ctx.revision) || ctx.state.person !== ctx.editor) { return; }
                    const latest = personDoc(fresh), nextBase = clone(ctx.original), draft = clone(ctx.work);
                    UI.rebaseFields(latest, paths, [nextBase, draft]);
                    clear(ctx.host);
                    personEditor(ctx.host, ctx.u, draft, ctx.defaults, ctx.libs, { rows: ctx.overrideRows, error: ctx.overridesError }, nextBase);
                });
            },
            keep: function () { return ctx.save(true); },
            error: function (failure) { showErrors(failure, ctx.box, ctx.claims); }
        });
        clear(ctx.box);
        ctx.box.classList.remove('hide');
        ctx.box.appendChild(panel);
        panel.focus();
    }
    Object.assign(D, {
        uiWord: uiWord,
        showSaveWarnings: showSaveWarnings,
        peopleCell: peopleCell,
        tableNames: tableNames,
        renderPeople: renderPeople,
        closePerson: closePerson,
        togglePerson: togglePerson,
        openPerson: openPerson,
        mountLibraryTable: mountLibraryTable,
        personEditor: personEditor,
        backfillNewGenreIds: backfillNewGenreIds,
        refreshSavedPersonRow: refreshSavedPersonRow,
        showPersonConflict: showPersonConflict
    });
})();
