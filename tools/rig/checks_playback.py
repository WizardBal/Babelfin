"""Playback and web-integration checks, using the signed-in rig administrator."""
import json
import os
import time


def _seconds(name, default):
    value = os.environ.get(name, "").strip()
    return float(value) if value else default


# Babelfin remembers an in-play change once a report at least this long after it still shows it (PlaybackMonitor.SettlePeriod).
SETTLE_PERIOD = 10.0
# Extra wait past the settle period before the confirming report, for server-side delays on a shared runner.
SETTLE_MARGIN = 1.5
POLL_TIMEOUT = _seconds("BABELFIN_RIG_POLL_TIMEOUT", 15)
SIMULATE_TIMEOUT = _seconds("BABELFIN_RIG_SIMULATE_TIMEOUT", 60)

# A browser-like device profile for PlaybackInfo: MP4 with H.264 and AAC or MP3 plays without converting, but only its first audio
# track (IsSecondaryAudio, as Chrome's profile says); anything else converts to HLS.
PROFILE = {
    "DirectPlayProfiles": [{"Container": "mp4,m4v", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac,mp3"}],
    "TranscodingProfiles": [{"Container": "ts", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac", "Protocol": "hls", "Context": "Streaming"}],
    "CodecProfiles": [{"Type": "VideoAudio", "Conditions": [{"Condition": "Equals", "Property": "IsSecondaryAudio", "Value": "false", "IsRequired": False}]}],
    "SubtitleProfiles": [{"Format": "vtt", "Method": "External"}],
}
# The fixture of the device checks: English AAC stereo #1 and English TrueHD stereo #2 (default), 15 seconds (make_media.py).
DEVICE_TEST = "Device Test (2044)"
# A media folder made before the fixture existed passes the file count but lacks the movie; the remedy is a fresh folder.
DEVICE_MISSING = f"{DEVICE_TEST} is missing: delete the rig media folder and run again"
# The DeviceId rig.Api sends; the device checks register capabilities for it and put them back.
RIG_DEVICE_ID = "babelfin-rig"
# What Jellyfin's ClientCapabilities holds for a device that never posted any.
DEFAULT_CAPABILITIES = {"PlayableMediaTypes": [], "SupportedCommands": [], "SupportsMediaControl": False, "SupportsPersistentIdentifier": True}


class PollTimeout(TimeoutError):
    """The condition did not hold by the deadline; last is the final value read."""

    def __init__(self, what, timeout, last):
        super().__init__(f"{what} did not hold within {timeout:g} s (last value {last!r})")
        self.last = last


def poll(read, done, timeout=None, interval=0.25, what="the condition", clock=time.monotonic, sleep=time.sleep):
    """Calls read() until done(value) is true and returns that value at once; raises PollTimeout once the deadline has passed.
    read() runs at least once, and once more at or after the deadline, so a slow server is not failed by the last sleep."""
    timeout = POLL_TIMEOUT if timeout is None else timeout
    deadline = clock() + timeout
    while True:
        value = read()
        if done(value):
            return value
        now = clock()
        if now >= deadline:
            raise PollTimeout(what, timeout, value)
        sleep(min(interval, deadline - now))


def settled(read, done, **kwargs):
    """poll(), returning the last value read instead of raising, so the caller's check reports what was seen."""
    try:
        return poll(read, done, **kwargs)
    except PollTimeout as timeout:
        return timeout.last


def run_playback_checks(api, check, viewer, ids, anime_library_id):
    check(viewer is not None and ids.get("Astercoil Test (2041) S01E01") is not None, "Viewer playback checks can run (a signed-in second user and the Astercoil Test episode)")
    # ── Playback memory: generic-app pre-play choices are not personal memory; in-play changes still are.
    dualAudio = ids.get("Astercoil Test (2041) S01E01")
    if dualAudio and viewer is not None:
        status, item, _ = viewer.get(f"/Users/{viewer.user_id}/Items/{dualAudio}")
        ms = item["MediaSources"][0]
        served = f"{ms.get('DefaultAudioStreamIndex')}/{ms.get('DefaultSubtitleStreamIndex')}"
        check(served == "2/4", f"viewer served {served} for Astercoil Test before the manual choice")
        status_events, before_events, _ = api.get("/Babelfin/Admin/Activity", limit=50, kind="override-created", userId=viewer.user_id)
        check(status_events == 200, f"can inspect the viewer's memory events before pre-play ({status_events})")
        body = {"UserId": viewer.user_id, "MediaSourceId": ms["Id"], "AudioStreamIndex": 1, "SubtitleStreamIndex": 3}
        status, info, _ = viewer.post(f"/Items/{dualAudio}/PlaybackInfo", body, userId=viewer.user_id)
        returned = (info or {}).get("MediaSources", [{}])[0]
        indices = f"{returned.get('DefaultAudioStreamIndex')}/{returned.get('DefaultSubtitleStreamIndex')}"
        check(status == 200 and indices == "2/4", f"generic BabelfinRig pre-play 1/3 follows ReplaceUnlessManual, without a manual-memory opt-in: {status}, {indices}")
        time.sleep(1.5)
        status, me, _ = viewer.get("/Babelfin/Me/Settings")
        overrides = (me or {}).get("Settings", {}).get("Overrides", [])
        manual = [o for o in overrides if o.get("Manual")]
        check(status == 200 and not manual,
              f"a generic app's differing pre-play pick creates no personal or show-wide memory ({[(o.get('Scope'), o.get('Manual')) for o in manual]})")
        status, playback, _ = api.get("/Babelfin/Admin/Playback")
        check(status == 200 and isinstance(playback, list), f"GET Admin/Playback: {status}, {len(playback or [])} entries")
        status, activity, _ = api.get("/Babelfin/Admin/Activity", limit=50, kind="override-created", userId=viewer.user_id)
        check(status == 200 and status_events == 200 and activity == before_events,
              f"generic pre-play creates no override-created event for the viewer ({len(activity or [])} events)")
        status, mine, _ = viewer.get("/Babelfin/Me/Activity", limit=20)
        check(status == 200 and all(e.get("UserId") in (None, viewer.user_id) for e in (mine or [])) and "\\\\" not in json.dumps(mine), "Me/Activity shows only the person's own entries, no paths")

        # Forgetting is harmless when pre-play created no memory; the served choice stays intact.
        status, _, _ = viewer.delete(f"/Babelfin/Me/Overrides/{dualAudio}", scope="Series", manual="true")
        status2, item2, _ = viewer.get(f"/Users/{viewer.user_id}/Items/{dualAudio}")
        ms2 = item2["MediaSources"][0]
        check(status == 204 and status2 == 200 and f"{ms2.get('DefaultAudioStreamIndex')}/{ms2.get('DefaultSubtitleStreamIndex')}" == "2/4", f"DELETE the remembered change (manual=true): {status}; served again {ms2.get('DefaultAudioStreamIndex')}/{ms2.get('DefaultSubtitleStreamIndex')}")

        # A play reported through Jellyfin's session endpoints: a subtitle change 6 s after start is remembered as "subtitles off"
        # once a report at least 10 s later (Babelfin's settle period) still shows it.
        play_session = "rig-play-1"
        start = {"ItemId": dualAudio, "MediaSourceId": ms["Id"], "AudioStreamIndex": 2, "SubtitleStreamIndex": 4, "PlaySessionId": play_session, "PositionTicks": 0, "CanSeek": True, "IsPaused": False, "PlayMethod": "DirectPlay"}
        status, _, _ = viewer.post("/Sessions/Playing", start)
        check(status in (200, 204), f"POST /Sessions/Playing (the app reports Babelfin's tracks): {status}")
        progress = dict(start, PositionTicks=20_000_000, EventName="TimeUpdate")
        viewer.post("/Sessions/Playing/Progress", progress)
        time.sleep(6.5)
        changed = dict(start, PositionTicks=80_000_000, SubtitleStreamIndex=-1, EventName="TimeUpdate")
        status, _, _ = viewer.post("/Sessions/Playing/Progress", changed)
        # Jellyfin handles a progress report synchronously, so the server has timed the change by the time the POST returns.
        changed_at = time.monotonic()
        # A negative check: it stays a single read after a short wait, well inside the settle period.
        time.sleep(1.5)
        status, held, _ = viewer.get("/Babelfin/Me/Settings")
        held_manual = [o for o in (held or {}).get("Settings", {}).get("Overrides", []) if o.get("Manual")]
        check(status == 200 and not held_manual and time.monotonic() - changed_at < SETTLE_PERIOD,
              f"an in-play subtitle change is not remembered before it has stayed selected for 10 s ({[o.get('Manual') for o in held_manual]})")
        # The confirming report goes out once the settle period has certainly passed on the server's clock, then memory is polled for.
        time.sleep(max(0.0, changed_at + SETTLE_PERIOD + SETTLE_MARGIN - time.monotonic()))
        confirmed = dict(changed, PositionTicks=190_000_000)
        viewer.post("/Sessions/Playing/Progress", confirmed)

        def manual_overrides():
            st, doc, _ = viewer.get("/Babelfin/Me/Settings")
            return st, [o for o in (doc or {}).get("Settings", {}).get("Overrides", []) if o.get("Manual")]

        status, manual2 = settled(manual_overrides, lambda r: r[0] == 200 and any(o.get("Scope") == "Series" and o["Manual"].get("SubtitlesOff") is True for o in r[1]),
                                  what="the in-play subtitle change remembered")
        check(status == 200 and any(o.get("Scope") == "Series" and o["Manual"].get("SubtitlesOff") is True for o in manual2),
              f"an in-play subtitle change from the generic app is still remembered for the show ({[o.get('Manual') for o in manual2]})")
        status, played_events, _ = api.get("/Babelfin/Admin/Activity", limit=50, kind="override-created", userId=viewer.user_id)
        new_events = [e for e in (played_events or []) if e not in (before_events or [])]
        check(status == 200 and any(e.get("ItemId") == dualAudio and (e.get("Details") or {}).get("Client") == "BabelfinRig"
                                    and (e.get("Details") or {}).get("SubtitleIndex") == "-1" for e in new_events),
              f"Admin/Activity records the generic app's in-play memory as override-created ({len(new_events)} new events)")
        viewer.post("/Sessions/Playing/Stopped", {"ItemId": dualAudio, "MediaSourceId": ms["Id"], "PlaySessionId": play_session, "PositionTicks": 200_000_000})
        status3, item3, _ = viewer.get(f"/Users/{viewer.user_id}/Items/{dualAudio}")
        ms3 = item3["MediaSources"][0]
        check(ms3.get("DefaultSubtitleStreamIndex") in (-1, None), f"the remembered 'off' applies to the next decision for the show ({ms3.get('DefaultAudioStreamIndex')}/{ms3.get('DefaultSubtitleStreamIndex')})")
        viewer.delete(f"/Babelfin/Me/Overrides/{dualAudio}", scope="Series", manual="true")

        # Compatibility mode: a PlaybackInfo writes Jellyfin's remembered selection, but only for a stream whose Jellyfin "based on previous
        # item" setting (RememberAudioSelections / RememberSubtitleSelections) is on for the person; turning the mode off restores it.
        # Babelfin turns those two settings off for a person whose next-episode handling (HandleNextEpisode) is on, as it is for the viewer
        # by default, so by default nothing is written (part 1); with the handling off, Babelfin puts the settings back and the write
        # happens (part 2). Jellyfin's UserData endpoint doesn't expose stream indices, so the proof is end to end: with Babelfin off for
        # this person, Jellyfin's own choice uses the remembered selection.
        def set_enabled(on):
            st, doc, _ = viewer.get("/Babelfin/Me/Settings")
            settings = doc["Settings"]
            settings["Enabled"] = on
            st2, _, _ = viewer.put("/Babelfin/Me/Settings", settings)
            return st2

        def set_handle_next_episode(on):
            st, doc, _ = viewer.get("/Babelfin/Me/Settings")
            settings = doc["Settings"]
            settings["HandleNextEpisode"] = on
            st2, _, _ = viewer.put("/Babelfin/Me/Settings", settings)
            return st2

        def jellyfin_own():
            st, it, _ = viewer.get(f"/Users/{viewer.user_id}/Items/{dualAudio}")
            m = it["MediaSources"][0]
            return f"{m.get('DefaultAudioStreamIndex')}/{m.get('DefaultSubtitleStreamIndex')}"

        def jellyfin_config():
            st, u, _ = api.get(f"/Users/{viewer.user_id}")
            return st, dict((u if isinstance(u, dict) else {}).get("Configuration") or {})

        check(set_enabled(False) == 200, "Babelfin turned off for the viewer (to see Jellyfin's own choice)")
        before_compat = jellyfin_own()
        check(before_compat != "2/4", f"Jellyfin's own choice for the viewer before compatibility mode: {before_compat} (Jellyfin's own remembered selection from the earlier play, not Babelfin's 2/4)")
        set_enabled(True)
        status, admin, _ = api.get("/Babelfin/Admin/Settings")
        admin["CompatibilityMode"] = True
        status, _, _ = api.put("/Babelfin/Admin/Settings", admin)
        check(status == 200, f"compatibility mode on: {status}")

        # The compatibility write runs on the thread pool; its activity entry is added after Jellyfin's user data is saved
        # (CompatibilityWriter.WriteAsync), and the undo's "restored" summary after the undo pass (UndoAllAsync).
        def compat_activity(kind):
            st, entries, _ = api.get("/Babelfin/Admin/Activity", limit=50, kind=kind)
            return st, (entries if isinstance(entries, list) else [])

        original_handle = None
        config_before_rig = None  # Jellyfin's configuration for the viewer, kept only when the rig itself turned the two settings on
        try:
            # Part 1, the default: the viewer's next-episode handling is on, so Babelfin has turned their two Jellyfin settings off
            # and compatibility mode writes nothing. A negative check: it waits the full poll time for a write that must not come.
            viewer.post(f"/Items/{dualAudio}/PlaybackInfo", {"UserId": viewer.user_id, "MediaSourceId": ms["Id"]}, userId=viewer.user_id)
            status, act0 = settled(lambda: compat_activity("jellyfin-setting-changed"),
                                   lambda r: r[0] == 200 and any(e.get("ItemId") == dualAudio and "compatibility" in (e.get("Text") or "") for e in r[1]),
                                   what="a compatibility write (none expected)")
            written0 = [e.get("Text") for e in (act0 or []) if e.get("ItemId") == dualAudio and "compatibility" in (e.get("Text") or "")]
            check(status == 200 and not written0,
                  f"compatibility mode with the viewer's Jellyfin remember settings off (next-episode handling on): no write for the item in the activity log ({status}, {written0})")
            set_enabled(False)
            without_write = jellyfin_own()
            check(without_write == before_compat and without_write != "2/4",
                  f"with Babelfin off, Jellyfin's own choice is unchanged, nothing was remembered for it: {without_write} (was {before_compat})")
            set_enabled(True)

            # Part 2: the viewer turns off "Use Babelfin's choice when playing the next episode"; Babelfin still chooses for them and
            # puts their two Jellyfin settings back, so the write happens.
            status, doc, _ = viewer.get("/Babelfin/Me/Settings")
            original_handle = ((doc or {}).get("Settings") or {}).get("HandleNextEpisode")
            check(status == 200 and original_handle is True and set_handle_next_episode(False) == 200,
                  f"the viewer turns off Babelfin's next-episode handling (it was {original_handle})")
            status, config = jellyfin_config()
            how = "put back by Babelfin"
            if status == 200 and config and not (config.get("RememberAudioSelections") is True and config.get("RememberSubtitleSelections") is True):
                # Never on for this account, so Babelfin had nothing to put back: turn them on through Jellyfin itself.
                config_before_rig = dict(config)
                st_on, _, _ = api.post("/Users/Configuration", dict(config, RememberAudioSelections=True, RememberSubtitleSelections=True), userId=viewer.user_id)
                how = (f"turned on by the rig through POST /Users/Configuration ({st_on}), as Babelfin had nothing to put back "
                       f"(they were audio {config.get('RememberAudioSelections')}, subtitles {config.get('RememberSubtitleSelections')})")
                status, config = jellyfin_config()
            check(status == 200 and config.get("RememberAudioSelections") is True and config.get("RememberSubtitleSelections") is True,
                  f"Jellyfin's RememberAudioSelections and RememberSubtitleSelections are on for the viewer: {config.get('RememberAudioSelections')} / {config.get('RememberSubtitleSelections')}, {how}")
            viewer.post(f"/Items/{dualAudio}/PlaybackInfo", {"UserId": viewer.user_id, "MediaSourceId": ms["Id"]}, userId=viewer.user_id)
            status, act = settled(lambda: compat_activity("jellyfin-setting-changed"),
                                  lambda r: r[0] == 200 and any(e.get("ItemId") and "compatibility" in (e.get("Text") or "") for e in r[1]),
                                  what="the compatibility write")
            set_enabled(False)
            with_compat = jellyfin_own()
            check(with_compat == "2/4", f"with Babelfin off, Jellyfin's own choice now follows the remembered selection Babelfin wrote: {with_compat}")
            check(status == 200 and any(e.get("ItemId") and "compatibility" in (e.get("Text") or "") for e in (act or [])), "the write is in the activity log")
            set_enabled(True)
            admin["CompatibilityMode"] = False
            api.put("/Babelfin/Admin/Settings", admin)
            settled(lambda: compat_activity("restored"),
                    lambda r: r[0] == 200 and any(e.get("UserId") is None and "compatibility mode" in (e.get("Text") or "") for e in r[1]),
                    what="the compatibility undo")
            set_enabled(False)
            after_undo = jellyfin_own()
            check(after_undo == before_compat, f"compatibility mode off: the remembered selection Babelfin overwrote is restored exactly ({after_undo}, was {before_compat})")
            status, act2, _ = api.get("/Babelfin/Admin/Activity", limit=50, kind="restored")
            check(status == 200 and len(act2 or []) >= 1, f"the restore is in the activity log ({len(act2 or [])} entries)")
            set_enabled(True)
        finally:
            # Everything this block changed goes back, also after a failed check or an error: compatibility mode, Babelfin on for the
            # viewer, Jellyfin's two settings if the rig turned them on, then the next-episode handling (which turns them off again).
            if admin.get("CompatibilityMode"):
                admin["CompatibilityMode"] = False
                api.put("/Babelfin/Admin/Settings", admin)
            set_enabled(True)
            if config_before_rig is not None:
                api.post("/Users/Configuration", config_before_rig, userId=viewer.user_id)
            if original_handle is not None:
                set_handle_next_episode(original_handle)

    # Babelfin's events stay in its own activity list; Jellyfin's activity log gets none of them.
    status, jf_log, _ = api.get("/System/ActivityLog/Entries", limit=500)
    babelfin_entries = [e for e in ((jf_log or {}).get("Items") or []) if e.get("Type") == "Babelfin"]
    check(status == 200 and not babelfin_entries, f"Jellyfin's activity log has no Babelfin entries ({len(babelfin_entries)}: {[e.get('Name') for e in babelfin_entries][:3]})")

    status, apps, _ = api.get("/Babelfin/Admin/Apps")
    check(status == 200 and any(a.get("Client") == "BabelfinRig" and a.get("Seen") for a in (apps or [])), f"Admin/Apps lists the rig's client as seen ({[a.get('Client') for a in (apps or [])]})")

    # ── Page assets, choice data and simulator endpoints.
    status, page, _ = api.call("GET", "/Babelfin/app", raw=True)
    check(status == 200 and b"Babelfin" in page and b"/Babelfin/assets/" in page, f"GET /Babelfin/app: {status}, {len(page)} bytes")
    for asset in (
        "ui/core.js", "ui/api.js", "ui/controls.js", "ui/tables.js", "ui/dialogs.js", "ui/styles.js", "ui.js",
        "app/state.js", "app/languages.js", "app/libraries.js", "app/overrides.js", "app.js",
        "dashboard/state.js", "dashboard/controls.js", "dashboard/libraries.js", "dashboard/people.js", "dashboard/advanced.js", "dashboard/tools.js", "dashboard/backup.js", "dashboard.js",
        "app.css", "i18n.js", "client.js", "client.css", "dashboard.css",
        "i18n/en.json", "i18n/ja.json", "i18n/pt-BR.json", "i18n-admin/en.json", "i18n-admin/de.json",
    ):
        status, body, headers = api.call("GET", f"/Babelfin/assets/{asset}", raw=True)
        check(status == 200 and len(body) > 50 and headers.get("ETag"), f"asset {asset}: {status}, {len(body) if body else 0} bytes")
    status, body, _ = api.call("GET", "/Babelfin/assets/../Plugin.cs", raw=True)
    check(status in (400, 404), f"asset path traversal refused ({status})")
    status, client, _ = api.call("GET", "/Babelfin/client.js", raw=True)
    text = client.decode("utf-8", "replace") if status == 200 else ""
    check("myPreferencesMenuPage" in text and "Me/Choice" in text and "itemDetailPage" in text and "app-user-menu" in text,
          "client.js carries the avatar menu entry, legacy menu row, choice refresh and item dialog code")
    status, en, _ = api.get("/Babelfin/assets/i18n/en.json")
    status2, ja, _ = api.get("/Babelfin/assets/i18n/ja.json")
    check(status == 200 and en.get("_machineTranslated") is False and status2 == 200 and ja.get("_machineTranslated") is True and set(ja) >= set(k for k in en if not k.startswith("_")) - set(["_machineTranslated"]),
          f"i18n: English is the source, Japanese is marked machine-translated and carries every key ({len(en)} / {len(ja)})")
    if dualAudio:
        status, choice, _ = api.get("/Babelfin/Me/Choice", itemId=dualAudio)
        c0 = (choice or [{}])[0]
        check(status == 200 and c0.get("AudioLanguage") == "ja" and c0.get("SubtitleLanguage") == "en" and c0.get("SubtitleKind") == "full", f"Me/Choice: {c0.get('AudioLanguage')} / {c0.get('SubtitleLanguage')} ({c0.get('SubtitleKind')})")
        # Series choice queries are made for the show's first episode.
        status, ep, _ = api.get(f"/Users/{api.user_id}/Items/{dualAudio}")
        series_id = (ep or {}).get("SeriesId")
        status, schoice, _ = api.get("/Babelfin/Me/Choice", itemId=series_id) if series_id else (0, None, None)
        s0 = (schoice or [{}])[0]
        check(status == 200 and s0.get("AudioLanguage") == "ja" and s0.get("ForItemId") and s0.get("ForItemId") != str(series_id).replace("-", ""),
              f"Me/Choice on the series page: {s0.get('AudioLanguage')} / {s0.get('SubtitleLanguage')} for its first episode ({s0.get('ForItemId')})")
        status, folder_choice, _ = api.get("/Babelfin/Me/Choice", itemId=anime_library_id)
        check(status == 200 and folder_choice == [], f"Me/Choice on a library folder: no chip ({status}, {folder_choice})")

    # The "Audio and subtitles" table's Default values, for the person and for the admin's People editor.
    status, me, _ = api.get("/Babelfin/Me/Settings")
    defaults = (me or {}).get("Defaults") or {}
    rows = defaults.get("Libraries") or {}
    anime_key = str(anime_library_id or "").replace("-", "").lower()
    anime_row = rows.get(anime_key) or {}
    check(status == 200 and (defaults.get("AllLibraries") or {}).get("AudioChain") and anime_row.get("AudioChain") and "WhenAudioNotUnderstood" in anime_row and "AudioFromLibrary" in anime_row,
          f"Me/Settings carries the table's defaults: all libraries {((defaults.get('AllLibraries') or {}).get('AudioChain') or [{}])[0].get('Kind')}, Anime {(anime_row.get('AudioChain') or [{}])[0]} ({len(rows)} library rows)")
    status, admin_defaults, _ = api.get(f"/Babelfin/Admin/Users/{api.user_id}/Defaults")
    check(status == 200 and set((admin_defaults or {}).get("Libraries") or {}) == set(rows), f"Admin/Users/{{id}}/Defaults: {status}, same library rows as the person's page")

    status, job, _ = api.post("/Babelfin/Admin/Simulate", {"UserId": api.user_id, "ItemId": anime_library_id})
    check(status in (200, 202) and job and job.get("JobId"), f"POST Admin/Simulate: {status} {job}")
    rows = []
    if status in (200, 202) and isinstance(job, dict) and job.get("JobId"):
        for _ in range(int(SIMULATE_TIMEOUT)):
            status, state, _ = api.get(f"/Babelfin/Admin/Simulate/{job['JobId']}")
            if status == 200 and isinstance(state, dict) and state.get("Done"):
                rows = state.get("Rows") or []
                break
            time.sleep(1)
        flags = {f for r in rows for f in (r.get("Flags") or [])}
        partial = [r for r in rows if "partial-chosen" in (r.get("Flags") or [])]
        forcedOnly = ids.get("Quorim Test (2043) S01E01")
        # Untagged Test: full subtitles wanted, none labelled English, so the subtitles are left to Jellyfin, which shows the untagged #3.
        # Coverage sees a shown subtitle (so no "no-subtitles") and audio from a matched step (the file default, step 3).
        untagged = ids.get("Untagged Test (2007) S01E01")
        u_rows = [r for r in rows if r.get("ItemId") == untagged]
        u = u_rows[0] if len(u_rows) == 1 else {}
        check(len(rows) >= 7 and all("Explanation" in r for r in rows)
              and len(u_rows) == 1 and u.get("Outcome") == "Applied" and u.get("AudioIndex") == 1 and u.get("SubtitleIndex") == 3
              and u.get("SubtitleLanguage") is None and u.get("SubtitlesWanted") is True
              and sorted(u.get("Flags") or []) == ["wanted-audio-found"]
              and len(partial) == 1 and partial[0].get("ItemId") == forcedOnly and partial[0].get("AudioIndex") == 3
              and partial[0].get("SubtitleIndex") == 0 and "coverage" in (partial[0].get("Explanation") or "")
              and "\\\\" not in json.dumps(rows) and "/media/" not in json.dumps(rows),
              f"simulator over the Anime library: {len(rows)} rows, flags {sorted(flags)}, no paths; Untagged Test "
              f"({len(u_rows)} row(s)): {u.get('Outcome')}, audio {u.get('AudioIndex')}, subtitle {u.get('SubtitleIndex')} "
              f"({u.get('SubtitleLanguage')}, wanted {u.get('SubtitlesWanted')}), flags {u.get('Flags')}")
    # The retired coverage endpoint answers 404 even with valid parameters.
    status, _, _ = api.call("GET", f"/Babelfin/Admin/Coverage?libraryId={anime_library_id}&userId={api.user_id}", raw=True)
    check(status == 404, f"GET Admin/Coverage is gone: {status} (want 404)")

    run_device_checks(api, check, ids)


def _same_id(a, b):
    """Whether two Jellyfin ids name the same item, whatever their dashes and case."""
    return bool(a) and bool(b) and str(a).replace("-", "").lower() == str(b).replace("-", "").lower()


def _registered_capabilities(api):
    """The capabilities the rig's device has registered now, without a device profile; Jellyfin's defaults when its session shows none."""
    status, sessions, _ = api.get("/Sessions", deviceId=RIG_DEVICE_ID)
    session = next((s for s in (sessions if isinstance(sessions, list) else []) if s.get("DeviceId") == RIG_DEVICE_ID), None)
    capabilities = dict(((session or {}).get("Capabilities") if status == 200 else None) or DEFAULT_CAPABILITIES)
    capabilities.pop("DeviceProfile", None)
    return capabilities


def run_device_checks(api, check, ids):
    """Device-aware track choice on the real server, with Device Test (2044). Both audio tracks match the person's preferences equally;
    without knowing the app Babelfin takes the lossless TrueHD #2, and for an app whose profile can play only the AAC #1 without
    converting, the PlaybackInfo response carries #1. Everything changed here (capabilities, the switch, the movie's watch state and a
    remembered change) is put back, also when a check fails or the server errs."""
    item_id = ids.get(DEVICE_TEST)
    if not item_id:
        check(False, DEVICE_MISSING)
        return

    # 1. Item pages don't know the app: the device-free choice.
    status, item, _ = api.get(f"/Users/{api.user_id}/Items/{item_id}")
    ms = (((item if isinstance(item, dict) else {}).get("MediaSources")) or [{}])[0]
    source_id = ms.get("Id")
    check(status == 200 and ms.get("DefaultAudioStreamIndex") == 2,
          f"{DEVICE_TEST}: the item page serves #2, the lossless TrueHD Babelfin picks without knowing the app ({status}, audio {ms.get('DefaultAudioStreamIndex')})")

    # 2. Me/Explain says the app is checked when playback starts.
    status, ex, _ = api.get("/Babelfin/Me/Explain", itemId=item_id)
    e0 = (ex[0] if ex and isinstance(ex[0], dict) else {}) if isinstance(ex, list) else {}
    codes = [l.get("Code") or l.get("code") for l in (e0.get("engineTrace") or []) if isinstance(l, dict)]
    check(status == 200 and e0.get("babelfinAudioIndex") == 2 and "audio.tiebreak.deviceunchecked" in codes
          and "checked against the app when playback starts" in (e0.get("explanation") or ""),
          f"{DEVICE_TEST}: Me/Explain shows #2 and says the app is checked when playback starts "
          f"({status}, audio {e0.get('babelfinAudioIndex')}, codes {codes}, {e0.get('explanation')!r})")

    def playback_info(with_profile=True, **extra):
        body = {"UserId": api.user_id, "MediaSourceId": source_id, "MaxStreamingBitrate": 120_000_000}
        if with_profile:
            body["DeviceProfile"] = PROFILE
        body.update(extra)
        st, info, _ = api.post(f"/Items/{item_id}/PlaybackInfo", body, userId=api.user_id)
        info = info if isinstance(info, dict) else {}
        return st, (info.get("MediaSources") or [{}])[0], info

    # 3. A PlaybackInfo with the profile: the AAC track, played without converting.
    status, played, _ = playback_info()
    check(status == 200 and played.get("DefaultAudioStreamIndex") == 1 and played.get("SupportsDirectPlay") is True and not played.get("TranscodingUrl"),
          f"{DEVICE_TEST}: PlaybackInfo with a device profile that plays AAC, not TrueHD, and only the first audio track gets #1, played directly "
          f"({status}, audio {played.get('DefaultAudioStreamIndex')}, direct play {played.get('SupportsDirectPlay')}, transcoding URL {bool(played.get('TranscodingUrl'))})")

    # 4. A request naming the device-free choice is changed to the playable track, and is not the app's own pick.
    def trusted():
        st, entries, _ = api.get("/Babelfin/Admin/Activity", limit=100, kind="manual-trusted")
        return st, [e for e in (entries if isinstance(entries, list) else []) if _same_id(e.get("ItemId"), item_id)]

    status_before, trusted_before = trusted()
    status, asked, _ = playback_info(AudioStreamIndex=2)
    status_after, trusted_after = trusted()
    check(status == 200 and asked.get("DefaultAudioStreamIndex") == 1 and status_before == 200 and status_after == 200 and trusted_after == trusted_before,
          f"{DEVICE_TEST}: PlaybackInfo naming #2 with the profile is answered with #1, and no manual-trusted entry is added "
          f"({status}, audio {asked.get('DefaultAudioStreamIndex')}, {len(trusted_before)} -> {len(trusted_after)} entries)")

    # 5. No profile in the body and none registered: today's choice.
    status, plain, _ = playback_info(with_profile=False)
    check(status == 200 and plain.get("DefaultAudioStreamIndex") == 2,
          f"{DEVICE_TEST}: PlaybackInfo without a device profile, sent or registered, still gets #2 ({status}, audio {plain.get('DefaultAudioStreamIndex')})")

    # 6. A profile the app only registered with Jellyfin counts too.
    capabilities = _registered_capabilities(api)
    try:
        status_caps, _, _ = api.post("/Sessions/Capabilities/Full", {"PlayableMediaTypes": ["Video"], "DeviceProfile": PROFILE})
        status, registered, _ = playback_info(with_profile=False)
        check(status_caps in (200, 204) and status == 200 and registered.get("DefaultAudioStreamIndex") == 1,
              f"{DEVICE_TEST}: with the profile registered through POST /Sessions/Capabilities/Full ({status_caps}), PlaybackInfo without one in "
              f"its body gets #1 ({status}, audio {registered.get('DefaultAudioStreamIndex')})")
    finally:
        status_back, _, _ = api.post("/Sessions/Capabilities/Full", capabilities)
        check(status_back in (200, 204), f"{DEVICE_TEST}: the rig's registered capabilities are put back without a device profile ({status_back})")

    # 7. The administrator switch turns it all off.
    status, admin, _ = api.get("/Babelfin/Admin/Settings")
    if status != 200 or not isinstance(admin, dict):
        check(False, f"{DEVICE_TEST}: Admin/Settings could not be read, so PreferPlayableTracks was not switched off ({status})")
    else:
        prefer = admin.get("PreferPlayableTracks", True)
        try:
            admin["PreferPlayableTracks"] = False
            status_off, _, _ = api.put("/Babelfin/Admin/Settings", admin)
            status, off, _ = playback_info()
            check(status_off == 200 and status == 200 and off.get("DefaultAudioStreamIndex") == 2 and bool(off.get("TranscodingUrl")),
                  f"{DEVICE_TEST}: with PreferPlayableTracks off ({status_off}), PlaybackInfo with the profile gets #2 and converts it "
                  f"({status}, audio {off.get('DefaultAudioStreamIndex')}, transcoding URL {bool(off.get('TranscodingUrl'))})")
        finally:
            admin["PreferPlayableTracks"] = prefer
            status_on, _, _ = api.put("/Babelfin/Admin/Settings", admin)
            check(status_on == 200, f"{DEVICE_TEST}: PreferPlayableTracks is {prefer} again ({status_on})")

    # 8. A reported play: started on the playable track, it expects that track; a hand switch to #2 is remembered and then wins over the app.
    status, before, _ = api.get(f"/Users/{api.user_id}/Items/{item_id}")
    user_data = dict((before if isinstance(before, dict) else {}).get("UserData") or {})
    if status != 200 or not user_data:
        check(False, f"{DEVICE_TEST}: its watch state could not be read, so the reported play was not started ({status})")
        return
    play = None
    stopped = forgotten = False
    try:
        status, _, info = playback_info()
        play_session = info.get("PlaySessionId") or "rig-device-play"
        start = {"ItemId": item_id, "MediaSourceId": source_id, "AudioStreamIndex": 1, "SubtitleStreamIndex": -1, "PlaySessionId": play_session,
                 "PositionTicks": 10_000_000, "CanSeek": True, "IsPaused": False, "PlayMethod": "DirectPlay"}
        status_start, _, _ = api.post("/Sessions/Playing", start)
        play = start

        def rig_play():
            st, entries, _ = api.get("/Babelfin/Admin/Playback")
            return st, next((e for e in (entries if isinstance(entries, list) else [])
                             if _same_id(e.get("ItemId"), item_id) and e.get("Client") == "BabelfinRig"), None)

        status, entry = settled(rig_play, lambda r: r[0] == 200 and r[1] is not None and r[1].get("LastAudio") == 1, what="the reported start of the play")
        entry = entry or {}
        # Under Auto a session that advertises no commands (the rig's) is never corrected, so CorrectionSentAt proves nothing here;
        # ExpectedAudio is the evidence. The browser test, whose session advertises SetAudioStreamIndex, checks that no correction is sent.
        check(status == 200 and status_start in (200, 204) and entry.get("ExpectedAudio") == 1 and entry.get("CorrectionSentAt") is None,
              f"{DEVICE_TEST}: a play started on #1 after that PlaybackInfo expects #1 (that no correction is sent is checked by browser test 44) "
              f"({status_start}, expected {entry.get('ExpectedAudio')}, reported {entry.get('LastAudio')}, correction sent {entry.get('CorrectionSentAt')})")
        time.sleep(6.5)
        changed = dict(start, AudioStreamIndex=2, PositionTicks=70_000_000, EventName="TimeUpdate")
        api.post("/Sessions/Playing/Progress", changed)
        # Jellyfin handles a progress report synchronously, so the server has timed the change by the time the POST returns.
        changed_at = time.monotonic()
        time.sleep(max(0.0, changed_at + SETTLE_PERIOD + SETTLE_MARGIN - time.monotonic()))
        api.post("/Sessions/Playing/Progress", dict(changed, PositionTicks=120_000_000))

        def remembered():
            st, doc, _ = api.get("/Babelfin/Me/Settings")
            return st, [o for o in ((doc if isinstance(doc, dict) else {}).get("Settings") or {}).get("Overrides", [])
                        if o.get("Manual") and _same_id(o.get("ItemId"), item_id)]

        status, manual = settled(remembered, lambda r: r[0] == 200 and any(o.get("Scope") == "Title" for o in r[1]), what="the in-play audio change remembered")
        check(status == 200 and any(o.get("Scope") == "Title" for o in manual),
              f"{DEVICE_TEST}: switching to #2 by hand during the play is remembered for the movie ({[(o.get('Scope'), o.get('Manual')) for o in manual]})")
        status, picked, _ = playback_info()
        check(status == 200 and picked.get("DefaultAudioStreamIndex") == 2,
              f"{DEVICE_TEST}: the remembered hand pick wins over the app: PlaybackInfo with the profile now gets #2 ({status}, audio {picked.get('DefaultAudioStreamIndex')})")
        api.post("/Sessions/Playing/Stopped", {"ItemId": item_id, "MediaSourceId": source_id, "PlaySessionId": play_session, "PositionTicks": 125_000_000})
        stopped = True
        status, _, _ = api.delete(f"/Babelfin/Me/Overrides/{item_id}", scope="Title", manual="true")
        forgotten = True
        check(status == 204, f"{DEVICE_TEST}: the remembered change is forgotten again (DELETE Me/Overrides scope=Title manual=true: {status})")
    finally:
        if play is not None and not stopped:
            api.post("/Sessions/Playing/Stopped", {"ItemId": item_id, "MediaSourceId": source_id, "PlaySessionId": play["PlaySessionId"], "PositionTicks": 125_000_000})
        if not forgotten:
            api.delete(f"/Babelfin/Me/Overrides/{item_id}", scope="Title", manual="true")
        # Jellyfin's UserData update keeps the existing LastPlayedDate when null is supplied; mark-unplayed clears it first.
        if user_data.get("LastPlayedDate") is None:
            api.delete(f"/UserPlayedItems/{item_id}", userId=api.user_id)
        status_data, _, _ = api.post(f"/UserItems/{item_id}/UserData", user_data, userId=api.user_id)
        status, after, _ = api.get(f"/Users/{api.user_id}/Items/{item_id}")
        actual = (after if isinstance(after, dict) else {}).get("UserData") or {}
        fields = ("Played", "PlayCount", "PlaybackPositionTicks", "LastPlayedDate", "AudioStreamIndex", "SubtitleStreamIndex")
        differs = [f"{k}: {user_data.get(k)!r} -> {actual.get(k)!r}" for k in fields if actual.get(k) != user_data.get(k)]
        check(status_data == 200 and status == 200 and not differs,
              f"{DEVICE_TEST}: watched, resume and remembered-track state restored ({status_data}{'; differs: ' + ', '.join(differs) if differs else ''})")
