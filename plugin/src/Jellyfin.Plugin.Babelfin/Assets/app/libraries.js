/* Babelfin person settings module. ES2017 classic script. */
(function () {
    'use strict';

    const A = window._bfApp;

    const UI = A.UI;
    const h = A.h;
    const state = A.state;
    const api = A.api;
    function t(key, values) {
        return A.t(key, values);
    }

    const ADVANCED_KEY = A.ADVANCED_KEY;
    const GROUP_KEY = A.GROUP_KEY;
    const RESTORED_FIELDS = A.RESTORED_FIELDS;
    const camel = A.camel;
    const changed = A.changed;
    const optional = A.optional;
    const defaultValue = A.defaultValue;
    const fieldValue = A.fieldValue;
    const textOf = A.textOf;
    const isLocked = A.isLocked;
    const fieldInfo = A.fieldInfo;
    const addFieldTarget = A.addFieldTarget;

    // ----- Audio and subtitles -----

    function tableSection() {
        const titleId = UI.uid('bf-table-title');
        const section = h('section', { class: 'bf-section bf-table-section', 'aria-labelledby': titleId },
            h('h2', { class: 'bf-section-title', id: titleId, text: t('table.title') }));
        A.table = UI.libraryTable(section, {
            settings: state.doc,
            defaults: state.defaults,
            libraries: state.libraries,
            languages: state.languages,
            translate: t,
            uiLanguage: state.uiLanguage,
            modeField: 'PerLibrary',
            onChange: changed
        });
        A.genres = UI.genreRows(section, {
            settings: state.doc, t: A.t, languages: state.languages, uiLanguage: state.uiLanguage,
            mine: function () { return A.workingList('Understood'); },
            reads: function () { return A.workingList('Reads'); },
            loadGenres: function () {
                if (!state.credentials || !state.credentials.userId) { return Promise.reject(new Error('No viewer')); }
                return api.getJSON('/Genres', { UserId: state.credentials.userId });
            },
            onChange: changed
        });
        state.targets.push(function (errors) { return A.table.showErrors(errors); });
        state.clearers.push(function () { A.table.clearErrors(); });
        return section;
    }


    // ----- Advanced -----

    // Advanced's open state: kept in memory too, so a re-render (after a save or "Restore defaults") keeps it even with storage blocked.
    function readAdvancedOpen() {
        if (state.advancedOpen !== null) {
            return state.advancedOpen;
        }
        try {
            return localStorage.getItem(ADVANCED_KEY) === '1';
        } catch (e) {
            return false;
        }
    }

    function writeAdvancedOpen(open) {
        state.advancedOpen = !!open;
        try {
            localStorage.setItem(ADVANCED_KEY, open ? '1' : '0');
        } catch (e) {
            // storage blocked: the section simply starts closed on the next visit
        }
    }

    /**
     * A dropdown for one everyday field: the plain options, with the stored value selected, else the value that applies
     * without it (defaultValue). Picking that value clears the stored field. A locked field shows the admin's value, disabled.
     * opts: { label, help, values, rare (values offered only while stored or the default), paths, after(value, control) }.
     */
    function everydaySelect(name, opts) {
        const o = opts || {};
        const field = fieldInfo(name);
        const bool = field.type === 'bool';
        const locked = isLocked(name);
        const holder = locked ? state.doc.Locks : state.doc.Everyday;
        const stored = UI.isFieldSet(holder, name) ? String(holder[name]) : null;
        const fallback = locked ? null : textOf(defaultValue(name));
        const current = stored !== null ? stored : fallback;
        const known = bool ? ['true', 'false'] : (UI.ENUMS[field.enumName] || []);
        const values = (o.values || known).slice();
        (o.rare || []).concat([current]).forEach(function (v) {
            if (v !== null && values.indexOf(v) < 0 && known.indexOf(v) >= 0 && (v === stored || v === fallback)) {
                values.push(v);
            }
        });
        function choiceLabel(v) {
            if (bool) {
                return optional('field.' + name + '.' + v) || t(v === 'true' ? 'ui.yes' : 'ui.no');
            }
            return t('enum.' + field.enumName + '.' + v);
        }
        const choices = values.map(function (v) { return [v, choiceLabel(v)]; });
        const control = UI.fieldSelect({
            t: A.t,
            label: o.label || t('field.' + name + '.label'),
            help: o.help || optional('field.' + name + '.help'),
            info: optional('field.' + name + '.info'),
            choices: choices,
            value: current,
            disabled: locked,
            lockedText: locked ? t('ui.lockedByAdmin') : '',
            onChange: function (value) {
                const everyday = state.doc.Everyday;
                if (value === null || value === fallback) {
                    UI.clearField(everyday, name);
                } else {
                    everyday[name] = bool ? value === 'true' : value;
                }
                if (o.after) {
                    o.after(value, control);
                }
                changed();
            }
        });
        control.element.setAttribute('data-field', name);
        addFieldTarget(['everyday.' + camel(name)].concat(o.paths || []), control);
        return control;
    }

    function switchRow(label, help, checked, onChange, info) {
        return UI.switchControl({ t: A.t, label: label, help: help, info: info || '', checked: checked, onChange: function (on) { onChange(on); changed(); } }).element;
    }

    /** One collapsible group of Advanced: closed by default, its state remembered per group. */
    function advancedGroup(id, title, help, children) {
        const group = UI.disclosure({
            title: title, level: 3, storageKey: GROUP_KEY + id, className: 'bf-group', id: 'bf-group-' + id,
            open: !!state.groupsOpen[id],
            onToggle: function (open) { state.groupsOpen[id] = open; }
        });
        if (help) {
            group.body.appendChild(h('p', { class: 'bfui-help bf-group-help', text: help }));
        }
        children.forEach(function (child) {
            if (child) {
                group.body.appendChild(child);
            }
        });
        return group;
    }

    /**
     * Advanced: the on/off switch at the top, then the groups Languages for subtitles, Subtitles, Audio,
     * Track changes, Burned-in subtitles (only when there are some) and Start over, then the "Restore defaults" button. Every option has an
     * infoTip saying what it does. Settings without a control here (rules, the retired "use my settings everywhere", the track order rules,
     * how the original language is found, audio tracks without a language, which only the admin sets, ...) stay in the document as they
     * are and are saved unchanged.
     */
    function advancedSection() {
        const body = h('div', { class: 'bf-advanced-body' });
        const titleId = UI.uid('bf-advanced-title');
        const details = h('details', { class: 'bf-section bf-advanced', id: 'bf-advanced', open: readAdvancedOpen() },
            h('summary', { class: 'bf-advanced-summary' }, h('h2', { class: 'bf-section-title', id: titleId, text: t('advanced.title') })),
            body);
        details.addEventListener('toggle', function () { writeAdvancedOpen(details.open); });

        body.appendChild(h('div', { class: 'bf-advanced-top' }, switchRow(t('advanced.enabled'), '', state.doc.Enabled !== false, function (on) {
            state.doc.Enabled = on;
            A.paintStatus();
        }, t('advanced.enabled.info'))));
        const reads = A.languageListControl('Reads', t('field.Reads.label'));
        body.appendChild(advancedGroup('reads', t('field.Reads.label'), optional('field.Reads.help'), [reads.element]).element);
        const sdh = everydaySelect('Sdh', { values: ['Neutral', 'Prefer', 'Avoid'] });
        const always = everydaySelect('PrefersSdh', { values: ['false', 'true'], after: function () { paintSdh(); } });
        // "Always show subtitles" picks SDH subtitles (ResolvedProfile.PrefersSdh), so while it is on the SDH menu shows that and waits.
        function paintSdh() {
            const on = String(fieldValue('PrefersSdh')) === 'true';
            sdh.select.disabled = on || isLocked('Sdh');
            sdh.select.value = on ? 'Prefer' : textOf(fieldValue('Sdh')) || '';
            UI.clear(sdh.extra);
            if (on) {
                sdh.extra.appendChild(h('div', { class: 'bfui-help', text: t('field.Sdh.byAlways') }));
            }
        }
        paintSdh();
        body.appendChild(advancedGroup('subtitles', t('advanced.subtitles'), '', [
            everydaySelect('IfNothingMatches', { values: ['ShowNothing', 'PartialInMyLanguage'], rare: ['FullInAnyBackupLanguage'] }).element,
            everydaySelect('Format', { values: ['PreferText', 'TextOnly', 'Neutral'] }).element,
            everydaySelect('Embedded', { values: ['Neutral', 'PreferEmbedded', 'PreferExternal'] }).element,
            always.element,
            sdh.element,
            everydaySelect('UnknownAudioCountsAsUnderstood', { values: ['false', 'true'] }).element
        ]).element);
        body.appendChild(advancedGroup('audio', t('advanced.audio'), '', [
            everydaySelect('UsesAudioDescription', { values: ['false', 'true'] }).element,
            everydaySelect('AvoidCommentary', { values: ['true', 'false'] }).element
        ]).element);
        // On by default for everyone: jellyfin-web-based apps copy the previous episode's tracks to the next one by position, codec and language
        // while Jellyfin's "Set audio/subtitle track based on previous item" are on, which overrides Babelfin's choice. The server turns those two
        // settings off for this person and puts the original values back when the switch goes off.
        body.appendChild(advancedGroup('trackChanges', t('advanced.trackChanges'), t('advanced.trackChanges.help'), [
            everydaySelect('Memory').element,
            switchRow(t('advanced.nextEpisode'), '', state.doc.HandleNextEpisode !== false, function (on) { state.doc.HandleNextEpisode = on; }, t('advanced.nextEpisode.help'))
        ]).element);
        const burned = advancedGroup('burnedIn', t('advanced.burnedIn'), t('advanced.burnedIn.help'), [A.buildBurnedIn()]);
        A.burnedGroup = burned.element;
        A.burnedGroup.hidden = !state.doc.BurnedIn.length;
        body.appendChild(A.burnedGroup);
        body.appendChild(advancedGroup('reset', t('advanced.startOver'), '', buildReset()).element);
        body.appendChild(h('div', { class: 'bf-actions bf-advanced-restore' },
            h('button', { type: 'button', class: 'bfui-btn', id: 'bf-restore-defaults', text: t('restore.button'), onclick: restoreDefaults })));
        return details;
    }

    // ----- Restore defaults -----

    /**
     * "Restore defaults": after a confirmation, clears every option of the Subtitles, Audio and Track changes groups
     * (RESTORED_FIELDS, and HandleNextEpisode back on) in the unsaved document and shows the page again; nothing is sent until Save.
     */
    async function restoreDefaults() {
        const ok = await UI.confirm({ t: A.t, title: t('restore.confirm.title'), message: t('restore.confirm.text'), okText: t('restore.confirm.ok') });
        if (!ok) {
            return;
        }
        const everyday = state.doc.Everyday;
        RESTORED_FIELDS.forEach(function (name) { UI.clearField(everyday, name); });
        if (state.doc.HandleNextEpisode === false) {
            state.doc.HandleNextEpisode = true;
        }
        A.renderPage();
        const again = document.getElementById('bf-restore-defaults');
        if (again) {
            again.focus();
        }
    }


    // ----- Start over -----

    function buildReset() {
        const reset = h('button', {
            type: 'button', class: 'bfui-btn bfui-btn-danger', text: t('startOver.button'),
            disabled: state.resetting,
            onclick: async function () {
                if (state.saving || state.resetting || state.burnedRemoving.size > 0) {
                    return;
                }
                const ok = await UI.confirm({ t: A.t, title: t('startOver.confirm.title'), message: t('startOver.confirm.text'), okText: t('startOver.confirm.ok'), danger: true });
                if (!ok || state.saving || state.resetting || state.burnedRemoving.size > 0) {
                    return;
                }
                state.resetting = true;
                reset.disabled = true;
                reset.setAttribute('aria-busy', 'true');
                try {
                    await api.postJSON('/Babelfin/Me/Reset');
                    UI.toast(t('startOver.done'));
                    await A.load();
                } catch (e) {
                    A.reportError(e);
                } finally {
                    state.resetting = false;
                    reset.disabled = false;
                    reset.removeAttribute('aria-busy');
                }
            }
        });
        return [h('div', { class: 'bf-actions' }, reset)];
    }

    Object.assign(A, {
        tableSection: tableSection,
        readAdvancedOpen: readAdvancedOpen,
        writeAdvancedOpen: writeAdvancedOpen,
        everydaySelect: everydaySelect,
        switchRow: switchRow,
        advancedGroup: advancedGroup,
        advancedSection: advancedSection,
        restoreDefaults: restoreDefaults,
        buildReset: buildReset
    });
})();
