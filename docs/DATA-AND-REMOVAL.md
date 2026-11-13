# Babelfin data, updates and removal

## Activity history and retained data

Babelfin keeps the newest **5,000** activity entries in memory, newest first. The list shows activity since Jellyfin last started and empties when Jellyfin restarts. Babelfin creates no activity files when recording or viewing this list. Deleting an account removes that person's entries from the list and blocks new entries for that account until it is restored or Jellyfin restarts.

The normal decision and settings events also appear in Jellyfin's own log with a `[Babelfin]` prefix. Per-title compatibility writes are Debug messages; their undo summary is logged at Information. Jellyfin manages its own log files. See **Dashboard → Logs** for earlier events.

Person settings backups and server backups are separate. Deleting a Jellyfin account retains its person settings file with a `.deleted-*` suffix. Uninstalling Babelfin leaves its settings and backups on disk.

Any existing `babelfin/pruned-overrides/` recovery exports are retained. They can contain account names and IDs, preferences and references to deleted titles, and do not expire automatically. The report-only task does not create or remove these files. Preview a recovery export under **Back up and restore** before importing it. Removing the entire `babelfin` data directory as described below also removes these exports.

Repaired-file backups (`users/*.json.repaired-*.bak`) and copy backups (`backups/copy-*.json`) are retained indefinitely; delete them once recovery is complete.

Babelfin does not read or write legacy `babelfin/activity.jsonl`, `babelfin/activity-recovery/` or `babelfin/deleted-users/` files. Existing files are left untouched and can be removed manually.

## Updates, disabling and removal

Before updating, download all Babelfin settings and back up Jellyfin's configuration and Babelfin data. Keep the previous plugin package for recovery.

To stop selection, use Babelfin's own server/person **Enabled** switch while the plugin is loaded. It restores recorded Jellyfin remember flags for that scope and keeps saved preferences. **Also save choices as Jellyfin's remembered tracks** is a separate compatibility setting; turn it off separately to undo those writes where Jellyfin still holds Babelfin's value.

For removal, uninstall through Jellyfin while Babelfin is loaded, then restart and check the logs. Cleanup attempts to restore remember flags and compatibility selections while respecting later external changes. Uninstall cleanup leaves each person's **Turn off Jellyfin's "based on previous item" track settings** switch as stored, so after a reinstall those Jellyfin settings are turned off again for people with the switch on. **Disabling Babelfin on Jellyfin's Plugins page and restarting** attempts the same restoration before shutdown. A crash, manual folder removal or a Jellyfin upgrade that stops loading Babelfin bypasses cleanup, so previously changed Jellyfin settings may remain; see [If Babelfin cannot load after a Jellyfin upgrade](#if-babelfin-cannot-load-after-a-jellyfin-upgrade). Restoration requires the plugin to be running and is best effort. A restore only ever turns these two Jellyfin settings back on, so a setting a person turned on in Jellyfin since stays on.

## If Babelfin cannot load after a Jellyfin upgrade

For each person whose **Turn off Jellyfin's "based on previous item" track settings** switch is on, Babelfin turns off Jellyfin's "Set audio track based on previous item" and "Set subtitle track based on previous item". It records the original values in that person's settings file and puts them back only while it runs. If a Jellyfin upgrade stops loading Babelfin (**Dashboard → Plugins** shows it as **Not supported**), nothing puts them back: those two settings stay off for those people until they are restored as described below.

Babelfin chooses default tracks by wrapping Jellyfin's media source manager. From this version, that wrapper is built when Jellyfin starts, against the media source manager interface of the running Jellyfin, so a change to that interface no longer stops Jellyfin from loading Babelfin. If Jellyfin changes one of the few members Babelfin acts on, Babelfin logs a warning and passes those calls through unchanged. That change, and any other Jellyfin member Babelfin finds missing at startup, is listed in `contractProblems` of `GET Admin/Status` (see the [HTTP API](API.md)). Other changes in Jellyfin can still make it mark Babelfin as **Not supported**; the steps below apply then.

Before upgrading Jellyfin, turn Babelfin's server **Enabled** switch off. This restores everyone's two settings. Upgrade Jellyfin, then turn the switch on again once Babelfin shows **Active** in **Dashboard → Plugins**.

If Babelfin is already marked **Not supported**, turn the two settings back on by hand in each person's Jellyfin **Playback** settings, or run `tools/restore_remember_flags.py` from Babelfin's source archive while Babelfin is not loaded. It reads the person files in the `babelfin/users` folder under Jellyfin's data directory:

```sh
# Prints what it would restore; contacts nothing and changes nothing.
python3 tools/restore_remember_flags.py /path/to/jellyfin/data/babelfin
# Restores through Jellyfin's API with an administrator API key from Dashboard → API Keys.
JELLYFIN_API_KEY='<api-key>' python3 tools/restore_remember_flags.py /path/to/jellyfin/data/babelfin --server https://jellyfin.example --apply
```

With `--apply`, the script reads each recorded person's current Jellyfin settings and posts them back with only the recorded settings turned on. It never turns a setting off and leaves every other setting as Jellyfin reports it. The API key is read only from the `JELLYFIN_API_KEY` environment variable and is never printed. Plain `http://` is refused unless the address is `127.0.0.1` or `[::1]`. The records stay in the person files. When a compatible Babelfin loads again, it turns the two settings off again for people whose switch is on, as before.

## Remove all Babelfin data

Uninstall through Jellyfin first so Babelfin can attempt to restore the Jellyfin settings it changed. Check the cleanup logs, then stop Jellyfin before removing files. For a complete removal, remove only Babelfin's files:

- Every `Babelfin_*` plugin directory under Jellyfin's plugin directory, including disabled or previous plugin copies there.
- `Jellyfin.Plugin.Babelfin.xml` under Jellyfin's plugin configuration directory (`plugins/configurations` in a standard installation).
- The entire `babelfin` directory under Jellyfin's data directory: user JSON files, `compat.json`, deleted-account settings copies, upgrade/reset backups, temporary files and any old activity data you retained.
- Downloaded exports and separate backup copies you retained outside Jellyfin's data directory.
- Babelfin's catalog entry under **Dashboard → Plugins → Repositories**, if no longer wanted.

Paths inside containers depend on the image and mounts. Check Jellyfin's startup log for its actual configuration/data directories. Do not remove shared plugin directories, Jellyfin's own databases, users or media. Keep backups until you have confirmed cleanup; removing backup copies is optional and irreversible.
