// Terminology check shared by person/validate-i18n.js and admin/validate.js.
// For each concept in glossary.json, every string whose English matches the concept's
// pattern must contain one of the locale's terms, so library cannot drift to collection,
// burned-in to embedded, or signs and songs to a second name.
const fs = require('fs');
const path = require('path');

const GLOSSARY = JSON.parse(fs.readFileSync(path.join(__dirname, 'glossary.json'), 'utf8'));
const fold = (text) => String(text).normalize('NFC').toLowerCase();

function checkGlossary(dir, label, fail) {
    const english = JSON.parse(fs.readFileSync(path.join(dir, 'en.json'), 'utf8'));
    const files = fs.readdirSync(dir).filter((f) => f.endsWith('.json') && f !== 'en.json').sort();
    for (const file of files) {
        const locale = file.slice(0, -5);
        const rulesFor = GLOSSARY.aliases[locale] || locale;
        let table;
        try { table = JSON.parse(fs.readFileSync(path.join(dir, file), 'utf8')); } catch (e) { continue; }
        for (const [concept, spec] of Object.entries(GLOSSARY.concepts)) {
            const terms = spec.terms[rulesFor];
            if (!Array.isArray(terms) || !terms.length) { fail(label + '/' + file + ' has no glossary term for ' + concept); continue; }
            const pattern = new RegExp(spec.english, 'i');
            for (const [key, text] of Object.entries(english)) {
                if (typeof text !== 'string' || !pattern.test(text) || typeof table[key] !== 'string') { continue; }
                const value = fold(table[key]);
                if (!terms.some((term) => value.includes(fold(term)))) {
                    fail(label + '/' + file + ' ' + key + ' says "' + concept + '" without the glossary term (' + terms.join(' / ') + '): ' + table[key]);
                }
            }
        }
    }
}

module.exports = { checkGlossary, GLOSSARY };
