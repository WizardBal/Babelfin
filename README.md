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

## Install

Back up your Jellyfin configuration before installing.

### Plugin catalog

Steps 1 to 3 of the [Quick start](#quick-start) install Babelfin from the catalog. Check that version **0.21.0.0** is **Active** in **Dashboard → Plugins**, then open Babelfin there to configure it.

Jellyfin checks the catalog for newer versions. New catalog installations allow automatic plugin updates; restart Jellyfin after an update. You can also install updates from the catalog manually.

### Manual installation

Use a manual installation when you do not install from the plugin catalog. The [beta release](https://github.com/WizardBal/Babelfin/releases/tag/v0.21.0-beta.1) contains the plugin ZIP with checksums. [Installing Babelfin manually](docs/INSTALL.md) covers supported versions, checking the download, plugins folders and updates.

## Set your preferences

Each person sets their own preferences in **Babelfin Settings**, in the avatar menu of Jellyfin Web. You can set:

- your languages, and your audio and subtitles for every library or for each library
- **Genres** rows, in order of priority
- choices for one show or movie, from its **⋮ → Audio and subtitles (Babelfin)** menu
- options under **Advanced**, such as **Languages for subtitles** and **Remember track changes for**

[Setting your preferences](docs/SETTINGS.md) explains each option, which choice wins, and how track changes are remembered.

### Use settings from another app

Some apps do not show Babelfin's menus; see [App support and limits](docs/APPS.md). You can open **Babelfin Settings** in a web browser instead:

1. In the browser, sign in to Jellyfin first, at the same server address and with the same account.
2. Go to your server address followed by `/Babelfin/app`, for example `https://jellyfin.example/Babelfin/app`. The general form is `{server-base-url}/Babelfin/app`. Keep any path your server address ends in, such as `/jellyfin` (`https://jellyfin.example/jellyfin/Babelfin/app`), and leave out `/web/`.

## Administrator setup

Administrators open **Dashboard → Plugins → Babelfin** to:

- turn selection on or off for the whole server (**Enabled**)
- set **Defaults for everyone** for libraries and genres
- review, edit or copy people's settings (**People**)
- choose how apps' track choices are handled (**Advanced → Apps**)
- see why a title got its tracks (**Troubleshooting → Check a title**)
- back up, restore or reset all settings (**Back up and restore**)

The [administrator guide](docs/ADMIN.md) explains each part, including when a backup is incomplete and the daily report of missing titles.

## App support

Babelfin depends on the track choices a player requests and reports. When tracks match your preferences equally, it picks one the app can [play without converting](docs/APPS.md#tracks-the-app-can-play-without-converting). [What has been tested](docs/APPS.md#what-has-been-tested) lists every tested app. [App support and limits](docs/APPS.md) shows how each app behaves, what has not been tested, and the known limits.

## Troubleshooting

If playback differs from your preferences, follow [If the wrong track plays](docs/SETTINGS.md#if-the-wrong-track-plays). [Report a problem](docs/SETTINGS.md#report-a-problem) lists what to include in a [bug report](https://github.com/WizardBal/Babelfin/issues) and what to remove first.

## Activity history and retained data

Babelfin keeps the newest **5,000** activity entries in memory, newest first. The list shows activity since Jellyfin last started and empties when Jellyfin restarts. Uninstalling Babelfin leaves its settings and backups on disk.

Details: [Activity history and retained data](docs/DATA-AND-REMOVAL.md#activity-history-and-retained-data).

## Updates, disabling and removal

- Before updating, download all Babelfin settings and back up Jellyfin's configuration and Babelfin data.
- To stop selection, use Babelfin's own switch for the server or the person while the plugin is loaded.
- To remove Babelfin, uninstall it through Jellyfin while Babelfin is loaded, then restart and check the logs.

Details: [Updates, disabling and removal](docs/DATA-AND-REMOVAL.md#updates-disabling-and-removal).

### Remove all Babelfin data

Uninstall through Jellyfin first so Babelfin can attempt to restore the Jellyfin settings it changed. Check the cleanup logs, then stop Jellyfin before removing files. Remove only Babelfin's files, as listed in [Remove all Babelfin data](docs/DATA-AND-REMOVAL.md#remove-all-babelfin-data).

## Development and testing

- [HTTP API](docs/API.md) for advanced integrations
- [Build and test](CONTRIBUTING.md#build-and-test) for the required tools and the four checks
- [testing and coverage](docs/TESTING-COVERAGE.md) for measured scope, reproduction commands and coverage limits
- [Building and releasing Babelfin](docs/RELEASING.md) for corresponding-source archives, reproducible release files and release preparation
- [contribution and translation instructions](CONTRIBUTING.md)

## License

Copyright (c) 2026 WizardBal. Licensed under the GNU General Public License version 3 only (`GPL-3.0-only`). See [LICENSE](LICENSE) and [NOTICE](NOTICE) for the upstream inventory and attribution.

The GPL permits use, modification, forks and commercial use. When distributing Babelfin or a modified version, preserve the required notices and provide the corresponding source under the GPL, including the scripts needed to build and install it. Releases include a corresponding-source archive tied to the same source commit as the binary.

No paid commercial license is required. These notices do not claim legal clearance for third-party rights.
