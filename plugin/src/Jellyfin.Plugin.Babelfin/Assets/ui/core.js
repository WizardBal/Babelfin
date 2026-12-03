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

    // ----- Model facts (the server's enum names the pages show, and SettingsFields in display order) -----

    const ENUMS = Object.freeze({
        Preference: ['Prefer', 'Neutral', 'Avoid'],
        FormatPreference: ['PreferText', 'Neutral', 'TextOnly'],
        EmbeddedPreference: ['Neutral', 'PreferEmbedded', 'PreferExternal'],
        WhenNothingMatches: ['ShowNothing', 'PartialInMyLanguage', 'FullInAnyBackupLanguage'],
        UnlabelledAudioRule: ['Unknown', 'OriginalLanguage', 'LibraryUsualOriginalLanguage', 'SpecificLanguage', 'OriginalWhenOnlyTrack'],
        MemoryScope: ['RestOfShow', 'Season', 'TitleOnly', 'DontRemember']
    });

    // type: languages | bool | enum | chain | tieBreaks | unlabelled; group: languages | audio | subtitles | memory
    const FIELDS = Object.freeze([
        { name: 'Understood', type: 'languages', group: 'languages' },
        { name: 'Reads', type: 'languages', group: 'languages' },
        { name: 'UsesAudioDescription', type: 'bool', group: 'languages' },
        { name: 'PrefersSdh', type: 'bool', group: 'languages' },
        { name: 'AudioChain', type: 'chain', group: 'audio' },
        { name: 'ForeignTitles', type: 'enum', enumName: 'ForeignTitlesRule', group: 'audio' },
        { name: 'AvoidCommentary', type: 'bool', group: 'audio' },
        { name: 'TieBreaks', type: 'tieBreaks', group: 'audio' },
        { name: 'UnlabelledAudio', type: 'unlabelled', enumName: 'UnlabelledAudioRule', group: 'audio' },
        { name: 'OriginalSource', type: 'enum', enumName: 'OriginalLanguageSource', group: 'audio' },
        { name: 'WhenAudioUnderstood', type: 'enum', enumName: 'SubtitleWant', group: 'subtitles' },
        { name: 'WhenAudioNotUnderstood', type: 'enum', enumName: 'SubtitleWant', group: 'subtitles' },
        { name: 'UnknownAudioCountsAsUnderstood', type: 'bool', group: 'subtitles' },
        { name: 'SubtitleLanguages', type: 'languages', group: 'subtitles' },
        { name: 'Sdh', type: 'enum', enumName: 'Preference', group: 'subtitles' },
        { name: 'Format', type: 'enum', enumName: 'FormatPreference', group: 'subtitles' },
        { name: 'Embedded', type: 'enum', enumName: 'EmbeddedPreference', group: 'subtitles' },
        { name: 'IfNothingMatches', type: 'enum', enumName: 'WhenNothingMatches', group: 'subtitles' },
        { name: 'Memory', type: 'enum', enumName: 'MemoryScope', group: 'memory' }
    ]);

    /** Whether a field is set in a layer (null and absent mean "use the default"). */
    function isFieldSet(layer, name) {
        return !!layer && layer[name] !== null && layer[name] !== undefined;
    }

    /** Unsets a field (UnlabelledAudio carries its language with it). */
    function clearField(layer, name) {
        delete layer[name];
        if (name === 'UnlabelledAudio') {
            delete layer.UnlabelledAudioLanguage;
        }
    }

    function deepCopy(value) {
        return value === null || value === undefined ? value : JSON.parse(JSON.stringify(value));
    }

    /** The names of the fields a layer sets, in display order. */
    function setFields(layer) {
        return FIELDS.filter(function (f) { return isFieldSet(layer, f.name); }).map(function (f) { return f.name; });
    }

    /** Maps a validation path's first segment ("audioChain[2].language", "unlabelledAudioLanguage") to a field name. */
    function fieldForPath(rest) {
        const segment = String(rest || '').split(/[.[]/)[0].toLowerCase();
        if (segment === 'unlabelledaudiolanguage') {
            return 'UnlabelledAudio';
        }
        const field = FIELDS.find(function (f) { return f.name.toLowerCase() === segment; });
        return field ? field.name : null;
    }

    // ----- DOM helpers -----

    let idCounter = 0;
    function uid(prefix) {
        idCounter += 1;
        return (prefix || 'bfui') + '-' + idCounter;
    }

    const DOM_PROPERTIES = new Set(['value', 'checked', 'disabled', 'selected', 'hidden', 'open', 'multiple']);

    /** Creates an element: h('button', { class, text, onclick, 'aria-label' }, child, [children], 'text'). Text is never parsed as HTML. */
    function h(tag, attrs) {
        const node = document.createElement(tag);
        if (attrs) {
            Object.keys(attrs).forEach(function (key) {
                const value = attrs[key];
                if (value === null || value === undefined || value === false) {
                    return;
                }
                if (key === 'class') {
                    node.className = value;
                } else if (key === 'text') {
                    node.textContent = String(value);
                } else if (key === 'dataset') {
                    Object.assign(node.dataset, value);
                } else if (key.slice(0, 2) === 'on' && typeof value === 'function') {
                    node.addEventListener(key.slice(2).toLowerCase(), value);
                } else if (DOM_PROPERTIES.has(key)) {
                    node[key] = value;
                } else {
                    node.setAttribute(key, value === true ? '' : String(value));
                }
            });
        }
        for (let i = 2; i < arguments.length; i++) {
            append(node, arguments[i]);
        }
        return node;
    }

    function append(node, child) {
        if (child === null || child === undefined || child === false) {
            return;
        }
        if (Array.isArray(child)) {
            child.forEach(function (c) { append(node, c); });
        } else if (typeof child === 'object' && typeof child.nodeType === 'number') {
            node.appendChild(child);
        } else {
            node.appendChild(document.createTextNode(String(child)));
        }
    }

    function clear(node) {
        while (node && node.firstChild) {
            node.removeChild(node.firstChild);
        }
    }

    // The translator used when a builder gets no options.t (set once with BabelfinUI.setTranslator(t)).
    U.defaultT = null;

    /** Translates through the caller's t, else the default translator; with neither, the key itself. */
    function tr(t, key, params) {
        const fn = typeof t === 'function' ? t : U.defaultT;
        return typeof fn === 'function' ? fn(key, params) : key;
    }

    /** Sets the translator used by builders called without options.t (and by confirm(message) with a plain string). */
    function setTranslator(t) {
        U.defaultT = typeof t === 'function' ? t : null;
    }

    /**
     * The language the pieces name things in, as a tag the browser's Intl accepts: Jellyfin Web stores some languages with an underscore
     * ("es_419"), which Intl refuses (localeCompare and Collator throw). BabelfinI18n.uiLocale canonicalises; without it (an older
     * i18n.js) the same steps run here. A tag that still isn't valid falls back to the translation file's language, else English.
     */
    function uiLanguage(o) {
        const raw = (o && (o.uiLanguage || (o.t && o.t.language))) || (typeof navigator !== 'undefined' && navigator.language) || 'en';
        const served = (o && o.t && o.t.language) || 'en';
        const I18n = global.BabelfinI18n;
        if (I18n && typeof I18n.uiLocale === 'function') {
            return I18n.uiLocale(raw, served);
        }
        return validLocale(raw) || validLocale(served) || 'en';
    }

    function isSimpleLocaleTag(tag) {
        const parts = tag.split('-');
        if (!/^[A-Za-z]{2,8}$/.test(parts[0])) {
            return false;
        }
        for (let i = 1; i < parts.length; i++) {
            if (!/^[A-Za-z0-9]{1,8}$/.test(parts[i])) {
                return false;
            }
        }
        return true;
    }

    function validLocale(value) {
        const tag = String(value || '').replace(/_/g, '-').trim();
        if (!tag) {
            return null;
        }
        try {
            if (typeof Intl !== 'undefined' && typeof Intl.getCanonicalLocales === 'function') {
                return Intl.getCanonicalLocales(tag)[0] || null;
            }
        } catch (e) {
            return null;
        }
        return isSimpleLocaleTag(tag) ? tag : null;
    }

    /**
     * A labelled on/off switch. options: { t, label, help, info, checked, disabled, onChange(checked) }; info adds an infoTip after the label.
     * Returns { element, input }.
     */
    function switchControl(options) {
        const o = options || {};
        const id = uid('bfui-sw');
        const helpId = o.help ? uid('bfui-swh') : null;
        const tip = o.info ? infoTip({ t: o.t, label: o.label, text: o.info }) : null;
        const input = h('input', {
            type: 'checkbox', id: id, class: 'bfui-switch-input', checked: !!o.checked, disabled: !!o.disabled,
            'aria-describedby': [helpId, tip && tip.tipId].filter(Boolean).join(' ') || null
        });
        input.addEventListener('change', function () {
            if (o.onChange) {
                o.onChange(input.checked);
            }
        });
        const element = h('div', { class: 'bfui bfui-switch' },
            h('div', { class: 'bfui-switch-line' },
                h('label', { for: id, class: 'bfui-switch-label' }, input, h('span', { class: 'bfui-switch-track', 'aria-hidden': 'true' }), h('span', { text: o.label || '' })),
                tip ? tip.element : null),
            o.help ? h('div', { class: 'bfui-help', id: helpId, text: o.help }) : null);
        return { element: element, input: input };
    }

    // The infoTip that is showing, so opening another one closes it.
    let shownTip = null;

    /**
     * infoTip(options): a small "i" button that explains a setting. The explanation shows while the pointer is over the button or the
     * button has keyboard focus, and stays after a click or tap until Escape, a click elsewhere or another click on the button. While it
     * shows it is moved to the end of <body> (above everything on the page) and put back when hidden. It is
     * also the button's accessible description; pass tipId to the control's aria-describedby so screen readers read it with the control.
     * options: { t, label (the setting's name, for "More about …"), text }. Returns { element, button, tip, tipId }.
     */
    function infoTip(options) {
        const o = options || {};
        const tipId = uid('bfui-tip');
        const button = h('button', {
            type: 'button', class: 'bfui-info', 'aria-label': tr(o.t, 'ui.info.about', { name: o.label || '' }), 'aria-describedby': tipId, 'aria-expanded': 'false'
        }, h('span', { class: 'bfui-info-mark', 'aria-hidden': 'true', text: 'i' }));
        const tip = h('span', { class: 'bfui-tip', id: tipId, role: 'tooltip', hidden: true, text: o.text || '' });
        const element = h('span', { class: 'bfui-info-wrap' }, button, tip);
        let hovered = false;
        let pinned = false;
        let watch = null;

        function place() {
            const margin = 8;
            const r = button.getBoundingClientRect();
            const width = Math.min(tip.offsetWidth || 0, window.innerWidth - 2 * margin);
            const left = Math.max(margin, Math.min(r.left - 12, window.innerWidth - width - margin));
            let top = r.bottom + 6;
            if (top + tip.offsetHeight > window.innerHeight - margin && r.top - tip.offsetHeight - 6 >= margin) {
                top = r.top - tip.offsetHeight - 6;
            }
            tip.style.left = Math.round(left) + 'px';
            tip.style.top = Math.round(top) + 'px';
        }

        function onOutside(e) {
            if (!element.contains(e.target)) {
                pinned = false;
                hovered = false;
                update();
            }
        }

        function onKey(e) {
            if (e.key === 'Escape' && !tip.hidden) {
                // Consumed, like the confirmation dialog does: jellyfin-web takes Escape as "go back" and would leave the page.
                e.preventDefault();
                e.stopPropagation();
                pinned = false;
                hovered = false;
                update();
            }
        }

        function toggleDocumentListeners(bind) {
            const method = bind ? 'addEventListener' : 'removeEventListener';
            document[method]('pointerdown', onOutside, true);
            document[method]('keydown', onKey, true);
            window[method]('scroll', place, true);
            window[method]('resize', place);
        }

        function update() {
            const show = (pinned || hovered) && element.isConnected;
            if (show === !tip.hidden) {
                if (show) {
                    place();
                }
                return;
            }
            // While it shows, the tip lives at the end of <body>, so no stacking context of the page (a table header, a positioned row)
            // can draw over it; it goes back next to its button when hidden. It also hides when its button leaves the page.
            if (show) {
                document.body.appendChild(tip);
                tip.hidden = false;
                watch = setInterval(function () {
                    if (!element.isConnected) {
                        hideNow();
                    }
                }, 400);
                if (shownTip && shownTip !== hideNow) {
                    shownTip();
                }
                shownTip = hideNow;
                place();
            } else {
                clearInterval(watch);
                watch = null;
                tip.hidden = true;
                if (tip.parentNode !== element) {
                    element.appendChild(tip);
                }
                if (shownTip === hideNow) {
                    shownTip = null;
                }
            }
            button.setAttribute('aria-expanded', show ? 'true' : 'false');
            toggleDocumentListeners(show);
        }

        function hideNow() {
            pinned = false;
            hovered = false;
            update();
        }

        button.addEventListener('mouseenter', function () { hovered = true; update(); });
        button.addEventListener('mouseleave', function () { hovered = false; update(); });
        button.addEventListener('focus', function () { hovered = true; update(); });
        button.addEventListener('blur', function () { hovered = false; pinned = false; update(); });
        button.addEventListener('click', function (e) {
            // Inside a <label> the click must not reach the labelled control.
            e.preventDefault();
            e.stopPropagation();
            pinned = !pinned;
            hovered = pinned;
            update();
        });
        return { element: element, button: button, tip: tip, tipId: tipId, hide: hideNow };
    }

    U.ENUMS = ENUMS;
    U.FIELDS = FIELDS;
    U.isFieldSet = isFieldSet;
    U.clearField = clearField;
    U.deepCopy = deepCopy;
    U.setFields = setFields;
    U.fieldForPath = fieldForPath;
    U.uid = uid;
    U.h = h;
    U.clear = clear;
    U.tr = tr;
    U.setTranslator = setTranslator;
    U.uiLanguage = uiLanguage;
    U.switchControl = switchControl;
    U.infoTip = infoTip;
})(typeof window !== 'undefined' ? window : this);
