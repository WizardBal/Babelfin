/* Babelfin shared UI module. ES2017 classic script. */
(function (global) {
    'use strict';

    if (global.BabelfinUI) {
        return;
    }
    if (!global._bfUi) {
        global._bfUi = {};
    }
    const U = global._bfUi;

    const uid = U.uid;
    const h = U.h;
    const clear = U.clear;
    const tr = U.tr;
    const uiLanguage = U.uiLanguage;
    const infoTip = U.infoTip;

    // ----- Language names -----

    const displayNamesByLocale = new Map();
    function intlName(code, locale) {
        if (!code || typeof Intl === 'undefined' || typeof Intl.DisplayNames !== 'function') {
            return null;
        }
        let names = displayNamesByLocale.get(locale);
        if (names === undefined) {
            try {
                names = new Intl.DisplayNames([locale], { type: 'language', fallback: 'none' });
            } catch (e) {
                names = null;
            }
            displayNamesByLocale.set(locale, names);
        }
        if (!names) {
            return null;
        }
        try {
            return names.of(code) || null;
        } catch (e) {
            return null;
        }
    }

    const nativeNames = new Map();
    function nativeName(code) {
        if (!code) {
            return null;
        }
        if (nativeNames.has(code)) {
            return nativeNames.get(code);
        }
        let name = null;
        try {
            if (typeof Intl.DisplayNames === 'function' && Intl.DisplayNames.supportedLocalesOf([code]).length) {
                name = intlName(code, code);
            }
        } catch (e) {
            name = null;
        }
        nativeNames.set(code, name);
        return name;
    }

    function normalize(text) {
        return String(text || '').toLowerCase().normalize('NFD').replace(/[\u0300-\u036f]/g, '');
    }

    const indexCache = new WeakMap();
    const noLanguages = [];

    /** Builds (once per list and UI language) the searchable language index from GET Languages. */
    function languageIndex(languages, locale) {
        const list = Array.isArray(languages) ? languages : noLanguages;
        let perLocale = indexCache.get(list);
        if (!perLocale) {
            perLocale = new Map();
            indexCache.set(list, perLocale);
        }
        if (perLocale.has(locale)) {
            return perLocale.get(locale);
        }
        const byCode = new Map();
        const entries = [];
        list.forEach(function (dto) {
            const code = dto && (dto.Code || dto.code);
            if (!code) {
                return;
            }
            const english = dto.Name || dto.name || code;
            const name = intlName(code, locale) || english;
            const native = nativeName(code);
            const entry = {
                code: code,
                base: dto.Base || dto.base || code.split('-')[0],
                variety: dto.Variety || dto.variety || null,
                script: dto.Script || dto.script || null,
                region: dto.Region || dto.region || null,
                english: english,
                name: name,
                native: native && normalize(native) !== normalize(name) ? native : null
            };
            entry.parts = [code, english, name, native].filter(Boolean).map(normalize);
            byCode.set(code.toLowerCase(), entry);
            entries.push(entry);
        });
        const index = { entries: entries, byCode: byCode };
        perLocale.set(locale, index);
        return index;
    }

    /**
     * The display name of a language code: { code, name (in the viewer's language), native, english, label ("name — native") }.
     * options: { languages (GET Languages), uiLanguage or t }.
     */
    function languageName(code, options) {
        const o = options || {};
        if (!code) {
            return { code: '', name: '', native: null, english: '', label: '' };
        }
        const locale = uiLanguage(o);
        const entry = languageIndex(o.languages, locale).byCode.get(String(code).toLowerCase());
        const name = entry ? entry.name : (intlName(code, locale) || String(code));
        const native = entry ? entry.native : null;
        return { code: code, name: name, native: native, english: entry ? entry.english : name, label: native ? name + ' — ' + native : name };
    }

    // ----- Language picker -----

    const pickerKeyHandlers = new WeakMap();

    // A page's capture handler can give the focused picker first refusal without changing native radio navigation.
    function handleLanguagePickerKey(e) {
        const handle = pickerKeyHandlers.get(e.target);
        if (!handle) { return false; }
        // Leave native text-caret movement to the input, rather than moving focus to adjacent page buttons.
        return handle(e) || e.key === 'ArrowLeft' || e.key === 'ArrowRight';
    }

    /**
     * languagePicker(options): a search box over GET Languages; results grouped by base language (the base first, then its
     * varieties and scripts), each with its name in the viewer's language, the native name, the English name and the code.
     * options: { t, languages, uiLanguage, exclude: [codes], onPick(code, entry), label, limit }.
     * Returns { element, input, focus(), setExclude(codes) }.
     */
    function languagePicker(options) {
        const o = Object.assign({ languages: [], exclude: [], limit: 60, onPick: null, label: null }, options);
        const t = o.t;
        const locale = uiLanguage(o);
        const index = languageIndex(o.languages, locale);
        // The guarded comparison: a tag the browser refuses never throws out of a search.
        const compareNames = U.compareText(locale);
        const listId = uid('bfui-langs');
        let exclude = new Set((o.exclude || []).map(function (c) { return String(c).toLowerCase(); }));
        let shown = [];
        let active = -1;

        const input = h('input', {
            type: 'search', class: 'bfui-input', role: 'combobox', autocomplete: 'off', spellcheck: 'false',
            'aria-autocomplete': 'list', 'aria-expanded': 'false', 'aria-controls': listId,
            placeholder: tr(t, 'ui.languages.search'), 'aria-label': o.label || tr(t, 'ui.languages.search')
        });
        const list = h('ul', { class: 'bfui-picker-list', role: 'listbox', id: listId, hidden: true, 'aria-label': o.label || tr(t, 'ui.languages.search') });
        const none = h('div', { class: 'bfui-help', hidden: true, role: 'status', text: tr(t, 'ui.languages.none') });
        const element = h('div', { class: 'bfui bfui-picker' }, input, list, none);

        function search(query) {
            const q = normalize(query).trim();
            if (!q) {
                return [];
            }
            const scored = [];
            index.entries.forEach(function (entry) {
                if (exclude.has(entry.code.toLowerCase())) {
                    return;
                }
                let score;
                if (entry.code.toLowerCase() === q) {
                    score = 0;
                } else if (entry.parts.some(function (part) { return part.indexOf(q) === 0; })) {
                    score = 1;
                } else if (entry.parts.some(function (part) { return part.indexOf(q) >= 0; })) {
                    score = 2;
                } else {
                    return;
                }
                scored.push({ entry: entry, score: score });
            });
            scored.sort(function (a, b) { return a.score - b.score || compareNames(a.entry.name, b.entry.name); });
            const groups = new Map();
            scored.slice(0, o.limit).forEach(function (s) {
                const base = s.entry.base.toLowerCase();
                if (!groups.has(base)) {
                    groups.set(base, []);
                }
                groups.get(base).push(s.entry);
            });
            groups.forEach(function (entries) {
                entries.sort(function (a, b) {
                    return (a.code.toLowerCase() === a.base.toLowerCase() ? 0 : 1) - (b.code.toLowerCase() === b.base.toLowerCase() ? 0 : 1);
                });
            });
            return Array.from(groups.entries());
        }

        function setActive(i) {
            if (!shown.length) {
                return;
            }
            if (active >= 0 && shown[active]) {
                shown[active].node.setAttribute('aria-selected', 'false');
                shown[active].node.classList.remove('bfui-active');
            }
            active = (i + shown.length) % shown.length;
            const node = shown[active].node;
            node.setAttribute('aria-selected', 'true');
            node.classList.add('bfui-active');
            input.setAttribute('aria-activedescendant', node.id);
            if (typeof node.scrollIntoView === 'function') {
                node.scrollIntoView({ block: 'nearest' });
            }
        }

        function createPickerOption(entry) {
            const secondary = [entry.native, entry.english !== entry.name ? entry.english : null, entry.code].filter(Boolean).join(' · ');
            const option = h('li', { id: uid('bfui-opt'), role: 'option', class: 'bfui-picker-option', 'aria-selected': 'false', dataset: { code: entry.code } },
                h('span', { class: 'bfui-picker-name', text: entry.name }),
                h('span', { class: 'bfui-picker-secondary', text: secondary }));
            option.addEventListener('mousedown', function (e) { e.preventDefault(); });
            option.addEventListener('click', function () { pick(entry); });
            shown.push({ entry: entry, node: option });
            list.appendChild(option);
        }

        function render() {
            clear(list);
            shown = [];
            active = -1;
            input.removeAttribute('aria-activedescendant');
            search(input.value).forEach(function (group) {
                const base = group[0];
                const baseEntry = index.byCode.get(base);
                if (group[1].length > 1 || group[1][0].code.toLowerCase() !== base) {
                    list.appendChild(h('li', { class: 'bfui-picker-group', role: 'presentation', text: baseEntry ? baseEntry.name : (intlName(base, locale) || base) }));
                }
                group[1].forEach(createPickerOption);
            });
            const open = shown.length > 0;
            list.hidden = !open;
            input.setAttribute('aria-expanded', open ? 'true' : 'false');
            none.hidden = open || !input.value.trim();
            if (open) {
                setActive(0);
            }
        }

        function pick(entry) {
            input.value = '';
            render();
            if (o.onPick) {
                o.onPick(entry.code, entry);
            }
        }

        input.addEventListener('input', render);
        function onPickerKey(e) {
            if (e.defaultPrevented) { return false; }
            if (e.key === 'ArrowDown' && shown.length) {
                e.preventDefault();
                setActive(active + 1);
            } else if (e.key === 'ArrowUp' && shown.length) {
                e.preventDefault();
                setActive(active - 1);
            } else if (e.key === 'Enter') {
                e.preventDefault();
                if (shown[active]) {
                    pick(shown[active].entry);
                }
            } else if (e.key === 'Escape') {
                e.preventDefault();
                e.stopPropagation();
                if (input.value) {
                    input.value = '';
                    render();
                } else if (o.onEscape) {
                    o.onEscape();
                }
            } else { return false; }
            return true;
        }
        pickerKeyHandlers.set(input, onPickerKey);
        input.addEventListener('keydown', onPickerKey);

        return {
            element: element,
            input: input,
            focus: function () { input.focus(); },
            setExclude: function (codes) {
                exclude = new Set((codes || []).map(function (c) { return String(c).toLowerCase(); }));
                render();
            }
        };
    }

    /**
     * languageChooser(options): a button showing one language; clicking it opens a picker below.
     * options: { t, languages, uiLanguage, value, label, disabled, onChange(code) }. Returns { element, getValue(), setValue(code), open() }.
     */
    function languageChooser(options) {
        const o = Object.assign({ value: null, label: null, disabled: false }, options);
        const t = o.t;
        let value = o.value || null;
        let picker = null;
        const button = h('button', { type: 'button', class: 'bfui-btn bfui-chooser', 'aria-expanded': 'false', disabled: !!o.disabled });
        const holder = h('div', { class: 'bfui-chooser-picker', hidden: true });
        const element = h('span', { class: 'bfui bfui-chooser-wrap' }, button, holder);

        function paint() {
            const name = value ? languageName(value, o).label : tr(t, 'ui.languages.choose');
            button.textContent = name;
            button.classList.toggle('bfui-missing', !value);
            button.setAttribute('aria-label', (o.label ? o.label + ': ' : '') + name);
        }

        function close() {
            holder.hidden = true;
            button.setAttribute('aria-expanded', 'false');
        }

        function open() {
            if (!picker) {
                picker = languagePicker(Object.assign({}, o, {
                    onEscape: function () { close(); button.focus(); },
                    onPick: function (code) {
                        value = code;
                        paint();
                        close();
                        button.focus();
                        if (o.onChange) {
                            o.onChange(code);
                        }
                    }
                }));
                holder.appendChild(picker.element);
            }
            holder.hidden = false;
            button.setAttribute('aria-expanded', 'true');
            picker.focus();
        }

        button.addEventListener('click', function () {
            if (holder.hidden) {
                open();
            } else {
                close();
            }
        });
        paint();
        return {
            element: element,
            getValue: function () { return value; },
            setValue: function (code) { value = code || null; paint(); },
            open: open
        };
    }

    // ----- Ordered list -----

    /**
     * orderedList(container, items, options): a list with move up / move down / remove buttons; the array is edited in place.
     * options: { t, render(item, index) → Node, onChange(items), label, emptyText, addControl (Node), removable, reorderable }.
     * Returns { element, getItems(), setItems(items), add(item), refresh(focusIndex, selector) }.
     */
    function orderedList(container, items, options) {
        const o = Object.assign({ render: function (item) { return String(item); }, onChange: null, label: null, emptyText: null, addControl: null, removable: true, reorderable: true }, options);
        const t = o.t;
        let list = Array.isArray(items) ? items : [];
        const ol = h('ol', { class: 'bfui-list', 'aria-label': o.label });
        const empty = h('p', { class: 'bfui-empty', text: o.emptyText || tr(t, 'ui.empty') });
        const element = h('div', { class: 'bfui bfui-ordered' }, ol, empty, o.addControl ? h('div', { class: 'bfui-list-add' }, o.addControl) : null);

        function render(focusIndex, selector) {
            clear(ol);
            list.forEach(function (item, i) {
                const actions = h('div', { class: 'bfui-list-actions' });
                if (o.reorderable) {
                    actions.appendChild(h('button', { type: 'button', class: 'bfui-icon-btn bfui-up', 'aria-label': tr(t, 'ui.moveUp'), title: tr(t, 'ui.moveUp'), disabled: i === 0, onclick: function () { move(i, -1); } }, '↑'));
                    actions.appendChild(h('button', { type: 'button', class: 'bfui-icon-btn bfui-down', 'aria-label': tr(t, 'ui.moveDown'), title: tr(t, 'ui.moveDown'), disabled: i === list.length - 1, onclick: function () { move(i, 1); } }, '↓'));
                }
                if (o.removable) {
                    actions.appendChild(h('button', { type: 'button', class: 'bfui-icon-btn bfui-remove', 'aria-label': tr(t, 'ui.remove'), title: tr(t, 'ui.remove'), onclick: function () { remove(i); } }, '×'));
                }
                ol.appendChild(h('li', { class: 'bfui-list-item' }, h('div', { class: 'bfui-list-content' }, o.render(item, i)), actions));
            });
            empty.hidden = list.length > 0;
            if (typeof focusIndex === 'number' && list.length) {
                const li = ol.children[Math.max(0, Math.min(focusIndex, list.length - 1))];
                let target = li && li.querySelector(selector || '.bfui-remove');
                if (target && target.disabled) {
                    target = li.querySelector('button:not([disabled])');
                }
                if (target) {
                    target.focus();
                }
            }
        }

        function changed() {
            if (o.onChange) {
                o.onChange(list);
            }
        }

        function move(i, delta) {
            const j = i + delta;
            if (j < 0 || j >= list.length) {
                return;
            }
            const item = list[i];
            list[i] = list[j];
            list[j] = item;
            changed();
            render(j, delta < 0 ? '.bfui-up' : '.bfui-down');
        }

        function remove(i) {
            list.splice(i, 1);
            changed();
            render(list.length ? Math.min(i, list.length - 1) : undefined);
            if (!list.length) {
                focusEmpty();
            }
        }

        // The last item is gone with its Remove button: focus goes to the add control, else to the "empty" line (unless onChange has
        // already put it on a live control).
        function focusEmpty() {
            const active = document.activeElement;
            if (!element.isConnected || (active && active !== document.body && active.isConnected)) {
                return;
            }
            let target = element.querySelector('.bfui-list-add input:not([disabled]), .bfui-list-add select:not([disabled]), .bfui-list-add button:not([disabled])');
            if (target && target.closest('[hidden]')) {
                target = null;
            }
            if (!target) {
                target = empty;
                target.setAttribute('tabindex', '-1');
            }
            target.focus();
        }

        render();
        if (container) {
            container.appendChild(element);
        }
        return {
            element: element,
            getItems: function () { return list; },
            setItems: function (next) { list = Array.isArray(next) ? next : []; render(); },
            add: function (item) { list.push(item); changed(); render(); },
            refresh: render
        };
    }

    /**
     * languageList(container, codes, options): an ordered list of languages with a picker to add more; the array is edited in place.
     * options: { t, languages, uiLanguage, onChange(codes), label, emptyText, assumed: [codes badged "assumed"], disabled }.
     * Returns the orderedList API.
     */
    function languageList(container, codes, options) {
        const o = Object.assign({ assumed: [], disabled: false }, options);
        const t = o.t;
        const assumed = new Set((o.assumed || []).map(function (c) { return String(c).toLowerCase(); }));
        let list = null;
        const picker = o.disabled ? null : languagePicker(Object.assign({}, o, {
            label: tr(t, 'ui.languages.add'),
            exclude: codes,
            onPick: function (code) {
                list.add(code);
                picker.setExclude(list.getItems());
                picker.focus();
            }
        }));
        list = orderedList(container, codes, {
            t: t,
            label: o.label,
            emptyText: o.emptyText || tr(t, 'ui.languages.emptyList'),
            removable: !o.disabled,
            reorderable: !o.disabled,
            addControl: picker ? picker.element : null,
            render: function (code) {
                return h('span', { class: 'bfui-lang' },
                    h('span', { text: languageName(code, o).label }),
                    assumed.has(String(code).toLowerCase()) ? h('span', { class: 'bfui-badge bfui-badge-warn', text: tr(t, 'ui.assumed') }) : null);
            },
            onChange: function (items) {
                if (picker) {
                    picker.setExclude(items);
                }
                if (o.onChange) {
                    o.onChange(items);
                }
            }
        });
        return list;
    }

    // ----- A labelled dropdown -----

    /**
     * fieldSelect(options): a labelled dropdown of plain options (no "Default (…)" entry; the caller selects the value that
     * applies). options: { label, ariaLabel, help, choices: [[value, text]], value (string; null selects nothing), disabled, lockedText (shown
     * under a control the person can't change), info (an explanation behind an infoTip after the label), onChange(value) }.
     * Returns { element, select, extra (a holder for a control that belongs to the choice), getValue(), setValue(value), showError(message),
     * clearError() }.
     */
    function fieldSelect(options) {
        const o = Object.assign({ choices: [], value: null, disabled: false, lockedText: '', info: '', onChange: null }, options);
        const id = uid('bfui-fs');
        const noteText = o.lockedText || o.help || '';
        const noteId = noteText ? uid('bfui-fsn') : null;
        const errorId = uid('bfui-fse');
        const tip = o.info ? infoTip({ t: o.t, label: o.label, text: o.info }) : null;
        const select = h('select', {
            id: id, class: 'bfui-select', disabled: !!o.disabled, 'aria-label': o.ariaLabel || null,
            'aria-describedby': [noteId, tip && tip.tipId, errorId].filter(Boolean).join(' ')
        });
        o.choices.forEach(function (choice) {
            select.appendChild(h('option', { value: String(choice[0]), text: choice[1] }));
        });
        const extra = h('div', { class: 'bfui-row-extra' });
        const error = h('div', { class: 'bfui-field-error', id: errorId, role: 'alert', hidden: true });
        const element = h('div', { class: 'bfui bfui-row' + (o.lockedText ? ' bfui-is-locked' : '') },
            h('div', { class: 'bfui-row-head' },
                h('label', { class: 'bfui-row-label', for: id }, o.lockedText ? lockIcon() : null, h('span', { text: o.label || '' })),
                tip ? tip.element : null),
            select,
            noteText ? h('div', { class: 'bfui-help', id: noteId, text: noteText }) : null,
            extra,
            error);

        function setValue(value) {
            select.value = value === null || value === undefined ? '' : String(value);
        }

        function clearError() {
            error.hidden = true;
            error.textContent = '';
            element.classList.remove('bfui-has-error');
        }

        setValue(o.value);
        select.addEventListener('change', function () {
            clearError();
            if (o.onChange) {
                o.onChange(select.value === '' ? null : select.value);
            }
        });
        return {
            element: element,
            select: select,
            extra: extra,
            getValue: function () { return select.value === '' ? null : select.value; },
            setValue: setValue,
            showError: function (message) {
                error.hidden = false;
                error.textContent = error.textContent ? error.textContent + ' · ' + message : String(message);
                element.classList.add('bfui-has-error');
            },
            clearError: clearError
        };
    }

    /** A small padlock drawn with SVG (no emoji, no external image). */
    function lockIcon() {
        const ns = 'http://www.w3.org/2000/svg';
        const svg = document.createElementNS(ns, 'svg');
        svg.setAttribute('viewBox', '0 0 16 16');
        svg.setAttribute('width', '1em');
        svg.setAttribute('height', '1em');
        svg.setAttribute('aria-hidden', 'true');
        svg.setAttribute('focusable', 'false');
        svg.setAttribute('class', 'bfui-lock');
        const body = document.createElementNS(ns, 'rect');
        body.setAttribute('x', '3');
        body.setAttribute('y', '7');
        body.setAttribute('width', '10');
        body.setAttribute('height', '8');
        body.setAttribute('rx', '1.5');
        body.setAttribute('fill', 'currentColor');
        const shackle = document.createElementNS(ns, 'path');
        shackle.setAttribute('d', 'M5 7V5a3 3 0 0 1 6 0v2');
        shackle.setAttribute('fill', 'none');
        shackle.setAttribute('stroke', 'currentColor');
        shackle.setAttribute('stroke-width', '1.6');
        svg.appendChild(body);
        svg.appendChild(shackle);
        return svg;
    }

    U.languageName = languageName;
    U.handleLanguagePickerKey = handleLanguagePickerKey;
    U.languagePicker = languagePicker;
    U.languageChooser = languageChooser;
    U.orderedList = orderedList;
    U.languageList = languageList;
    U.fieldSelect = fieldSelect;
})(typeof window !== 'undefined' ? window : this);
