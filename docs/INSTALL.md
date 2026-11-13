# Installing Babelfin manually

The [beta release](https://github.com/WizardBal/Babelfin/releases/tag/v0.20.0-beta.1) contains seven files:

| File | Purpose |
| --- | --- |
| `Babelfin-0.20.0.0.zip` | Plugin DLL, license, attribution, logo and Jellyfin metadata. |
| `Babelfin-0.20.0.0.zip.md5` | Checksum used by Jellyfin's plugin catalog. |
| `Babelfin-0.20.0.0.zip.sha256` | SHA-256 verification of the plugin ZIP. |
| `Babelfin-0.20.0.0-source.zip` | Corresponding source, embedded assets and build scripts. |
| `Babelfin-0.20.0.0-source.zip.sha256` | SHA-256 verification of the source archive. |
| `manifest.json` | Plugin catalog metadata, also published in the separate `catalog` release. |
| `NOTICE` | Upstream attribution and dependency inventory, also included in both ZIPs. |

1. Download the plugin ZIP and its `.sha256` from the same release. Verify the download before extracting it:

   ```sh
   # Linux
   sha256sum -c Babelfin-0.20.0.0.zip.sha256
   # macOS
   shasum -a 256 -c Babelfin-0.20.0.0.zip.sha256
   ```

   In Windows PowerShell, run `(Get-FileHash .\Babelfin-0.20.0.0.zip -Algorithm SHA256).Hash.ToLowerInvariant()` and compare it with the digest before the filename in `Babelfin-0.20.0.0.zip.sha256`. Continue when the digests match. A checksum detects damaged or mismatched downloads; it is not an independent signature.

2. Find the `plugins` folder inside Jellyfin's data directory. In Jellyfin 12.2, **Dashboard → Paths → Data** shows that directory; custom data paths override these defaults:

   | Setup | Plugins folder |
   | --- | --- |
   | Official Docker image (`jellyfin/jellyfin`) | `/config/plugins` inside the container; use the corresponding host folder mapped to `/config` |
   | linuxserver.io image | `/config/data/plugins` inside the container |
   | Debian/Ubuntu package | `/var/lib/jellyfin/plugins` |
   | Windows tray/service setup | `%ProgramData%\Jellyfin\Server\plugins` |
   | TrueNAS SCALE app | `plugins` inside the app's config storage host path; default user/group `568:568` |

   See Jellyfin's [server paths](https://jellyfin.org/docs/general/administration/configuration/), [container storage](https://jellyfin.org/docs/general/installation/container/) and [TrueNAS configuration](https://jellyfin.org/docs/general/installation/advanced/truenas/). Direct Windows launches can use `%LocalAppData%\jellyfin` instead; check **Paths** for the running server.

3. Create `Babelfin_0.20.0.0` inside the plugins folder. Extract the ZIP's five files directly into it: `Jellyfin.Plugin.Babelfin.dll`, `meta.json`, `logo.png`, `LICENSE` and `NOTICE`.
4. Make sure the account Jellyfin runs as can read that directory and its files. Docker uses the container's configured user. For the default TrueNAS user, run `chown -R 568:568 "/path/to/plugins/Babelfin_0.20.0.0"`, replacing the path with this plugin folder. If the app uses a custom user or group, use those IDs.
5. Restart Jellyfin and confirm **Babelfin 0.20.0.0** is **Active** in **Dashboard → Plugins**.
6. **Updating a manual install:** extract the new version into its own `Babelfin_<version>` folder next to the old version, then restart. In a Jellyfin 12.2 test, the new version became Active and Jellyfin removed the old plugin folder automatically. Settings remained outside those version folders. If you want to keep the old plugin files, move that folder out of the plugins folder before restarting. Confirm the new version is Active afterward. Before upgrading Jellyfin itself, turn Babelfin's server **Enabled** switch off; see [If Babelfin cannot load after a Jellyfin upgrade](DATA-AND-REMOVAL.md#if-babelfin-cannot-load-after-a-jellyfin-upgrade).

You can add the catalog repository at any time to receive update notices.
