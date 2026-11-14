# Installing Babelfin manually

This page is for administrators who install Babelfin without the plugin catalog, or who update a manual installation. To install from the catalog, follow the [Quick start](../README.md#quick-start).

## Before you install

- Back up your Jellyfin configuration.
- Babelfin is built against plugin ABI **12.0.0.0**, has automated integration tests on a disposable **Jellyfin 12.2.0** test instance, and is used and tested by hand on **Jellyfin 12.4**.

## What the release contains

The [beta release](https://github.com/WizardBal/Babelfin/releases/tag/v0.21.0-beta.1) contains seven files:

| File | Purpose |
| --- | --- |
| `Babelfin-0.21.0.0.zip` | Plugin DLL, license, attribution, logo and Jellyfin metadata. |
| `Babelfin-0.21.0.0.zip.md5` | Checksum used by Jellyfin's plugin catalog. |
| `Babelfin-0.21.0.0.zip.sha256` | SHA-256 verification of the plugin ZIP. |
| `Babelfin-0.21.0.0-source.zip` | Corresponding source, embedded assets and build scripts. |
| `Babelfin-0.21.0.0-source.zip.sha256` | SHA-256 verification of the source archive. |
| `manifest.json` | Plugin catalog metadata, also published in the separate `catalog` release. |
| `NOTICE` | Upstream attribution and dependency inventory, also included in both ZIPs. |

## Install manually

1. Download the plugin ZIP and its `.sha256` from the same release.
2. Verify the download before extracting it. On Linux or macOS, run:

   ```sh
   # Linux
   sha256sum -c Babelfin-0.21.0.0.zip.sha256
   # macOS
   shasum -a 256 -c Babelfin-0.21.0.0.zip.sha256
   ```

   In Windows PowerShell, run `(Get-FileHash .\Babelfin-0.21.0.0.zip -Algorithm SHA256).Hash.ToLowerInvariant()`. Compare the result with the digest before the filename in `Babelfin-0.21.0.0.zip.sha256`.

3. Continue when the digests match.
4. Find the `plugins` folder inside Jellyfin's data directory, using the table below.
5. Create a folder named `Babelfin_0.21.0.0` inside the plugins folder.
6. Extract the ZIP's five files directly into it: `Jellyfin.Plugin.Babelfin.dll`, `meta.json`, `logo.png`, `LICENSE` and `NOTICE`.
7. Make sure the account Jellyfin runs as can read that directory and its files. See [File permissions](#file-permissions).
8. Restart Jellyfin.
9. Confirm **Babelfin 0.21.0.0** is **Active** in **Dashboard → Plugins**.

A checksum detects damaged or mismatched downloads; it is not an independent signature.

### Where the plugins folder is

In Jellyfin 12.2, **Dashboard → Paths → Data** shows Jellyfin's data directory. Custom data paths override these defaults:

| Setup | Plugins folder |
| --- | --- |
| Official Docker image (`jellyfin/jellyfin`) | `/config/plugins` inside the container; use the corresponding host folder mapped to `/config` |
| linuxserver.io image | `/config/data/plugins` inside the container |
| Debian/Ubuntu package | `/var/lib/jellyfin/plugins` |
| Windows tray/service setup | `%ProgramData%\Jellyfin\Server\plugins` |
| TrueNAS SCALE app | `plugins` inside the app's config storage host path; default user/group `568:568` |

Direct Windows launches can use `%LocalAppData%\jellyfin` instead; check **Paths** for the running server. For more detail, see Jellyfin's [server paths](https://jellyfin.org/docs/general/administration/configuration/), [container storage](https://jellyfin.org/docs/general/installation/container/) and [TrueNAS configuration](https://jellyfin.org/docs/general/installation/advanced/truenas/).

### File permissions

- Docker uses the container's configured user.
- For the default TrueNAS user, run `chown -R 568:568 "/path/to/plugins/Babelfin_0.21.0.0"`, replacing the path with this plugin folder.
- If the TrueNAS app uses a custom user or group, use those IDs.

## Update a manual installation

Before you update, follow [Before you update](DATA-AND-REMOVAL.md#before-you-update).

1. Extract the new version into its own `Babelfin_<version>` folder, next to the old version.
2. If you want to keep the old plugin files, move the old folder out of the plugins folder.
3. Restart Jellyfin.
4. Confirm the new version is **Active** in **Dashboard → Plugins**.

In a Jellyfin 12.2 test, the new version became Active and Jellyfin removed the old plugin folder automatically. Settings remained outside those version folders.

Before upgrading Jellyfin itself, turn Babelfin's server **Enabled** switch off; see [If Babelfin cannot load after a Jellyfin upgrade](DATA-AND-REMOVAL.md#if-babelfin-cannot-load-after-a-jellyfin-upgrade).

You can add the catalog repository at any time to receive update notices.
