import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';
import { test, expect } from '@playwright/test';

const require = createRequire(import.meta.url);
const axeSource = fs.readFileSync(require.resolve('axe-core/axe.min.js'), 'utf8');

const REPO = path.resolve(import.meta.dirname, '../../..');
const ASSETS = path.join(REPO, 'plugin/src/Jellyfin.Plugin.Babelfin/Assets');
const CONFIG_PAGE = path.join(REPO, 'plugin/src/Jellyfin.Plugin.Babelfin/Configuration/configPage.html');

const SENTINEL = {
    token: 'bf-secret-token-do-not-export',
    dataFolder: 'C:\\secret-disk\\babelfin-private-data',
    baseUrl: 'https://secret-server.internal.example:8920/jf',
    userId: '11111111111111111111111111111111',
    userName: 'Alice SecretName',
    activityText: 'SECRET_ACTIVITY_TITLE_EPISODE_01',
};

const MIME = {
    '.js': 'application/javascript; charset=utf-8',
    '.css': 'text/css; charset=utf-8',
    '.html': 'text/html; charset=utf-8',
    '.json': 'application/json; charset=utf-8',
};

function createTestServer() {
    const languages = [
        { Code: 'en', Name: 'English', Base: 'en' },
        { Code: 'ja', Name: 'Japanese', Base: 'ja' },
        { Code: 'de', Name: 'German', Base: 'de' },
        { Code: 'es', Name: 'Spanish', Base: 'es' },
    ];
    const libraries = [
        { Id: 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', Name: 'Anime', CollectionType: 'tvshows', OriginalAudio: 'Auto', IsOriginalAudio: true, UsualOriginalLanguage: 'ja', Facts: null },
        { Id: 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb', Name: 'Movies', CollectionType: 'movies', OriginalAudio: 'No', IsOriginalAudio: false, UsualOriginalLanguage: null, Facts: null },
    ];
    const config = {
        ConfigVersion: 6,
        PerLibraryDefaults: null,
        Enabled: true,
        DryRun: false,
        AppModes: [
            { Client: 'Jellyfin Web', Mode: 'ReplaceOnAutoplay', Seen: true, LastSeen: '2026-10-18T10:00:00Z' },
        ],
        UnknownAppMode: 'Trust',
        CorrectAfterStart: 'Auto',
        CompatibilityMode: false,
        PreferPlayableTracks: true,
        ManualChangeAfterSeconds: 5,
        ServedWindowMinutes: 30,
        AutoplayWindowSeconds: 120,
        ActivityRetentionDays: 90,
        Everyday: { AudioChain: [{ Kind: 'MyLanguages' }, { Kind: 'FileDefault' }], WhenAudioUnderstood: 'PartialOnly', WhenAudioNotUnderstood: 'Full', SubtitleLanguages: [] },
        Libraries: [],
        SmartRules: [],
        Titles: [],
        BurnedIn: [],
        Keywords: { PartialWords: ['signs'], SdhWords: ['sdh'], FullWords: ['full'], CommentaryWords: ['commentary'], AudioDescriptionWords: ['audio description'] },
        LanguageAliases: [],
    };
    const personDoc = {
        SchemaVersion: 1,
        UserId: SENTINEL.userId,
        UserName: SENTINEL.userName,
        Enabled: true,
        UseEverydayEverywhere: false,
        HandleNextEpisode: true,
        Seed: { SeededAt: '2026-10-01T00:00:00Z', Assumed: [], Confirmed: true, FromTemplate: false },
        Everyday: { Understood: ['en'], Reads: ['en'], UnlabelledAudio: 'OriginalWhenOnlyTrack' },
        Libraries: [],
        SmartRules: [],
        Overrides: [],
        CollectionOrder: [],
        BurnedIn: [],
        Locks: {},
    };
    const personResponse = {
        Settings: personDoc,
        Inherited: {
            Profile: {
                Understood: ['en'],
                Reads: ['en'],
                UsesAudioDescription: false,
                PrefersSdh: false,
                AudioChain: [{ Kind: 'MyLanguages' }, { Kind: 'FileDefault' }],
                AvoidCommentary: true,
                TieBreaks: ['DirectPlayable', 'MoreChannels'],
                UnlabelledAudio: 'OriginalWhenOnlyTrack',
                WhenAudioUnderstood: 'PartialOnly',
                WhenAudioNotUnderstood: 'Full',
                SubtitleLanguages: [],
                Sdh: 'Neutral',
                Format: 'PreferText',
                Embedded: 'Neutral',
                IfNothingMatches: 'ShowNothing',
            },
            Sources: {},
            PersonEnabled: true,
            Assumed: [],
            LibraryIsOriginalAudio: false,
            LibraryUsualOriginalLanguage: null,
            BurnedInLanguages: [],
            Manual: null,
        },
        Libraries: libraries,
        Assumed: [],
        Defaults: {
            AllLibraries: {
                AudioChain: [{ Kind: 'MyLanguages' }, { Kind: 'FileDefault' }],
                WhenAudioUnderstood: 'PartialOnly',
                WhenAudioNotUnderstood: 'Full',
                SubtitleLanguages: [],
                Understood: ['en'],
                Reads: ['en'],
                AudioFromLibrary: false,
                SubtitlesFromLibrary: false,
            },
            Libraries: {},
        },
    };

    const server = http.createServer((req, res) => {
        const u = new URL(req.url, 'http://127.0.0.1');
        const p = u.pathname.replace(/^\/jf/, '');
        const sendJson = (obj, code = 200) => {
            res.writeHead(code, { 'Content-Type': MIME['.json'], 'Cache-Control': 'no-cache' });
            res.end(JSON.stringify(obj));
        };

        if (p === '/Babelfin/Ping') {
            return sendJson({ version: '0.21.0.0' });
        }
        if (p === '/Babelfin/Languages') {
            return sendJson(languages);
        }
        if (p === '/Babelfin/client.js') {
            res.writeHead(200, { 'Content-Type': MIME['.js'], 'Cache-Control': 'no-cache' });
            return res.end(fs.readFileSync(path.join(ASSETS, 'client.js')));
        }
        if (p === '/Babelfin/app') {
            res.writeHead(200, { 'Content-Type': MIME['.html'], 'Cache-Control': 'no-cache' });
            return res.end(fs.readFileSync(CONFIG_PAGE ? path.join(ASSETS, 'app.html') : ''));
        }
        if (p.startsWith('/Babelfin/assets/')) {
            const rel = p.slice('/Babelfin/assets/'.length);
            const target = path.resolve(ASSETS, rel);
            if (!target.startsWith(ASSETS + path.sep) && target !== ASSETS) {
                res.writeHead(403);
                return res.end();
            }
            if (!fs.existsSync(target) || !fs.statSync(target).isFile()) {
                res.writeHead(404);
                return res.end();
            }
            res.writeHead(200, { 'Content-Type': MIME[path.extname(target)] || 'application/octet-stream', 'Cache-Control': 'no-cache' });
            return res.end(fs.readFileSync(target));
        }

        if (p === '/Babelfin/Me/Settings') {
            return sendJson(personResponse);
        }
        if (p === '/Babelfin/Me/Overrides') {
            return sendJson([]);
        }
        if (p === '/Babelfin/Me/ChoiceStatus') {
            return sendJson({ HasChoices: true });
        }
        if (p.startsWith('/Babelfin/Me/Overrides/Target/')) {
            return sendJson({
                TargetId: 'cccccccccccccccccccccccccccccccc',
                Scope: 'Title',
                Type: 'Movie',
                Name: 'Example Film',
                LibraryName: 'Movies',
                Setting: {},
                BurnedIn: null,
                Inherited: personResponse.Inherited,
                HasNarrower: false,
            });
        }
        if (p.startsWith('/Items/')) {
            return sendJson({ Id: 'cccccccccccccccccccccccccccccccc', Type: 'Movie', Name: 'Example Film' });
        }

        if (p === '/Babelfin/Admin/Status') {
            return sendJson({
                version: '0.21.0.0',
                jellyfinVersion: '10.11.7.0',
                wrapped: true,
                innerType: 'MediaSourceManager',
                staticCalls: 12,
                playbackCalls: 8,
                setDefaultsCalls: 3,
                applied: 5,
                dryRunDecisions: 0,
                passedThrough: 2,
                errors: 0,
                decisionsCached: 4,
                enabled: true,
                dryRun: false,
                unknownAppMode: 'Trust',
                appModes: 1,
                correctAfterStart: 'Auto',
                compatibilityMode: false,
                dataFolder: SENTINEL.dataFolder,
                personFiles: 1,
                baseUrl: SENTINEL.baseUrl,
                hostsWebClient: true,
                hostSettingsRead: true,
                contractProblems: ['sample contract check note'],
            });
        }
        if (p === '/Babelfin/Admin/Settings') {
            return sendJson(config);
        }
        if (p === '/Babelfin/Admin/Defaults') {
            return sendJson(config);
        }
        if (p === '/Babelfin/Admin/Libraries') {
            return sendJson(libraries);
        }
        if (p === '/Babelfin/Admin/Users') {
            return sendJson([{
                UserId: SENTINEL.userId,
                Name: SENTINEL.userName,
                HasSettings: true,
                Enabled: true,
                UseEverydayEverywhere: false,
                Assumed: [],
                SeedConfirmed: true,
                UpdatedAt: '2026-10-18T10:00:00Z',
                PerLibrary: false,
                Table: null,
                LibraryRows: 0,
            }]);
        }
        if (p === '/Babelfin/Admin/ChoiceStatus') {
            return sendJson({ HasChoices: true });
        }
        if (p === '/Babelfin/Admin/Migrations') {
            return sendJson([]);
        }
        if (p === '/Genres') {
            return sendJson({ Items: [{ Name: 'Anime' }, { Name: 'Drama' }] });
        }
        if (p === '/Babelfin/Admin/Activity') {
            return sendJson([
                {
                    At: '2026-10-18T10:05:00Z',
                    Kind: 'override-created',
                    UserId: SENTINEL.userId,
                    Text: SENTINEL.activityText,
                },
            ]);
        }

        if (p === '/admin-host') {
            const raw = fs.readFileSync(CONFIG_PAGE, 'utf8');
            const body = raw.slice(raw.indexOf('<body>') + 6, raw.lastIndexOf('</body>'));
            const html = `<!DOCTYPE html>
<html lang="en">
<head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>Babelfin Admin Fixture</title>
    <link rel="icon" href="data:,">
    <style>
        body { margin: 0; background: #101010; color: #eee; font-family: system-ui, sans-serif; }
        .emby-checkbox-label, label { color: #eee; }
        button { color: #eee; background: #262626; border: 1px solid #555; padding: 0.4em 0.8em; }
        a { color: #6ec6ff; }
    </style>
    <script>
        window.ApiClient = {
            getUrl: function (pathPart, query) {
                var clean = String(pathPart || '').replace(/^\\//, '');
                var qs = '';
                if (query) {
                    var params = new URLSearchParams();
                    Object.keys(query).forEach(function (k) {
                        if (query[k] !== undefined && query[k] !== null && query[k] !== '') {
                            params.set(k, String(query[k]));
                        }
                    });
                    var str = params.toString();
                    if (str) { qs = '?' + str; }
                }
                return '/jf/' + clean + qs;
            },
            accessToken: function () { return '${SENTINEL.token}'; },
            getCurrentUserId: function () { return '${SENTINEL.userId}'; },
            setRequestHeaders: function (headers) { headers.Authorization = 'MediaBrowser Token="${SENTINEL.token}"'; },
            getJSON: function (url) { return fetch(url, { credentials: 'same-origin' }).then(function (r) { return r.json(); }); }
        };
        window.Dashboard = {
            showLoadingMsg: function () {},
            hideLoadingMsg: function () {},
            processPluginConfigurationUpdateResult: function () {}
        };
        window.Emby = { Page: { show: function () { return Promise.resolve(); }, back: function () { return Promise.resolve(); } } };
    </script>
</head>
<body>
    <main>${body}</main>
    <script>
        var page = document.querySelector('#babelfinConfigPage');
        if (page) {
            page.dispatchEvent(new Event('pageshow'));
        }
    </script>
</body>
</html>`;
            res.writeHead(200, { 'Content-Type': MIME['.html'], 'Cache-Control': 'no-cache' });
            return res.end(html);
        }

        if (p === '/client-host') {
            const html = `<!DOCTYPE html>
<html lang="en">
<head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>Babelfin Client Fixture</title>
    <link rel="icon" href="data:,">
    <style>
        body { margin: 0; background: #101010; color: #eee; font-family: system-ui, sans-serif; }
        button { color: #eee; background: #262626; border: 1px solid #555; padding: 0.45em 0.9em; cursor: pointer; }
        .dialogContainer { position: fixed; inset: 0; z-index: 999999; display: flex; align-items: center; justify-content: center; background: rgba(0, 0, 0, 0.5); }
        .actionSheet { background: #222; color: #eee; border-radius: 6px; padding: 0.5em; }
        .actionSheetMenuItem { display: block; width: 100%; text-align: left; margin: 0.25em 0; }
    </style>
    <script>
        window.ApiClient = {
            getUrl: function (pathPart, query) {
                var clean = String(pathPart || '').replace(/^\\//, '');
                var params = new URLSearchParams(query || {});
                var qs = params.toString();
                return '/jf/' + clean + (qs ? '?' + qs : '');
            },
            accessToken: function () { return '${SENTINEL.token}'; },
            getCurrentUserId: function () { return '${SENTINEL.userId}'; },
            getItem: function (uid, id) {
                return fetch('/jf/Items/' + id + '?userId=' + encodeURIComponent(uid)).then(function (r) { return r.json(); });
            },
            getJSON: function (url) {
                return fetch(url, { credentials: 'same-origin' }).then(function (r) { return r.json(); });
            },
            ajax: function (req) {
                return fetch(req.url, {
                    method: req.type || 'GET',
                    headers: req.contentType ? { 'Content-Type': req.contentType } : undefined,
                    body: req.data,
                    credentials: 'same-origin'
                }).then(function (r) { return r.text(); });
            }
        };
    </script>
</head>
<body>
    <main>
        <div id="itemDetailPage" class="page">
            <h1>Example Film</h1>
            <button id="itemMoreBtn" type="button" class="btnMoreCommands" data-id="cccccccccccccccccccccccccccccccc">More options</button>
        </div>
    </main>
    <script src="/jf/Babelfin/client.js?v=0.21.0.0"></script>
    <script>
        document.getElementById('itemMoreBtn').addEventListener('click', function () {
            if (document.querySelector('.dialogContainer')) { return; }
            var container = document.createElement('div');
            container.className = 'dialogContainer';
            var sheet = document.createElement('div');
            sheet.className = 'actionSheet opened';
            sheet.setAttribute('role', 'dialog');
            sheet.setAttribute('aria-label', 'Item actions');
            var existing = document.createElement('button');
            existing.type = 'button';
            existing.className = 'actionSheetMenuItem';
            existing.setAttribute('data-id', 'addtoplaylist');
            existing.innerHTML = '<span class="actionsheetMenuItemIcon"></span><span class="actionSheetItemText">Add to playlist</span>';
            container.appendChild(sheet);
            sheet.appendChild(existing);
            container.addEventListener('click', function (ev) {
                if (ev.target === container) {
                    container.remove();
                    sheet.dispatchEvent(new Event('close'));
                }
            });
            document.body.appendChild(container);
        });
    </script>
</body>
</html>`;
            res.writeHead(200, { 'Content-Type': MIME['.html'], 'Cache-Control': 'no-cache' });
            return res.end(html);
        }

        res.writeHead(404);
        res.end();
    });

    return {
        start: () => new Promise((resolve) => {
            server.listen(0, '127.0.0.1', () => {
                const { port } = server.address();
                resolve(`http://127.0.0.1:${port}`);
            });
        }),
        stop: () => new Promise((resolve) => server.close(resolve)),
    };
}

async function runAxeWcag2AA(page) {
    await page.addScriptTag({ content: axeSource });
    const results = await page.evaluate(async () => {
        return await window.axe.run(document, {
            runOnly: { type: 'tag', values: ['wcag2a', 'wcag2aa'] },
        });
    });
    const serious = results.violations.filter((v) => v.impact === 'critical' || v.impact === 'serious');
    expect(serious, `axe-core serious/critical violations: ${JSON.stringify(serious, null, 2)}`).toEqual([]);
}

let srv;
let baseUrl;

test.beforeAll(async () => {
    srv = createTestServer();
    baseUrl = await srv.start();
});

test.afterAll(async () => {
    await srv.stop();
});

test('Person Settings renders cleanly without horizontal overflow and passes WCAG 2A/2AA', async ({ page }) => {
    const errors = [];
    page.on('pageerror', (err) => errors.push(String(err)));
    page.on('console', (msg) => {
        if (msg.type() === 'error') { errors.push(msg.text()); }
    });
    page.on('response', (res) => {
        if (res.status() >= 400) { errors.push(`HTTP ${res.status()} ${res.url()}`); }
    });

    await page.addInitScript(({ token, userId, serverBase }) => {
        localStorage.setItem('jellyfin_credentials', JSON.stringify({
            Servers: [{ AccessToken: token, UserId: userId, ManualAddress: `${serverBase}/jf`, DateLastAccessed: Date.now() }],
        }));
    }, { token: SENTINEL.token, userId: SENTINEL.userId, serverBase: baseUrl });

    await page.goto(`${baseUrl}/jf/Babelfin/app`);
    await page.locator('#bf-app .bfui-table-wrap').waitFor({ state: 'visible' });

    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(2);

    await page.keyboard.press('Tab');
    const focusedTag = await page.evaluate(() => document.activeElement?.tagName || '');
    expect(focusedTag).not.toBe('BODY');

    await runAxeWcag2AA(page);
    expect(errors).toEqual([]);
});

test('Admin Dashboard renders cleanly, generates sanitized diagnostic summary, and passes WCAG 2A/2AA', async ({ page }) => {
    const errors = [];
    page.on('pageerror', (err) => errors.push(String(err)));
    page.on('console', (msg) => {
        if (msg.type() === 'error') { errors.push(msg.text()); }
    });
    page.on('response', (res) => {
        if (res.status() >= 400) { errors.push(`HTTP ${res.status()} ${res.url()}`); }
    });

    await page.goto(`${baseUrl}/jf/admin-host`);
    await page.locator('#bfLibraries table').first().waitFor({ state: 'visible' });
    await page.locator('#bfPeople table').waitFor({ state: 'visible' });

    const toolsSummary = page.locator('details[data-fold="tools"] summary');
    await toolsSummary.click();
    const diagButton = page.locator('#bf-group-diagnostics .bfui-disclosure-button');
    await diagButton.click();

    const outputBox = page.locator('#bf-group-diagnostics .bf-diag-output');
    await expect(outputBox).not.toHaveValue('', { timeout: 5000 });
    const summaryText = await outputBox.inputValue();

    expect(summaryText).toContain('10.11.7.0');
    expect(summaryText).toContain('sample contract check note');
    for (const secret of Object.values(SENTINEL)) {
        expect(summaryText).not.toContain(secret);
    }

    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(2);

    await runAxeWcag2AA(page);
    expect(errors).toEqual([]);
});

test('Override dialog appears above Jellyfin layers, passes WCAG 2A/2AA, and Escape restores focus', async ({ page }) => {
    const errors = [];
    page.on('pageerror', (err) => errors.push(String(err)));
    page.on('console', (msg) => {
        if (msg.type() === 'error') { errors.push(msg.text()); }
    });
    page.on('response', (res) => {
        if (res.status() >= 400) { errors.push(`HTTP ${res.status()} ${res.url()}`); }
    });

    await page.goto(`${baseUrl}/jf/client-host#/details?id=cccccccccccccccccccccccccccccccc`);
    const trigger = page.locator('#itemMoreBtn');
    await trigger.focus();
    await trigger.click();

    const menuEntry = page.locator('.bfSheetItem');
    await menuEntry.waitFor({ state: 'visible' });
    await menuEntry.click();

    const dialog = page.locator('.bfDialog');
    await dialog.waitFor({ state: 'visible' });
    await dialog.locator('select, button').first().waitFor({ state: 'visible' });

    const backdropZ = await page.locator('.bfBackdrop').evaluate((el) => Number(getComputedStyle(el).zIndex));
    expect(backdropZ).toBeGreaterThanOrEqual(1000000);

    const focusInDialog = await page.evaluate(() => Boolean(document.activeElement?.closest('.bfDialog')));
    expect(focusInDialog).toBe(true);

    await runAxeWcag2AA(page);

    await page.keyboard.press('Escape');
    await expect(page.locator('.bfDialog')).toHaveCount(0);
    const activeId = await page.evaluate(() => document.activeElement?.id || '');
    expect(activeId).toBe('itemMoreBtn');
    expect(errors).toEqual([]);
});
