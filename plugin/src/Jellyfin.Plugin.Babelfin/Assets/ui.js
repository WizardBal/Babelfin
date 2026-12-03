/* Babelfin shared UI: window.BabelfinUI.
   Reusable pieces for the person's page (app.js), the admin dashboard (dashboard.js) and the injected dialog (client.js):
   an API helper, the "Audio and subtitles" table with its two modes (libraryTable), the table's value readers (tableAudioValue,
   tableSubtitleValue), one column of that table as a dropdown with inherited defaults (tableChoice),
   the list of a person's show and movie overrides (overridesTable), collapsible groups (disclosure, reveal), a labelled
   dropdown of plain options (fieldSelect), the language picker and lists, an ordered list, a Jellyfin item
   search, a confirmation dialog and toasts.
   Plain ES2017 on purpose (old TV browsers run it: no ??, ?. or object spread), no framework, no build step, no external resources.
   Every visible string comes from the caller's translation function t(key, params) (keys "ui.*", "field.*", "enum.*" in
   Assets/i18n/<lang>.json). Styles are injected once, scoped to .bfui-* classes, through --bf-* variables that fall back to Jellyfin's
   theme variables, so nothing relies on the page's body styles.
   Data shapes are the server's (PascalCase, enums as names): SettingsLayer, PersonSettings, LanguageDto, BaseItemDto. */
(function (global) {
    'use strict';

    if (global.BabelfinUI) {
        delete global._bfUi;
        return;
    }

    const REQUIRED_UI = ['ENUMS', 'FIELDS', 'h', 'clear', 'uid', 'api', 'apiError', 'languagePicker', 'fieldSelect', 'libraryTable', 'tableChoice', 'overridesTable', 'confirmDialog', 'toast', 'styled', 'injectStyles'];
    function isCompleteUi(ui) {
        return Boolean(ui) && typeof ui === 'object' && REQUIRED_UI.every(function (key) { return ui[key] !== undefined; });
    }

    const U = global._bfUi;
    if (!isCompleteUi(U)) {
        delete global._bfUi;
        return;
    }
    const styled = U.styled;

    // Version 3 adds apiError, intentPayload, isFieldConflict, conflictPaths, rebaseFields, overridesActions, deepCopy and compactId. The
    // first copy loaded into a window stays, so a page may meet an older one: check a member before calling it.
    global.BabelfinUI = Object.freeze({
        version: 3,
        ENUMS: U.ENUMS,
        FIELDS: U.FIELDS,
        api: U.api,
        problemErrors: U.problemErrors,
        apiError: U.apiError,
        fieldValue: U.fieldValue, setFieldValue: U.setFieldValue, withExpected: U.withExpected,
        expectedHeaders: U.expectedHeaders, problemMessage: U.problemMessage, conflictPanel: U.conflictPanel,
        intentPayload: U.intentPayload, isFieldConflict: U.isFieldConflict, conflictPaths: U.conflictPaths, rebaseFields: U.rebaseFields,
        overridesActions: U.overridesActions,
        deepCopy: U.deepCopy,
        compactId: U.compactId,
        h: U.h,
        clear: U.clear,
        uid: U.uid,
        setTranslator: U.setTranslator,
        isFieldSet: U.isFieldSet,
        clearField: U.clearField,
        setFields: U.setFields,
        fieldForPath: U.fieldForPath,
        languageName: U.languageName,
        languagePicker: styled(U.languagePicker),
        handleLanguagePickerKey: U.handleLanguagePickerKey,
        languageChooser: styled(U.languageChooser),
        languageList: styled(U.languageList),
        orderedList: styled(U.orderedList),
        fieldSelect: styled(U.fieldSelect),
        libraryTable: styled(U.libraryTable),
        tableChoice: styled(U.tableChoice),
        genreRows: styled(U.genreRows),
        isGenreRow: U.isGenreRow,
        mergeGenreRows: U.mergeGenreRows,
        choiceStatus: styled(U.choiceStatus),
        overridesTable: styled(U.overridesTable),
        automaticPerLibrary: U.automaticPerLibrary,
        tableLanguages: U.tableLanguages,
        tableAudioValue: U.tableAudioValue,
        tableSubtitleValue: U.tableSubtitleValue,
        writeTableAudio: U.writeTableAudio,
        writeTableSubtitles: U.writeTableSubtitles,
        disclosure: styled(U.disclosure),
        reveal: U.reveal,
        switchControl: styled(U.switchControl),
        infoTip: styled(U.infoTip),
        itemSearch: styled(U.itemSearch),
        describeItem: U.describeItem,
        confirm: U.confirmDialog,
        toast: U.toast,
        injectStyles: U.injectStyles
    });

    delete global._bfUi;
})(typeof window !== 'undefined' ? window : this);
