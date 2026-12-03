/* Babelfin admin page (Dashboard > Plugins > Babelfin). Loaded by Configuration/configPage.html inside Jellyfin's
   dashboard, where ApiClient and Dashboard exist. window.BabelfinUI (Assets/ui.js) supplies the language lists and pickers, the "Audio and
   subtitles" table with its two modes (Defaults for everyone, a person's editor) and its value readers, the collapsible groups, the item
   search, dialogs and toasts. Every string comes from Assets/i18n-admin/<lang>.json; the ui.js pieces (and the few shared words such as
   "My languages") also read Assets/i18n/<lang>.json.
   Visible: the header, Defaults for everyone and People (Name, Audio, Subtitles, Edit, from GET Admin/Users). Collapsed: Advanced (Apps,
   New users, Track recognition, then "Restore defaults"), Troubleshooting (Check a title, Activity) and Back up and restore, each group
   collapsible on its own. Dropdowns outside the table list plain options: the stored value is selected, else the shipped value from
   GET Admin/Defaults; picking the shipped value clears a field that may be left unset.
   Server settings are saved by one Save bar: it reads Babelfin/Admin/Settings fresh, applies only the fields changed on this page and PUTs
   the result with explicit field intent, so the server merges the edits under its lock and keeps hidden settings. A person's settings are
   saved from their editor through Babelfin/Admin/Users/{id}/Settings?keepOverrides=true. The editor also lists the person's show and movie
   overrides (GET Babelfin/Admin/Users/{id}/Overrides) with a Remove per row and Remove all, which act at once.
   Nothing is saved on load. */
(function () {
    'use strict';

    if (window.BabelfinDashboard) {
        delete window._bfDash;
        return;
    }

    const REQUIRED_DASH = ['api', 'current', 'paintSaveBar', 'button', 'dropdown', 'renderSettings', 'renderPeople', 'renderAdvanced', 'renderTools', 'renderBackup'];
    function isCompleteDash(dash) {
        return Boolean(dash) && typeof dash === 'object' && REQUIRED_DASH.every(function (key) { return dash[key] !== undefined; });
    }

    const D = window._bfDash;
    if (!isCompleteDash(D)) {
        delete window._bfDash;
        return;
    }
    const FOLD_KEY = D.FOLD_KEY;
    const t = D.t;
    const uiLocale = D.uiLocale;
    const identityT = D.identityT;
    const combineT = D.combineT;
    const h = D.h;
    const append = D.append;
    const clear = D.clear;
    const q = D.q;
    const confirmAsync = D.confirmAsync;
    const busy = D.busy;
    const readStore = D.readStore;
    const writeStore = D.writeStore;
    const api = D.api;
    const clearProblem = D.clearProblem;
    const current = D.current;
    const languages = D.languages;
    const shippedSettings = D.shippedSettings;
    const track = D.track;
    const paintSaveBar = D.paintSaveBar;
    const savePage = D.savePage;
    const discardPage = D.discardPage;
    const renderSettings = D.renderSettings;
    const renderPeople = D.renderPeople;
    const renderAdvanced = D.renderAdvanced;
    const renderTools = D.renderTools;
    const renderBackup = D.renderBackup;

    // Without the Navigation API: how long a step back to this page may take before the question is asked where the browser is, and how
    // many such steps one leave may take.
    const ROLLBACK_WAIT_MS = 1500;
    const ROLLBACK_STEPS = 3;

    const FOLDS = { advanced: renderAdvanced, tools: renderTools, backup: renderBackup };

    function onFold(details) {
        const name = details.getAttribute('data-fold');
        writeStore(FOLD_KEY + name, details.open ? '1' : '0');
        if (details.open && !D.S.rendered[name] && FOLDS[name]) {
            FOLDS[name]();
        }
    }

    function translatePage(page) {
        page.querySelectorAll('[data-i18n]').forEach(function (node) {
            const key = node.getAttribute('data-i18n');
            if (D.S.t.has(key)) {
                node.textContent = t(key);
            }
        });
    }

    function baseUrl() {
        return ApiClient.getUrl('Babelfin').replace(/\/Babelfin$/i, '');
    }

    /** Every temporary page handler has a matching detach; cached pages can be shown again. */
    function listen(state, target, name, handler, capture) {
        target.addEventListener(name, handler, capture);
        let attached = true;
        const detach = function () {
            if (attached) { target.removeEventListener(name, handler, capture); attached = false; }
        };
        state.cleanups.push(detach);
        return detach;
    }

    function hasChanges(state) {
        return current(state) && (Object.keys(state.pending).length > 0 || !!(state.person && state.person.dirty));
    }

    function confirmLeave(state) {
        if (!hasChanges(state)) { return Promise.resolve(true); }
        if (state.leaving) { return state.leaving; }
        state.leaving = confirmAsync(state.uiT('app.discardConfirm.text'), {
            title: state.uiT('app.discardConfirm.title'), okText: state.uiT('app.discard'), danger: true
        }).then(function (ok) {
            state.leaving = null;
            if (!current(state)) { return false; }
            if (ok) {
                state.pending = {};
                if (state.person) { state.person.dirty = false; }
                paintSaveBar();
            }
            return ok;
        });
        return state.leaving;
    }

    // All route sources share one decision and retain the first requested destination.
    function requestLeave(state, resume, ready) {
        if (state.routePending) { return state.routePending; }
        state.routePending = Promise.resolve(ready).then(function () {
            return current(state) ? confirmLeave(state) : false;
        }).then(function (ok) {
            // A second native event may be rolling back while the existing modal is answered.
            return Promise.resolve(state.restoreWait).then(function () {
                if (ok && current(state)) { return resume(); }
            });
        }).then(function (value) {
            state.routePending = null;
            return value;
        }, function (error) {
            state.routePending = null;
            throw error;
        });
        return state.routePending;
    }

    /**
     * Without the Navigation API a leave is seen only once the browser has moved (popstate, hashchange). The move is kept from the host
     * router, the browser is stepped back to this page's entry, and then the question is asked; Discard goes on to where the person was
     * headed. This page's entry is known by its URL plus Jellyfin's history.state idx (its whole state when the router never stamped one);
     * history.length is not used, since it stops growing at the browser's entry cap and when a new entry prunes forward ones. An entry
     * without state is a new one on top of the last one seen (a bookmark, a typed URL, location.hash =). Every step back is checked: the
     * first popstate after it is where it landed, at most ROLLBACK_STEPS are taken, and when no step can be planned, or one hasn't landed
     * after ROLLBACK_WAIT_MS, the question is asked where the browser is (Cancel then puts this page's entry back on top). Navigation is never
     * left blocked.
     */
    function guardLegacyHistory(state) {
        const history = window.history, location = window.location;
        if (!history || !location || typeof history.go !== 'function') { return; }
        const originalGo = history.go;
        function indexOf(value) {
            const index = value && value.idx;
            return typeof index === 'number' && isFinite(index) ? index : null;
        }
        function signature(value) {
            try { return JSON.stringify(value === undefined ? null : value); } catch (e) { return null; }
        }
        const anchor = { url: location.href, index: indexOf(history.state), state: history.state, signature: signature(history.state) };
        let observedIndex = anchor.index, observedURL = anchor.url, pending = null, timer = null, watchdog = null, resolveRestore = null;
        let returning = false, steps = 0, hostLeft = false;
        function atAnchor() {
            if (location.href !== anchor.url) { return false; }
            return anchor.index !== null ? indexOf(history.state) === anchor.index : signature(history.state) === anchor.signature;
        }
        function entryIndex() {
            const stored = indexOf(history.state);
            if (stored !== null) { return stored; }
            if (atAnchor()) { return anchor.index; }
            return location.href === observedURL ? observedIndex : null;
        }
        function suppress(event) { event.preventDefault(); event.stopImmediatePropagation(); }
        function stopWatchdog() {
            if (watchdog !== null) { clearTimeout(watchdog); watchdog = null; }
        }
        function settleRestore() {
            if (resolveRestore) { const resolve = resolveRestore; resolveRestore = null; resolve(); }
        }
        // Back on this page's entry: the question can be asked here.
        function restored() {
            observedIndex = anchor.index;
            observedURL = anchor.url;
            returning = false;
            stopWatchdog();
            if (pending) { pending.unrestored = false; }
            settleRestore();
        }
        // Not back, and no step can get there: the question is asked where the browser is.
        function failOpen() {
            if (timer !== null) { clearTimeout(timer); timer = null; }
            returning = false;
            stopWatchdog();
            if (pending) { pending.unrestored = true; }
            settleRestore();
        }
        function stepBack(index) {
            const delta = anchor.index === null || index === null ? 0 : anchor.index - index;
            // go(0) would reload the page (an idx equal to this page's at another URL): there is no step to take.
            if (!delta || steps >= ROLLBACK_STEPS) { failOpen(); return; }
            steps++;
            returning = true;
            stopWatchdog();
            watchdog = setTimeout(function () {
                watchdog = null;
                if (returning) { failOpen(); }
            }, ROLLBACK_WAIT_MS);
            try {
                originalGo.call(history, delta);
            } catch (e) {
                failOpen();
            }
        }
        function restore() {
            if (!resolveRestore) {
                steps = 0;
                state.restoreWait = new Promise(function (resolve) { resolveRestore = resolve; });
            }
            if (timer !== null || returning) { return; }
            timer = setTimeout(function () {
                timer = null;
                if (!current(state) || !pending || atAnchor()) { restored(); return; }
                stepBack(entryIndex());
            }, 0);
        }
        function createLegacyPopstateEvent() {
            try { return document.createEvent('Event'); } catch (e) { return null; }
        }
        // A popstate of the entry the browser is on, as the browser sends one, so the host router follows it.
        function replay() {
            if (typeof window.dispatchEvent !== 'function') { return; }
            let event;
            try {
                event = typeof PopStateEvent === 'function' ? new PopStateEvent('popstate', { state: history.state }) : new Event('popstate');
            } catch (e) {
                event = createLegacyPopstateEvent();
                if (!event) { return; }
                event.initEvent('popstate', false, false);
            }
            try {
                window.dispatchEvent(event);
            } catch (e) {
                // the host's own listener failed
            }
        }
        function handleReturningPopstate(event, popped) {
            // A step back is under way: the host sees none of it, and the first popstate is where it landed.
            suppress(event);
            if (!popped) { return; }
            returning = false;
            stopWatchdog();
            if (!current(state) || !pending || atAnchor()) { restored(); return; }
            const landed = indexOf(history.state);
            if (landed === null) { failOpen(); return; }
            observedIndex = landed;
            observedURL = location.href;
            stepBack(landed);
        }
        function onHistory(event) {
            const popped = event.type === 'popstate';
            // Hash events carry the actual first URL even if several setters ran before their tasks were delivered.
            if (!popped && pending && pending.kind === 'hash' && !pending.hashSeen && event.newURL && event.newURL !== anchor.url) {
                pending.url = event.newURL;
                pending.hashSeen = true;
            }
            if (returning) {
                handleReturningPopstate(event, popped);
                return;
            }
            // A move that stays on this URL doesn't leave the page (Jellyfin's dialogs push and pop such entries), as with the Navigation API.
            if (!pending && location.href === anchor.url) { return; }
            if (!hasChanges(state) && !pending) { return; }
            suppress(event);
            if (atAnchor()) { restored(); return; }
            if ((!popped && event.newURL && event.newURL !== location.href) || (pending && pending.unrestored)) { return; }
            let targetIndex = entryIndex(), kind = 'traverse';
            if (targetIndex === null) {
                // An entry without state is a new one on top of the last one seen. Without an idx on this page's entry there is nothing to
                // step from: the question is asked where the browser is.
                targetIndex = anchor.index === null ? null : observedIndex + 1;
                kind = 'hash';
            }
            observedIndex = targetIndex;
            observedURL = location.href;
            if (pending) {
                restore();
                return;
            }
            const destination = pending = { url: location.href, index: targetIndex, kind: kind, hashSeen: !popped, unrestored: false };
            let left = false;
            const settled = function () {
                if (pending === destination) { pending = null; }
                // Cancel while the browser stayed on the destination: this page's entry goes back on top (and the host router, which
                // already followed the move, is told so).
                if (!left && current(state) && hasChanges(state) && location.href !== anchor.url) {
                    try {
                        history.pushState(anchor.state, '', anchor.url);
                    } catch (e) {
                        // the browser stays where it is; the draft is kept all the same
                    }
                    if (hostLeft && location.href === anchor.url) { replay(); }
                }
                hostLeft = false;
            };
            restore();
            requestLeave(state, function () {
                left = true;
                pending = null;
                if (timer !== null) { clearTimeout(timer); timer = null; }
                stopWatchdog();
                returning = false;
                const delta = destination.index === null || anchor.index === null ? 0 : destination.index - anchor.index;
                if (destination.unrestored) {
                    if (location.href !== destination.url) { location.href = destination.url; } else { replay(); }
                } else if (destination.kind === 'hash' || !delta) {
                    location.href = destination.url;
                } else {
                    originalGo.call(history, delta);
                }
            }, state.restoreWait).then(settled, settled);
        }
        // Window-target listeners may run after an older host listener. Hold its pagehide until rollback/confirmation.
        state.legacyLeave = function () {
            if (!hasChanges(state)) { return false; }
            hostLeft = true;
            if (location.href !== anchor.url && !pending) {
                onHistory({ type: 'popstate', preventDefault: function () {}, stopImmediatePropagation: function () {} });
            }
            return true;
        };
        state.legacyReenter = function (page) {
            if (!hasChanges(state) || location.href !== anchor.url) { return false; }
            if (state.page !== page) {
                // Jellyfin may rebuild the configuration view during rollback. Keep the live controls and their draft closures.
                const previous = state.page;
                clear(page);
                while (previous.firstChild) { page.appendChild(previous.firstChild); }
                state.page = page;
                page.setAttribute('data-bf-wired', '1');
                state.cleanups.push(function () { page.removeAttribute('data-bf-wired'); });
            }
            return true;
        };
        // history.back, forward and go need no wrapper: they end in the same popstate (and Jellyfin's own Back goes through Emby.Page.back).
        listen(state, window, 'popstate', onHistory, true);
        listen(state, window, 'hashchange', onHistory, true);
        state.cleanups.push(function () {
            if (timer !== null) { clearTimeout(timer); timer = null; }
            stopWatchdog();
            pending = null;
            returning = false;
            hostLeft = false;
            state.legacyLeave = null;
            state.legacyReenter = null;
            restored();
        });
    }

    function parseUrl(href, base) {
        try { return new URL(href, base); } catch (e) { return null; }
    }

    function guardNavigation(state) {
        listen(state, window, 'beforeunload', function (event) {
            if (hasChanges(state)) { event.preventDefault(); event.returnValue = ''; }
        });
        // Jellyfin's delegated sidebar click may destroy the view before Navigation API fires. Stop it in capture, then replay only on Discard.
        listen(state, document, 'click', function (event) {
            if (!hasChanges(state) || event.defaultPrevented || (event.button !== undefined && event.button !== 0)
                || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) { return; }
            let link = event.target;
            while (link && link !== document && !(link.tagName && link.tagName.toLowerCase() === 'a')) { link = link.parentNode; }
            if (!link || link === document || link.hasAttribute('download') || (link.getAttribute('target') && link.getAttribute('target') !== '_self')) { return; }
            const href = link.getAttribute('href');
            if (!href || href === '#' || !window.location) { return; }
            const currentURL = parseUrl(window.location.href);
            const destination = currentURL ? parseUrl(href, currentURL.href) : null;
            if (!destination || destination.origin !== currentURL.origin || destination.href === currentURL.href
                || (href.charAt(0) === '#' && href.indexOf('#/') !== 0)) { return; }
            event.preventDefault();
            event.stopImmediatePropagation();
            const backdrop = document.querySelector('.mdl-layout__obfuscator.is-visible, .MuiDrawer-root .MuiBackdrop-root, .mainDrawer-background, .drawerBackdrop');
            if (backdrop) { backdrop.click(); }
            requestLeave(state, function () { link.click(); });
        }, true);
        // Jellyfin exposes some router actions through Emby.Page; guard callers that don't dispatch a link click too.
        const router = window.Emby && window.Emby.Page;
        if (router) {
            ['show', 'back'].forEach(function (name) {
                const original = router[name];
                if (typeof original !== 'function') { return; }
                const wrapped = function () {
                    const receiver = this, args = arguments;
                    if (!hasChanges(state)) { return original.apply(receiver, args); }
                    return requestLeave(state, function () { return original.apply(receiver, args); });
                };
                router[name] = wrapped;
                state.cleanups.push(function () { if (router[name] === wrapped) { router[name] = original; } });
            });
        }
        // Browser history traversal does not call Emby.Page.back; Navigation API can cancel it before the host router sees it.
        // A navigation that stays on this URL does not leave the page (Jellyfin's dialogs push and pop such entries as they open and
        // close; a reload is still asked about by beforeunload), so it goes ahead.
        function staysHere(destination) {
            if (!destination || !destination.url || !window.location) { return false; }
            try { return new URL(destination.url, window.location.href).href === new URL(window.location.href).href; }
            catch (error) { return false; }
        }
        const navigation = window.navigation;
        if (navigation && navigation.addEventListener) {
            listen(state, navigation, 'navigate', function (event) {
                if (!event.cancelable || !hasChanges(state) || event.downloadRequest != null || staysHere(event.destination)) { return; }
                event.preventDefault();
                requestLeave(state, function () {
                    if (event.navigationType === 'traverse') { navigation.traverseTo(event.destination.key); }
                    else { navigation.navigate(event.destination.url, { history: event.navigationType === 'replace' ? 'replace' : 'push' }); }
                });
            });
        } else {
            guardLegacyHistory(state);
        }
    }

    function wire(page) {
        if (page.getAttribute('data-bf-wired') === '1') {
            return;
        }
        page.setAttribute('data-bf-wired', '1');
        const state = D.S;
        state.cleanups.push(function () { page.removeAttribute('data-bf-wired'); });
        const enabled = page.querySelector('#bfEnabled');
        listen(state, enabled, 'change', function () {
            if (!current(state)) {
                return;
            }
            const v = enabled.checked;
            track('Enabled', D.S.enabledInitial, v, function (fresh) { fresh.Enabled = v; });
        });
        listen(state, page.querySelector('#bfSave'), 'click', function () {
            if (current(state)) {
                savePage();
            }
        });
        listen(state, page.querySelector('#bfDiscard'), 'click', function () {
            if (current(state)) {
                discardPage();
            }
        });
        page.querySelectorAll('details[data-fold]').forEach(function (details) {
            listen(state, details, 'toggle', function () {
                if (current(state)) {
                    onFold(details);
                }
            });
        });
    }

    function show(page, options) {
        if (D.S && D.S.legacyReenter && D.S.legacyReenter(page)) { return; }
        if (D.S && D.S.page === page && D.S.shown) {
            return;
        }
        hide();
        D.S = {
            page: page,
            shown: true,
            cache: {},
            pending: {},
            claims: [],
            rendered: {},
            timers: {},
            status: options && options.status,
            config: null,
            t: identityT(),
            uiT: identityT(),
            lang: 'en',
            languageList: [],
            userList: [],
            shipped: null,
            restorers: [],
            appsReady: null,
            person: null,
            cleanups: [],
            revision: 0,
            saving: false
        };
        const state = D.S;
        guardNavigation(state);
        q('#bfEnabled').disabled = true;
        // A cached page may retain a disabled Save button after an abandoned save.
        busy(q('#bfSave'), false);
        clearProblem(q('#bfSaveError'));
        paintSaveBar();
        Dashboard.showLoadingMsg();
        const lang = window.BabelfinI18n ? window.BabelfinI18n.detectLanguage(ApiClient.getCurrentUserId()) : (navigator.language || 'en');
        const version = state.status && (state.status.version || state.status.Version);
        const loadT = function (folder) {
            return window.BabelfinI18n
                ? window.BabelfinI18n.load(baseUrl(), lang, folder, version).then(null, function () { return null; })
                : Promise.resolve(null);
        };
        // The shipped settings are read up front (a dropdown outside the table selects them when nothing is stored); without them the
        // built-in values stand in and "Restore defaults" asks again when used.
        const shipped = shippedSettings().then(null, function (err) {
            console.warn('[Babelfin] the shipped settings could not be loaded', err);
            return null;
        });
        Promise.all([loadT('i18n-admin'), loadT('i18n'), api.get('Babelfin/Admin/Settings'), languages(), shipped]).then(function (res) {
            if (!current(state)) {
                return;
            }
            D.S.t = res[0] || identityT();
            D.S.uiT = combineT(D.S.t, res[1]);
            D.S.lang = uiLocale(lang, (res[0] && (res[0].served || res[0].language)) || 'en');
            D.S.config = res[2] || {};
            translatePage(page);
            const status = state.status;
            const started = !status || (status.wrapped !== false && status.Wrapped !== false);
            q('#bfNotStarted').classList.toggle('hide', started);
            paintContractProblems(status);
            q('#bfLoadError').classList.add('hide');
            wire(page);
            renderSettings();
            renderPeople();
            page.querySelectorAll('details[data-fold]').forEach(function (details) {
                details.open = readStore(FOLD_KEY + details.getAttribute('data-fold')) === '1';
                if (details.open) {
                    onFold(details);
                }
            });
            Dashboard.hideLoadingMsg();
        }, function (err) {
            if (!current(state)) { return; }
            Dashboard.hideLoadingMsg();
            console.error('[Babelfin] the settings could not be loaded', err);
            q('#bfLoadError').classList.remove('hide');
        });
    }

    /** The Jellyfin names Babelfin relies on that the running server lacks (the status's contractProblems): one English sentence
        each from the server, shown as text. Hidden when there are none, the status is missing or the server is older. */
    function paintContractProblems(status) {
        const box = q('#bfContractProblems');
        const list = q('#bfContractProblemList');
        if (!box || !list) {
            return;
        }
        const raw = status && (status.contractProblems || status.ContractProblems);
        const problems = Array.isArray(raw) ? raw.filter(function (p) { return typeof p === 'string' && p.length; }) : [];
        append(clear(list), problems.map(function (p) { return h('li', { text: p }); }));
        box.classList.toggle('hide', !problems.length);
    }

    function hide(page) {
        if (!D.S || (page && D.S.page !== page)) {
            return;
        }
        // A host pagehide belongs to that view; an explicit hide() still tears down every owned handler.
        if (page && D.S.legacyLeave && D.S.legacyLeave()) { return; }
        if (D.S.timers.check) {
            clearTimeout(D.S.timers.check);
            D.S.timers.check = null;
        }
        D.S.shown = false;
        if (D.S.check) { D.S.check.seq++; }
        D.S.cleanups.splice(0).forEach(function (detach) { detach(); });
    }

    Object.assign(D, {
        FOLDS: FOLDS,
        onFold: onFold,
        translatePage: translatePage,
        baseUrl: baseUrl,
        listen: listen,
        hasChanges: hasChanges,
        confirmLeave: confirmLeave,
        requestLeave: requestLeave,
        guardLegacyHistory: guardLegacyHistory,
        parseUrl: parseUrl,
        guardNavigation: guardNavigation,
        wire: wire,
        show: show,
        paintContractProblems: paintContractProblems,
        hide: hide
    });

    Object.defineProperty(window, 'BabelfinDashboard', {
        configurable: true,
        value: {
            show: function (page, options) { show(page, options); },
            hide: function (page) { hide(page); }
        }
    });

    delete window._bfDash;
})();
