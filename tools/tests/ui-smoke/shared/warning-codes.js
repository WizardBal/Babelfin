'use strict';
// The warning codes a successful save can come back with (the person page reads them from the answer's Warnings, the dashboard from
// the X-Babelfin-Warning header). Each has a "warning.<code>" key in Assets/i18n/en.json and Assets/i18n-admin/en.json.
module.exports = Object.freeze(['remember-flags-not-changed', 'remember-flags-not-restored']);
