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

    // ----- Collapsible groups -----

    function readStorageItem(key) {
        try {
            return global.localStorage ? global.localStorage.getItem(key) : null;
        } catch (e) {
            return null;
        }
    }

    function readOpen(key) {
        if (!key) {
            return null;
        }
        const value = readStorageItem(key);
        if (value === '1') { return true; }
        return value === '0' ? false : null;
    }

    function writeOpen(key, open) {
        if (!key) {
            return;
        }
        try {
            if (global.localStorage) {
                global.localStorage.setItem(key, open ? '1' : '0');
            }
        } catch (e) {
            // storage blocked: the group just isn't remembered
        }
    }

    /**
     * disclosure(options): a group with a heading button that shows and hides its body (aria-expanded, aria-controls). Closed by default;
     * with a storageKey its state is remembered in localStorage ('1' open, '0' closed; blocked storage is ignored).
     * options: { title, level (heading level, 2–6; default 3), storageKey, open (when nothing is stored; default false), className, id,
     *   build(body) (called once, on the first opening), onToggle(open) }.
     * Returns { element, body, button, open(), close(), toggle(), isOpen() }; element.bfuiDisclosure is the same object (see reveal).
     */
    function disclosure(options) {
        const o = Object.assign({ title: '', level: 3, storageKey: null, open: false, className: '', id: null, build: null, onToggle: null }, options);
        const bodyId = uid('bfui-dc');
        const level = Math.min(6, Math.max(2, Number(o.level) || 3));
        const button = h('button', { type: 'button', class: 'bfui-disclosure-button', 'aria-expanded': 'false', 'aria-controls': bodyId },
            h('span', { class: 'bfui-disclosure-icon', 'aria-hidden': 'true' }),
            h('span', { class: 'bfui-disclosure-title', text: o.title }));
        const body = h('div', { class: 'bfui-disclosure-body', id: bodyId, hidden: true });
        const element = h('section', { class: 'bfui bfui-disclosure' + (o.className ? ' ' + o.className : ''), id: o.id || null },
            h('h' + level, { class: 'bfui-disclosure-heading' }, button),
            body);
        let built = false;
        let open = false;

        function set(next, remember) {
            open = !!next;
            if (open && !built) {
                built = true;
                if (o.build) {
                    o.build(body);
                }
            }
            body.hidden = !open;
            button.setAttribute('aria-expanded', open ? 'true' : 'false');
            element.classList.toggle('bfui-disclosure-open', open);
            if (remember) {
                writeOpen(o.storageKey, open);
            }
            if (o.onToggle) {
                o.onToggle(open);
            }
        }

        button.addEventListener('click', function () { set(!open, true); });
        const stored = readOpen(o.storageKey);
        set(stored === null ? !!o.open : stored, false);
        const handle = {
            element: element,
            body: body,
            button: button,
            open: function () { if (!open) { set(true, true); } },
            close: function () { if (open) { set(false, true); } },
            toggle: function () { set(!open, true); },
            isOpen: function () { return open; }
        };
        element.bfuiDisclosure = handle;
        return handle;
    }

    /** Opens every closed <details> and disclosure group around a node, so something inside them (an error) can be seen. */
    function reveal(node) {
        for (let n = node; n && n.nodeType === 1; n = n.parentNode) {
            if (n.tagName === 'DETAILS' && !n.open) {
                n.open = true;
            } else if (n.bfuiDisclosure && !n.bfuiDisclosure.isOpen()) {
                n.bfuiDisclosure.open();
            }
        }
    }

    // ----- Items (Jellyfin search) -----

    /** A one-line description of a Jellyfin item ("Show · S1E2 · Name", "Movie (2001)"). */
    function describeItem(item, t) {
        if (!item) {
            return '';
        }
        const name = item.Name || '';
        // A number that is 0 (season 0, Specials) stays; only a missing one reads "?".
        const number = function (n) { return n === null || n === undefined ? '?' : n; };
        switch (item.Type) {
            case 'Episode':
                return tr(t, 'ui.item.episode', { series: item.SeriesName || '', season: number(item.ParentIndexNumber), episode: number(item.IndexNumber), name: name });
            case 'Season':
                return tr(t, 'ui.item.season', { series: item.SeriesName || '', name: name });
            default: {
                // A name that already ends in its year (taken from the file name or the file's own title) doesn't get it twice.
                const hasYearSuffix = item.ProductionYear && endsWithYear(name, String(item.ProductionYear));
                return item.ProductionYear && !hasYearSuffix
                    ? tr(t, 'ui.item.withYear', { name: name, year: item.ProductionYear })
                    : name;
            }
        }
    }

    function endsWithYear(name, year) {
        const trimmed = name.trimEnd();
        if (trimmed.length < year.length + 2) {
            return false;
        }
        const open = trimmed.charAt(trimmed.length - year.length - 2);
        const close = trimmed.charAt(trimmed.length - 1);
        const mid = trimmed.slice(trimmed.length - year.length - 1, trimmed.length - 1);
        return (open === '(' || open === '[') && (close === ')' || close === ']') && mid === year;
    }

    /**
     * itemSearch(container, options): a search box over Jellyfin's GET /Items, as the person options.userId names (else as the signed-in one).
     * options: { t, api (from BabelfinUI.api, or anything with the same getJSON), userId, types (default Series, Movie, Season, Episode, BoxSet),
     * limit, label, onPick(item) }.
     * Returns { element, focus(), clear() }.
     */
    function itemSearch(container, options) {
        const o = Object.assign({ types: ['Series', 'Movie', 'Season', 'Episode', 'BoxSet'], limit: 20, onPick: null, label: null }, options);
        const t = o.t;
        const inputId = uid('bfui-is');
        const input = h('input', { type: 'search', id: inputId, class: 'bfui-input', autocomplete: 'off', placeholder: tr(t, 'ui.search.placeholder') });
        const status = h('div', { class: 'bfui-help', role: 'status', 'aria-live': 'polite' });
        const results = h('ul', { class: 'bfui-results', 'aria-label': tr(t, 'ui.search.results') });
        const element = h('div', { class: 'bfui bfui-search' }, h('label', { for: inputId, class: 'bfui-field-label', text: o.label || tr(t, 'ui.search.label') }), input, status, results);
        let timer = null;
        let controller = null;

        async function run() {
            const term = input.value.trim();
            if (controller) {
                controller.abort();
                controller = null;
            }
            clear(results);
            if (term.length < 2) {
                status.textContent = '';
                return;
            }
            const mine = typeof AbortController === 'function' ? new AbortController() : null;
            controller = mine;
            status.textContent = tr(t, 'ui.search.searching');
            try {
                const answer = await o.api.getJSON('/Items', {
                    searchTerm: term, includeItemTypes: o.types.join(','), recursive: true, limit: o.limit, userId: o.userId,
                    enableImages: false, enableUserData: false
                }, mine ? { signal: mine.signal } : undefined);
                if (controller !== mine) {
                    return;
                }
                const items = (answer && answer.Items) || [];
                status.textContent = items.length ? tr(t, 'ui.search.count', { count: items.length }) : tr(t, 'ui.search.none');
                items.forEach(function (item) {
                    results.appendChild(h('li', null, h('button', {
                        type: 'button', class: 'bfui-result',
                        onclick: function () {
                            if (o.onPick) {
                                o.onPick(item);
                            }
                        }
                    }, h('span', { class: 'bfui-result-name', text: describeItem(item, t) }), h('span', { class: 'bfui-badge', text: tr(t, 'ui.itemType.' + item.Type) }))));
                });
            } catch (e) {
                if (e && e.name === 'AbortError') {
                    return;
                }
                status.textContent = tr(t, 'ui.search.error');
            }
        }

        input.addEventListener('input', function () {
            clearTimeout(timer);
            timer = setTimeout(run, 300);
        });
        input.addEventListener('keydown', function (e) {
            if (e.key === 'Enter') {
                e.preventDefault();
                clearTimeout(timer);
                run();
            }
        });
        if (container) {
            container.appendChild(element);
        }
        return {
            element: element,
            focus: function () { input.focus(); },
            clear: function () { input.value = ''; clear(results); status.textContent = ''; }
        };
    }

    // ----- Confirm and toast -----

    /**
     * confirm(options) or confirm(message, options): an accessible modal; resolves true (OK) or false (cancel, Escape, backdrop).
     * options: { t, title, message, okText, cancelText, danger }. Without okText/cancelText the buttons read ui.ok / ui.cancel
     * through options.t or the default translator; with no translator at all they show ✓ and ✕.
     */
    function confirmDialog(options, extra) {
        const o = typeof options === 'string' ? Object.assign({ message: options }, extra || {}) : (options || {});
        const t = o.t || U.defaultT;
        const label = function (key, symbol) {
            const text = tr(t, key);
            return text === key ? symbol : text;
        };
        U.injectStyles();
        return new Promise(function (resolve) {
            const previous = document.activeElement;
            const titleId = uid('bfui-dt');
            const messageId = uid('bfui-dm');
            const cancel = h('button', { type: 'button', class: 'bfui-btn', text: o.cancelText || label('ui.cancel', '✕') });
            const ok = h('button', { type: 'button', class: 'bfui-btn ' + (o.danger ? 'bfui-btn-danger' : 'bfui-btn-primary'), text: o.okText || label('ui.ok', '✓') });
            const box = h('div', { class: 'bfui-dialog', role: o.danger ? 'alertdialog' : 'dialog', 'aria-modal': 'true', 'aria-labelledby': titleId, 'aria-describedby': messageId },
                h('h2', { class: 'bfui-dialog-title', id: titleId, text: o.title || '' }),
                h('p', { class: 'bfui-dialog-message', id: messageId, text: o.message || '' }),
                h('div', { class: 'bfui-dialog-actions' }, cancel, ok));
            const notice = t && t.machineTranslated ? h('a', { class: 'bfui-translation-notice', href: 'https://github.com/WizardBal/Babelfin/blob/main/CONTRIBUTING.md#translations', target: '_blank', rel: 'noopener', text: tr(t, 'common.machineTranslated') }) : null;
            if (notice) { box.appendChild(notice); }
            const overlay = h('div', { class: 'bfui bfui-overlay' }, box);
            function onKey(e) {
                const dialogs = document.querySelectorAll('.bfui-dialog');
                if (dialogs[dialogs.length - 1] !== box) { return; }
                const key = e.key || '', code = e.keyCode || 0;
                if (key === 'Escape' || key === 'Esc' || code === 27 || key === 'BrowserBack' || key === 'GoBack' || code === 461 || code === 10009) {
                    e.preventDefault();
                    e.stopPropagation();
                    done(false);
                } else if (e.key === 'Tab') {
                    const focusables = notice ? [cancel, ok, notice] : [cancel, ok];
                    const i = focusables.indexOf(document.activeElement);
                    e.preventDefault();
                    focusables[(i + (e.shiftKey ? -1 : 1) + focusables.length) % focusables.length].focus();
                }
            }
            function done(answer) {
                document.removeEventListener('keydown', onKey, true);
                overlay.remove();
                if (previous && typeof previous.focus === 'function') {
                    previous.focus();
                }
                resolve(answer);
            }
            cancel.addEventListener('click', function () { done(false); });
            ok.addEventListener('click', function () { done(true); });
            overlay.addEventListener('click', function (e) {
                if (e.target === overlay) {
                    done(false);
                }
            });
            document.addEventListener('keydown', onKey, true);
            document.body.appendChild(overlay);
            (o.danger ? cancel : ok).focus();
        });
    }

    /** toast(message, options): a short message in a polite live region. options: { kind: 'info' | 'error', timeout (ms) }. */
    function toast(message, options) {
        const o = options || {};
        U.injectStyles();
        let region = document.querySelector('.bfui-toasts');
        if (!region) {
            region = h('div', { class: 'bfui bfui-toasts', role: 'status', 'aria-live': 'polite' });
            document.body.appendChild(region);
        }
        const node = h('div', { class: 'bfui-toast' + (o.kind === 'error' ? ' bfui-toast-error' : ''), text: message });
        region.appendChild(node);
        setTimeout(function () { node.remove(); }, o.timeout || (o.kind === 'error' ? 8000 : 3500));
        return node;
    }

    U.disclosure = disclosure;
    U.reveal = reveal;
    U.describeItem = describeItem;
    U.itemSearch = itemSearch;
    U.confirmDialog = confirmDialog;
    U.toast = toast;
})(typeof window !== 'undefined' ? window : this);
