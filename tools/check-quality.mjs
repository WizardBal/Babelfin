import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const ESLINT_BIN = path.join(ROOT, 'node_modules/eslint/bin/eslint.js');
const STYLELINT_BIN = path.join(ROOT, 'node_modules/stylelint/bin/stylelint.mjs');
const ASSET_DIR = 'plugin/src/Jellyfin.Plugin.Babelfin/Assets';

function runJson(bin, args) {
    const res = spawnSync(process.execPath, [bin, ...args], {
        cwd: ROOT,
        encoding: 'utf8',
        stdio: ['ignore', 'pipe', 'pipe'],
        maxBuffer: 32 * 1024 * 1024,
    });
    if (res.error) {
        throw res.error;
    }
    const raw = (res.stdout || '').trim() || (res.stderr || '').trim();
    if (!raw) {
        throw new Error(`${path.basename(bin)} produced no output (status ${res.status})`);
    }
    return { status: res.status, report: JSON.parse(raw) };
}

function relPosix(filePath) {
    return path.relative(ROOT, path.resolve(ROOT, filePath)).replace(/\\/g, '/');
}

function collectEslintIssues() {
    const { status, report } = runJson(ESLINT_BIN, ['--max-warnings', '0', '--format', 'json', ASSET_DIR]);
    const issues = [];
    for (const entry of report) {
        const file = relPosix(entry.filePath);
        for (const msg of entry.messages || []) {
            issues.push(`${file}:${msg.line || 0}:${msg.column || 0} [${msg.ruleId || 'fatal'}] ${msg.message}`);
        }
    }
    if (status !== 0 && issues.length === 0) {
        issues.push(`eslint exited with status ${status}`);
    }
    return issues;
}

function collectStylelintIssues() {
    const { status, report } = runJson(STYLELINT_BIN, ['--max-warnings', '0', '--formatter', 'json', `${ASSET_DIR}/**/*.css`]);
    const issues = [];
    for (const entry of report) {
        const file = relPosix(entry.source);
        for (const msg of entry.warnings || []) {
            issues.push(`${file}:${msg.line || 0}:${msg.column || 0} [${msg.rule || 'error'}] ${msg.text}`);
        }
    }
    if (status !== 0 && issues.length === 0) {
        issues.push(`stylelint exited with status ${status}`);
    }
    return issues;
}

const eslintIssues = collectEslintIssues();
const stylelintIssues = collectStylelintIssues();
const allIssues = [...eslintIssues, ...stylelintIssues];

if (allIssues.length > 0) {
    console.error(`Quality checks failed (${allIssues.length} issue(s)):`);
    for (const issue of allIssues) {
        console.error('  ' + issue);
    }
    process.exit(1);
}

console.log('Quality checks passed (0 ESLint issues, 0 Stylelint issues).');
