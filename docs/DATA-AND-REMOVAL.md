# Babelfin data, updates and removal

This page is for the person who runs the Jellyfin server. It explains what Babelfin keeps, how to update or turn it off safely, and how to remove it completely.

## Activity history and retained data

### The Activity list

- Babelfin keeps the newest **5,000** activity entries in memory, newest first.
- The list shows activity since Jellyfin last started and empties when Jellyfin restarts.
- Babelfin creates no activity files when recording or viewing this list.
- Deleting an account removes that person's entries from the list. It also blocks new entries for that account until it is restored or Jellyfin restarts.

### Babelfin in Jellyfin's log

- The normal decision and settings events also appear in Jellyfin's own log with a `[Babelfin]` prefix.
- Per-title compatibility writes are Debug messages; their undo summary is logged at Information.
- Jellyfin manages its own log files. See **Dashboard → Logs** for earlier events.

### Files Babelfin keeps

- Person settings backups and server backups are separate.
- Deleting a Jellyfin account retains its person settings file with a `.deleted-*` suffix.
- Uninstalling Babelfin leaves its settings and backups on disk.
- Repaired-file backups (`users/*.json.repaired-*.bak`) and copy backups (`backups/copy-*.json`) keep up to the newest 20 files per category. Delete them earlier once recovery is complete.

Any existing `babelfin/pruned-overrides/` recovery exports are retained:
- They can contain account names and IDs, preferences and references to deleted titles, and do not expire automatically.
- The report-only task does not create or remove these files.
- Preview a recovery export under **Back up and restore** before importing it.
- Removing the entire `babelfin` data directory, as described below, also removes these exports.

### Old activity files

Babelfin does not read or write legacy `babelfin/activity.jsonl`, `babelfin/activity-recovery/` or `babelfin/deleted-users/` files. Existing files are left untouched and can be removed manually.

## Updates, disabling and removal

### Before you update

1. Download all Babelfin settings with **Download all settings**; see [Download all settings](ADMIN.md#download-all-settings).
2. Back up Jellyfin's configuration and Babelfin data.
3. Keep the previous plugin package for recovery.

Before upgrading Jellyfin itself, see [Before you upgrade Jellyfin](#before-you-upgrade-jellyfin).

### Turn Babelfin off without removing it

To stop selection, use Babelfin's own switch while the plugin is loaded. For the whole server, that is **Enabled** on the administrator page. For one person, it is **Let Babelfin choose your audio and subtitles** under **Advanced** in their **Babelfin Settings**, or **Babelfin chooses tracks for this person** under **People**.

- The switch restores recorded Jellyfin remember flags for that scope.
- It keeps saved preferences.
- **Also save choices as Jellyfin's remembered tracks** is a separate compatibility setting. Turn it off separately to undo those writes where Jellyfin still holds Babelfin's value.

### Uninstall Babelfin

1. Uninstall Babelfin through Jellyfin while Babelfin is loaded.
2. Restart Jellyfin.
3. Check the logs.

What the uninstall cleanup does:

- It attempts to restore remember flags and compatibility selections, while respecting later external changes.
- Restoration requires the plugin to be running and is best effort.
- A restore only ever turns Jellyfin's two "based on previous item" settings back on. A setting a person turned on in Jellyfin since then stays on.
- It leaves each person's **Turn off Jellyfin's "based on previous item" track settings** switch as stored. After a reinstall, those Jellyfin settings are turned off again for people with the switch on.
- **Disabling Babelfin on Jellyfin's Plugins page and restarting** attempts the same restoration before shutdown.

A crash, manual folder removal or a Jellyfin upgrade that stops loading Babelfin bypasses cleanup. Previously changed Jellyfin settings may then remain; see [If Babelfin cannot load after a Jellyfin upgrade](#if-babelfin-cannot-load-after-a-jellyfin-upgrade).

## If Babelfin cannot load after a Jellyfin upgrade

### Why some Jellyfin settings can stay off

While a person's **Turn off Jellyfin's "based on previous item" track settings** switch is on, Babelfin turns off their Jellyfin settings "Set audio track based on previous item" and "Set subtitle track based on previous item". It records the original values in that person's settings file and puts them back only while it runs.

If a Jellyfin upgrade stops loading Babelfin, **Dashboard → Plugins** shows it as **Not supported**. Nothing then puts those settings back. They stay off for those people until they are restored as described below.

### How Babelfin copes with Jellyfin changes

- Babelfin chooses default tracks by wrapping Jellyfin's media source manager.
- From this version, that wrapper is built when Jellyfin starts, against the media source manager interface of the running Jellyfin. A change to that interface no longer stops Jellyfin from loading Babelfin.
- If Jellyfin changes one of the few members Babelfin acts on, Babelfin logs a warning and passes those calls through unchanged.
- That change, and any other Jellyfin member Babelfin finds missing at startup, is listed in `contractProblems` of `GET Admin/Status` (see the [HTTP API](API.md)).
- Other changes in Jellyfin can still make it mark Babelfin as **Not supported**. The steps below apply then.

### Before you upgrade Jellyfin

1. Turn Babelfin's server **Enabled** switch off. This restores everyone's two settings.
2. Upgrade Jellyfin.
3. Wait until Babelfin shows **Active** in **Dashboard → Plugins**.
4. Turn the switch on again.

### If Babelfin is already marked Not supported

Turn the two settings back on in one of two ways:

- By hand, in each person's Jellyfin **Playback** settings.
- With `tools/restore_remember_flags.py` from Babelfin's source archive, run while Babelfin is not loaded. It reads the person files in the `babelfin/users` folder under Jellyfin's data directory.

```sh
# Prints what it would restore; contacts nothing and changes nothing.
python3 tools/restore_remember_flags.py /path/to/jellyfin/data/babelfin
# Restores through Jellyfin's API with an administrator API key from Dashboard → API Keys.
JELLYFIN_API_KEY='<api-key>' python3 tools/restore_remember_flags.py /path/to/jellyfin/data/babelfin --server https://jellyfin.example --apply
```

What the script does with `--apply`:

- It reads each recorded person's current Jellyfin settings and posts them back with only the recorded settings turned on.
- It never turns a setting off, and leaves every other setting as Jellyfin reports it.
- It reads the API key only from the `JELLYFIN_API_KEY` environment variable and never prints it.
- It refuses plain `http://` unless the address is `127.0.0.1` or `[::1]`.
- It leaves the records in the person files.

When a compatible Babelfin loads again, it turns the two settings off again for people whose switch is on, as before.

## Remove all Babelfin data

1. Uninstall through Jellyfin first, so Babelfin can attempt to restore the Jellyfin settings it changed.
2. Check the cleanup logs.
3. Stop Jellyfin before removing files.
4. Remove only Babelfin's files, listed below.

For a complete removal, remove:

- Every `Babelfin_*` plugin directory under Jellyfin's plugin directory, including disabled or previous plugin copies there.
- `Jellyfin.Plugin.Babelfin.xml` under Jellyfin's plugin configuration directory (`plugins/configurations` in a standard installation).
- The entire `babelfin` directory under Jellyfin's data directory: user JSON files, `compat.json`, deleted-account settings copies, upgrade/reset backups, temporary files and any old activity data you retained.
- Downloaded exports and separate backup copies you retained outside Jellyfin's data directory.
- Babelfin's catalog entry under **Dashboard → Plugins → Repositories**, if no longer wanted.

Before you remove anything:

- Paths inside containers depend on the image and mounts. Check Jellyfin's startup log for its actual configuration and data directories.
- Do not remove shared plugin directories, Jellyfin's own databases, users or media.
- Keep backups until you have confirmed cleanup. Removing backup copies is optional and irreversible.
