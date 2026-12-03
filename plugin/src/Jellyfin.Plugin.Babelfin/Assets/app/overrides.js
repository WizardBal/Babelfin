/* Babelfin person settings module. ES2017 classic script. */
(function () {
    'use strict';

    const A = window._bfApp;

    const UI = A.UI;
    const h = A.h;
    const state = A.state;
    const api = A.api;
    const compactId = A.compactId;
    const ctx = A.ctx;
    function t(key, values) {
        return A.t(key, values);
    }

    const GROUP_KEY = A.GROUP_KEY;
    const languageNames = A.languageNames;
    const errorLine = A.errorLine;

    // ----- Names of stored titles (burned-in subtitles) -----

    function displayName(itemId, fallback) {
        return state.itemNames.get(compactId(itemId)) || fallback || '';
    }

    function scopePhrase(scope, itemId) {
        if (scope === 'Title') {
            const type = state.itemTypes.get(compactId(itemId));
            if (type === 'Episode') { return t('titles.scope.episode'); }
            return t(type === 'Movie' ? 'titles.scope.movie' : 'titles.scope.title');
        }
        return t({ Season: 'titles.scope.season', Series: 'titles.scope.show', Collection: 'titles.scope.collection' }[scope] || 'titles.scope.title');
    }

    function itemRow(name, meta, button, error) {
        return h('li', { class: 'bf-item' },
            h('div', { class: 'bf-item-text' },
                h('span', { class: 'bf-item-name', text: name }),
                h('span', { class: 'bf-item-meta', text: meta }),
                error ? error.element : null),
            button);
    }

    // ----- Show and movie overrides -----

    /** "Show and movie overrides (N)": the count is left off while the list couldn't be loaded. */
    function overridesTitle() {
        return state.overrides ? t('overrides.title') + ' (' + state.overrides.length + ')' : t('overrides.title');
    }

    function paintOverridesTitle() {
        const title = A.overridesGroup && A.overridesGroup.button.querySelector('.bfui-disclosure-title');
        if (title) {
            title.textContent = overridesTitle();
        }
    }

    /** The person's overrides as GET Me/Overrides sends them: one summary each (names, library, what it sets, the remembered track change). */
    async function fetchOverrides() {
        const rows = await api.getJSON('/Babelfin/Me/Overrides');
        return Array.isArray(rows) ? rows : [];
    }

    // Takes a removed override out of the page's copy of the document and out of its saved baseline: nothing is left to save for it, and
    // the next Save (which keeps the stored overrides) can't bring it back.
    function forgetStored(row) {
        [state.doc, state.base].forEach(function (doc) {
            doc.Overrides = (doc.Overrides || []).filter(function (o) {
                return !(compactId(o.ItemId) === compactId(row.ItemId) && String(o.Scope) === String(row.Scope));
            });
        });
    }

    // The section's steps (and its stale-answer guard) are shared with the admin People editor; the requests and the repainting are this page's.
    const overrideActions = UI.overridesActions({
        beforeReload: function () { if (state.choiceStatus) { state.choiceStatus.refresh(); } },
        load: fetchOverrides,
        // A failure keeps what the page shows: the removal that came before it has happened anyway.
        loaded: function (rows) {
            state.overrides = rows;
            paintOverridesTitle();
            if (A.overridesView) {
                A.overridesView.refresh(state.overrides);
            } else if (A.overridesGroup && A.overridesGroup.body.firstChild) {
                // Built while the list had not loaded (the error and "Try again" are showing): the body gets its A.table now, like the title.
                fillOverrides(A.overridesGroup.body);
            }
        },
        // Removal acts at once (no save bar): DELETE Me/Overrides/{itemId}?scope=…, which takes out the explicit settings and the remembered
        // change. A row without a real id (32 hex digits) is refused before making a single-override request. One gone already (removed
        // on another device) counts as removed: the list is brought up to date all the same.
        remove: async function (row) {
            const id = compactId(row.ItemId);
            if (!/^[0-9a-f]{32}$/.test(id)) {
                throw new Error('the override has no valid id');
            }
            await api.deleteJSON('/Babelfin/Me/Overrides/' + id, { scope: row.Scope });
        },
        removed: function (row) {
            forgetStored(row);
            state.overrides = (state.overrides || []).filter(function (each) {
                return !(compactId(each.ItemId) === compactId(row.ItemId) && String(each.Scope) === String(row.Scope));
            });
            paintOverridesTitle();
            UI.toast(t('overrides.removed'));
        },
        removeAll: function () { return api.deleteJSON('/Babelfin/Me/Overrides/All'); },
        removedAll: function () {
            state.doc.Overrides = [];
            state.base.Overrides = [];
            state.overrides = [];
            paintOverridesTitle();
            UI.toast(t('overrides.removeAll.done'));
        }
    });

    /**
     * Fetches the summaries again (after a removal or a save, so an override added meanwhile from the ⋮ menu shows too) and redraws the
     * section. A failure keeps what the page shows: the removal that came before it has happened anyway. Only the answer to the latest
     * request is shown (Save does not wait for its reload, so a removal right after it can overlap): an earlier one arriving later is stale.
     */
    function reloadOverrides() {
        return overrideActions.reload();
    }

    function removeOverride(row) {
        return overrideActions.remove(row);
    }

    function removeAllOverrides() {
        return overrideActions.removeAll();
    }

    // The section's body: the help line, then the A.table (or, when the list couldn't be loaded, a line saying so with a way to try again).
    function fillOverrides(body) {
        UI.clear(body);
        A.overridesView = null;
        body.appendChild(h('p', { class: 'bfui-help bf-overrides-help', text: t('overrides.help') }));
        if (!state.overrides) {
            body.appendChild(h('div', { class: 'bfui-field-error', role: 'alert', text: t('common.error') }));
            body.appendChild(h('div', { class: 'bf-actions' }, h('button', {
                type: 'button', class: 'bfui-btn', text: t('app.retry'),
                onclick: async function () {
                    await reloadOverrides();
                    // A list that loaded has been drawn by reloadOverrides; one that didn't gets its message drawn again.
                    if (!state.overrides) {
                        fillOverrides(body);
                    }
                }
            })));
            return;
        }
        // My languages and Languages for subtitles are given as functions, asked at each drawing, so the words follow edits not saved yet.
        A.overridesView = UI.overridesTable(body, Object.assign(ctx(), {
            rows: state.overrides,
            mine: function () { return A.workingList('Understood'); },
            reads: function () { return A.workingList('Reads'); },
            onRemove: removeOverride,
            onRemoveAll: removeAllOverrides,
            onError: function (err) { A.reportError(err); },
            confirmText: t('overrides.removeAll.confirmText')
        }));
    }

    /**
     * "Show and movie overrides (N)": a collapsible section between "Audio and subtitles" and Advanced, closed by default; its state is
     * remembered like the groups of Advanced (localStorage, and in memory when storage is blocked). The A.table is built on the first opening.
     */
    function overridesSection() {
        A.overridesView = null;
        A.overridesGroup = UI.disclosure({
            title: overridesTitle(), level: 2, storageKey: GROUP_KEY + 'overrides', className: 'bf-section bf-overrides', id: 'bf-overrides',
            open: !!state.groupsOpen.overrides,
            onToggle: function (open) { state.groupsOpen.overrides = open; },
            build: fillOverrides
        });
        return A.overridesGroup.element;
    }

    async function fetchItemsBatch(idsBatch) {
        try {
            return await api.getJSON('/Items', { ids: idsBatch.join(','), userId: state.credentials.userId, enableImages: false, enableUserData: false });
        } catch (e) {
            return null;
        }
    }

    // Fills in readable names ("Show · S1E2 · Name") and item types for the burned-in subtitle flags' ids, in one request.
    async function lookupNames() {
        const ids = new Set();
        state.doc.BurnedIn.forEach(function (b) { ids.add(compactId(b.ItemId)); });
        const missing = Array.from(ids).filter(function (id) { return id && !state.itemNames.has(id); });
        if (!missing.length) {
            return;
        }
        for (let i = 0; i < missing.length; i += 100) {
            const answer = await fetchItemsBatch(missing.slice(i, i + 100));
            if (!answer) { return; }
            (answer.Items || []).forEach(function (item) {
                state.itemNames.set(compactId(item.Id), UI.describeItem(item, t));
                state.itemTypes.set(compactId(item.Id), item.Type);
            });
        }
        if (A.paintBurnedIn) {
            A.paintBurnedIn();
        }
    }


    // ----- Burned-in subtitles -----

    function burnedKey(flag) {
        return compactId(flag.ItemId) + ':' + flag.Scope;
    }

    function canRemoveBurned(flag) {
        const id = compactId(flag.ItemId);
        return /^[0-9a-f]{32}$/.test(id) && id !== '00000000000000000000000000000000'
            && ['Title', 'Season', 'Series', 'Collection'].indexOf(flag.Scope) >= 0;
    }

    // Unlike Save with keepOverrides=true, this endpoint changes the stored flag immediately.
    // Filter the current copies only after success: edits made while DELETE was pending stay intact.
    async function removeBurnedIn(flag, button) {
        const key = burnedKey(flag);
        if (state.saving || state.resetting || state.needsSignIn || state.burnedRemoving.has(key) || !canRemoveBurned(flag)) { return; }
        const hadFocus = button && document.activeElement === button;
        const focusAt = state.doc.BurnedIn.findIndex(function (each) { return burnedKey(each) === key; });
        state.burnedRemoving.add(key);
        state.burnedFailures.delete(key);
        if (button) { button.disabled = true; button.setAttribute('aria-busy', 'true'); }
        A.paintSaveBar();
        try {
            const id = compactId(flag.ItemId);
            const query = { scope: flag.Scope };
            if (flag.Scope === 'Collection') { query.collectionId = id; }
            await api.deleteJSON('/Babelfin/Me/BurnedIn/' + id, query);
            [state.doc, state.base].forEach(function (doc) {
                doc.BurnedIn = doc.BurnedIn.filter(function (each) { return burnedKey(each) !== key; });
            });
        } catch (e) {
            state.burnedFailures.set(key, (e && e.message) || t('common.error'));
            A.reportError(e);
        } finally {
            state.burnedRemoving.delete(key);
            if (!state.needsSignIn && A.paintBurnedIn) {
                const active = document.activeElement;
                const resume = hadFocus && (!active || active === button || active === document.body || !active.isConnected);
                A.paintBurnedIn(resume ? focusAt : undefined);
            }
            A.paintSaveBar();
        }
    }

    function buildBurnedIn() {
        const box = h('div', { class: 'bf-burned' });
        const rowErrors = new Map();
        A.paintBurnedIn = function (resumeAt) {
            const active = document.activeElement;
            const focusedKey = active && active.getAttribute ? active.getAttribute('data-bf-burned-key') : null;
            const focusAt = typeof resumeAt === 'number' ? resumeAt
                : Array.prototype.indexOf.call(box.querySelectorAll('.bf-item button'), active);
            UI.clear(box);
            rowErrors.clear();
            if (A.burnedGroup) {
                A.burnedGroup.hidden = !state.doc.BurnedIn.length;
            }
            const ul = h('ul', { class: 'bf-items' });
            state.doc.BurnedIn.forEach(function (flag) {
                const error = errorLine();
                rowErrors.set(flag, error);
                const key = burnedKey(flag);
                if (state.burnedFailures.has(key)) { error.showError(state.burnedFailures.get(key)); }
                const meta = [languageNames(flag.Languages || []), scopePhrase(flag.Scope, flag.ItemId)].filter(Boolean).join(' · ');
                ul.appendChild(itemRow(displayName(flag.ItemId, flag.Name), meta, h('button', {
                    type: 'button', class: 'bfui-btn', text: t('common.remove'), 'aria-label': t('titles.removeFor', { name: displayName(flag.ItemId, flag.Name) }),
                    disabled: state.saving || state.resetting || state.needsSignIn || state.burnedRemoving.has(key) || !canRemoveBurned(flag),
                    'aria-busy': state.burnedRemoving.has(key) ? 'true' : null,
                    'data-bf-burned-key': key,
                    onclick: function (e) { removeBurnedIn(flag, e.currentTarget); }
                }), error));
            });
            box.appendChild(ul);
            if (focusAt >= 0) {
                const buttons = Array.prototype.slice.call(box.querySelectorAll('.bf-item button'));
                const next = buttons.find(function (b) { return !b.disabled && b.getAttribute('data-bf-burned-key') === focusedKey; })
                    || buttons.slice(focusAt).find(function (b) { return !b.disabled; })
                    || buttons.slice(0, focusAt).reverse().find(function (b) { return !b.disabled; })
                    || A.root.querySelector('#bf-group-reset .bfui-disclosure-button');
                if (next) { next.focus(); }
            }
        };
        A.paintBurnedIn();
        state.targets.push(function (errors) {
            return errors.filter(function (e) {
                const m = /^burnedIn\[(\d+)\]/i.exec(String(e.path || ''));
                const flag = m ? state.doc.BurnedIn[Number(m[1])] : null;
                const error = flag ? rowErrors.get(flag) : null;
                if (error) {
                    error.showError(e.message);
                    return false;
                }
                return true;
            });
        });
        state.clearers.push(function () { rowErrors.forEach(function (error) { error.clearError(); }); });
        return box;
    }

    Object.assign(A, {
        displayName: displayName,
        scopePhrase: scopePhrase,
        itemRow: itemRow,
        overridesTitle: overridesTitle,
        paintOverridesTitle: paintOverridesTitle,
        fetchOverrides: fetchOverrides,
        forgetStored: forgetStored,
        overrideActions: overrideActions,
        reloadOverrides: reloadOverrides,
        removeOverride: removeOverride,
        removeAllOverrides: removeAllOverrides,
        fillOverrides: fillOverrides,
        overridesSection: overridesSection,
        lookupNames: lookupNames,
        burnedKey: burnedKey,
        canRemoveBurned: canRemoveBurned,
        removeBurnedIn: removeBurnedIn,
        buildBurnedIn: buildBurnedIn
    });
})();
