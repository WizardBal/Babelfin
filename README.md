<p align="center"><img src="plugin/package/logo.png" width="320" alt="Babelfin logo"></p>

# Babelfin

Audio and subtitle preferences for each person, genre, library, show, and movie in Jellyfin.

Babelfin helps when episodes have tracks in different orders, a file marks Signs & Songs as its default subtitle, or people in one household want different languages. Set your preferences once and Babelfin matches them against the tracks available for each title.

**0.21.0.0 — Beta (`v0.21.0-beta.1`)** by [WizardBal](https://github.com/WizardBal).

AI tools are used for development, review and all translations. Tested with Jellyfin 12.4 and the Jellyfin Android app on Google Pixel 11 Pro XL. Automated integration tests use Jellyfin Web on a disposable Jellyfin 12.2 test instance. Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.

## Screenshots

Jellyfin/Babelfin on the isolated test server, with synthetic accounts, genres and media:

![Person settings with audio, subtitles and genre rows](docs/images/person-settings-genres-desktop.png)

![Administrator defaults and People settings](docs/images/admin-defaults-people-desktop.png)

![Show and movie override dialog at a narrow browser width](docs/images/override-dialog-375.png)

## Quick start

1. Add this repository address in **Dashboard → Plugins → Repositories** (or **Manage Repositories**):

   ```text
   https://github.com/WizardBal/Babelfin/releases/download/catalog/manifest.json
   ```

2. Install **Babelfin** from the plugin **Catalog** and restart Jellyfin.
3. Confirm Babelfin is **Active** in **Dashboard → Plugins**.
4. In Jellyfin Web, open your avatar menu and choose **Babelfin Settings**.
5. Review **My languages**, confirm or change the detected languages, set your choices under **Audio and subtitles**, then **Save**.
6. Administrators set **Defaults for everyone** in **Dashboard → Plugins → Babelfin**.

The sections below cover [installation](#install), [your preferences](#set-your-preferences) and [administrator setup](#administrator-setup) in detail.

## Install

Babelfin is built against plugin ABI **12.0.0.0**, has automated integration tests on a disposable **Jellyfin 12.2.0** test instance, and is used and tested by hand on **Jellyfin 12.4**. Back up your Jellyfin configuration before installing.

### Plugin catalog

Add this repository address in **Dashboard → Plugins → Repositories** (or **Manage Repositories**):

```text
https://github.com/WizardBal/Babelfin/releases/download/catalog/manifest.json
```

Install **Babelfin** from the plugin **Catalog**, restart Jellyfin, and confirm version **0.21.0.0** is **Active** in **Dashboard → Plugins**. Open Babelfin there to configure it.

Jellyfin checks the catalog for newer versions. New catalog installations allow automatic plugin updates; restart Jellyfin after an update. You can also install updates from the catalog manually. For a manual installation, follow the update steps in [Installing Babelfin manually](docs/INSTALL.md).

### Manual installation

Use a manual installation when you do not install from the plugin catalog. The [beta release](https://github.com/WizardBal/Babelfin/releases/tag/v0.21.0-beta.1) contains the plugin ZIP with checksums. See [Installing Babelfin manually](docs/INSTALL.md) for the files, verification, plugins folders and update steps.

## Set your preferences

1. In Jellyfin Web, open your avatar menu → **Babelfin Settings**.
2. Review **My languages** and confirm or change the detected languages.
3. Under **Audio and subtitles**, choose **Same for every library** or **Choose for each library**, set your choices, then **Save**.
4. Under **Genres**, add rows and move them up/down to set priority. The genres offered come from titles visible to your account.
5. For one show or movie, use its **⋮ → Audio and subtitles (Babelfin)** menu. Review or remove entries under **Show and movie overrides**.
6. Open **Advanced** for **Languages for subtitles**, accessibility preferences, **Remember track changes for**, and Jellyfin's previous-item track settings. Remembering changes depends on what the player reports. A track change made during playback is remembered once it has stayed selected for 10 seconds: a later progress report shows it, or playback stops with it selected after at least 10 seconds. A change reverted or replaced within 10 seconds is not remembered, including the brief "subtitles off" that Jellyfin Web reports while it restarts a stream. Track choices made before playback starts are remembered at once.

**Advanced → Track changes → Turn off Jellyfin's "based on previous item" track settings** is on by default for every person. While it is on, Babelfin turns off that person's Jellyfin **Set audio track based on previous item** and **Set subtitle track based on previous item**. With those Jellyfin settings on, Jellyfin Web and apps built on it (Jellyfin Desktop, Jellyfin Media Player and the Android app's web player) copy the previous episode's audio and subtitle tracks to the next episode, which replaces Babelfin's choice. Babelfin records the original values and puts them back when the switch is turned off, when Babelfin is turned off for that person or the server, and when Babelfin is uninstalled. Person settings stored in an older format are upgraded when first read, and that upgrade turns the switch on; turning it off afterwards is kept.

Audio options include a specific language, **My languages, in order**, and **The title's original language**. Original language comes from the title's metadata, inherited from its show for episodes.

Subtitle options include **When the audio isn't in my languages**, **Signs and songs only**, and **Always show subtitles**. When an option asks for full subtitles and no track labelled with a wanted language exists, but the file has subtitle tracks with no language tag, Babelfin leaves the subtitle choice to Jellyfin instead of turning subtitles off. A subtitle track you then pick during playback is remembered like any other choice. You can also set accessibility preferences such as SDH. Requested tracks must exist in the file or as available external subtitles.

Audio and subtitles inherit separately. Personal show/movie choices and remembered changes take priority, followed by personal genre rows, personal library choices, administrator genre rows, and administrator library choices. Within genre rows, the first matching row that sets the field wins. The show/movie editor applies to a whole show or movie.

### Use settings from another app

Sign in to the same server and account in a browser and open Babelfin Settings. The standalone page is `{server-base-url}/Babelfin/app`; keep any server base path and omit `/web/`. Sign in to Jellyfin in that browser and origin first if needed.

Babelfin adds its menus to the server-served web client. Apps with their own interface or bundled web client may lack those menus. Their players may also ignore server track choices; use the app's own language preferences where necessary.

## Administrator setup

Open **Dashboard → Plugins → Babelfin**:

- **Enabled** controls server-wide selection.
- **Defaults for everyone** sets library and genre preferences. People's own choices take priority.
- **People** lets you review, edit or copy settings. **Advanced → New users** sets starting languages for new accounts.
- **Advanced → Apps** controls how reported clients' choices are handled and whether choices made before playback can be remembered. In **Use Babelfin's choice when playing the next episode** mode, a track an app carries over to the next episode is replaced whenever it differs from Babelfin's choice; changes made during playback reach the next episode through Babelfin's remembered track changes.
- **Troubleshooting → Check a title** explains a selection. **Activity** shows recorded events.
- **Back up and restore → Download all settings** exports readable settings and reports any skipped accounts by name and reason. An export with skipped accounts is incomplete; keep other backups and resolve the reported problems before relying on it. Preview imports before applying them. Importing a backup that contains a person also repairs that person's settings when their stored file was damaged; the damaged original is kept.

**Reset all settings** first saves a recovery export. Review its report for skipped or failed accounts, their names and reasons, and whether server settings were reset. Skipped accounts are omitted from the backup and left unchanged. A failed Jellyfin remember-flag restoration can be reported after that person's settings have already been reset. Do not treat a partial export or reset backup as a full backup.

Jellyfin lists **Babelfin: report missing-item overrides** under **Dashboard → Scheduled Tasks**. It runs on a daily interval and does not run at startup; you can run it manually from that page. It reports references to missing items without removing overrides or burned-in subtitle flags. The scheduled task and manual report endpoints leave saved settings and recovery files unchanged. It skips active library scans and an empty or unavailable library. Check the server log for missing-reference counts and skipped-account reasons.

Track recognition supports editable commentary/full/SDH words and language-code aliases. Selection covers shows and movies; Live TV and music are outside its scope.

## App support

Tested with Jellyfin 12.4 and the Jellyfin Android app on Google Pixel 11 Pro XL. Jellyfin Desktop 2.0.0 was also tested on Linux. Automated integration tests use Jellyfin Web on a disposable Jellyfin 12.2 test instance. Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.

Automated browser checks cover desktop, mobile and legacy layouts, plus keyboard navigation in Jellyfin Web's TV layout. Mobile sizes and TV keys are simulated; these checks do not verify a physical remote, native decoder or native app. MPV Shim, webOS/Tizen and other native players still need app testing.

Babelfin depends on the track choices a player requests and reports. Without a device ID, choices made before playback are not remembered; normal Jellyfin token authentication supplies the device identity. A player can ignore server selections or report changes late. Current selection assumes text and image subtitle support and does not evaluate a device's direct-play audio compatibility, so it cannot promise to avoid transcoding. If another automatic track selector is installed, test with that selector disabled first, then test coexistence separately.

The Jellyfin Android app reports itself as "Jellyfin for Android". Babelfin lists that name with **Use Babelfin's choice when playing the next episode** and remembers its pre-play choices. A server upgrading from an earlier Babelfin version gets that row unless an administrator has already set one.

Some apps start playback without naming tracks, such as the Jellyfin Android app's built-in player. For those requests, Babelfin marks its audio choice as the person's own and gives its subtitle choice the highest subtitle score. Jellyfin's stream selection then keeps both, instead of switching to a default-flagged audio track or an equally ranked subtitle track. When the device cannot play the chosen audio codec, Jellyfin converts that track rather than picking another one.

If an app sends its original track choices again after Babelfin replaced them, Babelfin can't tell that from a new choice and may remember it.

In reports, include the app, its version and player mode, and whether it ran in a browser, emulator or physical device.

## Troubleshooting

If playback differs from your preferences:

1. Confirm Babelfin is enabled for the server and person, and save your choices.
2. Review **Show and movie overrides** and remembered changes.
3. In **Troubleshooting → Check a title**, select the same person/title and open **Why**. Compare the available languages, full/partial/SDH classification, forced/default flags, format, and burned-in subtitle flags.
4. Check **Activity** and the [App support](#app-support) section. In a [bug report](https://github.com/WizardBal/Babelfin/issues), include Jellyfin, app and Babelfin versions, player mode, expected/actual tracks, and a sanitized explanation.

Babelfin selects available tracks. A burned-in subtitle flag is a language declaration, not OCR or subtitle detection. Babelfin does not download, translate or generate subtitles; providers and downloads are managed separately by Jellyfin.

Before sharing logs, explanations or screenshots, remove credentials, account IDs, server addresses and media paths, and replace people's names and media titles with sample names.

**Reporting a problem:** open **Dashboard → Logs**, open the current log and copy the lines containing `[Babelfin]` from around the time of the problem. Include **Check a title** output for the affected title. Apply the redaction guidance above before sharing either output.

## Activity history and retained data

Babelfin keeps the newest **5,000** activity entries in memory, newest first. The list shows activity since Jellyfin last started and empties when Jellyfin restarts. Uninstalling Babelfin leaves its settings and backups on disk.

Details: [Activity history and retained data](docs/DATA-AND-REMOVAL.md#activity-history-and-retained-data).

## Updates, disabling and removal

Before updating, download all Babelfin settings and back up Jellyfin's configuration and Babelfin data. To stop selection, use Babelfin's own server/person **Enabled** switch while the plugin is loaded. For removal, uninstall through Jellyfin while Babelfin is loaded, then restart and check the logs.

Details: [Updates, disabling and removal](docs/DATA-AND-REMOVAL.md#updates-disabling-and-removal).

### Remove all Babelfin data

Uninstall through Jellyfin first so Babelfin can attempt to restore the Jellyfin settings it changed. Check the cleanup logs, then stop Jellyfin before removing files. For a complete removal, remove only Babelfin's files.

Details: [Remove all Babelfin data](docs/DATA-AND-REMOVAL.md#remove-all-babelfin-data).

## Development and testing

Advanced integrations can use the documented [HTTP API](docs/API.md).

See [testing and coverage](docs/TESTING-COVERAGE.md) for measured scope, reproduction commands and coverage limits.

Requires the **.NET 10 SDK pinned in [global.json](global.json)** (latest patch within that feature band). The checks use **Node.js 24**, as CI does, and **Python 3.9+**.

From the repository root:

```sh
dotnet build plugin/src/Jellyfin.Plugin.Babelfin/Jellyfin.Plugin.Babelfin.csproj -c Release --warnaserror
dotnet test plugin/tests/Babelfin.Engine.Tests/Babelfin.Engine.Tests.csproj -c Release
dotnet run --project plugin/bindtest/app/App.csproj -c Release
python -X utf8 tools/tests/ui-smoke/run.py
```

The binding check loads Jellyfin 12.2 assemblies. The UI smoke suites use fake DOMs and APIs; see their [instructions](tools/tests/ui-smoke/README.md). The [HTTP harness](plugin/harness/Program.cs) uses loopback, fake server services and a self-contained companion middleware fixture to check script injection, compression and caching together. These commands do not install anything on a server.

For corresponding-source archives, reproducible release files and release preparation, see [Building and releasing Babelfin](docs/RELEASING.md).

See [contribution and translation instructions](CONTRIBUTING.md).

## License

Copyright (c) 2026 WizardBal. Licensed under the GNU General Public License version 3 only (`GPL-3.0-only`). See [LICENSE](LICENSE) and [NOTICE](NOTICE) for the upstream inventory and attribution.

The GPL permits use, modification, forks and commercial use. When distributing Babelfin or a modified version, preserve the required notices and provide the corresponding source under the GPL, including the scripts needed to build and install it. Releases include a corresponding-source archive tied to the same source commit as the binary. No paid commercial license is required. These notices do not claim legal clearance for third-party rights.
