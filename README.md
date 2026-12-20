<p align="center"><img src="plugin/package/logo.png" width="280" alt="Babelfin logo"></p>

# Babelfin

Automatic audio and subtitle track selection for Jellyfin — tailored per person, library, genre, show, and movie.

**1.0.0.0 — Release (`v1.0.0`)** · Built for **Jellyfin 12.4** (Jellyfin 12.x / ABI `12.0.0.0`) · by [WizardBal](https://github.com/WizardBal) · [Release downloads](https://github.com/WizardBal/Babelfin/releases/tag/v1.0.0) · [Changelog](CHANGELOG.md)

- **Per-person preferences** — Personal languages and audio/subtitle rules from the Jellyfin user menu.
- **Layered control** — One rule everywhere, per-library/genre rules, or per-show/movie overrides from the **⋮** menu.
- **Smart subtitles** — Separates Signs & Songs from full subtitles, handles SDH/burned-in flags, and matches external `Subs/`/`Subtitles/` tracks.
- **Direct-play friendly** — Prefers tracks the app can [play without converting](docs/APPS.md#tracks-the-app-can-play-without-converting), and remembers manual switches across episodes.

## How it works

Babelfin selects among existing tracks offline on the server — no client changes, telemetry, or subtitle translation:

1. **Resolves your winning rule:** **Show or movie override & remembered switch → Your genre rules → Your library rules → Server defaults**.
2. **Scores tracks:** Matches your languages, track kind (audio description, commentary, Signs & Songs, full, SDH), burned-in notes, and Direct Play/Direct Stream support.
3. **Remembers changes:** Pre-play switches save immediately, in-player switches stick after 10 seconds, and Jellyfin's previous-item settings don't interfere.

## Quick start

> Back up your Jellyfin configuration before installing.

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and add:

   ```text
   https://github.com/WizardBal/Babelfin/releases/download/catalog/manifest.json
   ```

2. Install **Babelfin** from the plugin **Catalog**, restart Jellyfin, and confirm **1.0.0.0** is **Active** in **Dashboard → Plugins**.
3. Open your avatar menu → **Babelfin Settings**, confirm **My languages**, set **Audio and subtitles**, and click **Save**.
4. *(Optional)* Administrators can set **Defaults for everyone** in **Dashboard → Plugins → Babelfin**.

New catalog installations allow automatic plugin updates (restart Jellyfin after updating). Prefer to install by hand? See [Manual installation](docs/INSTALL.md).

## Screenshots

![Person settings with audio, subtitles and genre rows](docs/images/person-settings-genres-desktop.png)

<details>
<summary>More screenshots (administrator dashboard and mobile override dialog)</summary>

![Administrator defaults and People settings](docs/images/admin-defaults-people-desktop.png)

![Show and movie override dialog at a narrow browser width](docs/images/override-dialog-375.png)

</details>

## Documentation

### For viewers

| Guide | What it covers |
| --- | --- |
| [Setting your preferences](docs/SETTINGS.md) | Languages, libraries, genre priority, show/movie overrides, [other apps](docs/SETTINGS.md#use-settings-from-another-app), and [troubleshooting](docs/SETTINGS.md#if-the-wrong-track-plays) |
| [App support and limits](docs/APPS.md) | Tested apps, Direct Play & Direct Stream track picking, and known client limits |

### For server administrators

| Guide | What it covers |
| --- | --- |
| [Administrator guide](docs/ADMIN.md) | Server defaults, managing people, per-app modes, track recognition, **Check a title**, diagnostics, backups, and resets |
| [Manual installation](docs/INSTALL.md) | Checksum verification, plugin folders (Docker, Linux, Windows, TrueNAS), permissions, and manual updates |
| [Data, updates and removal](docs/DATA-AND-REMOVAL.md) | Activity memory, retained backups, safe updates, disabling, and complete uninstall/cleanup |

### Support and development

[Report a problem](docs/SETTINGS.md#report-a-problem) · [HTTP API](docs/API.md) · [Build and test](CONTRIBUTING.md#build-and-test) · [Building and releasing Babelfin](docs/RELEASING.md) · [Contributing and translations](CONTRIBUTING.md)

## Status

Tested with Jellyfin 12.4 and the Jellyfin Android app on Google Pixel 11 Pro XL. Automated integration tests use Jellyfin Web on disposable Jellyfin 12.2 and 12.4 test instances. Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.

Babelfin is an independent third-party plugin, not affiliated with the Jellyfin project or other Babel-named tools. Parts of the code, tests, and docs were written with AI assistance and reviewed and tested.

## License

Copyright (c) 2026 WizardBal. Licensed under the GNU General Public License version 3 only (`GPL-3.0-only`). See [LICENSE](LICENSE) and [NOTICE](NOTICE) for the upstream inventory and attribution.

The GPL permits use, modification, forks and commercial use. When distributing Babelfin or a modified version, preserve the required notices and provide the corresponding source under the GPL, including the scripts needed to build and install it. Releases include a corresponding-source archive tied to the same source commit as the binary.

No paid commercial license is required. These notices do not claim legal clearance for third-party rights.
