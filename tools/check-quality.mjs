import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const BASELINE_PATH = path.join(ROOT, 'tools/quality-baseline.json');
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
    return JSON.parse(raw);
}

function relPosix(filePath) {
    return path.relative(ROOT, path.resolve(ROOT, filePath)).replace(/\\/g, '/');
}

function sortCounts(map) {
    const out = {};
    for (const file of Object.keys(map).sort()) {
        const rules = {};
        for (const rule of Object.keys(map[file]).sort()) {
            rules[rule] = map[file][rule];
        }
        if (Object.keys(rules).length > 0) {
            out[file] = rules;
        }
    }
    return out;
}

function collectEslint() {
    const report = runJson(ESLINT_BIN, ['--format', 'json', ASSET_DIR]);
    const warnings = {};
    const errors = [];
    for (const entry of report) {
        const file = relPosix(entry.filePath);
        for (const msg of entry.messages || []) {
            if (msg.severity === 2 || msg.fatal) {
                errors.push(`${file}:${msg.line || 0}:${msg.column || 0} ${msg.ruleId || 'fatal'}: ${msg.message}`);
            } else {
                const rule = msg.ruleId || 'unknown';
                warnings[file] ??= {};
                warnings[file][rule] = (warnings[file][rule] || 0) + 1;
            }
        }
    }
    return { warnings: sortCounts(warnings), errors };
}

function collectStylelint() {
    const report = runJson(STYLELINT_BIN, ['--formatter', 'json', `${ASSET_DIR}/*.css`]);
    const warnings = {};
    const errors = [];
    for (const entry of report) {
        const file = relPosix(entry.source);
        for (const msg of entry.warnings || []) {
            if (msg.severity === 'error') {
                errors.push(`${file}:${msg.line || 0}:${msg.column || 0} ${msg.rule || 'error'}: ${msg.text}`);
            } else {
                const rule = msg.rule || 'unknown';
                warnings[file] ??= {};
                warnings[file][rule] = (warnings[file][rule] || 0) + 1;
            }
        }
    }
    return { warnings: sortCounts(warnings), errors };
}

function compareSection(name, baseline, current) {
    const regressions = [];
    for (const file of Object.keys(current).sort()) {
        const prevFile = baseline?.[file] || {};
        for (const [rule, count] of Object.entries(current[file])) {
            const allowed = prevFile[rule] || 0;
            if (count > allowed) {
                regressions.push(`${name} ${file} [${rule}]: ${allowed} -> ${count}`);
            }
        }
    }
    return regressions;
}

function totalWarnings(section) {
    let sum = 0;
    for (const rules of Object.values(section)) {
        for (const count of Object.values(rules)) {
            sum += count;
        }
    }
    return sum;
}

const update = process.argv.includes('--update');
const eslintResult = collectEslint();
const stylelintResult = collectStylelint();
const hardErrors = [...eslintResult.errors, ...stylelintResult.errors];

if (hardErrors.length > 0) {
    console.error('Quality check found hard lint errors:');
    for (const err of hardErrors) {
        console.error('  ' + err);
    }
    process.exit(1);
}

const snapshot = {
    eslint: eslintResult.warnings,
    stylelint: stylelintResult.warnings,
};

if (update) {
    fs.writeFileSync(BASELINE_PATH, JSON.stringify(snapshot, null, 2) + '\n', 'utf8');
    console.log(
        `Updated ${relPosix(BASELINE_PATH)} (eslint warnings: ${totalWarnings(snapshot.eslint)}, stylelint warnings: ${totalWarnings(snapshot.stylelint)}).`,
    );
    process.exit(0);
}

if (!fs.existsSync(BASELINE_PATH)) {
    console.error(`Missing ${relPosix(BASELINE_PATH)}; run "npm run lint:update-baseline".`);
    process.exit(1);
}

const baseline = JSON.parse(fs.readFileSync(BASELINE_PATH, 'utf8'));
const regressions = [
    ...compareSection('eslint', baseline.eslint, snapshot.eslint),
    ...compareSection('stylelint', baseline.stylelint, snapshot.stylelint),
];

if (regressions.length > 0) {
    console.error('Quality ratchet failed (warning count increased):');
    for (const item of regressions) {
        console.error('  ' + item);
    }
    process.exit(1);
}

console.log(
    `Quality ratchet passed (eslint warnings: ${totalWarnings(snapshot.eslint)}/${totalWarnings(baseline.eslint || {})}, stylelint warnings: ${totalWarnings(snapshot.stylelint)}/${totalWarnings(baseline.stylelint || {})}).`,
);
