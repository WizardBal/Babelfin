# Changelog

## v1.0.1 — Stale track indices and external subtitles

Babelfin 1.0.1.0 for Jellyfin 12.4 (ABI 12.0.0.0).

- Detects stale pre-play audio and subtitle stream indices after external subtitle additions, removals, renames, stream shifts, or multi-version switches, replacing stale requests without saving false subtitle-off overrides.
- Tracks recent served stream layouts across rapid refreshes and preserves legitimate post-reload track choices.
- Normalizes Unicode sidecar filenames and rejects invalid stream indices during track-change recording.

Download all settings before installing. Verified with unit tests, binding checks against Jellyfin 12.2 and 12.4, cross-browser accessibility checks and automated integration tests using Jellyfin Web on disposable Jellyfin 12.2 and 12.4 test instances. The Jellyfin Android app and Jellyfin Desktop have not been retested with this release. Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.

## v1.0.0 — Initial release

- Built for **Jellyfin 12.4** (plugin ABI `12.0.0.0`).
- Personal audio and subtitle preferences, ordered languages, library and genre rules, and show/movie overrides from Jellyfin Web menus (including keyboard navigation in its TV layout and standalone `/Babelfin/app`).
- Full-dialogue, signs-and-songs, forced, commentary, audio description and SDH track selection, external `Subs/` and `Subtitles/` subtitle detection, burned-in subtitle flags, editable track recognition, and region/CJK language handling.
- Direct Play and Direct Stream track selection. When tracks match a person's preferences equally, Babelfin picks one the app can play without converting, judged from the device profile the app sends when playback starts, or the one it registered with Jellyfin. For audio the choice evaluates both Direct Play and container remuxes that copy audio directly (**Direct Stream**), staying within the same language and kind of track, and an equally preferred subtitle the app can show ranks above one it would have to burn in. A track changed by hand, a remembered change, the language order and avoided tracks are never overridden. **Advanced → Apps → Prefer tracks the app can play without converting** turns it off; it is on by default.
- Remembered track changes across episodes (pre-play choices immediately; in-player switches after 10 seconds), per-app next-episode handling, and automatic management of Jellyfin's "Set audio/subtitle track based on previous item" settings with safe restoration when disabled or uninstalled (plus `tools/restore_remember_flags.py` offline recovery).
- Runtime media source manager wrapping with startup contract checks, administrator defaults, new-account templates, People management, **Check a title** explanations, sanitized **Diagnostic summary**, daily and manual missing-item reports, in-memory session [activity history](docs/DATA-AND-REMOVAL.md#activity-history-and-retained-data), and atomic field-intent saves with conflict resolution, readable exports and recovery backups.
- Right-to-left (RTL) logical CSS layout support, WCAG 2AA contrast, and multi-language interface translations.
- Manual file-copy installation and a plugin catalog for automatic updates. Download all settings before installing.
- Verified with unit tests, binding checks against Jellyfin 12.2 and 12.4, cross-browser accessibility checks, and automated integration tests using Jellyfin Web on disposable Jellyfin 12.2 and 12.4 test instances. The Jellyfin Android app and Jellyfin Desktop have not been retested with this release. Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.

Jellyfin checks the plugin catalog for updates. Babelfin selects existing tracks; it does not download, translate or generate subtitles.
