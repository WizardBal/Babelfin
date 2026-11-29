# Administrator guide

This page is for the person who runs the Jellyfin server. It covers Babelfin's administrator page, backups, resets and the daily report of missing titles.

## What each part of the administrator page does

Open **Dashboard → Plugins → Babelfin**.

| Part of the page | What it does |
| --- | --- |
| **Enabled** | Controls selection for the whole server. |
| **Defaults for everyone** | Sets library and genre preferences. People's own choices take priority. |
| **People** | Lets you review, edit or copy each person's settings. |
| **Advanced → Apps** | Controls how reported apps' choices are handled, and whether choices made before playback can be remembered. **Prefer tracks the app can play without converting** is here too; see [Tracks the app can play without converting](APPS.md#tracks-the-app-can-play-without-converting). |
| **Advanced → New users** | Sets starting languages for new accounts. |
| **Advanced → Track recognition** | Holds editable commentary, full and SDH words, and language-code aliases. |
| **Troubleshooting → Check a title** | Explains a selection. |
| **Troubleshooting → Activity** | Shows recorded events. |
| **Troubleshooting → Diagnostic summary** | Copies a sanitized troubleshooting summary (versions, runtime status, counts, and app modes) with server paths, tokens, account names, and titles omitted. |
| **Back up and restore** | Downloads, restores and resets settings. |

## How apps' track choices are handled

In **Use Babelfin's choice when playing the next episode** mode:

- A track an app carries over to the next episode is replaced whenever it differs from Babelfin's choice.
- Changes made during playback reach the next episode through Babelfin's remembered track changes.

For how particular apps behave, see [App support and limits](APPS.md).

## Back up, restore and reset settings

### Download all settings

**Download all settings** exports readable settings and reports any skipped accounts by name and reason.

- An export with skipped accounts is incomplete.
- Keep other backups, and resolve the reported problems before relying on it.

### Restore from a backup

1. Choose **Restore from a file** and select the backup.
2. Review the preview under **What would change**.
3. If the preview is what you expect, select **Restore**.
4. Confirm when asked to replace the settings listed.

Importing a backup that contains a person also repairs that person's settings when their stored file was damaged. The damaged original is kept.

### Reset all settings

**Reset all settings** first saves a recovery export. After the reset, review its report for skipped or failed accounts, their names and reasons, and whether server settings were reset.

- Skipped accounts are omitted from the backup and left unchanged.
- A failed Jellyfin remember-flag restoration can be reported after that person's settings have already been reset.
- Do not treat a partial export or reset backup as a full backup.

## Find overrides for shows and movies that no longer exist

Jellyfin lists **Babelfin: report missing-item overrides** under **Dashboard → Scheduled Tasks**.

- It runs on a daily interval and does not run at startup.
- You can run it manually from that page.
- It reports references to missing items without removing overrides or burned-in subtitle flags.
- The scheduled task and manual report endpoints leave saved settings and recovery files unchanged.
- It skips active library scans and an empty or unavailable library.

Check the server log for missing-reference counts and skipped-account reasons.

## Related administrator guides

For activity history, files Babelfin keeps, updates and removal, see [Babelfin data, updates and removal](DATA-AND-REMOVAL.md).

- [Installing Babelfin manually](INSTALL.md) — checksum verification, plugin folders for Docker/Linux/Windows/TrueNAS, permissions, and manual updates
- [App support and limits](APPS.md) — client compatibility, Direct Play track choices, and per-app limits
- [Babelfin data, updates and removal](DATA-AND-REMOVAL.md) — retained data, disabling, safe Jellyfin upgrades, and complete cleanup
- [HTTP API](API.md) — endpoints for automation, field-intent updates, and diagnostics
