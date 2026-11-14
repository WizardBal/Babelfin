# App support and limits

This page is for anyone choosing an app to watch with, or checking why an app behaves differently. It lists what has been tested, how Babelfin works with each kind of app, and the limits that apply to all of them.

## What has been tested

- Tested with Jellyfin 12.4 and the Jellyfin Android app on Google Pixel 11 Pro XL.
- Jellyfin Desktop 2.0.0 was also tested on Linux.
- Automated integration tests use Jellyfin Web on a disposable Jellyfin 12.2 test instance.
- Automated browser checks cover desktop, mobile and legacy layouts, plus keyboard navigation in Jellyfin Web's TV layout.
- Those checks simulate mobile sizes and TV keys. They do not verify a physical remote, native decoder or native app.
- Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.
- MPV Shim, webOS/Tizen and other native players still need app testing.

## How Babelfin works with each app

| App | Tested | What to know |
| --- | --- | --- |
| Jellyfin Web served by your server | Automated integration tests | Babelfin adds its menus here. See [When Jellyfin copies tracks from the previous episode](SETTINGS.md#when-jellyfin-copies-tracks-from-the-previous-episode). |
| Jellyfin Desktop | Jellyfin Desktop 2.0.0 on Linux | Built on Jellyfin Web. See [When Jellyfin copies tracks from the previous episode](SETTINGS.md#when-jellyfin-copies-tracks-from-the-previous-episode). |
| Jellyfin Media Player | Not in the tested list | Built on Jellyfin Web. See [When Jellyfin copies tracks from the previous episode](SETTINGS.md#when-jellyfin-copies-tracks-from-the-previous-episode). |
| Jellyfin Android app | On Google Pixel 11 Pro XL | Its web player is built on Jellyfin Web; see [When Jellyfin copies tracks from the previous episode](SETTINGS.md#when-jellyfin-copies-tracks-from-the-previous-episode). Its built-in player starts playback without naming tracks; see [The Jellyfin Android app](#the-jellyfin-android-app). |
| Apps with their own interface or a bundled web client | Depends on the app; see [What has been tested](#what-has-been-tested) | May lack Babelfin's menus; change settings in a browser instead ([Use settings from another app](../README.md#use-settings-from-another-app)). Their players may ignore server track choices; use the app's own language preferences where necessary. |

## The Jellyfin Android app

- The app reports itself as "Jellyfin for Android".
- Babelfin lists that name with **Use Babelfin's choice when playing the next episode** and remembers its choices made before playback.
- A server upgrading from an earlier Babelfin version gets that row unless an administrator has already set one.

### Apps that start playback without naming tracks

Some apps start playback without naming tracks, such as the Jellyfin Android app's built-in player. For those requests:

- Babelfin marks its audio choice as the person's own.
- Babelfin gives its subtitle choice the highest subtitle score.
- Jellyfin's stream selection then keeps both. It does not switch to a default-flagged audio track or an equally ranked subtitle track.

## Limits that apply to every app

- Babelfin depends on the track choices a player requests and reports.
- A player can ignore server selections or report changes late.
- Without a device ID, choices made before playback are not remembered. Normal Jellyfin token authentication supplies the device identity.
- If an app sends its original track choices again after Babelfin replaced them, Babelfin can't tell that from a new choice and may remember it.

<!-- device-profile-note -->
Current selection assumes text and image subtitle support and does not evaluate a device's direct-play audio compatibility, so it cannot promise to avoid transcoding. When the device cannot play the chosen audio codec, Jellyfin converts that track rather than picking another one.

## If you use another automatic track selector

If another automatic track selector is installed, test with that selector disabled first. Then test the two together separately.

## Reporting an app problem

Follow [Report a problem](SETTINGS.md#report-a-problem). It lists the app details to include.
