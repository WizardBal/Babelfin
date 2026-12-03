/* Babelfin person settings module. ES2017 classic script. */
(function () {
    'use strict';

    const A = window._bfApp;

    const UI = A.UI;
    const h = A.h;
    const state = A.state;
    const ctx = A.ctx;
    function t(key, values) {
        return A.t(key, values);
    }

    const camel = A.camel;
    const changed = A.changed;
    const languageNames = A.languageNames;
    const inheritedProfile = A.inheritedProfile;
    const isLocked = A.isLocked;
    const addFieldTarget = A.addFieldTarget;
    const errorLine = A.errorLine;
    const matchesPrefix = A.matchesPrefix;

    function confirmSeed() {
        if (state.doc.Seed && !state.doc.Seed.Confirmed) {
            state.doc.Seed.Confirmed = true;
        }
        const line = document.getElementById('bf-detected');
        if (line) {
            line.hidden = true;
        }
    }

    // The list shown for Understood or Reads: the person's own (edited in place) or, while unset, a copy of what applies now.
    function workingList(name) {
        const own = state.doc.Everyday;
        if (isLocked(name)) {
            return state.doc.Locks[name].slice();
        }
        if (UI.isFieldSet(own, name)) {
            return own[name];
        }
        const row = state.defaults && state.defaults.AllLibraries;
        const profile = inheritedProfile();
        return ((row && row[name]) || (profile && profile[name]) || []).slice();
    }

    function languageListControl(name, label, after) {
        const locked = isLocked(name);
        const list = workingList(name);
        const error = errorLine();
        const box = h('div', { class: 'bf-list-field' });
        UI.languageList(box, list, Object.assign(ctx(), {
            label: label,
            disabled: locked,
            onChange: function (items) {
                state.doc.Everyday[name] = items;
                confirmSeed();
                if (after) {
                    after(items);
                }
                if (A.table) {
                    A.table.refresh();
                }
                if (A.genres) {
                    A.genres.refreshLanguages();
                }
                if (A.overridesView) {
                    A.overridesView.refresh();
                }
                changed();
            }
        }));
        if (locked) {
            box.appendChild(h('div', { class: 'bfui-help', text: t('ui.lockedByAdmin') }));
        }
        box.appendChild(error.element);
        addFieldTarget(['everyday.' + camel(name)], error);
        return { element: box, list: list, error: error };
    }

    function languagesSection() {
        const section = h('section', { class: 'bf-section bf-languages', 'aria-label': t('languages.title') });
        const summary = h('span', { class: 'bf-languages-summary' });
        const editorId = UI.uid('bf-understood');
        const editor = h('div', { class: 'bf-languages-editor', id: editorId, hidden: true });
        const change = h('button', { type: 'button', class: 'bfui-btn', 'aria-expanded': 'false', 'aria-controls': editorId, text: t('languages.change') });
        // Register before languageListControl adds its consuming field target so validation errors reveal the collapsed editor.
        state.targets.push(function (errors) {
            const mine = errors.filter(function (e) { return matchesPrefix(e.path, 'everyday.understood'); });
            if (mine.length) {
                editor.hidden = false;
                change.setAttribute('aria-expanded', 'true');
                change.textContent = t('languages.done');
            }
            return errors;
        });
        const control = languageListControl('Understood', t('languages.title'), function () { paint(); });
        function paint() {
            const codes = control.list;
            summary.textContent = t('languages.summary', { languages: codes.length ? languageNames(codes) : t('languages.none') });
        }
        paint();
        editor.appendChild(control.element);
        change.addEventListener('click', function () {
            editor.hidden = !editor.hidden;
            change.setAttribute('aria-expanded', editor.hidden ? 'false' : 'true');
            change.textContent = t(editor.hidden ? 'languages.change' : 'languages.done');
            if (!editor.hidden) {
                const input = editor.querySelector('input');
                if (input) {
                    input.focus();
                }
            }
        });
        section.appendChild(h('div', { class: 'bf-languages-line' }, h('span', { class: 'bf-languages-text' }, summary), isLocked('Understood') ? null : change));
        section.appendChild(editor);
        state.clearers.push(function () { /* the list's own error line is cleared through its target */ });
        const confirmed = state.doc.Seed && state.doc.Seed.Confirmed;
        if (!confirmed && state.assumed.length) {
            const fromUi = state.assumed.every(function (a) { return (a.From || a.from) === 'ui'; });
            section.appendChild(h('p', { class: 'bf-detected', id: 'bf-detected' },
                h('span', { text: t(fromUi ? 'languages.detected.ui' : 'languages.detected.server') }), ' ',
                h('button', {
                    type: 'button', class: 'bfui-btn bfui-btn-primary', text: t('languages.confirm'),
                    onclick: function () {
                        if (state.saving || state.resetting) { return; }
                        state.doc.Seed = state.doc.Seed || {};
                        state.doc.Seed.Confirmed = true;
                        A.save();
                    }
                })));
        }
        return section;
    }

    Object.assign(A, {
        confirmSeed: confirmSeed,
        workingList: workingList,
        languageListControl: languageListControl,
        languagesSection: languagesSection
    });
})();
