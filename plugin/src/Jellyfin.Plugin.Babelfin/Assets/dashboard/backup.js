/* Babelfin admin dashboard module. ES2017 classic script. */
(function () {
    'use strict';

    const D = window._bfDash;
    const t = D.t;
    const h = D.h;
    const append = D.append;
    const clear = D.clear;
    const uid = D.uid;
    const q = D.q;
    const toast = D.toast;
    const confirmAsync = D.confirmAsync;
    const saveBlob = D.saveBlob;
    const busy = D.busy;
    const api = D.api;
    const userError = D.userError;
    const problemOf = D.problemOf;
    const errorBox = D.errorBox;
    const clearProblem = D.clearProblem;
    const showErrors = D.showErrors;
    const showLoadError = D.showLoadError;
    const loading = D.loading;
    const current = D.current;
    const paintSaveBar = D.paintSaveBar;
    const renderSettings = D.renderSettings;
    const smallButton = D.smallButton;
    const button = D.button;
    const hint = D.hint;
    const table = D.table;
    const row = D.row;
    const renderPeople = D.renderPeople;
    const stopCheck = D.stopCheck;

    function renderBackup() {
        D.S.rendered.backup = true;
        const body = clear(q('#bfBackup'));
        try {
            backupTool(body);
        } catch (e) {
            console.error('[Babelfin] backup', e);
            showLoadError(body, e);
        }
    }

    /** Back up and restore: download every setting, or restore from a file after seeing what would change. */
    function backupTool(host) {
        const state = D.S;
        let previewSequence = 0;
        const box = errorBox();
        const preview = h('div');
        const exportBtn = button(t('backup.export'), function () {
            clearProblem(box);
            busy(exportBtn, true);
            api.blob('Babelfin/Admin/Export', { allowPartial: true }, 'babelfin-settings.json').then(function (file) {
                return file.blob.text().then(function (text) {
                    if (!current(state)) { return; }
                    let exported;
                    try { exported = JSON.parse(text); }
                    catch (error) { throw userError(t('backup.notJson')); }
                    saveBlob(file.blob, file.name);
                    const skipped = exported.SkippedUsers || exported.skippedUsers || [];
                    if (exported.Complete === false || exported.complete === false || skipped.length) {
                        showErrors(userError(incompleteBackup(skipped)), box, []);
                    }
                    busy(exportBtn, false);
                });
            }).catch(function (err) {
                if (!current(state)) { return; }
                busy(exportBtn, false);
                showErrors(err, box, []);
            });
        });
        const file = h('input', { type: 'file', accept: '.json,application/json', class: 'bf-file', id: uid() });
        file.addEventListener('change', function () {
            const sequence = ++previewSequence;
            clearProblem(box);
            clear(preview);
            const f = file.files && file.files[0];
            if (!f) {
                return;
            }
            const reader = new FileReader();
            reader.onload = function () {
                if (!current(state) || sequence !== previewSequence) { return; }
                let doc;
                try {
                    doc = JSON.parse(String(reader.result || ''));
                } catch (e) {
                    showErrors(userError(t('backup.notJson')), box, []);
                    return;
                }
                api.post('Babelfin/Admin/Import', doc, { dryRun: true }).then(function (result) {
                    if (current(state) && sequence === previewSequence) { renderImportPreview(preview, result, doc, box); }
                }, function (err) {
                    if (current(state) && sequence === previewSequence) { showErrors(err, box, []); }
                });
            };
            reader.onerror = function () { if (current(state) && sequence === previewSequence) { showErrors(userError(t('backup.readError')), box, []); } };
            reader.readAsText(f);
        });
        append(host, [
            h('div', { class: 'bf-actions' }, exportBtn),
            row(t('backup.import'), file, t('backup.importHelp')),
            box,
            preview
        ]);
        resetTool(host);
    }

    function accountProblems(rows) {
        return rows.map(function (account) {
            const name = account.UserName || account.userName || account.UserId || account.userId || '—';
            const reason = account.Reason || account.reason || '';
            return name + (reason ? ': ' + reason : '');
        });
    }

    function incompleteBackup(skipped) {
        const names = accountProblems(skipped).join('; ') || '—';
        const text = t('backup.incomplete', { names: names });
        return text === 'backup.incomplete' ? 'Incomplete backup. Skipped accounts: ' + names + '.' : text;
    }

    /**
     * "Reset all settings": after a confirmation, POST Admin/ResetAll resets readable accounts and the server settings.
     * It saves a recovery export first and reports every skipped or failed account. The page then reads the fresh settings.
     */
    function resetTool(host) {
        const state = D.S;
        const box = errorBox();
        const done = h('div', { class: 'bf-reset-done', role: 'status' });
        const resetBtn = button(t('reset.button'), function () {
            const revision = state.revision;
            clearProblem(box);
            clear(done);
            confirmAsync(t('reset.confirmText'), { title: t('reset.confirmTitle'), okText: t('reset.ok'), danger: true }).then(function (ok) {
                if (!ok || !current(state, revision)) {
                    return null;
                }
                busy(resetBtn, true);
                return api.post('Babelfin/Admin/ResetAll', undefined, { allowPartial: true }).then(function (res) {
                    if (!current(state, revision)) { return; }
                    busy(resetBtn, false);
                    return showResult(res);
                }, function (err) {
                    if (!current(state, revision)) { return; }
                    busy(resetBtn, false);
                    const result = err && err.problem;
                    if (result && (result.FailedNames || result.failedNames || result.SkippedUsers || result.skippedUsers || result.FailedUsers || result.failedUsers || result.AdminReset === false || result.adminReset === false)) {
                        return showResult(result);
                    }
                    showErrors(userError(t('reset.failed', { message: problemOf(err).message })), box, []);
                });
            });
        }, 'button-delete');
        function showResult(res) {
            const skipped = (res && (res.SkippedUsers || res.skippedUsers)) || [];
            const details = (res && (res.FailedUsers || res.failedUsers)) || [];
            const failed = accountProblems(skipped).concat(accountProblems(details));
            if (res && (res.AdminReset === false || res.adminReset === false)) {
                const reason = res.AdminResetReason || res.adminResetReason || '';
                failed.push(t('backup.adminSame') + (reason ? ' ' + reason : ''));
            }
            ((res && (res.FailedNames || res.failedNames)) || []).forEach(function (name) {
                if (!skipped.concat(details).some(function (account) { return (account.UserName || account.userName || account.UserId || account.userId) === name; })) { failed.push(name); }
            });
            const path = (res && (res.BackupPath || res.backupPath || res.BackupFile || res.backupFile)) || '';
            append(done, h('p', {
                class: 'bf-alert ' + (failed.length ? 'bf-alert-error' : 'bf-alert-ok'),
                role: failed.length ? 'alert' : 'status',
                text: failed.length ? t('reset.partial', { names: failed.join(', '), path: path }) : t('reset.done', { path: t('backup.relativePath', { path: path }) })
            }));
            if (skipped.length) { append(done, h('p', { class: 'bf-alert bf-alert-error', role: 'alert', text: incompleteBackup(skipped) })); }
            return refreshAfterMutation(done);
        }
        append(host, [
            h('h5', { class: 'bf-sub-title bf-reset-title', text: t('reset.title') }),
            hint(t('reset.help')),
            h('div', { class: 'bf-actions' }, resetBtn),
            box,
            done
        ]);
    }

    // A committed reset/import invalidates every editor, even when the following read fails.
    // A retry repeats only the reads; it must never submit the mutation again.
    function refreshAfterMutation(host) {
        const state = D.S;
        state.revision = (state.revision || 0) + 1;
        if (state.saveOperation) { state.saveOperation.finish(); }
        const revision = state.revision;
        stopCheck();
        if (state.searchDetach) { state.searchDetach(); state.searchDetach = null; }
        state.cache = {};
        state.pending = {};
        clearProblem(q('#bfSaveError'));
        state.person = null;
        state.claims = [];
        paintSaveBar();
        const enabled = q('#bfEnabled');
        enabled.disabled = true;
        ['#bfLibraries', '#bfPeople', '#bfAdvanced'].forEach(function (selector) { loading(q(selector)); });
        const status = h('div', { role: 'status', 'aria-busy': 'true' }, hint(t('common.loading')));
        append(host, status);
        function refresh() {
            clear(status);
            status.setAttribute('aria-busy', 'true');
            append(status, hint(t('common.loading')));
            return api.get('Babelfin/Admin/Settings').then(function (cfg) {
                if (!current(state, revision)) { return; }
                state.config = cfg;
                state.expectedBase = null;
                enabled.disabled = false;
                return Promise.all([renderSettings(), renderPeople()]).then(function () {
                    if (current(state, revision)) { status.remove(); }
                });
            }).catch(function (err) {
                if (!current(state, revision)) { return; }
                clear(status);
                status.setAttribute('aria-busy', 'false');
                append(status, [hint(t('page.loadError')), smallButton(D.S.uiT('app.retry'), refresh)]);
                console.warn('[Babelfin] refresh after reset/import failed', err);
            });
        }
        return refresh();
    }

    function renderImportPreview(host, result, doc, box) {
        clear(host);
        const admin = result.Admin || result.admin || {};
        const people = result.Users || result.users || [];
        const warnings = result.Warnings || result.warnings || [];
        const applied = result.Applied || result.applied;
        // The server names each changed section by its identifier ("perLibraryDefaults"); an identifier without words shows as itself.
        const sections = (admin.ChangedSections || admin.changedSections || []).map(function (name) {
            const key = 'backup.section.' + name;
            return D.S.t.has(key) ? t(key) : String(name);
        });
        append(host, [
            h('h5', { class: 'bf-sub-title', text: applied ? t('backup.appliedTitle') : t('backup.previewTitle') }),
            h('p', { text: (admin.WillChange || admin.willChange) ? t('backup.adminChanges', { sections: sections.join(', ') }) : t('backup.adminSame') }),
            people.length ? table([t('common.person'), t('backup.matchedBy'), t('backup.action'), t('backup.reason')], people.map(function (u) {
                const action = u.Action || u.action || '';
                const matched = u.MatchedBy || u.matchedBy;
                return h('tr', null, [
                    h('td', { text: u.UserName || u.userName || '' }),
                    h('td', { text: matched ? t('backup.matched.' + matched) : '—' }),
                    h('td', { text: t('backup.action.' + action) }),
                    h('td', { text: u.Reason || u.reason || '' })
                ]);
            })) : hint(t('backup.noPeople')),
            warnings.length ? h('ul', { class: 'bf-warnings' }, warnings.map(function (w) { return h('li', { text: w }); })) : null
        ]);
        const storageBlocked = result.StorageBlocked === true || result.storageBlocked === true;
        if (storageBlocked) {
            const blockedPeople = people.filter(function (person) { return (person.Action || person.action) === 'skip' && (person.Reason || person.reason); });
            const names = blockedPeople.map(function (person) { return person.UserName || person.userName || person.UserId || person.userId; }).filter(Boolean);
            append(host, hint(t('backup.storageBlocked', { name: names.join(', ') || t('backup.blockedPeople') })));
        }
        const blocked = result.CanApply === false || result.canApply === false || result.StorageBlocked === true || result.storageBlocked === true;
        const applicable = !blocked && ((admin.WillChange || admin.willChange) || people.some(function (person) {
            const action = person.Action || person.action;
            return action === 'create' || action === 'update';
        }));
        if (applied || !applicable) {
            return;
        }
        const state = D.S, revision = state.revision;
        const apply = button(t('backup.apply'), function () {
            confirmAsync(t('backup.applyConfirm')).then(function (ok) {
                if (!ok || !current(state, revision)) {
                    return;
                }
                clearProblem(box);
                busy(apply, true);
                api.post('Babelfin/Admin/Import', doc, { dryRun: false }).then(function (res) {
                    if (!current(state, revision)) { return; }
                    busy(apply, false);
                    renderImportPreview(host, res, doc, box);
                    toast(t('backup.applied'));
                    return refreshAfterMutation(host);
                }).then(null, function (err) {
                    if (!current(state, revision)) { return; }
                    busy(apply, false);
                    const problem = err && err.problem;
                    const report = problem && (problem.Import || problem.import || problem.Preview || problem.preview);
                    if (report && (report.Applied !== undefined || report.applied !== undefined)) {
                        // A conflict may have committed earlier targets. Show that report and never offer a blind retry.
                        const outcome = Object.assign({}, report, { CanApply: false });
                        renderImportPreview(host, outcome, doc, box);
                        showErrors(err, box, []);
                        if (report.Applied === true || report.applied === true) { return refreshAfterMutation(host); }
                    } else {
                        showErrors(err, box, []);
                    }
                });
            });
        }, 'button-submit');
        append(host, h('div', { class: 'bf-actions' }, apply));
    }

    Object.assign(D, {
        renderBackup: renderBackup,
        backupTool: backupTool,
        accountProblems: accountProblems,
        incompleteBackup: incompleteBackup,
        resetTool: resetTool,
        refreshAfterMutation: refreshAfterMutation,
        renderImportPreview: renderImportPreview
    });
})();
