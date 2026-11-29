# Changelog

## v0.21.0-beta.1 — Direct-play track choices, Jellyfin 12.4 support and a sturdier server hook

- Built for **Jellyfin 12.4** (plugin ABI `12.0.0.0`).
- When tracks match a person's preferences equally, Babelfin picks one the app can play without converting, judged from the device profile the app sends when playback starts, or the one it registered with Jellyfin. For audio the choice evaluates both Direct Play and container remuxes that copy audio directly (**Direct Stream**), staying within the same language and kind of track, and an equally preferred subtitle the app can show ranks above one it would have to burn in. A track changed by hand, a remembered change, the language order and avoided tracks are never overridden. **Advanced → Apps → Prefer tracks the app can play without converting** turns it off; it is on by default.
- Turning Jellyfin's **Set audio track based on previous item** and **Set subtitle track based on previous item** off, and putting them back, starts from Jellyfin's own copy of the person's settings and changes nothing else. Putting them back never turns one of the two settings off. When Jellyfin cannot be updated, the save reports it.
- Importing a backup to repair damaged settings keeps the record of the person's original Jellyfin settings, so they are still put back later.
- A Jellyfin release that changes its media source interface no longer stops Babelfin from loading. At startup Babelfin checks for the Jellyfin features it relies on and lists any that are missing on its dashboard page. If Jellyfin cannot load Babelfin at all, `tools/restore_remember_flags.py` puts the two Jellyfin settings back.
- Added **Troubleshooting → Diagnostic summary** to copy a sanitized status report for bug reports with server addresses, folder paths, tokens, account names and media titles omitted.
- External subtitle detection now handles `Subs/` and `Subtitles/` subfolder layouts and numbered track prefixes, and track title recognition supports common Chinese, Japanese and Korean language names.
- Explicit manual subtitle picks now take precedence over burned-in subtitle defaults, while keeping burned-in defaults ahead of profile fallback rules.
- Playback tracking avoids races between initial choice resolution and rapid progress reports, leaves Jellyfin's automatic once-a-second reports alone, and keeps theme videos untouched. Saving choices as Jellyfin's remembered tracks skips people whose Jellyfin "based on previous item" settings are off.
- When a file's subtitle tracks have no language tag and full subtitles are wanted, Babelfin leaves the subtitle choice to Jellyfin instead of turning subtitles off, and a subtitle track picked during playback is remembered.
- Language codes with a region, such as `nb-NO` and `iw-IL`, are recognised.
- Saving administrator settings keeps omitted fields intact, synchronizes settings access safely, writes configuration and backup files atomically, deduplicates restart backups and bounds backup files on disk to the newest 20 per category.
- The dashboard keeps working across reloads, clears stale asynchronous requests cleanly, leaves Jellyfin's `/web/index.html` framing headers untouched, raises primary button and mode pill contrast for WCAG 2AA accessibility, and handles Jellyfin display languages written with an underscore, such as `es_419`. An item page reopened with Back shows the current track choice.
- **Check a title** no longer gives "Always show subtitles is on" as the reason when that setting is off.
- Corrected translations in Chinese, Italian, German, French, Japanese, Korean, Dutch, Polish, Portuguese and Russian. The import preview names its sections in the display language.
- Download all settings before installing.
- Checked with automated tests only so far: unit tests, binding checks against Jellyfin 12.2 and 12.4, and integration tests that use Jellyfin Web on a disposable Jellyfin 12.2 test instance. The Jellyfin Android app and Jellyfin Desktop have not been retested with this release. Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.

## v0.20.0-beta.1 — Track choices across autoplay and native players

- Tracks an app copies from the previous episode are replaced with Babelfin's choice in **Use Babelfin's choice when playing the next episode** mode, including tracks of the same language and kind.
- Apps that start playback without naming tracks, such as the Jellyfin Android app's built-in player, keep Babelfin's audio and subtitle choices instead of Jellyfin's default-flagged audio track or an equally ranked subtitle track.
- Jellyfin's **Set audio track based on previous item** and **Set subtitle track based on previous item** are turned off by default for people Babelfin chooses for, and their original values are restored when the switch, the person or the server is turned off, or when Babelfin is uninstalled.
- A track change made during playback is remembered once it has stayed selected for 10 seconds.
- The Android app is recognised as "Jellyfin for Android".
- Person and server settings are converted to a newer format on first start. Download all settings before installing.
- Tested with Jellyfin 12.4, the Jellyfin Android app 2.7.3 on Google Pixel 11 Pro XL and Jellyfin Desktop 2.0.0 on Linux. Automated integration tests use Jellyfin Web on a disposable Jellyfin 12.2 test instance. Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.

## v0.19.0-beta.1 — First public beta

- Personal audio and subtitle preferences, ordered languages, library and genre defaults, and show/movie overrides.
- Full-dialogue, signs-and-songs and SDH subtitle choices, editable track recognition and accessibility preferences.
- Remembered track changes where the player reports them, with separate handling for startup corrections and later manual picks.
- Administrator defaults, new-account languages, People management and title-selection explanations.
- Edited-field saves with conflict choices, readable settings exports, recovery backups and import previews that identify blocked accounts.
- Jellyfin Web menus and settings, including keyboard navigation in its TV layout. Tested with Jellyfin 12.4 and the Jellyfin Android app on Google Pixel 11 Pro XL. Automated integration tests use Jellyfin Web on a disposable Jellyfin 12.2 test instance. Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.
- Manual file-copy installation and a plugin catalog for updates.
- Daily and manual missing-item reports preserve overrides and burned-in flags.
- Recent activity held in memory for the current Jellyfin session, with decisions and settings changes in Jellyfin's own logs. Separate settings backups are retained. See [activity history](README.md#activity-history-and-retained-data).

Jellyfin checks the plugin catalog for updates. Babelfin selects existing tracks; it does not download, translate or generate subtitles.
