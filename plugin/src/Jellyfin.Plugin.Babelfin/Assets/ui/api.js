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

    // ----- API helper -----

    /** Normalises ApiProblem.Errors ([{ Path, Message }]) and ASP.NET's { errors: { path: [messages] } } to [{ path, message }]. */
    // Resolve field-intent paths against either casing used by the API, including stable library ids.
    function missingFieldDefault(path) {
        if (path === 'seed.confirmed') { return false; }
        return path.slice(-14) === '.originalAudio' ? 'Auto' : null;
    }

    function fieldValue(doc, path) {
        let value = doc;
        const parts = path.split('.');
        if (parts[0] === 'libraries' && parts.length > 1) {
            const rows = doc && (doc.Libraries || doc.libraries) || [];
            value = rows.find(function (row) { return String(row.LibraryId || row.libraryId || '').replace(/-/g, '').toLowerCase() === parts[1]; });
            parts.splice(0, 2);
        }
        parts.forEach(function (part) {
            const key = value && Object.keys(value).find(function (key) { return key.toLowerCase() === part.toLowerCase(); });
            value = key ? value[key] : null;
        });
        if (value === undefined || value === null) { return missingFieldDefault(path); }
        return value;
    }

    function setFieldValue(doc, path, value) {
        const parts = path.split('.');
        let holder = doc;
        if (parts[0] === 'libraries' && parts.length > 1) {
            const rows = doc.Libraries = doc.Libraries || [];
            holder = rows.find(function (row) { return String(row.LibraryId || '').replace(/-/g, '').toLowerCase() === parts[1]; });
            if (!holder) { holder = { LibraryId: parts[1], Settings: {} }; rows.push(holder); }
            parts.splice(0, 2);
        }
        parts.forEach(function (part, index) {
            const key = Object.keys(holder).find(function (key) { return key.toLowerCase() === part.toLowerCase(); }) || part.charAt(0).toUpperCase() + part.slice(1);
            if (index === parts.length - 1) { holder[key] = value === undefined ? null : JSON.parse(JSON.stringify(value)); }
            else { holder[key] = holder[key] || {}; holder = holder[key]; }
        });
    }

    function expectedValues(original, fields) {
        function camel(value) {
            if (Array.isArray(value)) { return value.map(camel); }
            if (value && typeof value === 'object') {
                const out = {};
                Object.keys(value).forEach(function (key) { out[key.charAt(0).toLowerCase() + key.slice(1)] = camel(value[key]); });
                return out;
            }
            return value;
        }
        const values = {};
        fields.forEach(function (path) { values[path] = camel(fieldValue(original, path)); });
        return values;
    }

    function withExpected(body, original, fields) {
        const submitted = Object.assign({}, body);
        submitted.ExpectedValues = expectedValues(original, fields);
        return submitted;
    }

    // Retained for older integrations; the bundled pages use body metadata to avoid header limits.
    function expectedHeaders(original, fields) {
        const values = expectedValues(original, fields);
        // Encode UTF-8 without depending on a newer browser's TextEncoder or btoa extensions.
        const bytes = encodeURIComponent(JSON.stringify(values)).replace(/%([0-9A-F]{2})/g, function (_, hex) { return String.fromCharCode(parseInt(hex, 16)); });
        const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_';
        let encoded = '', buffer = 0, bits = 0;
        for (let i = 0; i < bytes.length; i++) {
            buffer = (buffer << 8) | bytes.charCodeAt(i); bits += 8;
            while (bits >= 6) { bits -= 6; encoded += alphabet[(buffer >>> bits) & 63]; }
        }
        if (bits) { encoded += alphabet[(buffer << (6 - bits)) & 63]; }
        return { 'X-Babelfin-Expected': encoded };
    }

    function problemMessage(t, body, fallback) {
        const code = body && (body.Code || body.code);
        const key = 'api.' + code;
        const translated = code && t && t(key);
        return translated && translated !== key ? translated : body && (body.Message || body.message || body.Title || body.title) || fallback || '';
    }

    // ----- Field-intent saves (the person page, the dashboard's server settings and its People editor) -----

    /** The body a field-intent save sends: with the baseline's values of the named fields (ExpectedValues), or as it is when force is true ("Keep mine"). */
    function intentPayload(body, original, fields, force) {
        return force === true ? body : withExpected(body, original, fields);
    }

    /** Whether a failed save is the field-conflict answer: 409 with Code "field-conflict" (someone else changed a field this save names). */
    function isFieldConflict(status, body) {
        return status === 409 && !!body && (body.Code || body.code) === 'field-conflict';
    }

    /** The field paths a field-conflict answer names. */
    function conflictPaths(problem) {
        return problem.ConflictingPaths || problem.conflictingPaths || [];
    }

    /** "Reload": takes each conflicting path's value from the server's fresh document into every given document (the draft and its baseline), in order. */
    function rebaseFields(fresh, paths, docs) {
        paths.forEach(function (path) {
            docs.forEach(function (doc) { setFieldValue(doc, path, fieldValue(fresh, path)); });
        });
    }

    function conflictPanel(options) {
        const o = options, p = o.problem, t = o.t;
        const paths = conflictPaths(p);
        const actor = p.LastChangedBy || p.lastChangedBy;
        const name = p.LastChangedByName || p.lastChangedByName || o.actor || (actor === 'admin' ? t('conflict.admin') : t('conflict.someone'));
        const panel = h('div', { class: 'bfui bf-conflict', role: 'alert', tabindex: '-1' },
            h('p', { text: t('conflict.message', { name: name, fields: paths.map(function (path) { return o.label ? o.label(path) : t('conflict.settings'); }).filter(function (value, i, list) { return list.indexOf(value) === i; }).join(', ') }) }));
        const reload = h('button', { type: 'button', class: 'bfui-btn', 'data-conflict': 'reload', text: t('conflict.reload') });
        const keep = h('button', { type: 'button', class: 'bfui-btn', 'data-conflict': 'keep', text: t('conflict.keep') });
        [reload, keep].forEach(function (button, i) {
            button.addEventListener('click', function () {
                reload.disabled = keep.disabled = true;
                Promise.resolve().then(i ? o.keep : o.reload).catch(function (err) {
                    reload.disabled = keep.disabled = false;
                    if (o.error) { o.error(err); }
                });
            });
        });
        panel.appendChild(h('div', { class: 'bfui-actions' }, reload, keep));
        return panel;
    }

    function problemErrors(body) {
        if (!body || typeof body !== 'object') {
            return [];
        }
        const raw = body.Errors || body.errors;
        if (Array.isArray(raw)) {
            return raw.map(function (e) { return { path: String(e.Path || e.path || ''), message: String(e.Message || e.message || '') }; });
        }
        if (raw && typeof raw === 'object') {
            const list = [];
            Object.keys(raw).forEach(function (path) {
                [].concat(raw[path]).forEach(function (message) { list.push({ path: path.replace(/^\$\.?/, ''), message: String(message) }); });
            });
            return list;
        }
        return [];
    }

    /** The error the API helper throws: status (0 = network), body (parsed JSON or text), errors ([{ path, message }]), itemIds. */
    function apiError(status, body, message) {
        const error = new Error(message || ('HTTP ' + status));
        error.name = 'BabelfinApiError';
        error.status = status;
        error.body = body;
        error.errors = problemErrors(body);
        error.itemIds = (body && typeof body === 'object' && (body.ItemIds || body.itemIds)) || null;
        return error;
    }

    /**
     * api(baseUrl, authHeaderFn): { url(path, query), request(method, path, body, query, init), getJSON(path, query, init),
     * putJSON(path, body, query), postJSON(path, body, query), deleteJSON(path, query) }.
     * Paths are relative to the server's base URL ("/Babelfin/Me/Settings", "/Items"). authHeaderFn returns the Authorization value
     * (a string), a headers object, or null. Answers: parsed JSON, text, or null for an empty body; failures throw an error with
     * status, body, errors and itemIds (see apiError); an aborted request rethrows the AbortError.
     */
    function trimTrailingSlashes(text) {
        let end = text.length;
        while (end > 0 && text.charAt(end - 1) === '/') { end--; }
        return text.slice(0, end);
    }

    function buildApiHeaders(authHeaderFn, hasBody, initHeaders) {
        const headers = { Accept: 'application/json' };
        const auth = typeof authHeaderFn === 'function' ? authHeaderFn() : null;
        if (typeof auth === 'string' && auth) {
            headers.Authorization = auth;
        } else if (auth && typeof auth === 'object') {
            Object.assign(headers, auth);
        }
        Object.assign(headers, initHeaders);
        if (hasBody) {
            headers['Content-Type'] = 'application/json';
        }
        return headers;
    }

    function tryParseApiResponse(text) {
        if (!text) {
            return null;
        }
        try {
            return JSON.parse(text);
        } catch (e) {
            return text;
        }
    }

    function api(baseUrl, authHeaderFn) {
        const root = trimTrailingSlashes(String(baseUrl || ''));

        function url(path, query) {
            let full = root + (String(path).charAt(0) === '/' ? '' : '/') + path;
            if (query) {
                const parts = [];
                Object.keys(query).forEach(function (key) {
                    const value = query[key];
                    if (value === null || value === undefined || value === '') {
                        return;
                    }
                    parts.push(encodeURIComponent(key) + '=' + encodeURIComponent(Array.isArray(value) ? value.join(',') : String(value)));
                });
                if (parts.length) {
                    full += (full.indexOf('?') >= 0 ? '&' : '?') + parts.join('&');
                }
            }
            return full;
        }

        async function request(method, path, body, query, init) {
            const headers = buildApiHeaders(authHeaderFn, body !== undefined, init && init.headers);
            const options = Object.assign({ method: method, credentials: 'same-origin' }, init || {});
            options.headers = headers;
            if (body !== undefined) {
                options.body = JSON.stringify(body);
            }
            let response;
            let text;
            try {
                response = await fetch(url(path, query), options);
                text = await response.text();
            } catch (e) {
                if (e && e.name === 'AbortError') {
                    throw e;
                }
                throw apiError(0, null, e && e.message);
            }
            const data = tryParseApiResponse(text);
            if (!response.ok) {
                const message = data && typeof data === 'object' ? (data.Message || data.message || data.title) : null;
                throw apiError(response.status, data, message || ('HTTP ' + response.status));
            }
            return data;
        }

        return {
            url: url,
            request: request,
            getJSON: function (path, query, init) { return request('GET', path, undefined, query, init); },
            putJSON: function (path, body, query, init) { return request('PUT', path, body === undefined ? null : body, query, init); },
            postJSON: function (path, body, query) { return request('POST', path, body === undefined ? null : body, query); },
            deleteJSON: function (path, query) { return request('DELETE', path, undefined, query); }
        };
    }

    U.fieldValue = fieldValue;
    U.setFieldValue = setFieldValue;
    U.expectedValues = expectedValues;
    U.withExpected = withExpected;
    U.expectedHeaders = expectedHeaders;
    U.problemMessage = problemMessage;
    U.intentPayload = intentPayload;
    U.isFieldConflict = isFieldConflict;
    U.conflictPaths = conflictPaths;
    U.rebaseFields = rebaseFields;
    U.conflictPanel = conflictPanel;
    U.problemErrors = problemErrors;
    U.apiError = apiError;
    U.api = api;
})(typeof window !== 'undefined' ? window : this);
