/* Babelfin admin dashboard module. ES2017 classic script. */
(function () {
    'use strict';

    const D = window._bfDash;
    const CHECK_POLL_MS = D.CHECK_POLL_MS;
    const CHECK_ROWS = D.CHECK_ROWS;
    const CHECK_TYPES = D.CHECK_TYPES;
    const ACTIVITY_PAGE = D.ACTIVITY_PAGE;
    const ACTIVITY_MAX = D.ACTIVITY_MAX;
    const t = D.t;
    const ui = D.ui;
    const h = D.h;
    const append = D.append;
    const clear = D.clear;
    const uid = D.uid;
    const q = D.q;
    const enumName = D.enumName;
    const fmtDate = D.fmtDate;
    const langName = D.langName;
    const itemLabel = D.itemLabel;
    const busy = D.busy;
    const authHeaders = D.authHeaders;
    const api = D.api;
    const userError = D.userError;
    const errorBox = D.errorBox;
    const clearProblem = D.clearProblem;
    const showErrors = D.showErrors;
    const showLoadError = D.showLoadError;
    const loading = D.loading;
    const current = D.current;
    const users = D.users;
    const userName = D.userName;
    const smallButton = D.smallButton;
    const hint = D.hint;
    const table = D.table;
    const row = D.row;
    const option = D.option;
    const foldGroup = D.foldGroup;

    function renderTools() {
        D.S.rendered.tools = true;
        const body = clear(q('#bfTools'));
        foldGroup(body, 'check', t('check.title'), checkTool);
        foldGroup(body, 'activity', t('activity.title'), activityTool, true);
        foldGroup(body, 'diagnostics', t('diag.title'), diagnosticsTool, true);
    }

    function guardedCheckSearchApi(requestApi, getGeneration, isCurrent) {
        return {
            getJSON: function () {
                const generation = getGeneration();
                const stale = new Error('Search was cleared');
                stale.name = 'AbortError';
                return requestApi.getJSON.apply(requestApi, arguments).then(function (answer) {
                    if (generation !== getGeneration() || !isCurrent()) { throw stale; }
                    return answer;
                }, function (error) {
                    if (generation !== getGeneration() || !isCurrent()) { throw stale; }
                    throw error;
                });
            }
        };
    }

    function personSelect(firstText) {
        const sel = h('select', { class: 'bf-select', id: uid(), 'aria-label': t('common.person') });
        append(sel, option('', firstText || t('common.choosePerson')));
        (D.S.userList || []).forEach(function (u) { append(sel, option(u.UserId, u.Name)); });
        return sel;
    }

    /** The Jellyfin API as BabelfinUI.itemSearch reads it (GET /Items with the dashboard's sign-in). */
    function searchApi() {
        const UI = ui();
        return UI.api(D.baseUrl(), function () {
            const headers = authHeaders(false);
            delete headers.Accept;
            return headers;
        });
    }

    /**
     * "Check a title": pick a person, search for a show, season, episode or movie as that person, and see what plays for each episode or
     * movie (POST Admin/Simulate, then GET Admin/Simulate/{jobId} until it is done): at most CHECK_ROWS rows.
     */
    function checkTool(host) {
        const state = D.S, revision = state.revision;
        loading(host);
        users().then(function () {
            if (!current(state, revision)) { return; }
            clear(host);
            const UI = ui();
            const person = personSelect();
            const searchHost = h('div', { class: 'bf-check-search' });
            const status = h('p', { class: 'bf-hint bf-check-status', role: 'status', 'aria-live': 'polite' });
            const box = errorBox();
            const results = h('div', { class: 'bf-check-results' });
            D.S.check = { seq: 0, status: status, box: box, results: results };
            const paintSearch = function () {
                if (state.searchDetach) { state.searchDetach(); state.searchDetach = null; }
                stopCheck();
                clear(searchHost);
                clear(results);
                clearProblem(box);
                status.textContent = '';
                if (!person.value) {
                    append(searchHost, hint(t('check.choosePerson')));
                    return;
                }
                if (!UI || typeof UI.itemSearch !== 'function') {
                    append(searchHost, hint(t('people.needsUpdate')));
                    return;
                }
                const userId = person.value;
                const requestApi = searchApi();
                let searchGeneration = 0;
                const search = UI.itemSearch(searchHost, {
                    t: D.S.uiT,
                    api: guardedCheckSearchApi(requestApi,
                        function () { return searchGeneration; },
                        function () { return current(state, revision) && person.value === userId; }),
                    userId: userId,
                    types: CHECK_TYPES,
                    label: t('check.search'),
                    onPick: function (item) {
                        search.clear();
                        runCheck(userId, item);
                    }
                });
                // Consume Escape before Jellyfin's document Back shortcut. First clear, then leave the search.
                const input = search.element.querySelector('input');
                const onEscape = function (event) {
                    if (!current(state, revision) || event.key !== 'Escape' || event.target !== input) { return; }
                    event.preventDefault();
                    event.stopImmediatePropagation();
                    if (input.value) {
                        searchGeneration++;
                        search.clear();
                    } else {
                        person.focus();
                    }
                };
                const detach = D.listen(state, document, 'keydown', onEscape, true);
                state.searchDetach = detach;
            };
            person.addEventListener('change', paintSearch);
            append(host, [row(t('common.person'), person), searchHost, status, box, results]);
            paintSearch();
        }, function (err) {
            if (!current(state, revision)) { return; }
            showLoadError(host, err);
        });
    }

    function stopCheck() {
        if (D.S.timers.check) {
            clearTimeout(D.S.timers.check);
            D.S.timers.check = null;
        }
        if (D.S.check) {
            D.S.check.seq++;
        }
    }

    function runCheck(userId, item) {
        const state = D.S, c = state.check;
        stopCheck();
        const seq = c.seq;
        clear(c.results);
        clearProblem(c.box);
        c.status.textContent = t('check.running', { name: itemLabel(item) });
        api.post('Babelfin/Admin/Simulate', { UserId: userId, ItemId: item.Id }).then(function (res) {
            if (current(state) && state.check === c && seq === c.seq) {
                pollCheck(c, seq, res && (res.JobId || res.jobId));
            }
        }, function (err) {
            if (!current(state) || state.check !== c || seq !== c.seq) {
                return;
            }
            c.status.textContent = '';
            showErrors(err.status === 409 ? userError(t('check.busy')) : err, c.box, []);
        });
    }

    function pollCheck(c, seq, jobId) {
        api.get('Babelfin/Admin/Simulate/' + encodeURIComponent(jobId)).then(function (job) {
            if (!D.S || !D.S.shown || D.S.check !== c || seq !== c.seq) {
                return;
            }
            if (!job || !job.Done) {
                D.S.timers.check = setTimeout(function () { pollCheck(c, seq, jobId); }, CHECK_POLL_MS);
                return;
            }
            D.S.timers.check = null;
            c.status.textContent = '';
            if (job.Error) {
                showErrors(userError(job.Error), c.box, []);
            }
            renderCheckRows(c, job.Rows || []);
        }, function (err) {
            if (!D.S || !D.S.shown || D.S.check !== c || seq !== c.seq) {
                return;
            }
            c.status.textContent = '';
            showErrors(err.status === 404 ? userError(t('check.expired')) : err, c.box, []);
        });
    }

    function checkTitle(r) {
        if (!r.SeriesName) {
            return r.Name || '';
        }
        const numbered = r.SeasonNumber !== null && r.SeasonNumber !== undefined && r.EpisodeNumber !== null && r.EpisodeNumber !== undefined;
        return r.SeriesName + (numbered ? ' S' + String(r.SeasonNumber).padStart(2, '0') + 'E' + String(r.EpisodeNumber).padStart(2, '0') : '') + ' · ' + (r.Name || '');
    }

    function formatCheckAudio(r) {
        if (r.AudioIndex === null || r.AudioIndex === undefined) { return '—'; }
        return r.AudioLanguage ? langName(r.AudioLanguage) : t('common.unknownLanguage');
    }

    function formatCheckSubtitles(r, kind) {
        if (r.SubtitleIndex === null || r.SubtitleIndex === undefined) {
            return t(r.SubtitlesWanted ? 'check.noneFound' : 'check.off');
        }
        const label = r.SubtitleLanguage ? langName(r.SubtitleLanguage) : t('common.unknownLanguage');
        return label + kind;
    }

    function renderCheckRows(c, rows) {
        clear(c.results);
        if (!rows.length) {
            append(c.results, hint(t('check.none')));
            return;
        }
        const shown = rows.slice(0, CHECK_ROWS);
        const trs = shown.map(function (r) {
            const audio = formatCheckAudio(r);
            const kind = r.SubtitleKind && D.S.t.has('kind.' + r.SubtitleKind) ? ' · ' + t('kind.' + r.SubtitleKind) : '';
            const subtitles = formatCheckSubtitles(r, kind);
            // Applied (or the retired test mode) means Babelfin chose the tracks; anything else leaves them to the video and Jellyfin.
            const chosen = r.Outcome === 'Applied' || r.Outcome === 'DryRun';
            const mark = t(chosen ? 'check.chosen' : 'check.videoDefault');
            const why = r.Explanation
                ? h('details', { class: 'bf-why' }, [h('summary', { text: mark }), h('div', { text: r.Explanation })])
                : h('span', { text: mark });
            return h('tr', { 'data-outcome': chosen ? 'chosen' : 'video' }, [
                h('td', { class: 'bf-check-name', text: checkTitle(r) }),
                h('td', { text: audio, 'data-label': t('libraries.audio') }),
                h('td', { text: subtitles, 'data-label': t('libraries.subtitles') }),
                h('td', { 'data-label': t('check.why') }, why)
            ]);
        });
        append(c.results, [
            rows.length > shown.length ? hint(t('check.showing', { shown: shown.length, total: rows.length })) : null,
            table([t('common.title'), t('libraries.audio'), t('libraries.subtitles'), t('check.why')], trs, 'bf-stack bf-check-table')
        ]);
    }

    /** Activity: the newest entries (ACTIVITY_PAGE at a time, "Show more" for more), for everyone or one person. Loaded when opened. */
    function activityTool(host) {
        let limit = ACTIVITY_PAGE;
        const person = personSelect(t('activity.everyone'));
        const result = h('div', { class: 'bf-activity' });
        const more = smallButton(t('activity.more'), function () {
            limit = Math.min(limit + ACTIVITY_PAGE, ACTIVITY_MAX);
            load();
        });
        more.classList.add('hide');
        // A change of filter or Refresh can overlap an earlier request: only the latest one's answer is shown.
        const state = D.S;
        let revision = 0;
        const load = function () {
            if (!current(state)) { return; }
            const token = ++revision;
            busy(more, true);
            api.get('Babelfin/Admin/Activity', { limit: limit, userId: person.value || null }).then(function (entries) {
                if (!current(state) || token !== revision) { return; }
                busy(more, false);
                const list = entries || [];
                clear(result);
                more.classList.toggle('hide', list.length < limit || limit >= ACTIVITY_MAX);
                if (!list.length) {
                    append(result, hint(t('activity.none')));
                    return;
                }
                append(result, table([t('activity.when'), t('activity.kind'), t('common.person'), t('activity.what')], list.map(function (e) {
                    return h('tr', null, [
                        h('td', { class: 'bf-activity-when', text: fmtDate(e.At) }),
                        h('td', { text: D.S.t.has('activityKind.' + e.Kind) ? t('activityKind.' + e.Kind) : e.Kind, 'data-label': t('activity.kind') }),
                        h('td', { text: e.UserId ? userName(e.UserId) : '—', 'data-label': t('common.person') }),
                        h('td', { text: e.Text || '', 'data-label': t('activity.what') })
                    ]);
                }), 'bf-stack bf-activity-table'));
            }, function (err) {
                if (!current(state) || token !== revision) { return; }
                busy(more, false);
                more.classList.add('hide');
                showLoadError(result, err);
            });
        };
        person.addEventListener('change', function () {
            limit = ACTIVITY_PAGE;
            load();
        });
        append(host, [
            hint(t('activity.sessionHint')),
            h('div', { class: 'bf-inline' }, [person, smallButton(t('common.refresh'), load)]),
            result,
            h('div', { class: 'bf-actions' }, more)
        ]);
        loading(result);
        users().then(function () {
            if (!current(state)) { return; }
            while (person.options.length > 1) {
                person.removeChild(person.options[person.options.length - 1]);
            }
            (D.S.userList || []).forEach(function (u) { append(person, option(u.UserId, u.Name)); });
        }, function () { /* the filter offers everyone only */ }).then(load);
    }

    function pickValue(primary, secondary) {
        return primary === undefined ? secondary : primary;
    }

    function keepJsonValue(_key, value) {
        return value;
    }

    function buildStatusSummary(status) {
        const s = status && typeof status === 'object' ? status : {};
        const problems = pickValue(s.contractProblems, s.ContractProblems);
        const problemList = Array.isArray(problems)
            ? problems.filter(function (entry) { return typeof entry === 'string' && entry.length > 0; })
            : [];
        return {
            version: pickValue(s.version, s.Version) || 'unknown',
            jellyfinVersion: pickValue(s.jellyfinVersion, s.JellyfinVersion) || 'unknown',
            wrapped: Boolean(pickValue(s.wrapped, s.Wrapped)),
            innerType: pickValue(s.innerType, s.InnerType) || undefined,
            enabled: Boolean(pickValue(s.enabled, s.Enabled)),
            dryRun: Boolean(pickValue(s.dryRun, s.DryRun)),
            unknownAppMode: pickValue(s.unknownAppMode, s.UnknownAppMode) || undefined,
            correctAfterStart: pickValue(s.correctAfterStart, s.CorrectAfterStart) || undefined,
            compatibilityMode: Boolean(pickValue(s.compatibilityMode, s.CompatibilityMode)),
            hostsWebClient: Boolean(pickValue(s.hostsWebClient, s.HostsWebClient)),
            hostSettingsRead: Boolean(pickValue(s.hostSettingsRead, s.HostSettingsRead)),
            personFiles: Number(pickValue(s.personFiles, s.PersonFiles) || 0),
            decisionsCached: Number(pickValue(s.decisionsCached, s.DecisionsCached) || 0),
            counters: {
                staticCalls: Number(pickValue(s.staticCalls, s.StaticCalls) || 0),
                playbackCalls: Number(pickValue(s.playbackCalls, s.PlaybackCalls) || 0),
                setDefaultsCalls: Number(pickValue(s.setDefaultsCalls, s.SetDefaultsCalls) || 0),
                applied: Number(pickValue(s.applied, s.Applied) || 0),
                dryRunDecisions: Number(pickValue(s.dryRunDecisions, s.DryRunDecisions) || 0),
                passedThrough: Number(pickValue(s.passedThrough, s.PassedThrough) || 0),
                errors: Number(pickValue(s.errors, s.Errors) || 0)
            },
            contractProblems: problemList
        };
    }

    function buildConfigSummary(settings) {
        const c = settings && typeof settings === 'object' ? settings : {};
        const modes = Array.isArray(c.AppModes) ? c.AppModes : [];
        const appModes = [];
        for (const row of modes) {
            if (!row || typeof row !== 'object') {
                continue;
            }
            appModes.push({
                client: row.Client || '',
                mode: enumName('AppModeKind', row.Mode) || String(row.Mode || ''),
                seen: Boolean(row.Seen)
            });
        }
        return {
            configVersion: c.ConfigVersion,
            enabled: Boolean(c.Enabled),
            dryRun: Boolean(c.DryRun),
            unknownAppMode: enumName('AppModeKind', c.UnknownAppMode) || String(c.UnknownAppMode || ''),
            correctAfterStart: enumName('CorrectAfterStartMode', c.CorrectAfterStart) || String(c.CorrectAfterStart || ''),
            compatibilityMode: Boolean(c.CompatibilityMode),
            preferPlayableTracks: Boolean(c.PreferPlayableTracks),
            appModes: appModes,
            counts: {
                libraries: Array.isArray(c.Libraries) ? c.Libraries.length : 0,
                smartRules: Array.isArray(c.SmartRules) ? c.SmartRules.length : 0,
                titleRules: Array.isArray(c.Titles) ? c.Titles.length : 0,
                burnedIn: Array.isArray(c.BurnedIn) ? c.BurnedIn.length : 0
            }
        };
    }

    function buildActivitySummary(activity) {
        const list = Array.isArray(activity) ? activity : [];
        const kindCounts = new Map();
        const recent = [];
        for (const entry of list) {
            if (!entry || typeof entry !== 'object') {
                continue;
            }
            const kind = typeof entry.Kind === 'string' && entry.Kind ? entry.Kind : 'unknown';
            kindCounts.set(kind, (kindCounts.get(kind) || 0) + 1);
            if (recent.length < 20) {
                recent.push({
                    at: entry.At || '',
                    kind: kind,
                    scope: entry.UserId ? 'user' : 'server'
                });
            }
        }
        const byKind = [];
        for (const [kind, count] of kindCounts) {
            byKind.push({ kind: kind, count: count });
        }
        return {
            sampled: list.length,
            byKind: byKind,
            recent: recent
        };
    }

    function buildSanitizedDiagnosticSummary(status, settings, activity) {
        return {
            generatedAt: new Date().toISOString(),
            babelfin: buildStatusSummary(status),
            settings: buildConfigSummary(settings),
            recentActivity: buildActivitySummary(activity)
        };
    }

    function selectOutputText(output) {
        if (typeof output.focus === 'function') {
            output.focus();
        }
        if (typeof output.select === 'function') {
            output.select();
        }
    }

    async function copySummaryText(text, output, messageNode) {
        output.value = text;
        if (navigator && navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
            let copied;
            try {
                await navigator.clipboard.writeText(text);
                copied = true;
            } catch (error) {
                copied = Boolean(error && error.copied);
            }
            if (copied) {
                messageNode.textContent = t('diag.copied');
                return;
            }
        }
        messageNode.textContent = t('diag.copyFallback');
        selectOutputText(output);
    }

    async function loadDiagnosticStatus(state) {
        let status = state && state.status;
        try {
            status = await api.get('Babelfin/Admin/Status');
        } catch (error) {
            if (error && error.status === 0) {
                return state && state.status;
            }
        }
        return status;
    }

    async function loadDiagnosticActivity() {
        let entries = [];
        try {
            entries = await api.get('Babelfin/Admin/Activity', { limit: 50 });
        } catch (error) {
            if (error && error.status === 0) {
                return [];
            }
        }
        return entries;
    }

    function diagnosticsTool(host) {
        const statusLine = hint('');
        statusLine.classList.add('hide');
        const output = h('textarea', {
            class: 'bf-textarea bf-diag-output',
            readonly: true,
            rows: 10,
            'aria-label': t('diag.outputLabel')
        });
        let revision = 0;
        const refresh = async function (copyAfterLoad) {
            const state = D.S;
            const revisionId = ++revision;
            const [status, activity] = await Promise.all([loadDiagnosticStatus(state), loadDiagnosticActivity()]);
            if (revisionId !== revision || !current(state)) {
                return;
            }
            const summary = JSON.stringify(buildSanitizedDiagnosticSummary(status, state.config, activity), keepJsonValue, 2);
            output.value = summary;
            if (!copyAfterLoad) {
                return;
            }
            statusLine.classList.remove('hide');
            await copySummaryText(summary, output, statusLine);
        };
        const copyButton = smallButton(t('diag.copy'), async function () {
            const state = D.S;
            busy(copyButton, true);
            try {
                await refresh(true);
            } finally {
                if (current(state)) {
                    busy(copyButton, false);
                }
            }
        });
        append(host, [
            hint(t('diag.help')),
            h('div', { class: 'bf-actions' }, [copyButton]),
            statusLine,
            output
        ]);
        refresh(false);
    }
    Object.assign(D, {
        renderTools: renderTools,
        guardedCheckSearchApi: guardedCheckSearchApi,
        personSelect: personSelect,
        searchApi: searchApi,
        checkTool: checkTool,
        stopCheck: stopCheck,
        runCheck: runCheck,
        pollCheck: pollCheck,
        checkTitle: checkTitle,
        formatCheckAudio: formatCheckAudio,
        formatCheckSubtitles: formatCheckSubtitles,
        renderCheckRows: renderCheckRows,
        activityTool: activityTool,
        pickValue: pickValue,
        keepJsonValue: keepJsonValue,
        buildStatusSummary: buildStatusSummary,
        buildConfigSummary: buildConfigSummary,
        buildActivitySummary: buildActivitySummary,
        buildSanitizedDiagnosticSummary: buildSanitizedDiagnosticSummary,
        selectOutputText: selectOutputText,
        copySummaryText: copySummaryText,
        loadDiagnosticStatus: loadDiagnosticStatus,
        loadDiagnosticActivity: loadDiagnosticActivity,
        diagnosticsTool: diagnosticsTool
    });
})();
