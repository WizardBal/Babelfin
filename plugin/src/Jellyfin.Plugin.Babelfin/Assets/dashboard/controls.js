/* Babelfin admin dashboard module. ES2017 classic script. */
(function () {
    'use strict';

    const D = window._bfDash;
    const PICK = D.PICK;
    const FOLD_KEY = D.FOLD_KEY;
    const t = D.t;
    const ui = D.ui;
    const h = D.h;
    const append = D.append;
    const clear = D.clear;
    const uid = D.uid;
    const langName = D.langName;
    const langOf = D.langOf;
    const fieldErrorBox = D.fieldErrorBox;
    const showLoadError = D.showLoadError;
    const track = D.track;
    const claim = D.claim;

    function smallButton(text, onClick, title) {
        return h('button', { type: 'button', class: 'bf-btn', onclick: onClick, title: title || null }, text);
    }

    function button(text, onClick, cls) {
        // "emby-button" is named too: when jellyfin-web doesn't upgrade a button made by script, it still gets Jellyfin's button styling.
        return h('button', { is: 'emby-button', type: 'button', class: 'raised emby-button ' + (cls || ''), onclick: onClick }, h('span', { text: text }));
    }

    function hint(text) {
        return h('p', { class: 'bf-hint', text: text });
    }

    function groupTitle(text) {
        return h('h4', { class: 'bf-group-title', text: text });
    }

    /** An "i" button explaining a setting (BabelfinUI.infoTip), or null before the shared components load. Returns { element, tipId }. */
    function info(label, text) {
        const UI = ui();
        return UI && text ? UI.infoTip({ t: D.S.uiT || t, label: label, text: text }) : null;
    }

    /** Adds the tip's text to a control's accessible description. */
    function describe(control, tip) {
        if (control && tip && control.setAttribute) {
            control.setAttribute('aria-describedby', ((control.getAttribute('aria-describedby') || '') + ' ' + tip.tipId).trim());
        }
    }

    /** A title (h4, h5, …) with an infoTip beside it: the heading keeps only its text (its accessible name), the tip follows it. */
    function titleWithInfo(tag, cls, text, infoText) {
        const tip = info(text, infoText);
        const title = h(tag, { class: cls, text: text });
        return tip ? h('div', { class: 'bf-title-line ' + cls + '-line' }, [title, tip.element]) : title;
    }

    /** headers: texts, or [text, infoText] pairs for a header with an infoTip. */
    function table(headers, rows, cls) {
        return h('div', { class: 'bf-table-wrap' }, h('table', { class: 'bf-table ' + (cls || '') }, [
            h('thead', null, h('tr', null, headers.map(function (x) {
                if (Array.isArray(x)) {
                    const tip = info(x[0], x[1]);
                    return h('th', { scope: 'col', class: 'bf-has-info' }, [h('span', { text: x[0] }), tip && tip.element]);
                }
                return h('th', { scope: 'col', text: x });
            }))),
            h('tbody', null, rows)
        ]));
    }

    /** A labelled row: the label (with an infoTip when infoText is given), the control, an optional help line and a place for an error. */
    function row(labelText, control, help, infoText) {
        const target = control && (control.id ? control : control.querySelector && control.querySelector('select, input, textarea'));
        const id = target && target.id;
        const tip = info(labelText, infoText);
        describe(target, tip);
        const label = h(id ? 'label' : 'div', { class: 'bf-row-label', for: id || null, text: labelText });
        return h('div', { class: 'bf-row' }, [
            tip ? h('div', { class: 'bf-row-head' }, [label, tip.element]) : label,
            h('div', { class: 'bf-row-control' }, control),
            help ? h('div', { class: 'bf-hint', text: help }) : null,
            fieldErrorBox()
        ]);
    }

    function option(value, text) {
        return h('option', { value: value, text: text });
    }

    function dropdown(choices, value, label) {
        const sel = h('select', { class: 'bf-select', id: uid(), 'aria-label': label || null });
        choices.forEach(function (c) { append(sel, option(c[0], c[1])); });
        sel.value = value === null || value === undefined ? '' : String(value);
        if (sel.selectedIndex < 0 && sel.options.length) {
            sel.selectedIndex = 0;
        }
        return sel;
    }

    function checkbox(text, checked, onChange, infoText) {
        const input = h('input', { is: 'emby-checkbox', type: 'checkbox' });
        input.checked = !!checked;
        if (onChange) {
            input.addEventListener('change', function () { onChange(input.checked); });
        }
        const tip = info(text, infoText);
        describe(input, tip);
        const label = h('label', { class: 'checkboxContainer bf-check' }, [input, h('span', { text: text })]);
        return { node: tip ? h('div', { class: 'bf-check-line' }, [label, tip.element]) : label, input: input };
    }

    /**
     * A dropdown whose values can also be languages ('lang:<code>'): the fixed choices, then the common languages, then an entry
     * ("A specific language…") that opens BabelfinUI.languageChooser beside the dropdown. o: { choices: [[value, text]], common: [codes],
     * value, label, pickText, onChange(value) }. Returns { node, select, value(), setValue(value) (selects it without calling onChange) }.
     */
    function languageDropdown(o) {
        const sel = h('select', { class: 'bf-select', id: uid(), 'aria-label': o.label || null });
        const extra = h('span', { class: 'bf-chooser hide' });
        let previous = '';

        function fill(value) {
            clear(sel);
            o.choices.forEach(function (c) { append(sel, option(c[0], c[1])); });
            const codes = (o.common || []).slice();
            const current = langOf(value);
            if (current && !codes.some(function (c) { return String(c).toLowerCase() === current.toLowerCase(); })) {
                codes.push(current);
            }
            codes.forEach(function (c) { append(sel, option('lang:' + c, langName(c))); });
            if (ui() && typeof ui().languageChooser === 'function') {
                append(sel, option(PICK, o.pickText || t('common.specificLanguage')));
            }
            const match = Array.prototype.find.call(sel.options, function (opt) {
                return opt.value === value || (langOf(opt.value) && current && langOf(opt.value).toLowerCase() === current.toLowerCase());
            });
            const fallbackOpt = sel.options.length ? sel.options[0].value : '';
            sel.value = match ? match.value : fallbackOpt;
            previous = sel.value;
        }

        function closeChooser() {
            clear(extra);
            extra.classList.add('hide');
        }

        function openChooser() {
            clear(extra);
            extra.classList.remove('hide');
            const chooser = ui().languageChooser({
                t: D.S.uiT,
                languages: D.S.languageList || [],
                uiLanguage: D.S.lang,
                label: o.label,
                value: null,
                onChange: function (code) {
                    if (!code) {
                        return;
                    }
                    closeChooser();
                    fill('lang:' + code);
                    o.onChange(sel.value);
                    sel.focus();
                }
            });
            append(extra, [chooser.element, smallButton(t('common.cancel'), function () {
                closeChooser();
                sel.value = previous;
                sel.focus();
            })]);
            if (typeof chooser.open === 'function') {
                chooser.open();
            }
        }

        sel.addEventListener('change', function () {
            if (sel.value === PICK) {
                openChooser();
                return;
            }
            closeChooser();
            previous = sel.value;
            o.onChange(sel.value);
        });
        fill(o.value || '');
        return {
            node: h('span', { class: 'bf-langdrop' }, [sel, extra]),
            select: sel,
            value: function () { return sel.value === PICK ? previous : sel.value; },
            setValue: function (value) {
                closeChooser();
                fill(value || '');
            }
        };
    }

    /** A checkbox for a boolean setting; write(fresh, value) stores it. Returns { node, set(value) } (set: as if the person clicked it). */
    function checkRow(label, value, key, write, infoText) {
        const initial = !!value;
        const changed = function (on) {
            track(key, initial, on, function (fresh) { write(fresh, on); });
        };
        const box = checkbox(label, initial, changed, infoText);
        return {
            node: box.node,
            set: function (on) {
                box.input.checked = !!on;
                changed(!!on);
            }
        };
    }

    function fromLines(text) {
        return String(text || '').split(/\r?\n/).map(function (s) { return s.trim(); }).filter(Boolean);
    }

    /** A text area with one entry per line for a list setting. Returns { node, set(values) } (set: as if the person typed them). */
    function linesRow(label, values, key, path, write, help) {
        const initial = (values || []).slice();
        const area = h('textarea', { class: 'bf-textarea', rows: 4, id: uid(), spellcheck: 'false' });
        area.value = initial.join('\n');
        const changed = function () {
            const v = fromLines(area.value);
            track(key, initial, v, function (fresh) { write(fresh, v); });
        };
        area.addEventListener('input', changed);
        const r = row(label, area, help);
        claim(path, r);
        return {
            node: r,
            set: function (list) {
                area.value = (list || []).join('\n');
                changed();
            }
        };
    }

    function everyday(fresh) {
        fresh.Everyday = fresh.Everyday || {};
        return fresh.Everyday;
    }

    /**
     * Adds a collapsible group to host: BabelfinUI.disclosure, closed by default and remembered per group, or a plain titled section with
     * an older ui.js. fill(body) builds the content at once, or on the first opening when lazy is true.
     */
    function foldGroup(host, id, title, fill, lazy) {
        function safeFill(body) {
            try {
                fill(body);
            } catch (e) {
                console.error('[Babelfin] ' + id, e);
                showLoadError(body, e);
            }
        }
        const UI = ui();
        if (UI && typeof UI.disclosure === 'function') {
            const group = UI.disclosure({ title: title, level: 4, storageKey: FOLD_KEY + 'group.' + id, className: 'bf-group', id: 'bf-group-' + id, build: lazy ? safeFill : null });
            append(host, group.element);
            if (!lazy) {
                safeFill(group.body);
            }
            return group;
        }
        const body = h('div', { class: 'bf-group-body' });
        append(host, h('section', { class: 'bf-group', id: 'bf-group-' + id }, [groupTitle(title), body]));
        safeFill(body);
        return null;
    }
    Object.assign(D, {
        smallButton: smallButton,
        button: button,
        hint: hint,
        groupTitle: groupTitle,
        info: info,
        describe: describe,
        titleWithInfo: titleWithInfo,
        table: table,
        row: row,
        option: option,
        dropdown: dropdown,
        checkbox: checkbox,
        languageDropdown: languageDropdown,
        checkRow: checkRow,
        fromLines: fromLines,
        linesRow: linesRow,
        everyday: everyday,
        foldGroup: foldGroup
    });
})();
