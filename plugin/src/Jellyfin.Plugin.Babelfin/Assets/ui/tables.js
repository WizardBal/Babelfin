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

    const h = U.h;
    const clear = U.clear;
    const tr = U.tr;
    const uiLanguage = U.uiLanguage;
    const infoTip = U.infoTip;
    const deepCopy = U.deepCopy;
    const isFieldSet = U.isFieldSet;
    const fieldForPath = U.fieldForPath;
    const languageName = U.languageName;

    // ----- The "Audio and subtitles" table -----

    const TABLE_AUDIO_FIELDS = ['AudioChain', 'ForeignTitles'];
    const TABLE_SUBTITLE_FIELDS = ['WhenAudioUnderstood', 'WhenAudioNotUnderstood', 'SubtitleLanguages'];
    const TABLE_FIELDS = TABLE_AUDIO_FIELDS.concat(TABLE_SUBTITLE_FIELDS);
    // Regional, script and spoken forms offered next to the plain languages (GET Languages lists them under another base or code).
    const TABLE_EXTRA_CODES = ['pt-BR', 'pt-PT', 'zh-Hans', 'zh-Hant', 'es-419', 'fr-CA', 'yue', 'fil'];
    // First audio steps that leave the track to the video file: shown as "Video default".
    const VIDEO_AUDIO_KINDS = ['VideoDefault', 'FileDefault', 'FirstTrack'];
    // The subtitle choices without a language: [WhenAudioUnderstood, WhenAudioNotUnderstood].
    const SUBTITLE_PAIRS = Object.freeze({
        video: ['VideoDefault', 'VideoDefault'],
        off: ['Off', 'Off'],
        smart: ['PartialOnly', 'Full'],
        signs: ['PartialOnly', 'PartialOnly']
    });

    function compactId(id) {
        return String(id || '').replace(/-/g, '').toLowerCase();
    }

    function sameCode(a, b) {
        return String(a || '').toLowerCase() === String(b || '').toLowerCase();
    }

    function layerHasValues(layer) {
        return !!layer && Object.keys(layer).some(function (key) { return layer[key] !== null && layer[key] !== undefined; });
    }

    function oneCode(list) {
        return Array.isArray(list) && list.length === 1 && list[0] ? String(list[0]) : null;
    }

    function isTwoStepChain(chain, first, kind) {
        return chain.length === 2 && first.Kind === kind && chain[1] && chain[1].Kind === 'VideoDefault'
            && !first.Language && !first.TitleContains && !chain[1].Language && !chain[1].TitleContains;
    }

    function chainAudioValue(chain, mine) {
        const first = chain[0];
        if (!first) {
            return 'custom';
        }
        if (isTwoStepChain(chain, first, 'MyLanguages')) { return 'mine'; }
        if (isTwoStepChain(chain, first, 'OriginalLanguage')) { return 'original'; }
        if (first.Kind === 'VideoDefault') { return 'video'; }
        const onlyFirstLanguage = first.Kind === 'Language' && first.Language && !first.TitleContains
            && !chain.slice(1).some(function (s) { return s && s.Kind === 'Language'; });
        if (onlyFirstLanguage) { return 'lang:' + first.Language; }
        return first.Kind === 'MyLanguages' && mine ? 'lang:' + mine : 'custom';
    }

    /**
     * The table's audio choice for a layer: '' (Default), 'video', 'mine', 'original', 'lang:<code>' or 'custom'. A chain whose first step is a language
     * (without track-name text, and with no other language after it) shows as that language. "My languages first" (an order starting
     * with MyLanguages, or a dub in my language) keeps its legacy single-language display unless it is the exact new two-step choice.
     */
    function tableAudioValue(layer, understood) {
        const mine = oneCode(understood);
        if (isFieldSet(layer, 'AudioChain')) {
            return chainAudioValue(Array.isArray(layer.AudioChain) ? layer.AudioChain : [], mine);
        }
        if (!isFieldSet(layer, 'ForeignTitles')) {
            return '';
        }
        return layer.ForeignTitles === 'DubInMyLanguage' && mine ? 'lang:' + mine : 'custom';
    }

    /** Writes a table audio choice into a layer ('custom' is never written): Default unsets; explicit choices set the order. */
    function writeTableAudio(layer, value) {
        delete layer.ForeignTitles;
        if (!value) {
            delete layer.AudioChain;
        } else if (value === 'video') {
            layer.AudioChain = [{ Kind: 'VideoDefault' }];
        } else if (value === 'mine' || value === 'original') {
            layer.AudioChain = [{ Kind: value === 'mine' ? 'MyLanguages' : 'OriginalLanguage' }, { Kind: 'VideoDefault' }];
        } else if (String(value).indexOf('lang:') === 0) {
            layer.AudioChain = [{ Kind: 'Language', Language: String(value).slice(5) }, { Kind: 'VideoDefault' }];
        }
    }

    /**
     * The table's subtitle choice for a layer: '' (Default), 'video', 'off', 'smart', 'signs', 'lang:<code>' or 'custom'. Full subtitles
     * with no language of their own (Jellyfin's "Always" mode, carried over) show as the person's single subtitle language, when there is one.
     */
    function tableSubtitleValue(layer, reads) {
        const u = isFieldSet(layer, 'WhenAudioUnderstood') ? layer.WhenAudioUnderstood : null;
        const n = isFieldSet(layer, 'WhenAudioNotUnderstood') ? layer.WhenAudioNotUnderstood : null;
        const languages = isFieldSet(layer, 'SubtitleLanguages') ? layer.SubtitleLanguages : null;
        if (u === null && n === null && languages === null) {
            return '';
        }
        if (languages === null) {
            const pair = Object.keys(SUBTITLE_PAIRS).find(function (k) { return SUBTITLE_PAIRS[k][0] === u && SUBTITLE_PAIRS[k][1] === n; });
            if (pair) {
                return pair;
            }
            const read = oneCode(reads);
            return u === 'Full' && n === 'Full' && read ? 'lang:' + read : 'custom';
        }
        const code = oneCode(languages);
        return u === 'Full' && n === 'Full' && code ? 'lang:' + code : 'custom';
    }

    /** Writes a table subtitle choice into a layer: all three fields every time ('custom' is never written). */
    function writeTableSubtitles(layer, value) {
        delete layer.SubtitleLanguages;
        if (!value) {
            delete layer.WhenAudioUnderstood;
            delete layer.WhenAudioNotUnderstood;
        } else if (SUBTITLE_PAIRS[value]) {
            layer.WhenAudioUnderstood = SUBTITLE_PAIRS[value][0];
            layer.WhenAudioNotUnderstood = SUBTITLE_PAIRS[value][1];
        } else if (String(value).indexOf('lang:') === 0) {
            layer.WhenAudioUnderstood = 'Full';
            layer.WhenAudioNotUnderstood = 'Full';
            layer.SubtitleLanguages = [String(value).slice(5)];
        }
    }

    /** Whether a layer sets any of the table's five fields. */
    function hasTableFields(layer) {
        return TABLE_FIELDS.some(function (f) { return isFieldSet(layer, f); });
    }

    /**
     * The table's mode when nothing is stored (matching the server's rule): true (a choice per library) when any library entry
     * sets one of the five table fields, else false (the same for every library). settings: { Libraries: [{ Settings }] }.
     */
    function automaticPerLibrary(settings) {
        const list = settings && Array.isArray(settings.Libraries) ? settings.Libraries : [];
        return list.some(function (entry) { return !!entry && hasTableFields(entry.Settings); });
    }

    function compareText(locale) {
        try {
            return new Intl.Collator(locale).compare;
        } catch (e) {
            return function (a, b) {
                if (a < b) { return -1; }
                return a > b ? 1 : 0;
            };
        }
    }

    /** The language codes a list of layers stores (audio order languages, subtitle languages, understood and read languages). */
    function storedCodes(layers) {
        const out = [];
        (layers || []).forEach(function (layer) {
            if (!layer) {
                return;
            }
            (Array.isArray(layer.AudioChain) ? layer.AudioChain : []).forEach(function (step) {
                if (step && step.Kind === 'Language' && step.Language) {
                    out.push(step.Language);
                }
            });
            ['SubtitleLanguages', 'Understood', 'Reads'].forEach(function (name) {
                (Array.isArray(layer[name]) ? layer[name] : []).forEach(function (code) {
                    if (code) {
                        out.push(code);
                    }
                });
            });
        });
        return out;
    }

    /**
     * The "All languages" list: every plain language of GET Languages with a two-letter code, the regional and script forms people pick
     * (pt-BR, pt-PT, zh-Hans, zh-Hant, es-419, fr-CA, yue, fil) and the given stored codes, sorted by name in the viewer's language.
     * options: { languages, uiLanguage or t }. Returns [{ code, name }].
     */
    function tableLanguages(options, extraCodes) {
        const o = options || {};
        const byKey = new Map();
        function add(code) {
            const text = String(code || '').trim();
            if (text && !byKey.has(text.toLowerCase())) {
                byKey.set(text.toLowerCase(), text);
            }
        }
        (Array.isArray(o.languages) ? o.languages : []).forEach(function (dto) {
            const code = dto && (dto.Code || dto.code);
            const base = dto && (dto.Base || dto.base);
            if (code && base && sameCode(code, base) && /^[A-Za-z]{2}$/.test(String(base))) {
                add(code);
            }
        });
        TABLE_EXTRA_CODES.forEach(add);
        (extraCodes || []).forEach(add);
        const compare = compareText(uiLanguage(o));
        const list = Array.from(byKey.values()).map(function (code) { return { code: code, name: languageName(code, o).name }; });
        // Two codes the browser names alike (it calls both "tl" and "fil" Filipino) get the server's own names, so no two options read the same.
        const serverName = new Map();
        (Array.isArray(o.languages) ? o.languages : []).forEach(function (dto) {
            const code = dto && (dto.Code || dto.code);
            const name = dto && (dto.Name || dto.name);
            if (code && name) { serverName.set(String(code).toLowerCase(), String(name)); }
        });
        function clashes() {
            const counts = new Map();
            list.forEach(function (e) { const k = e.name.toLowerCase(); counts.set(k, (counts.get(k) || 0) + 1); });
            return counts;
        }
        let counts = clashes();
        list.forEach(function (e) {
            const own = serverName.get(e.code.toLowerCase());
            if (counts.get(e.name.toLowerCase()) > 1 && own && own.toLowerCase() !== e.name.toLowerCase()) {
                e.name = own;
            }
        });
        counts = clashes();
        list.forEach(function (e) {
            if (counts.get(e.name.toLowerCase()) > 1) {
                e.name = e.name + ' (' + e.code + ')';
            }
        });
        return list.sort(function (a, b) { return compare(a.name, b.name) || compare(a.code, b.code); });
    }

    /**
     * Fills a <select> with one column's choices: Default, Video default, (subtitles: Off, When the audio isn't in my languages, Signs and
     * songs only), the "My languages" group, the "All languages" group and Custom. cfg: { t, kind ('audio' | 'subtitles'), audience
     * ('person' | 'admin'), mine ([codes] for "My languages"; none for the admin), catalogue (tableLanguages), lang (languageName options) }.
     * Returns { defaultOption, videoOption, customOption, allGroup }; the Video default and Custom options are left for the caller to place.
     */
    function fillTableSelect(select, cfg) {
        const t = cfg.t;
        const admin = cfg.audience === 'admin';
        const defaultOption = h('option', { value: '', text: tr(t, 'ui.default') });
        const videoOption = h('option', { value: 'video', text: tr(t, 'ui.table.videoDefault') });
        const customOption = h('option', { value: 'custom', text: tr(t, 'ui.table.custom') });
        select.appendChild(defaultOption);
        select.appendChild(videoOption);
        if (cfg.kind === 'audio') {
            select.appendChild(h('option', { value: 'mine', text: tr(t, 'ui.table.audioMyLanguages') }));
            select.appendChild(h('option', { value: 'original', text: tr(t, 'ui.table.audioOriginal') }));
        }
        if (cfg.kind === 'subtitles') {
            select.appendChild(h('option', { value: 'off', text: tr(t, 'ui.table.off') }));
            select.appendChild(h('option', { value: 'smart', text: tr(t, admin ? 'ui.table.admin.smart' : 'ui.table.smart') }));
            select.appendChild(h('option', { value: 'signs', text: tr(t, 'ui.table.signs') }));
        }
        const allGroup = fillTableLanguageGroups(select, cfg);
        return { defaultOption: defaultOption, videoOption: videoOption, customOption: customOption, allGroup: allGroup };
    }

    function fillTableLanguageGroups(select, cfg) {
        const t = cfg.t;
        const admin = cfg.audience === 'admin';
        const used = new Set();
        const mine = admin ? [] : (cfg.mine || []).filter(function (code) {
            const key = String(code || '').toLowerCase();
            if (!key || used.has(key)) {
                return false;
            }
            used.add(key);
            return true;
        });
        if (mine.length) {
            const group = h('optgroup', { label: tr(t, 'ui.table.myLanguages') });
            mine.forEach(function (code) {
                const listed = (cfg.catalogue || []).find(function (entry) { return entry.code.toLowerCase() === String(code).toLowerCase(); });
                group.appendChild(h('option', { value: 'lang:' + code, text: listed ? listed.name : languageName(code, cfg.lang).name }));
            });
            select.appendChild(group);
        }
        const allGroup = h('optgroup', { label: tr(t, 'ui.table.allLanguages') });
        (cfg.catalogue || []).forEach(function (entry) {
            if (!used.has(entry.code.toLowerCase())) {
                allGroup.appendChild(h('option', { value: 'lang:' + entry.code, text: entry.name }));
            }
        });
        select.appendChild(allGroup);
        return allGroup;
    }

    // A language-list edit updates option groups in place, keeping the select, tips and table rows.
    function refreshTableLanguages(select, parts, cfg) {
        Array.prototype.slice.call(select.querySelectorAll('optgroup')).forEach(function (group) { select.removeChild(group); });
        if (parts.customOption.parentNode === select) { select.removeChild(parts.customOption); }
        parts.allGroup = fillTableLanguageGroups(select, cfg);
    }

    /** Selects the option for a value (language codes compare without case); a language with no option yet is added to "All languages". */
    function selectTableValue(select, parts, value, lang) {
        const wanted = value === null || value === undefined ? '' : String(value);
        let match = Array.prototype.find.call(select.options, function (option) { return sameCode(option.value, wanted); });
        if (!match && wanted.indexOf('lang:') === 0) {
            match = h('option', { value: wanted, text: languageName(wanted.slice(5), lang).name });
            parts.allGroup.appendChild(match);
        }
        select.value = match ? match.value : '';
    }

    // Explains just the selected audio option. Keep the select node and its native open/focus state intact.
    function audioChoiceInfo(select, t, kind) {
        const tips = kind === 'audio' ? ['original'].map(function (value) {
            const key = 'ui.table.audioOriginal';
            const tip = infoTip({ t: t, label: tr(t, key), text: tr(t, key + '.info') });
            tip.element.hidden = true;
            return { value: value, tip: tip };
        }) : [];
        const element = h('div', { class: 'bfui-choice-line' }, select);
        return {
            element: element,
            paint: function () {
                let description = '';
                tips.forEach(function (entry) {
                    entry.tip.element.hidden = select.value !== entry.value;
                    if (entry.tip.element.hidden) {
                        entry.tip.hide();
                        if (entry.tip.element.parentNode) { entry.tip.element.parentNode.removeChild(entry.tip.element); }
                    } else {
                        if (!entry.tip.element.parentNode) { element.appendChild(entry.tip.element); }
                        description = entry.tip.tipId;
                    }
                });
                if (description) { select.setAttribute('aria-describedby', description); }
                else { select.removeAttribute('aria-describedby'); }
            }
        };
    }

    // ----- The table's words (shared by libraryTable, tableChoice and overridesTable) -----

    /**
     * What a resolved audio order gives, in words: { video } when the first step leaves the track to the video, else { text } (empty when
     * the table has no word for it). w: { t, admin, name(code), understood ([codes], for an order starting with "My languages") }.
     */
    function tableAudioWords(w, chain) {
        const list = Array.isArray(chain) ? chain : null;
        if (!list) {
            return { video: false, text: '' };
        }
        const value = tableAudioValue({ AudioChain: list }, w.understood);
        if (value === 'mine' || value === 'original') {
            return { video: false, text: tr(w.t, value === 'mine' ? 'ui.table.audioMyLanguages' : 'ui.table.audioOriginal') };
        }
        const first = list[0];
        if (!first || VIDEO_AUDIO_KINDS.indexOf(first.Kind) >= 0) {
            return { video: true, text: '' };
        }
        switch (first.Kind) {
            case 'Language':
                return { video: false, text: first.Language ? w.name(first.Language) : '' };
            case 'OriginalLanguage':
            case 'LibraryUsualOriginalLanguage':
                return { video: false, text: tr(w.t, 'ui.table.original') };
            case 'MyLanguages': {
                const key = w.admin ? 'ui.table.admin.myLanguages' : 'ui.table.myLanguages';
                return { video: false, text: w.understood.length ? w.name(w.understood[0]) : tr(w.t, key) };
            }
            default:
                return { video: false, text: '' };
        }
    }

    function fixedSubtitleKey(pairKey, admin) {
        if (pairKey === 'Off|Off') { return 'ui.table.off'; }
        if (pairKey === 'PartialOnly|Full') { return admin ? 'ui.table.admin.smart' : 'ui.table.smart'; }
        return pairKey === 'PartialOnly|PartialOnly' ? 'ui.table.signs' : null;
    }

    /** The same for a subtitle pair and its languages (w also carries reads: [codes] for full subtitles with no language of their own). */
    function tableSubtitleWords(w, u, n, languages) {
        const pairKey = u + '|' + n;
        if (pairKey === 'VideoDefault|VideoDefault') {
            return { video: true, text: '' };
        }
        if (pairKey === 'Full|Full') {
            const list = Array.isArray(languages) && languages.length ? languages : w.reads;
            return { video: false, text: list.length ? w.name(list[0]) : '' };
        }
        const fixedKey = fixedSubtitleKey(pairKey, w.admin);
        return { video: false, text: fixedKey ? tr(w.t, fixedKey) : '' };
    }

    /** A Defaults row (or any layer carrying the five table fields) in words for one column; no row gives the empty words. */
    function tableRowWords(w, row, kind) {
        if (!row) {
            return { video: false, text: '' };
        }
        return kind === 'audio' ? tableAudioWords(w, row.AudioChain) : tableSubtitleWords(w, row.WhenAudioUnderstood, row.WhenAudioNotUnderstood, row.SubtitleLanguages);
    }

    /** Puts an option in a <select> (before the given node) or takes it out. */
    function placeOption(select, option, wanted, before) {
        if (wanted && option.parentNode !== select) {
            select.insertBefore(option, before || null);
        } else if (!wanted && option.parentNode === select) {
            select.removeChild(option);
        }
    }

    /**
     * Paints one table dropdown (fillTableSelect made it): the Default option's text from the words of what applies without the choice
     * (a default that leaves the track to the video reads "Video default", and an explicit "Video default" is offered only when the default
     * is something else, or is the current value), the Custom option when offered, and the selection (never anything else).
     * cfg: { t, words ({ video, text, perLibrary }), current (the table value), custom (offer Custom), lang (languageName options) }.
     */
    function paintTableSelect(select, parts, cfg) {
        const t = cfg.t;
        const d = cfg.words;
        const offerVideo = !d.video || cfg.current === 'video';
        const video = tr(t, 'ui.table.videoDefault');
        if (d.video) {
            parts.defaultOption.textContent = offerVideo ? tr(t, 'ui.defaultValue', { value: video }) : video;
        } else if (d.perLibrary) {
            parts.defaultOption.textContent = tr(t, 'ui.table.defaultPerLibrary');
        } else {
            parts.defaultOption.textContent = d.text ? tr(t, 'ui.defaultValue', { value: d.text }) : tr(t, 'ui.default');
        }
        placeOption(select, parts.videoOption, offerVideo, parts.defaultOption.nextSibling);
        placeOption(select, parts.customOption, cfg.custom, null);
        selectTableValue(select, parts, cfg.current, cfg.lang);
    }

    /** A function from a language code to its name as the table's dropdowns show it (the catalogue's name, else languageName's). */
    function catalogueNamer(catalogue, lang) {
        const byCode = new Map();
        (catalogue || []).forEach(function (entry) { byCode.set(entry.code.toLowerCase(), entry.name); });
        return function (code) {
            return byCode.get(String(code || '').toLowerCase()) || languageName(code, lang).name;
        };
    }

    /**
     * libraryTable(container, options): the "Audio and subtitles" card. At the top, a two-option segmented control (a
     * radiogroup labelled "Audio and subtitles"):
     * - "Same for every library" shows one row, "All libraries", editing the five table fields of settings.Everyday;
     * - "Choose for each library" shows one row per library, editing that library's entry in settings.Libraries (created on the first
     *   change, dropped when its settings become empty and nothing else is stored in it).
     * Picking a mode stores settings[modeField] = false or true and calls onChange; the other mode's values stay stored. While the field is
     * null the mode is automatic (per library when a library entry sets a table field). It is worked out once, so editing never switches
     * the rows; emptying the last library choice of an automatic per-library table stores true, so the next load shows the same mode.
     * Every language sits in the dropdowns: "My languages" (the person's, in order) and "All languages". Each dropdown starts with
     * "Default (…)" from options.defaults (rows the server computes without the person's table fields): a library row reads its own row;
     * the All libraries row reads the value every library row agrees on, else "Default (set by the server for each library)". A default
     * that leaves the track to the video reads "Video default", and an explicit "Video default" is offered only when the default is
     * something else. A choice the table can't show (an audio order or subtitle mix set elsewhere) appears as "Custom" and is left as it
     * is unless another option is picked.
     * options: { settings (a person's document, a template or { Everyday, Libraries, PerLibraryDefaults }, edited in place),
     *   modeField ('PerLibrary', the default, or 'PerLibraryDefaults'), defaults ({ AllLibraries: Row, Libraries: { "<id>": Row } } or null),
     *   libraries ([{ Id, Name }]), languages (GET Languages), translate (t), uiLanguage, audience ('person', the default, or 'admin': "the
     *   viewer's languages" wording and no "My languages" group), onChange() after each edit }.
     * Returns { element, refresh(defaults) (re-reads the settings; new defaults when given), perLibrary(), showErrors(errors) → unmatched,
     * clearErrors() }.
     */
    function libraryTable(container, options) {
        const o = Object.assign({ settings: null, modeField: 'PerLibrary', defaults: null, libraries: [], languages: [], translate: null, onChange: null, audience: 'person' }, options);
        const t = o.translate || o.t;
        const admin = o.audience === 'admin';
        const lang = { languages: o.languages, uiLanguage: o.uiLanguage || (t && t.language), t: t };
        let defaults = o.defaults || null;
        let automatic = null; // the mode shown while nothing is stored, worked out on the first render
        const snapshots = new Map(); // "<row key>|<kind>" → { fields as first shown (what "Custom" puts back), custom (first shown as Custom) }
        const rows = [];
        const tbody = h('tbody');
        const noLibraries = h('p', { class: 'bfui-empty bfui-table-none', text: tr(t, 'ui.table.noLibraries'), hidden: true });
        const modeButtons = [false, true].map(function (each) {
            const button = h('button', {
                type: 'button', role: 'radio', class: 'bfui-mode-option', dataset: { mode: each ? 'each' : 'same' },
                text: tr(t, each ? 'ui.table.mode.each' : 'ui.table.mode.same')
            });
            button.addEventListener('click', function () { pick(each, false); });
            button.addEventListener('keydown', onModeKey);
            return button;
        });
        const modeGroup = h('div', { class: 'bfui-mode', role: 'radiogroup', 'aria-label': tr(t, 'ui.table.mode') }, modeButtons);
        const element = h('div', { class: 'bfui bfui-table-wrap' },
            modeGroup,
            h('table', { class: 'bfui-table' },
                h('thead', null, h('tr', null,
                    h('th', { scope: 'col', text: tr(t, 'ui.table.library') }),
                    h('th', { scope: 'col', text: tr(t, 'ui.table.audio') }),
                    h('th', { scope: 'col', text: tr(t, 'ui.table.subtitles') }))),
                tbody),
            noLibraries,
            h('p', { class: 'bfui-help bfui-table-help', text: tr(t, admin ? 'ui.table.admin.videoDefaultHelp' : 'ui.table.videoDefaultHelp') }),
            h('p', { class: 'bfui-help bfui-table-help', text: tr(t, admin ? 'ui.table.admin.smartHelp' : 'ui.table.smartHelp') }));

        function settings() {
            const s = o.settings || {};
            s.Everyday = s.Everyday || {};
            s.Libraries = Array.isArray(s.Libraries) ? s.Libraries : [];
            return s;
        }

        // ----- The mode -----

        function storedMode() {
            const value = settings()[o.modeField];
            return value === true || value === false ? value : null;
        }

        function perLibrary() {
            const stored = storedMode();
            if (stored !== null) {
                return stored;
            }
            if (automatic === null) {
                automatic = automaticPerLibrary(settings());
            }
            return automatic;
        }

        function paintMode() {
            const each = perLibrary();
            modeButtons.forEach(function (button, i) {
                const on = (i === 1) === each;
                button.setAttribute('aria-checked', on ? 'true' : 'false');
                button.setAttribute('tabindex', on ? '0' : '-1');
            });
        }

        function pick(each, focus) {
            if (each !== perLibrary()) {
                settings()[o.modeField] = each;
                render();
                if (o.onChange) {
                    o.onChange();
                }
            }
            if (focus) {
                modeButtons[each ? 1 : 0].focus();
            }
        }

        // The radio group keys: Right and Down move to the next choice and pick it, Left and Up to the previous one (Left and Right swap on a
        // right-to-left page), both wrapping; Home and End pick the first and the last; Space and Enter pick the focused one. Tab leaves.
        function onModeKey(e) {
            const i = modeButtons.indexOf(e.currentTarget);
            const rtl = !!(modeGroup.closest && modeGroup.closest('[dir="rtl"]'));
            let next;
            switch (e.key) {
                case 'ArrowRight':
                    next = rtl ? i - 1 : i + 1;
                    break;
                case 'ArrowLeft':
                    next = rtl ? i + 1 : i - 1;
                    break;
                case 'ArrowDown':
                    next = i + 1;
                    break;
                case 'ArrowUp':
                    next = i - 1;
                    break;
                case 'Home':
                    next = 0;
                    break;
                case 'End':
                    next = modeButtons.length - 1;
                    break;
                case ' ':
                case 'Spacebar':
                case 'Enter':
                    next = i;
                    break;
                default:
                    return;
            }
            e.preventDefault();
            next = (next + modeButtons.length) % modeButtons.length;
            pick(next === 1, true);
        }

        // ----- Default values -----

        function rowDefault(libraryId) {
            if (!defaults) {
                return null;
            }
            if (libraryId === null) {
                return defaults.AllLibraries || null;
            }
            const map = defaults.Libraries || {};
            const wanted = compactId(libraryId);
            const key = Object.keys(map).find(function (k) { return compactId(k) === wanted; });
            return key ? map[key] : (defaults.AllLibraries || null);
        }

        // The person's languages as they stand now: the unsaved list when set, else what applies (from the defaults).
        function live(name, row) {
            if (admin) {
                return [];
            }
            const everyday = settings().Everyday;
            if (isFieldSet(everyday, name) && Array.isArray(everyday[name])) {
                return everyday[name];
            }
            const fallback = row || rowDefault(null);
            return (fallback && Array.isArray(fallback[name]) && fallback[name]) || [];
        }

        // Names come from the table's own language list, so a Default label always reads like the option it stands for.
        let currentCatalogue = [];
        function name(code) {
            const key = String(code || '').toLowerCase();
            const listed = currentCatalogue.find(function (entry) { return entry.code.toLowerCase() === key; });
            return listed ? listed.name : languageName(code, lang).name;
        }

        // A Defaults row in words for one column (tableRowWords), with this table's names and the languages as they stand now.
        function rowWords(row, kind) {
            return tableRowWords({ t: t, admin: admin, name: name, understood: live('Understood', row), reads: live('Reads', row) }, row, kind);
        }

        // What "Default" gives for a row: a library row reads its own Defaults row; the All libraries row the value every library row agrees
        // on (Defaults.AllLibraries when there is no library), else { perLibrary } ("set by the server for each library").
        function defaultFor(entry, kind) {
            if (entry.libraryId !== null) {
                return rowWords(rowDefault(entry.libraryId), kind);
            }
            const libs = libraryEntries();
            if (!defaults || !libs.length) {
                return rowWords(rowDefault(null), kind);
            }
            const all = libs.map(function (l) { return rowWords(rowDefault(l.libraryId), kind); });
            const agree = all.every(function (w) { return w.video === all[0].video && w.text === all[0].text; });
            return agree ? all[0] : { video: false, text: '', perLibrary: true };
        }

        // ----- Rows and cells -----

        function libraryEntries() {
            return (o.libraries || []).map(function (l) {
                return { key: compactId(l.Id || l.id), libraryId: l.Id || l.id, name: l.Name || l.name || '' };
            });
        }

        function findEntry(libraryId) {
            return settings().Libraries.find(function (l) { return l && compactId(l.LibraryId) === compactId(libraryId); }) || null;
        }

        function layerFor(entry, create) {
            if (entry.libraryId === null) {
                return settings().Everyday;
            }
            let found = findEntry(entry.libraryId);
            if (!found && create) {
                found = { LibraryId: compactId(entry.libraryId), Name: entry.name, Settings: {} };
                settings().Libraries.push(found);
            }
            if (found) {
                found.Settings = found.Settings || {};
            }
            return found ? found.Settings : null;
        }

        // A library entry goes when its settings are empty and it stores nothing else (an admin entry may mark an original-language library).
        function dropIfEmpty(entry) {
            if (entry.libraryId === null) {
                return;
            }
            const list = settings().Libraries;
            const i = list.findIndex(function (l) { return l && compactId(l.LibraryId) === compactId(entry.libraryId); });
            if (i < 0) {
                return;
            }
            const found = list[i];
            const others = Object.keys(found).filter(function (k) {
                if (k === 'LibraryId' || k === 'Name' || k === 'Settings' || found[k] === null || found[k] === undefined) {
                    return false;
                }
                return !(k === 'OriginalAudio' && (found[k] === 'Auto' || found[k] === 0));
            });
            if (!layerHasValues(found.Settings) && !others.length) {
                list.splice(i, 1);
            }
        }

        function readValue(entry, kind) {
            const layer = layerFor(entry, false);
            const row = rowDefault(entry.libraryId);
            return kind === 'audio' ? tableAudioValue(layer, live('Understood', row)) : tableSubtitleValue(layer, live('Reads', row));
        }

        function myLanguages(kind, row) {
            if (admin) {
                return [];
            }
            return kind === 'audio' ? live('Understood', row).slice() : live('Reads', row).concat(live('Understood', row));
        }

        // One cell: the dropdown and its error line.
        function cell(entry, kind, catalogue) {
            const fields = kind === 'audio' ? TABLE_AUDIO_FIELDS : TABLE_SUBTITLE_FIELDS;
            const snapKey = entry.key + '|' + kind;
            let current = readValue(entry, kind);
            if (!snapshots.has(snapKey)) {
                const layer = layerFor(entry, false);
                const taken = {};
                fields.forEach(function (f) {
                    if (isFieldSet(layer, f)) {
                        taken[f] = deepCopy(layer[f]);
                    }
                });
                snapshots.set(snapKey, { fields: taken, custom: current === 'custom' });
            }
            const snapshot = snapshots.get(snapKey).fields;
            const offerCustom = function () { return current === 'custom' || snapshots.get(snapKey).custom; };
            const select = h('select', {
                class: 'bfui-select',
                'aria-label': tr(t, kind === 'audio' ? 'ui.table.audioFor' : 'ui.table.subtitlesFor', { name: entry.name })
            });
            const parts = fillTableSelect(select, { t: t, kind: kind, audience: o.audience, mine: myLanguages(kind, rowDefault(entry.libraryId)), catalogue: catalogue, lang: lang });
            const error = h('div', { class: 'bfui-field-error', role: 'alert', hidden: true });
            const choiceInfo = audioChoiceInfo(select, t, kind);
            const td = h('td', { class: 'bfui-table-cell bfui-table-' + kind, dataset: { label: tr(t, kind === 'audio' ? 'ui.table.audio' : 'ui.table.subtitles') } }, choiceInfo.element, error);

            // Updates the Default text, whether Video default and Custom are offered, and the selection (never anything else).
            function paint() {
                paintTableSelect(select, parts, { t: t, words: defaultFor(entry, kind), current: current, custom: offerCustom(), lang: lang });
                choiceInfo.paint();
            }

            function clearError() {
                error.hidden = true;
                error.textContent = '';
                td.classList.remove('bfui-has-error');
            }

            function apply(value) {
                clearError();
                if (value === 'custom') {
                    const target = layerFor(entry, Object.keys(snapshot).length > 0);
                    if (target) {
                        fields.forEach(function (f) {
                            if (f in snapshot) {
                                target[f] = deepCopy(snapshot[f]);
                            } else {
                                delete target[f];
                            }
                        });
                    }
                } else if (value || layerFor(entry, false)) {
                    const target = layerFor(entry, true);
                    if (kind === 'audio') {
                        writeTableAudio(target, value);
                    } else {
                        writeTableSubtitles(target, value);
                    }
                }
                dropIfEmpty(entry);
                // An automatic per-library table whose last library choice went back to Default would load as "Same for every library"
                // next time: the mode shown is stored instead.
                if (entry.libraryId !== null && storedMode() === null && perLibrary() && !automaticPerLibrary(settings())) {
                    settings()[o.modeField] = true;
                }
                current = value;
                if (o.onChange) {
                    o.onChange();
                }
                paintAll();
            }

            select.addEventListener('change', function () {
                apply(select.value);
            });
            return {
                element: td,
                select: select,
                paint: paint,
                refreshLanguages: function (catalogue) {
                    current = readValue(entry, kind);
                    refreshTableLanguages(select, parts, {
                        t: t, kind: kind, audience: o.audience, mine: myLanguages(kind, rowDefault(entry.libraryId)), catalogue: catalogue, lang: lang
                    });
                },
                fields: fields,
                showError: function (message) {
                    error.hidden = false;
                    error.textContent = error.textContent ? error.textContent + ' · ' + message : String(message);
                    td.classList.add('bfui-has-error');
                },
                clearError: clearError
            };
        }

        function paintAll() {
            rows.forEach(function (row) {
                row.audio.paint();
                row.subtitles.paint();
            });
        }

        function render() {
            clear(tbody);
            rows.length = 0;
            paintMode();
            const s = settings();
            const each = perLibrary();
            const catalogue = tableLanguages(lang, storedCodes([s.Everyday].concat(s.Libraries.map(function (l) { return l && l.Settings; }))));
            currentCatalogue = catalogue;
            const entries = each ? libraryEntries() : [{ key: 'all', libraryId: null, name: tr(t, 'ui.table.allLibraries') }];
            entries.forEach(function (entry) {
                const audio = cell(entry, 'audio', catalogue);
                const subtitles = cell(entry, 'subtitles', catalogue);
                const row = h('tr', { class: 'bfui-table-row' + (entry.libraryId === null ? ' bfui-table-all' : ''), dataset: { row: entry.key } },
                    h('th', { scope: 'row', class: 'bfui-table-name', text: entry.name }), audio.element, subtitles.element);
                tbody.appendChild(row);
                rows.push({ entry: entry, audio: audio, subtitles: subtitles });
            });
            element.setAttribute('data-mode', each ? 'each' : 'same');
            noLibraries.hidden = !(each && !entries.length);
            paintAll();
        }

        render();
        if (container) {
            container.appendChild(element);
        }

        return {
            element: element,
            refresh: function (next) {
                if (next !== undefined) {
                    defaults = next || null;
                }
                if (element.getAttribute('data-mode') !== (perLibrary() ? 'each' : 'same')) {
                    render();
                } else {
                    const s = settings();
                    const catalogue = tableLanguages(lang, storedCodes([s.Everyday].concat(s.Libraries.map(function (l) { return l && l.Settings; }))));
                    currentCatalogue = catalogue;
                    rows.forEach(function (row) {
                        row.audio.refreshLanguages(catalogue);
                        row.subtitles.refreshLanguages(catalogue);
                    });
                    paintAll();
                }
            },
            perLibrary: perLibrary,
            showErrors: function (errors) {
                const unmatched = [];
                const s = settings();
                (errors || []).forEach(function (error) {
                    const path = String(error.path || '');
                    let rest = null;
                    let key = null;
                    const library = /^libraries\[(\d+)\]\.settings\.(.*)$/i.exec(path);
                    if (/^everyday\./i.test(path)) {
                        key = 'all';
                        rest = path.slice(9);
                    } else if (library && s.Libraries[Number(library[1])]) {
                        key = compactId(s.Libraries[Number(library[1])].LibraryId);
                        rest = library[2];
                    }
                    const field = rest === null ? null : fieldForPath(rest);
                    const row = key === null ? null : rows.find(function (r) { return r.entry.key === key; });
                    const target = row && field ? [row.audio, row.subtitles].find(function (c) { return c.fields.indexOf(field) >= 0; }) : null;
                    if (target) {
                        target.showError(error.message);
                    } else {
                        unmatched.push(error);
                    }
                });
                return unmatched;
            },
            clearErrors: function () {
                rows.forEach(function (row) {
                    row.audio.clearError();
                    row.subtitles.clearError();
                });
            }
        };
    }

    // ----- One column of the table as a dropdown -----

    /**
     * tableChoice(options): one dropdown with exactly the table's choices for one column, built by fillTableSelect and painted
     * by the same code as the table's cells: "Default (X)" (X is what applies without the choice, worded the way the table words its Default),
     * "Video default" (only when the default isn't the video's own), for subtitles Off, "When the audio isn't in my languages" and "Signs and
     * songs only", the "My languages" and "All languages" groups, and "Custom" for a stored choice the table can't show (it stays offered once
     * it has been the value, and it is never written).
     * options: { t, kind ('audio' | 'subtitles'), audience ('person', the default, or 'admin'), languages (GET Languages), uiLanguage,
     *   mine ([codes]: My languages), reads ([codes]: Languages for subtitles; optional, listed before mine for subtitles and used for the
     *   Default text, and mine stands in when it is left out; the 'admin' audience has no person's languages, so it uses neither),
     *   defaultLayer (a layer-like object with AudioChain, ForeignTitles, WhenAudioUnderstood,
     *   WhenAudioNotUnderstood, SubtitleLanguages: what applies without the choice), value (a table value: '', 'video', 'lang:xx', 'off',
     *   'smart', 'signs' or 'custom'), label (the dropdown's aria-label), onChange(value) after the person picks one }.
     * custom keeps an original Custom choice available across row moves. Returns { element, select, getValue(), setValue(value), setLanguages(mine, reads) }. tableAudioValue / tableSubtitleValue turn a layer into a value, and
     * writeTableAudio / writeTableSubtitles write a value back into a layer.
     */
    function tableChoice(options) {
        const o = Object.assign({ kind: 'audio', audience: 'person', languages: [], mine: [], reads: null, defaultLayer: null, value: '', label: null, onChange: null }, options);
        const t = o.t;
        const kind = o.kind === 'subtitles' ? 'subtitles' : 'audio';
        const lang = { languages: o.languages, uiLanguage: o.uiLanguage || (t && t.language), t: t };
        let mine = Array.isArray(o.mine) ? o.mine : [];
        let reads = Array.isArray(o.reads) ? o.reads : mine;
        const value = o.value === null || o.value === undefined ? '' : String(o.value);
        let catalogue = tableLanguages(lang, storedCodes([o.defaultLayer, { Understood: mine, Reads: reads }]).concat(value.indexOf('lang:') === 0 ? [value.slice(5)] : []));
        const select = h('select', { class: 'bfui-select', 'aria-label': o.label || null });
        const parts = fillTableSelect(select, { t: t, kind: kind, audience: o.audience, mine: kind === 'audio' ? mine : reads.concat(mine), catalogue: catalogue, lang: lang });
        // The admin table words its Default without any person's languages (live() gives it none), so this does too.
        const admin = o.audience === 'admin';
        let words = tableRowWords({ t: t, admin: admin, name: catalogueNamer(catalogue, lang), understood: admin ? [] : mine, reads: admin ? [] : reads }, o.defaultLayer, kind);
        let current = value;
        let offerCustom = value === 'custom' || !!o.custom;
        const choiceInfo = audioChoiceInfo(select, t, kind);

        function paint() {
            paintTableSelect(select, parts, { t: t, words: words, current: current, custom: offerCustom, lang: lang });
            choiceInfo.paint();
        }

        select.addEventListener('change', function () {
            current = select.value;
            paint();
            if (o.onChange) {
                o.onChange(current);
            }
        });
        paint();
        return {
            element: h('div', { class: 'bfui bfui-table-choice' }, choiceInfo.element),
            select: select,
            getValue: function () { return select.value; },
            setLanguages: function (nextMine, nextReads) {
                mine = Array.isArray(nextMine) ? nextMine : [];
                reads = Array.isArray(nextReads) ? nextReads : mine;
                catalogue = tableLanguages(lang, storedCodes([o.defaultLayer, { Understood: mine, Reads: reads }])
                    .concat(current.indexOf('lang:') === 0 ? [current.slice(5)] : []));
                refreshTableLanguages(select, parts, {
                    t: t, kind: kind, audience: o.audience, mine: kind === 'audio' ? mine : reads.concat(mine), catalogue: catalogue, lang: lang
                });
                words = tableRowWords({ t: t, admin: admin, name: catalogueNamer(catalogue, lang), understood: admin ? [] : mine, reads: admin ? [] : reads }, o.defaultLayer, kind);
                paint();
            },
            setValue: function (next) {
                current = next === null || next === undefined ? '' : String(next);
                if (current === 'custom') {
                    offerCustom = true;
                }
                paint();
            }
        };
    }

    /** Reads a saved-choice status without blocking the page; never infers it from an unsaved table. */
    function choiceStatus(options) {
        const o = options || {};
        const element = h('p', { class: o.className || 'bfui-help', role: 'status', hidden: true, text: o.text || '' });
        let revision = 0;
        function refresh() {
            const token = ++revision;
            element.hidden = true;
            return Promise.resolve().then(o.load).then(function (answer) {
                if (token === revision) { element.hidden = !(answer && answer.HasChoices === false); }
            }, function () { /* Unknown status says nothing. */ });
        }
        refresh();
        return { element: element, refresh: refresh };
    }

    /** A deliberately narrow rule shape: one enabled, positive, literal Genre condition with one name. */
    function isGenreRow(rule) {
        if (!rule || rule.Enabled !== true || !Array.isArray(rule.Conditions) || rule.Conditions.length !== 1) { return false; }
        const c = rule.Conditions[0];
        return !!c && c.Kind === 'Genre' && (c.Negate === false || c.Negate === undefined)
            && (c.IsRegex === false || c.IsRegex === undefined) && Array.isArray(c.Values) && c.Values.length === 1
            && typeof c.Values[0] === 'string' && c.Values[0].trim().length > 0
            && (rule.Match === 'All' || rule.Match === 'Any' || rule.Match === undefined);
    }

    /** Applies genre edits without undoing fresh saved-row order; new rows keep their edited position before surviving saved rows. */
    function mergeGenreRows(before, edited, fresh) {
        function genreKey(rule) {
            return rule.Conditions[0].Values[0].trim().toLowerCase();
        }
        function identity(rule) {
            return rule.Id ? 'id:' + String(rule.Id).toLowerCase() : 'genre:' + genreKey(rule);
        }
        const initialRows = (before || []).filter(isGenreRow);
        const editedRows = (edited || []).filter(isGenreRow);
        const initial = new Map();
        initialRows.forEach(function (rule) { initial.set(identity(rule), rule); });
        const wanted = new Set(editedRows.map(identity));
        // Compare only surviving original rows: adding/removing a row is not a request to reorder the others.
        const originalOrder = initialRows.map(identity).filter(function (id) { return wanted.has(id); });
        const editedOrder = editedRows.map(identity).filter(function (id) { return initial.has(id); });
        const orderEdited = originalOrder.some(function (id, i) { return id !== editedOrder[i]; });
        const stored = new Map();
        (fresh || []).filter(isGenreRow).forEach(function (rule) { stored.set(identity(rule), rule); });
        const desired = [];
        const additions = [];
        editedRows.forEach(function (rule) {
            const id = identity(rule);
            const was = initial.get(id);
            if (!was) {
                additions.push(rule);
                return;
            }
            const target = stored.get(id);
            if (!target) { return; } // A concurrent removal is kept.
            TABLE_FIELDS.forEach(function (field) {
                const oldValue = was.Settings && was.Settings[field];
                const newValue = rule.Settings && rule.Settings[field];
                if (JSON.stringify(oldValue) !== JSON.stringify(newValue)) {
                    target.Settings = target.Settings || {};
                    if (newValue === undefined) { delete target.Settings[field]; }
                    else { target.Settings[field] = deepCopy(newValue); }
                }
            });
            desired.push(target);
        });
        let out = (fresh || []).filter(function (rule) {
            return !isGenreRow(rule) || !initial.has(identity(rule)) || wanted.has(identity(rule));
        });
        if (orderEdited) {
            let at = 0;
            out = out.map(function (rule) {
                return isGenreRow(rule) && initial.has(identity(rule)) ? desired[at++] : rule;
            });
        }
        const genres = new Set(out.filter(isGenreRow).map(genreKey));
        additions.forEach(function (rule) {
            const genre = genreKey(rule);
            // Two admins may add the same genre before either sees the other's row.
            // The fresh row wins the entire addition conflict: retain its id, choices, fields and position unchanged.
            if (!String(rule.Id || '').trim() && genres.has(genre)) { return; }
            // Add appends by default. Moving a new row up gives it a following saved-row anchor.
            // Insert before the next surviving anchor in edited order, leaving the fresh saved rows in their current order.
            const next = editedRows.slice(editedRows.indexOf(rule) + 1).find(function (following) {
                const id = identity(following);
                return initial.has(id) && out.indexOf(stored.get(id)) >= 0;
            });
            const at = next ? out.indexOf(stored.get(identity(next))) : out.length;
            out.splice(at, 0, deepCopy(rule));
            genres.add(genre);
        });
        return out;
    }

    /**
     * Genre rows edit settings.SmartRules in place, using tableChoice. No network writes.
     * options: { settings, t, languages, uiLanguage, audience, mine/reads (arrays or live getters),
     * loadGenres() -> /Genres response (filtered to the signed-in viewer by the caller), onChange() }.
     * Only structural edits draw rows again; changing either dropdown preserves every control node.
     */
    function genreRows(container, options) {
        const o = options || {};
        const t = o.t;
        let catalogue = null;
        let loading = false;
        const snapshots = new Map(); // rule object -> original audio/subtitle columns, retained across structural edits
        const controls = [];
        const tbody = h('tbody');
        const list = h('table', { class: 'bfui-table' },
            h('thead', null, h('tr', null,
                h('th', { scope: 'col', text: tr(t, 'ui.genres.title') }),
                h('th', { scope: 'col', text: tr(t, 'ui.table.audio') }),
                h('th', { scope: 'col', text: tr(t, 'ui.table.subtitles') }),
                h('th', { scope: 'col' }, h('span', { class: 'bfui-sr', text: tr(t, 'ui.remove') })))), tbody);
        const empty = h('p', { class: 'bfui-help', text: tr(t, 'ui.genres.empty') });
        const message = h('p', { class: 'bfui-help', role: 'status', hidden: true });
        const error = h('p', { class: 'bfui-field-error', role: 'alert', hidden: true });
        const picker = h('select', { class: 'bfui-select', 'aria-label': tr(t, 'ui.genres.choose') });
        const add = h('button', { type: 'button', class: 'bfui-btn', text: tr(t, 'ui.genres.add'), onclick: openPicker });
        const confirm = h('button', { type: 'button', class: 'bfui-btn', text: tr(t, 'ui.genres.add'), disabled: true, onclick: addRow });
        const retry = h('button', { type: 'button', class: 'bfui-btn', text: tr(t, 'ui.genres.retry'), hidden: true, onclick: openPicker });
        const pickerBox = h('div', { class: 'bfui-genres-picker', hidden: true }, picker, confirm,
            h('button', { type: 'button', class: 'bfui-btn', text: tr(t, 'ui.cancel'), onclick: function () { pickerBox.hidden = true; add.focus(); } }));
        const element = h('section', { class: 'bfui bfui-genres', 'aria-label': tr(t, 'ui.genres.title') },
            h('h3', { text: tr(t, 'ui.genres.title') }),
            h('p', { class: 'bfui-help', text: tr(t, 'ui.genres.firstMatch') }), list, empty,
            add, pickerBox, message, error, retry);
        picker.addEventListener('change', function () { confirm.disabled = !picker.value; });

        function rules() { return Array.isArray(o.settings.SmartRules) ? o.settings.SmartRules : []; }
        function rows() { return rules().filter(isGenreRow); }
        function genre(rule) { return rule.Conditions[0].Values[0]; }
        function key(name) { return String(name).trim().toLowerCase(); }
        function duplicate(name) { return rows().some(function (r) { return key(genre(r)) === key(name); }); }
        function full() { return rows().length >= 100; }
        function live(name) {
            const value = typeof o[name] === 'function' ? o[name]() : o[name];
            return Array.isArray(value) ? value : [];
        }
        function notify() { if (o.onChange) { o.onChange(); } }
        function fillPicker() {
            clear(picker);
            picker.appendChild(h('option', { value: '', text: tr(t, 'ui.genres.choose') }));
            (catalogue || []).filter(function (name) { return !duplicate(name); }).forEach(function (name) {
                picker.appendChild(h('option', { value: name, text: name }));
            });
            picker.value = '';
            confirm.disabled = true;
            message.hidden = picker.options.length > 1;
            message.textContent = tr(t, 'ui.genres.none');
        }
        function openPicker() {
            if (loading || full()) { return; }
            error.hidden = true;
            retry.hidden = true;
            if (catalogue !== null) {
                fillPicker();
                pickerBox.hidden = false;
                picker.focus();
                return;
            }
            loading = true;
            add.disabled = true;
            message.hidden = false;
            message.textContent = tr(t, 'common.loading');
            Promise.resolve().then(function () {
                if (typeof o.loadGenres !== 'function') { throw new Error('Missing genre loader'); }
                return o.loadGenres();
            }).then(function (response) {
                const items = Array.isArray(response) ? response : response && response.Items;
                if (!Array.isArray(items)) { throw new Error('Invalid genre response'); }
                const seen = new Set();
                catalogue = items.map(function (item) { return typeof item === 'string' ? item : item && item.Name; })
                    .filter(function (name) {
                        if (typeof name !== 'string' || !name.trim() || seen.has(key(name))) { return false; }
                        seen.add(key(name));
                        return true;
                    }).sort(compareText(uiLanguage(o)));
                loading = false;
                add.disabled = full();
                fillPicker();
                pickerBox.hidden = false;
                if (element.isConnected) { picker.focus(); }
            }).catch(function () {
                loading = false;
                add.disabled = full();
                message.hidden = true;
                error.hidden = false;
                error.textContent = tr(t, 'ui.genres.loadError');
                retry.hidden = false;
            });
        }
        function addRow() {
            const name = picker.value;
            if (!name || full()) { return; }
            if (duplicate(name)) {
                error.textContent = tr(t, 'ui.genres.duplicate');
                error.hidden = false;
                return;
            }
            if (!catalogue || catalogue.indexOf(name) < 0) { return; }
            if (!Array.isArray(o.settings.SmartRules)) { o.settings.SmartRules = []; }
            o.settings.SmartRules.push({
                Id: '', Name: name, Enabled: true, Match: 'All',
                Conditions: [{ Kind: 'Genre', Values: [name], Negate: false, IsRegex: false }], Settings: {}
            });
            pickerBox.hidden = true;
            message.hidden = true;
            error.hidden = true;
            render();
            notify();
            const selects = tbody.querySelectorAll('select');
            if (selects.length) { selects[selects.length - 2].focus(); }
        }
        function move(rule, direction) {
            const visible = rows();
            const next = visible[visible.indexOf(rule) + direction];
            if (!next) { return; }
            const stored = rules();
            const a = stored.indexOf(rule);
            const b = stored.indexOf(next);
            stored[a] = next;
            stored[b] = rule;
            render();
            notify();
            focusRow(rule, direction < 0 ? 'up' : 'down');
        }
        function focusRow(rule, action) {
            const row = tbody.children[rows().indexOf(rule)];
            const target = row && row.querySelector('[data-action="' + action + '"]');
            if (target && !target.disabled) { target.focus(); }
            else if (row) { row.querySelector('select').focus(); }
            else { add.focus(); }
        }
        function takeGenreSnapshot(rule, kind, fields, current) {
            if (!snapshots.has(rule)) { snapshots.set(rule, {}); }
            const saved = snapshots.get(rule);
            if (!saved[kind]) {
                const taken = {};
                fields.forEach(function (field) {
                    if (isFieldSet(rule.Settings, field)) { taken[field] = deepCopy(rule.Settings[field]); }
                });
                saved[kind] = { fields: taken, custom: current === 'custom' };
            }
            return saved[kind];
        }
        function applyGenreCellChange(rule, kind, fields, snapshot, value) {
            // Custom restores just this column's initial fields; other stored settings always survive.
            rule.Settings = rule.Settings || {};
            if (value === 'custom') {
                fields.forEach(function (field) {
                    if (field in snapshot) { rule.Settings[field] = deepCopy(snapshot[field]); }
                    else { delete rule.Settings[field]; }
                });
            } else if (kind === 'audio') {
                writeTableAudio(rule.Settings, value);
            } else {
                writeTableSubtitles(rule.Settings, value);
            }
            notify();
        }
        function buildGenreCell(rule, name, kind) {
            const fields = kind === 'audio' ? TABLE_AUDIO_FIELDS : TABLE_SUBTITLE_FIELDS;
            const current = kind === 'audio' ? tableAudioValue(rule.Settings, live('mine')) : tableSubtitleValue(rule.Settings, live('reads'));
            const saved = takeGenreSnapshot(rule, kind, fields, current);
            const control = tableChoice({
                t: t, kind: kind, audience: o.audience, languages: o.languages || [], uiLanguage: o.uiLanguage,
                mine: live('mine'), reads: live('reads'),
                value: current, custom: saved.custom,
                label: tr(t, kind === 'audio' ? 'ui.table.audioFor' : 'ui.table.subtitlesFor', { name: name }),
                onChange: function (value) { applyGenreCellChange(rule, kind, fields, saved.fields, value); }
            });
            controls.push(control);
            return h('td', { class: 'bfui-table-cell', 'data-label': tr(t, kind === 'audio' ? 'ui.table.audio' : 'ui.table.subtitles') }, control.element);
        }
        function render() {
            clear(tbody);
            controls.length = 0;
            const visible = rows();
            visible.forEach(function (rule, index) {
                const name = genre(rule);
                const cells = ['audio', 'subtitles'].map(function (kind) { return buildGenreCell(rule, name, kind); });
                const actions = h('div', { class: 'bfui-genres-actions' });
                function action(id, text, label, disabled, fn) {
                    actions.appendChild(h('button', {
                        type: 'button', class: 'bfui-btn', text: text, disabled: disabled, 'data-action': id,
                        'aria-label': label + ' · ' + name, onclick: fn
                    }));
                }
                action('up', '↑', tr(t, 'ui.moveUp'), index === 0, function () { move(rule, -1); });
                action('down', '↓', tr(t, 'ui.moveDown'), index === visible.length - 1, function () { move(rule, 1); });
                action('remove', tr(t, 'ui.remove'), tr(t, 'ui.remove'), false, function () {
                    rules().splice(rules().indexOf(rule), 1);
                    snapshots.delete(rule);
                    render();
                    notify();
                    focusRow(rows()[Math.min(index, rows().length - 1)], 'remove');
                });
                tbody.appendChild(h('tr', { class: 'bfui-table-row' },
                    h('th', { scope: 'row', class: 'bfui-table-name', text: name }), cells, h('td', null, actions)));
            });
            list.hidden = !visible.length;
            empty.hidden = visible.length > 0;
            add.disabled = loading || full();
            message.hidden = true;
            if (full()) {
                message.hidden = false;
                message.textContent = tr(t, 'ui.genres.limit');
                pickerBox.hidden = true;
            }
        }
        render();
        if (container) { container.appendChild(element); }
        return {
            element: element,
            refreshLanguages: function () {
                controls.forEach(function (control) { control.setLanguages(live('mine'), live('reads')); });
            }
        };
    }

    // ----- Show and movie overrides -----

    /** An override's item with its year; a season or an episode after its show ("Show · Season 2"). row: an OverrideSummary. */
    function overrideName(row, t) {
        const inShow = !!row.SeriesName && (row.Type === 'Season' || row.Type === 'Episode');
        // An episode has no season or episode number here, so it reads like a season does: "Show · Name".
        return U.describeItem({ Name: row.Name || '', Type: inShow ? 'Season' : '', ProductionYear: row.ProductionYear, SeriesName: row.SeriesName }, t);
    }

    /** The word for an override that is narrower than a show or a movie (a season, an episode, an older collection choice); '' otherwise. */
    function overrideScopeWord(row, t) {
        const scope = String(row.Scope || '');
        if (scope === 'Season') {
            return tr(t, 'titles.scope.season');
        }
        if (scope === 'Title' && row.Type === 'Episode') {
            return tr(t, 'titles.scope.episode');
        }
        return scope === 'Collection' ? tr(t, 'titles.scope.collection') : '';
    }

    /** A table value (not '') as the option reads. w: { t, admin, name(code) }. */
    function tableValueText(w, value) {
        switch (value) {
            case 'mine':
                return tr(w.t, 'ui.table.audioMyLanguages');
            case 'original':
                return tr(w.t, 'ui.table.audioOriginal');
            case 'video':
                return tr(w.t, 'ui.table.videoDefault');
            case 'off':
                return tr(w.t, 'ui.table.off');
            case 'smart':
                return tr(w.t, w.admin ? 'ui.table.admin.smart' : 'ui.table.smart');
            case 'signs':
                return tr(w.t, 'ui.table.signs');
            case 'custom':
                return tr(w.t, 'ui.table.custom');
            default:
                return String(value).indexOf('lang:') === 0 ? w.name(String(value).slice(5)) : '';
        }
    }

    /** A remembered track in words: its language, and "commentary", "audio description", "signs and songs" or "SDH" when it is one. */
    function rememberedTrackText(w, track, kind) {
        const code = track && (track.Variety || track.Language);
        const language = code ? w.name(code) : tr(w.t, 'titles.summary.unknownLanguage');
        const word = String((track && track.Kind) || '').toLowerCase();
        if (kind === 'audio') {
            if (word === 'commentary') {
                return tr(w.t, 'titles.summary.commentary', { language: language });
            }
            return word === 'ad' ? tr(w.t, 'titles.summary.audioDescription', { language: language }) : language;
        }
        if (word === 'partial') {
            return tr(w.t, 'titles.summary.subtitlesPartial', { languages: language });
        }
        return word === 'sdh' ? tr(w.t, 'titles.summary.subtitlesSdh', { languages: language }) : language;
    }

    /**
     * What an override sets for one column, in the table's words: { text, set }. The override's own settings come first (through
     * tableAudioValue / tableSubtitleValue), then a remembered track change; a column neither sets reads "Library's choice" (set false).
     */
    function overrideColumn(w, row, kind) {
        const settings = row.Settings || {};
        const value = kind === 'audio' ? tableAudioValue(settings, w.understood) : tableSubtitleValue(settings, w.reads);
        if (value) {
            return { text: tableValueText(w, value), set: true };
        }
        const manual = row.Manual || null;
        if (manual && kind === 'audio' && manual.Audio) {
            return { text: rememberedTrackText(w, manual.Audio, 'audio'), set: true };
        }
        if (manual && kind === 'subtitles' && manual.SubtitlesOff) {
            return { text: tr(w.t, 'ui.table.off'), set: true };
        }
        if (manual && kind === 'subtitles' && manual.Subtitle) {
            return { text: rememberedTrackText(w, manual.Subtitle, 'subtitles'), set: true };
        }
        return { text: tr(w.t, 'overrides.notSet'), set: false };
    }

    /** The language codes the remembered track changes of some overrides name. */
    function rememberedCodes(rows) {
        const out = [];
        rows.forEach(function (row) {
            [row.Manual && row.Manual.Audio, row.Manual && row.Manual.Subtitle].forEach(function (track) {
                const code = track && (track.Variety || track.Language);
                if (code) {
                    out.push(code);
                }
            });
        });
        return out;
    }

    /**
     * overridesActions(options): the section glue around overridesTable, shared by the person page and the admin People editor. The page
     * keeps its requests, its copy of the list and its repainting; this keeps the order of the steps and the stale-answer guard.
     * options: { load() → Promise (the list), loaded(rows) (an array), failed(error) (optional), beforeReload() (optional),
     *   beforeRemove() (optional), remove(row) → Promise (DELETE one; refuse a row without a real id by rejecting), removed(row),
     *   removeAll() → Promise, removedAll() }.
     * Returns { reload(), remove(row), removeAll() }:
     * - reload() asks for the list again; only the answer to the latest call is used (Save doesn't wait for its reload, so a removal right
     *   after it can overlap: an earlier answer arriving later is stale). It never rejects for a failed request (failed(error) is told).
     * - remove(row) treats an override already gone (404, removed meanwhile) as removed; then removed(row) and reload().
     * - removeAll() then removedAll() and reload(). A failed DELETE rejects before either.
     */
    function overridesActions(options) {
        const o = options;
        let revision = 0;

        function reload() {
            if (o.beforeReload) { o.beforeReload(); }
            const token = ++revision;
            return Promise.resolve(o.load()).then(function (list) {
                if (token !== revision) { return; }
                o.loaded(Array.isArray(list) ? list : []);
            }, function (err) {
                if (token !== revision) { return; }
                if (o.failed) { o.failed(err); }
            });
        }

        function remove(row) {
            if (o.beforeRemove) { o.beforeRemove(); }
            return Promise.resolve(o.remove(row)).then(null, function (err) {
                if (err && err.status === 404) {
                    return null;
                }
                throw err;
            }).then(function () {
                o.removed(row);
                return reload();
            });
        }

        function removeAll() {
            if (o.beforeRemove) { o.beforeRemove(); }
            return Promise.resolve(o.removeAll()).then(function () {
                o.removedAll();
                return reload();
            });
        }

        return { reload: reload, remove: remove, removeAll: removeAll };
    }

    /**
     * overridesTable(container, options): a person's show and movie overrides as a table, for the person page and the admin
     * People editor: Show or movie | Library | Audio | Subtitles | Remove, sorted by library then name (a show's seasons after the show; rows
     * in no library last).
     * - The first column is the item's name with its year, and for a season or an episode its scope ("Show · Season 2 · For this season");
     *   a remembered track change adds a second line, "Remembered from a track change".
     * - Audio and Subtitles are worded like the "Audio and subtitles" table ("Japanese", "Off", "Video default", "Custom", …); a column the
     *   override doesn't set reads "Library's choice", unless only a remembered track change sets it, which shows that track's language.
     * - Each row has a Remove button (aria-label "Remove the override for <name>"). It calls onRemove(row) and, when that resolves, takes the
     *   row out and moves focus to the next row's Remove (else the previous one's, else the section's heading button). A row whose ItemId
     *   isn't 32 hex digits (after the dashes are dropped) gets a disabled Remove and never reaches onRemove. Bulk removal uses its own
     *   explicit action.
     * - "Remove all show and movie overrides" (a danger button, shown while there is a row) asks first, then calls onRemoveAll().
     * - With no row the table gives way to a line saying so, and the section stays.
     * - It stacks like the other tables on a narrow screen.
     * options: { t, rows (OverrideSummary[]: ItemId, Scope, Name, Type, ProductionYear, SeriesName, LibraryName, Settings, Manual),
     *   languages (GET Languages), uiLanguage, mine ([codes]: My languages) and reads ([codes]: Languages for subtitles) for the table's words
     *   (each an array, or a function returning one so it can follow unsaved edits), audience ('person', the default, or 'admin'),
     *   onRemove(row) → Promise, onRemoveAll() → Promise (a rejection leaves the rows as they are and goes to onError(error) when given),
     *   confirmText (the confirmation's message; the default is overrides.removeAll.confirmText) }.
     * Returns { element, refresh(rows) } (without rows, refresh draws the same rows again, e.g. after My languages changed).
     */
    function overridesTable(container, options) {
        const o = Object.assign({ rows: [], languages: [], mine: [], reads: [], audience: 'person', onRemove: null, onRemoveAll: null, onError: null, confirmText: '' }, options);
        const t = o.t;
        const lang = { languages: o.languages, uiLanguage: o.uiLanguage || (t && t.language), t: t };
        const compare = compareText(uiLanguage(lang));
        const element = h('div', { class: 'bfui bfui-overrides' });
        const buttons = new Map(); // row key → that row's Remove button
        let removeAllButton = null;
        let list = Array.isArray(o.rows) ? o.rows.slice() : [];
        let shown = []; // the keys of the rows that have a working Remove, in the order they are drawn
        let busy = false;
        let fresh = 0; // counts refresh(rows) calls: rows a callback has just brought up to date aren't emptied again

        function rowKey(row) {
            return compactId(row.ItemId) + '|' + String(row.Scope || '');
        }

        // Only an override with a real id can be removed alone; without one the DELETE would be the route that removes them all.
        function removable(row) {
            return /^[0-9a-f]{32}$/.test(compactId(row.ItemId));
        }

        function codes(source) {
            const value = typeof source === 'function' ? source() : source;
            return Array.isArray(value) ? value : [];
        }

        function fail(error) {
            if (o.onError) {
                o.onError(error);
            }
        }

        // The Remove buttons are off while a removal is on its way, so a second click can't start another.
        function setBusy(on) {
            busy = on;
            buttons.forEach(function (button) { button.disabled = on; });
            if (removeAllButton) {
                removeAllButton.disabled = on;
            }
        }

        // The section the table sits in (its heading button), else the table itself: where focus goes when no row is left to take it.
        function focusSection() {
            const section = element.closest ? element.closest('.bfui-disclosure') : null;
            const heading = section ? section.querySelector('.bfui-disclosure-button') : null;
            if (heading) {
                heading.focus();
            } else {
                element.setAttribute('tabindex', '-1');
                element.focus();
            }
        }

        function render() {
            const active = typeof document !== 'undefined' ? document.activeElement : null;
            let focusKey = null;
            buttons.forEach(function (button, key) {
                if (button === active) {
                    focusKey = key;
                }
            });
            const focusAll = !!removeAllButton && removeAllButton === active;
            clear(element);
            buttons.clear();
            removeAllButton = null;
            shown = [];
            if (!list.length) {
                element.appendChild(h('p', { class: 'bfui-empty bfui-overrides-empty', text: tr(t, 'overrides.empty') }));
                return;
            }
            const mine = codes(o.mine);
            const reads = codes(o.reads);
            const catalogue = tableLanguages(lang, storedCodes(list.map(function (row) { return row.Settings; })).concat(rememberedCodes(list), mine, reads));
            const w = { t: t, admin: o.audience === 'admin', name: catalogueNamer(catalogue, lang), understood: mine, reads: reads };
            const keys = new Set(); // each row gets a key of its own, also rows that share an id or have none
            const entries = list.map(function (row, at) {
                const name = overrideName(row, t);
                const scope = overrideScopeWord(row, t);
                let key = removable(row) ? rowKey(row) : '#' + at;
                if (keys.has(key)) {
                    key += '#' + at;
                }
                keys.add(key);
                return { row: row, key: key, sort: row.SeriesName || row.Name || '', name: name, title: scope ? name + ' · ' + scope : name, library: row.LibraryName || '' };
            }).sort(function (a, b) {
                if (!a.library !== !b.library) {
                    return a.library ? -1 : 1;
                }
                // Within a show, the show's own row (no SeriesName) comes before its seasons and episodes.
                return compare(a.library, b.library) || compare(a.sort, b.sort) || (a.row.SeriesName ? 1 : 0) - (b.row.SeriesName ? 1 : 0)
                    || compare(a.title, b.title) || compare(a.key, b.key);
            });
            const tbody = h('tbody');
            entries.forEach(function (entry) {
                const row = entry.row;
                const can = removable(row);
                const remove = h('button', {
                    type: 'button', class: 'bfui-btn bfui-overrides-remove', text: tr(t, 'common.remove'), disabled: busy || !can,
                    'aria-label': tr(t, 'overrides.removeFor', { name: entry.title }),
                    onclick: function () { removeOne(row, entry.key); }
                });
                const cell = function (kind) {
                    const column = overrideColumn(w, row, kind);
                    return h('td', {
                        class: 'bfui-overrides-cell bfui-overrides-' + kind + (column.set ? '' : ' bfui-overrides-unset'),
                        dataset: { label: tr(t, kind === 'audio' ? 'overrides.col.audio' : 'overrides.col.subtitles') }, text: column.text
                    });
                };
                // A disabled Remove (no usable id) stays out of the focus order and out of setBusy, which would switch it back on.
                if (can) {
                    buttons.set(entry.key, remove);
                    shown.push(entry.key);
                }
                tbody.appendChild(h('tr', { class: 'bfui-overrides-row', dataset: { item: compactId(row.ItemId), scope: String(row.Scope || '') } },
                    h('th', { scope: 'row', class: 'bfui-overrides-name' },
                        h('span', { class: 'bfui-overrides-title', text: entry.title }),
                        row.Manual ? h('span', { class: 'bfui-overrides-note', text: tr(t, 'overrides.remembered') }) : null),
                    h('td', {
                        class: 'bfui-overrides-cell bfui-overrides-library' + (entry.library ? '' : ' bfui-overrides-unset'),
                        dataset: { label: tr(t, 'overrides.col.library') }, text: entry.library || tr(t, 'overrides.noLibrary')
                    }),
                    cell('audio'),
                    cell('subtitles'),
                    h('td', { class: 'bfui-overrides-action' }, remove)));
            });
            removeAllButton = h('button', {
                type: 'button', class: 'bfui-btn bfui-btn-danger bfui-overrides-remove-all', text: tr(t, 'overrides.removeAll'), disabled: busy, onclick: removeAll
            });
            element.appendChild(h('table', { class: 'bfui-table bfui-overrides-table', 'aria-label': tr(t, 'overrides.title') },
                h('thead', null, h('tr', null,
                    h('th', { scope: 'col', text: tr(t, 'overrides.col.item') }),
                    h('th', { scope: 'col', text: tr(t, 'overrides.col.library') }),
                    h('th', { scope: 'col', text: tr(t, 'overrides.col.audio') }),
                    h('th', { scope: 'col', text: tr(t, 'overrides.col.subtitles') }),
                    h('th', { scope: 'col' }, h('span', { class: 'bfui-sr', text: tr(t, 'common.remove') })))),
                tbody));
            element.appendChild(h('div', { class: 'bfui-overrides-actions' }, removeAllButton));
            // A redraw for another reason (new rows, My languages changed) keeps focus on the same button.
            if (focusKey && buttons.get(focusKey)) {
                buttons.get(focusKey).focus();
            } else if (focusAll) {
                removeAllButton.focus();
            }
        }

        async function removeOne(row, key) {
            if (busy || !removable(row)) {
                return;
            }
            const at = shown.indexOf(key);
            const neighbour = shown[at + 1] || shown[at - 1] || null;
            setBusy(true);
            let done = false;
            try {
                await o.onRemove(row);
                done = true;
            } catch (e) {
                fail(e);
            }
            if (!done) {
                setBusy(false);
                // The button was disabled during the request, which drops focus; put it back where the person was.
                const again = buttons.get(key);
                if (again) {
                    again.focus();
                }
                return;
            }
            busy = false;
            const gone = rowKey(row);
            list = list.filter(function (each) { return !removable(each) || rowKey(each) !== gone; });
            render();
            const next = neighbour ? buttons.get(neighbour) : null;
            if (next) {
                next.focus();
            } else {
                focusSection();
            }
        }

        async function removeAll() {
            if (busy) {
                return;
            }
            const ok = await U.confirmDialog({
                t: t, title: tr(t, 'overrides.removeAll.confirmTitle'), message: o.confirmText || tr(t, 'overrides.removeAll.confirmText'),
                okText: tr(t, 'common.remove'), danger: true
            });
            if (!ok) {
                return;
            }
            const seen = fresh;
            setBusy(true);
            let done = false;
            try {
                await o.onRemoveAll();
                done = true;
            } catch (e) {
                fail(e);
            }
            if (!done) {
                setBusy(false);
                // The button was disabled during the request, which drops focus; put it back where the person was.
                if (removeAllButton) {
                    removeAllButton.focus();
                }
                return;
            }
            busy = false;
            if (fresh === seen) {
                list = [];
            }
            render();
            focusSection();
        }

        render();
        if (container) {
            container.appendChild(element);
        }
        return {
            element: element,
            refresh: function (rows) {
                if (rows !== undefined) {
                    list = Array.isArray(rows) ? rows.slice() : [];
                    fresh++;
                }
                render();
            }
        };
    }

    U.compactId = compactId;
    U.compareText = compareText;
    U.tableLanguages = tableLanguages;
    U.tableAudioValue = tableAudioValue;
    U.tableSubtitleValue = tableSubtitleValue;
    U.writeTableAudio = writeTableAudio;
    U.writeTableSubtitles = writeTableSubtitles;
    U.automaticPerLibrary = automaticPerLibrary;
    U.libraryTable = libraryTable;
    U.tableChoice = tableChoice;
    U.choiceStatus = choiceStatus;
    U.isGenreRow = isGenreRow;
    U.mergeGenreRows = mergeGenreRows;
    U.genreRows = genreRows;
    U.overridesActions = overridesActions;
    U.overridesTable = overridesTable;
})(typeof window !== 'undefined' ? window : this);
