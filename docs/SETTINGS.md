# Setting your preferences

This page is for everyone who watches on a Jellyfin server with Babelfin. It explains how to set your audio and subtitle choices, which choice wins, and what to do when the wrong track plays.

## Set up your preferences

1. In Jellyfin Web, open your avatar menu and choose **Babelfin Settings**.
2. Review **My languages**, and confirm or change the detected languages.
3. Under **Audio and subtitles**, choose **Same for every library** or **Choose for each library**.
4. Set your audio and subtitle choices.
5. Under **Genres**, add rows.
6. Move the rows up or down to set their priority.
7. Open **Advanced** for **Languages for subtitles**, accessibility preferences, **Remember track changes for**, and Jellyfin's previous-item track settings.
8. Select **Save**. This one **Save** covers every change on the page.

The genres offered come from titles visible to your account. To change your settings while you watch in another app, see [Use settings from another app](#use-settings-from-another-app).

## Use settings from another app

Some apps do not show Babelfin's menus; see [App support and limits](APPS.md). You can open **Babelfin Settings** in a web browser instead:

1. In the browser, sign in to Jellyfin first, at the same server address and with the same account.
2. Go to your server address followed by `/Babelfin/app`, for example `https://jellyfin.example/Babelfin/app`. The general form is `{server-base-url}/Babelfin/app`. Keep any path your server address ends in, such as `/jellyfin` (`https://jellyfin.example/jellyfin/Babelfin/app`), and leave out `/web/`.

## Set choices for one show or movie

1. Open the show or movie's **⋮ → Audio and subtitles (Babelfin)** menu.
2. Set your choices, then select **Save** in that dialog. It saves separately from the settings page.
3. To review or remove those choices, go to **Show and movie overrides** in **Babelfin Settings**.

## Audio choices

Audio options include:

- a specific language
- **My languages, in order**
- **The title's original language**

The original language comes from the title's metadata. Episodes inherit it from their show.

## Subtitle choices

Subtitle options include **When the audio isn't in my languages**, **Signs and songs only**, and **Always show subtitles**. You can also set accessibility preferences such as SDH.

- Requested tracks must exist in the file or as available external subtitles.
- Sometimes no track is labelled with a wanted language, but the file has subtitle tracks with no language tag. If an option then asks for full subtitles, Babelfin leaves the subtitle choice to Jellyfin. It does not turn subtitles off. In that case, a subtitle track you pick during playback is remembered like any other choice.

## Which choice wins

Audio and subtitles inherit separately. For each of them, the first of these that sets a choice wins:

1. Your own choices for a show or movie, and your remembered track changes
2. Your genre rows
3. Your library choices
4. The administrator's genre rows
5. The administrator's library choices

Within genre rows, the first matching row that sets the field wins. The show and movie editor applies to a whole show or movie.

## How track changes are remembered

You set this with **Remember track changes for** under **Advanced**. Remembering changes depends on what the player reports.

- Track choices made before playback starts are remembered at once.
- A track change made during playback is remembered once it has stayed selected for 10 seconds.
- Babelfin knows this from a later progress report that shows the track, or when playback stops with it selected after at least 10 seconds.
- A change reverted or replaced within 10 seconds is not remembered.
- That includes the brief "subtitles off" that Jellyfin Web reports while it restarts a stream.

Some apps limit what can be remembered; see [Limits that apply to every app](APPS.md#limits-that-apply-to-every-app).

## When Jellyfin copies tracks from the previous episode

Jellyfin has two settings of its own: **Set audio track based on previous item** and **Set subtitle track based on previous item**. With them on, Jellyfin Web and apps built on it copy the previous episode's audio and subtitle tracks to the next episode. That replaces Babelfin's choice. Apps built on Jellyfin Web include Jellyfin Desktop, Jellyfin Media Player and the Android app's web player.

Babelfin handles this with **Advanced → Track changes → Turn off Jellyfin's "based on previous item" track settings**:

- The switch is on by default for every person.
- While it is on, Babelfin turns off that person's two Jellyfin settings.
- Babelfin records the original values.
- It puts them back when the switch is turned off, when Babelfin is turned off for that person or the server, and when Babelfin is uninstalled.
- Person settings stored in an older format are upgraded when first read, and that upgrade turns the switch on.
- If you turn the switch off after that upgrade, your choice is kept.

If a Jellyfin upgrade stops Babelfin from loading, see [If Babelfin cannot load after a Jellyfin upgrade](DATA-AND-REMOVAL.md#if-babelfin-cannot-load-after-a-jellyfin-upgrade).

## What Babelfin does not do

- Babelfin selects available tracks.
- A burned-in subtitle flag is a language declaration, not OCR or subtitle detection.
- Babelfin does not download, translate or generate subtitles. Jellyfin manages subtitle providers and downloads separately.
- Selection covers shows and movies. Live TV and music are outside its scope.

## If the wrong track plays

1. Confirm Babelfin is enabled for the server and for the person. Your own switch is **Let Babelfin choose your audio and subtitles** under **Advanced** in **Babelfin Settings**. [Turn Babelfin off without removing it](DATA-AND-REMOVAL.md#turn-babelfin-off-without-removing-it) lists every switch.
2. Save your choices.
3. Review **Show and movie overrides** and remembered changes.

Steps 4 to 6 need an administrator. **Check a title** and **Activity** are under **Troubleshooting** in **Dashboard → Plugins → Babelfin**, the administrator page.

4. In **Troubleshooting → Check a title**, select the same person and title, and open **Why**. If the track that plays differs from the one shown there, see [Tracks the app can play without converting](APPS.md#tracks-the-app-can-play-without-converting).
5. Compare the available languages, full/partial/SDH classification, forced/default flags, format, and burned-in subtitle flags.
6. Check **Activity** and [App support and limits](APPS.md).

## Report a problem

Steps 1 to 3 need an administrator.

1. Open **Dashboard → Logs** and open the current log.
2. Copy the lines containing `[Babelfin]` from around the time of the problem.
3. Copy the **Check a title** explanation for the affected title and, under **Troubleshooting → Diagnostic summary**, copy a sanitized diagnostic summary.
4. Remove personal details from logs and explanations, as described below.
5. Open a [bug report](https://github.com/WizardBal/Babelfin/issues).

Include in the report:

- the Jellyfin, app and Babelfin versions
- the app's player mode, and whether it ran in a browser, emulator or physical device
- the expected and actual tracks
- a sanitized explanation from **Check a title**

Before sharing logs, explanations or screenshots:

- Remove credentials, account IDs, server addresses and media paths.
- Replace people's names and media titles with sample names.
