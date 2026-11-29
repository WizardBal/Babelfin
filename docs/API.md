# Babelfin HTTP API

These routes support integrations and diagnostics in addition to the settings pages. Prefix each path with the Jellyfin base URL and `/Babelfin`. Use a Jellyfin access token in the `X-Emby-Token` header. Do not put tokens in shared URLs or logs.

Settings and diagnostic routes require authentication. A `Me` route always acts as the signed-in person. `Admin` routes require a Jellyfin administrator. Items hidden from a person are reported as not found. Static assets and the health ping have separate access rules.

## Personal settings

| Method and path | Purpose |
| --- | --- |
| `GET Me/Settings` | Stored settings, inherited defaults and visible libraries. |
| `PUT Me/Settings?keepOverrides=true` | Save settings while retaining the latest show/movie overrides and burned-in flags. Send the settings document, not the whole GET response. |
| `GET Me/Effective?itemId={itemId}` | Resolved preferences and the source of each field. |
| `GET Me/Libraries` | Visible libraries without server folder paths. |
| `GET Me/Explain?itemId={itemId}&mediaSourceId={optionalSourceId}` | Decisions and explanations for a visible item. |
| `GET Me/Choice?itemId={itemId}&mediaSourceId={optionalSourceId}` | Chosen stream indices and languages for a visible item. |
| `GET Me/ChoiceStatus` | Whether the person has preferences that affect track selection. |
| `GET Me/Activity?limit={count}&kind={optionalKind}` | The person's activity since Jellyfin last started, newest first, from the shared 5,000-entry memory ring. Default 50, maximum 200 per request. |
| `GET Me/Export` | Export personal settings. |
| `POST Me/Import` | Validate and import a personal export. |
| `POST Me/Reset` | Remove personal preferences. `HandleNextEpisode` returns to its default, `true`. |

The existing JSON field names `Understood` and `Reads` mean **My languages** and **Languages for subtitles**. Language codes are listed by `GET Languages`. Keep codes from that catalogue rather than translating them.

`HandleNextEpisode` defaults to `true`. While it is `true` and Babelfin is enabled for the server and the person, Babelfin turns off the person's Jellyfin `RememberAudioSelections` and `RememberSubtitleSelections` (**Set audio track based on previous item** and **Set subtitle track based on previous item**) and records their values; setting it to `false` writes the recorded values back. A person document stored with an older `SchemaVersion` is upgraded when first read or imported, and that upgrade sets `HandleNextEpisode` to `true` once; a later `false` is kept.

Genre rows match one positive genre name and set audio/subtitle table fields. Other stored rule shapes are retained for backup compatibility and remain inactive.

An unset field inherits its default. Explicit video-default audio is `AudioChain: [{"Kind":"VideoDefault"}]`. An ordered language preference is an array of `Language` steps followed by `VideoDefault`. The settings pages can generate valid documents for each supported choice.

## Save only edited fields

The personal, administrator-per-person and server settings PUT routes accept an optional `fields` query. Send the usual settings document and name only the changed properties, for example:

```text
PUT Me/Settings?keepOverrides=true&fields=everyday.reads,everyday.audioChain
PUT Admin/Users/{userId}/Settings?keepOverrides=true&fields=everyday.memory
PUT Admin/Settings?fields=keywords.commentaryWords,everyday.unlabelledAudio
```

Field paths use exact camelCase even when the body uses Jellyfin's PascalCase. The server applies these fields to its latest document under the write lock. Unlisted fields are preserved; a named nullable field set to `null` inherits, `[]` explicitly clears a list, and `false` remains an explicit value. Without expected values in the body or legacy header, two writers changing the same named field use the last accepted value.

Use `everyday.<field>` and, for an administrator editing a person, `locks.<field>`; whole-object `everyday` or `locks` intent is rejected. Personal callers cannot edit locks. Library cells use stable IDs:

```text
fields=libraries.{libraryId}.settings.audioChain,libraries.{libraryId}.settings.subtitleLanguages
```

The body keeps its normal `Libraries` array. Only the named leaves of matching rows change; other rows, hidden fields and concurrent changes survive. Omitting that row from the body clears only the named leaf. Administrators can also name `libraries.{libraryId}.originalAudio`.

The New users language editor uses `newUserTemplate.everyday.understood`. This changes only that language list, retaining the latest hidden template preferences. A `null` list clears it without deleting other template settings.

Person-facing settings responses, personal exports and field-conflict problems identify administrator changes as `admin` without the administrator account ID or name. Administrator responses retain the full identity.

Other explicitly named list fields are atomic replacements. Omitting `fields` uses the legacy settings save on all three routes: only the top-level properties present in the body change, each replaced as a whole, and every omitted top-level property keeps its stored value. On `PUT Admin/Settings`, validation runs on the merged result. An explicitly present empty list or `null` clears an editable list; `null` also clears nullable fields. Empty, overlapping, unknown or server-owned paths, or more than 100 paths, return `400`. `keepOverrides=true` preserves both stored overrides and burned-in flags; use their dedicated endpoints to remove them.

## Show and movie overrides

| Method and path | Purpose |
| --- | --- |
| `GET Me/Overrides` | List stored explicit and remembered overrides. |
| `GET Me/Overrides/Target/{itemId}` | Resolve a movie/video or the whole show containing a season/episode. Returns the target, inherited settings and any existing override. |
| `PUT Me/Overrides/{itemId}?scope={scope}` | Save a settings layer for the target. Use `Series` for a show and `Title` for a movie/video. |
| `DELETE Me/Overrides/{itemId}?scope={scope}` | Remove one stored override. A missing or invalid item ID must never mean remove all. |
| `DELETE Me/Overrides/All` | Explicitly remove all overrides for the signed-in person. |
| `GET Me/Overrides/Missing?after={optionalGuid}` | Report a bounded page of missing item references without changing settings. |
| `POST Me/Overrides/Prune?after={optionalGuid}` | Deprecated alias of `GET Me/Overrides/Missing`, kept for older clients; same report. |

An override needs explicit settings or a remembered track change. An entry left with neither, whether from `PUT Me/Overrides/{itemId}` with an empty layer or from an `Overrides` list in `PUT Me/Settings` or `POST Me/Import`, has no effect and is not stored; the `PUT` still answers `200` with that entry.

The bare `DELETE Me/Overrides` route is not supported. The final `/All` segment is required for bulk removal. Validate IDs before constructing single-item requests.

Burned-in flags are separate from track overrides: `POST Me/BurnedIn/{itemId}?scope={scope}` and `DELETE Me/BurnedIn/{itemId}?scope={scope}`. Removing an override does not remove a burned-in flag.

## Administration

| Method and path | Purpose |
| --- | --- |
| `GET Admin/Settings`, `PUT Admin/Settings` | Read or save server defaults. |
| `GET Admin/Defaults` | Shipped defaults for restore controls. |
| `GET Admin/Users` | People and their preference summaries. |
| `GET Admin/Users/{userId}/Settings`, `PUT Admin/Users/{userId}/Settings?keepOverrides=true` | Read or save one person's settings. |
| `GET Admin/Users/{userId}/Defaults` | Defaults inherited by that person. |
| `GET Admin/Users/{userId}/Overrides` | Overrides as visible to that person. |
| `DELETE Admin/Users/{userId}/Overrides/{itemId}?scope={scope}` | Remove one override. |
| `DELETE Admin/Users/{userId}/Overrides/All` | Explicitly remove all of that person's overrides. |
| `GET Admin/Users/{userId}/Overrides/Missing?after={optionalGuid}` | Report missing item references for that person without changing settings. |
| `POST Admin/Users/{userId}/Overrides/Prune?after={optionalGuid}` | Deprecated alias of `GET Admin/Users/{userId}/Overrides/Missing`, kept for older clients; same report. |
| `POST Admin/Users/{userId}/CopyTo/{targetUserId}` | Copy supported preferences without replacing the target's locks or remembered track changes. |
| `GET Admin/Apps` | Detected and configured client behavior. |
| `GET Admin/Status` | Plugin status and integration diagnostics. `wrapped` tells whether Jellyfin uses Babelfin's media source manager wrapper (it is false when another component replaced it); `contractProblems` lists the Jellyfin members Babelfin relies on that the running server lacks, each with the feature that is off, and is empty when all is well. |
| `GET Admin/Playback` | Playback sessions currently followed by Babelfin. |
| `GET Admin/Libraries`, `POST Admin/Libraries/Refresh` | Inspect or refresh library facts. |
| `GET Admin/Activity?limit={count}&kind={optionalKind}&userId={optionalUserId}` | Filter activity since Jellyfin last started, newest first, from the 5,000-entry memory ring. Default 100, maximum 5,000 per request. |
| `GET Admin/Export`, `POST Admin/Import` | Back up or validate and restore settings. Export accepts `allowPartial=true` to report and skip unreadable accounts. |
| `POST Admin/ResetAll` | Back up settings, then reset users. `allowPartial=true` permits readable accounts to proceed while unavailable accounts remain untouched. |
| `POST Admin/Users/{userId}/BurnedIn/{itemId}/Approve` | Approve a reported burned-in subtitle language. |
| `POST Admin/Simulate` | Start an asynchronous check for a selected person and item/search. |
| `GET Admin/Simulate/{jobId}`, `DELETE Admin/Simulate/{jobId}` | Poll or cancel that check. |
| `GET Admin/ChoiceStatus` | Whether server defaults affect selection. |
| `GET Admin/Migrations` | Settings changes made by an upgrade that await acknowledgement: one entry for the server (`UserId` null) and one per person, each with `Name` and the list of `Changes`. |
| `POST Admin/Migrations/Acknowledge` | Clear those notes for the server and every person. Returns `204`. |

`PreferPlayableTracks` (default `true`) is a server setting of `GET`/`PUT Admin/Settings`, with the edited-field path `preferPlayableTracks`. While it is `true`, a `POST Items/{itemId}/PlaybackInfo` request uses the device profile in its body, or else the profile the app registered with Jellyfin, to prefer, among tracks that match the person's preferences equally, one the app can play without converting. A request made before playback that names Babelfin's device-free choice is changed to that track, unless the person changed that stream by hand; during playback, a request naming it is a change by hand. A remembered change, avoided tracks, the language order and the subtitle kind are never overridden. Item pages, `Me/Explain`, `Me/Choice` and Check a title use the device-free choice. Compatibility mode writes the device-free choice when playback starts; while the person's Jellyfin setting to remember tracks is on, Jellyfin then records the track the app plays.

## Partial backups, reset and maintenance

Import files use the export JSON contract independently of the host's request naming policy: both camelCase exports and PascalCase documents are accepted, including compact and hyphenated GUIDs. Downloaded exports retain their existing format. Empty or unrelated JSON objects are rejected instead of being reported as applied. Preview the file before applying it.

Full export/reset retains the strict failure behavior when an account cannot be read safely. A person's settings file that cannot be parsed is renamed to `<userId>.json.corrupt-<ticks>` in Babelfin's `users` folder. Such a quarantined account remains reported, also after a restart, until its settings are repaired: its settings endpoints, strict export and strict reset return `409` with code `damaged-settings`. Playback meanwhile uses temporary defaults held in memory, writes nothing and does not end the report; the server log says so once per account. Two actions repair the account: an applied `POST Admin/Import` whose file contains a valid document for that person, or a valid settings file placed at `<userId>.json`. The person's own saves, the administrator's per-person saves and Reset all remain refused until then. The recovery archive is kept after a repair and is acknowledged in `<userId>.json.quarantine-ack`, so the report ends. Newer-format documents are omitted with an explicit incomplete-backup warning rather than exported with unknown fields lost. With `allowPartial=true`, an export includes `Complete: false` and `SkippedUsers` entries with account IDs, names and reasons. An incomplete export is not a backup of every account. Reset only processes successfully backed-up account snapshots; accounts changed since backup are retained and reported. Inspect `FailedUsers`, `FailedNames`, `SkippedUsers`, `AdminReset` and `AdminResetReason` as well as the HTTP status. Never treat a partial response as an all-settings reset.

Missing-item reports inspect at most 500 distinct item IDs per call and return `Ready`, `SkippedReason`, `MissingOverrides`, `MissingBurnedIn`, `MissingItemIds` and optional `NextAfter`. The `POST …/Overrides/Prune` routes are deprecated aliases that return the same report; use the `GET …/Overrides/Missing` routes. The response also carries `RemovedOverrides` and `RemovedBurnedIn` (always `0`), `ReportOnly` (always `true`) and `BackupFile` (always null, so usually omitted); they are kept only for compatibility with older clients and say nothing about the library. Continue with `NextAfter` until it is absent. Existence checks are global, so an item hidden from the person is not reported as deleted. A skipped report returns **200 with `Ready: false`**. No settings, overrides, burned-in flags or recovery exports are changed.

The **Babelfin: report missing-item overrides** scheduled task provides the same report daily and through Jellyfin's manual Run control. It has no startup trigger and skips active scans or empty/unavailable library readiness checks. A report can read a newer-format document only as far as safely supported; unavailable accounts are skipped with a reason.

## Concurrent edits

For edited-field PUTs, include an `expectedValues` object in the otherwise unchanged flat settings body. Its keys are the same camelCase field paths listed in `fields`; its values are the original values loaded before editing, for example `{"everyday.subtitleLanguages":["en"]}`. Compare original values, not the proposed replacements. The server compares them with the latest stored fields under the write lock. This request-only metadata is never saved or exported; it is limited to 8 MiB of UTF-8 JSON and requires `fields`. Missing metadata retains the legacy unconditional-save contract used by Keep mine. The legacy `X-Babelfin-Expected` base64url header remains accepted, but HTTP server and proxy header limits make it unsuitable for larger tables. Supply expectations in the body or the header, never both; null, duplicate metadata properties and missing or additional field paths return 400.

For example, a `PUT Me/Settings?fields=everyday.subtitleLanguages` changing an original list of `["en"]` to `["de"]` sends:

```json
{
  "Everyday": { "SubtitleLanguages": ["de"] },
  "ExpectedValues": { "everyday.subtitleLanguages": ["en"] }
}
```

A mismatch returns `409` with code `field-conflict`, the conflicting paths and information about the last change. No fields are saved. The settings pages offer **Reload** to replace only conflicting draft fields, or **Keep mine** to resend the edited fields without expected values in either transport. A change to a different field does not conflict. Person documents record the last successful change's timestamp and actor. Dedicated override and burned-in endpoints do not use this expected-values check. Legacy callers that omit both body metadata and the header retain the usual save behavior.

## Import and recovery responses

Import previews serialize `StorageBlocked` when a person's stored settings cannot be read. Damaged settings that were quarantined do not block an import: the preview marks that person as `create` with a warning, and applying it repairs the account. Do not offer Apply for such a preview, even if other people could be updated. A failure containing only `Applied: false` is not an import report; keep the last preview unless an actual `Import` report is returned.

When an applied import cannot save the server settings, people are still imported and the report's `Admin` carries `Reason` and `Code`: `settings-changed` when an administrator changed the server settings during the import (reload the preview and retry), `storage-unavailable` when they could not be written. Apps that playback discovers or marks as seen meanwhile are not treated as a change, here or by Reset all.

Copy settings saves the target's current document in a restorable export first and returns its backup filename. References to items hidden from the target are preserved. Reset-all responses identify their backup by filename and a path relative to Babelfin's data folder, never by an absolute server path.

## Responses and safety

Request bodies are limited to 8 MiB for `PUT Me/Settings`, `POST Me/Import` and `PUT Me/Overrides/{itemId}`, and to 128 MiB for `POST Admin/Import`; a larger body is refused with `413` and code `request-too-large`.

Jellyfin normally serializes property names in PascalCase. A successful deletion returns `204`; authentication and elevation failures return `401` or `403`. Invalid input returns `400`, invisible or missing targets return `404`, and busy simulator jobs can return `409`. Unavailable, unreadable, damaged or newer-format settings also return an actionable `409`; the original file remains untouched. A temporarily unavailable library returns `503` with code `library-unavailable`; retry later. Known API errors also carry stable codes such as `newer-format`, `account-recreated`, `invalid-settings` and `field-conflict`, which the settings pages translate. Unknown codes retain their server message. Reload after a concurrent account/settings change rather than treating the request as saved. Inspect the response body for validation details and partial-reset failures.

A save can succeed with a warning. The settings were saved; only Jellyfin's "Set audio track based on previous item" and "Set subtitle track based on previous item" could not be updated, and Babelfin tries again on the next save or when Jellyfin restarts. `PUT Me/Settings` and `POST Me/Import` then include `Warnings`, a list of `{Code, Message}` objects that is absent when there is nothing to report. These two and `PUT Admin/Users/{userId}/Settings` also set the response header `X-Babelfin-Warning` to the codes, comma-separated; the admin save's body stays the saved settings document. Codes: `remember-flags-not-changed` (the two Jellyfin settings could not be turned off) and `remember-flags-not-restored` (they could not be put back; the original values are kept). `POST Admin/Import` and `POST Admin/ResetAll` report such a failure for each person as before.

Export before destructive operations. Treat exports and activity responses as private: they can identify people, titles and viewing activity. The activity list clears on restart; see [Babelfin data, updates and removal](DATA-AND-REMOVAL.md) for settings backup and cleanup behavior.
