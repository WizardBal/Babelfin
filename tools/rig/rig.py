"""Integration rig for a disposable Jellyfin 12.2 Windows instance with the plugin and generated sample library, or for an
official Jellyfin container image on a Linux Docker host (--docker-image; CI runs it nightly in .github/workflows/integration.yml).
It drives checks through the HTTP API and prints PASS/FAIL lines. Run it against a disposable instance when evaluating
server integration; record the commands, source revision and results.

Usage (from the Babelfin folder):
  python tools/rig/rig.py (--jellyfin <folder with jellyfin.exe> | --docker-image <image@sha256:digest>)
                          [--plugin <folder with Jellyfin.Plugin.Babelfin.dll>] [--media <folder>] [--port 8097] [--keep]
                          [--e2e] [--e2e-arg=<argument> ...]
  --jellyfin: a Windows portable Jellyfin runtime folder (jellyfin.exe, jellyfin-web/ and ffmpeg.exe).
  --docker-image: runs that image with host networking; the data and media folders are mounted at the same path, and the image's
                  own jellyfin-web and jellyfin-ffmpeg are used. The container is removed when the rig ends, unless --keep.
  --e2e: after the API checks pass, with Jellyfin still running, also run the browser tests (node tools/rig/e2e/run.js).
  --e2e-arg: one more argument for the browser tests (repeatable): --e2e-arg=--serial, or --e2e-arg=--skip --e2e-arg=20,36.

Environment (defaults in brackets): BABELFIN_RIG_TEMP [TEMP, else /tmp] is the base folder; timeouts in seconds are
BABELFIN_RIG_STARTUP_TIMEOUT [120], BABELFIN_RIG_SCAN_TIMEOUT [180], BABELFIN_RIG_STOP_TIMEOUT [15],
BABELFIN_RIG_DOCKER_STOP_TIMEOUT [20], BABELFIN_RIG_REQUEST_TIMEOUT [60], and for the checks BABELFIN_RIG_FACTS_TIMEOUT [30],
BABELFIN_RIG_SIMULATE_TIMEOUT [60] and BABELFIN_RIG_POLL_TIMEOUT [15].

What it does:
  1. Fresh data folder under <base>/babelfin-rig/run-<n>; network.xml with the chosen port; the plugin copied into plugins/Babelfin_<ver>/.
  2. Starts Jellyfin; waits up to STARTUP_TIMEOUT seconds for GET /health == Healthy (a hung startup fails the check).
  3. Completes the startup wizard, authenticates, adds the libraries (Anime, TV Shows, Movies) pointing at the sample media with
     every online metadata and image fetcher off, and waits for the scan.
  4. Sets the original language on the test series, then runs the checks (items, PlaybackInfo, Explain, settings API). A check
     that crashes is recorded as a FAIL and the run still reaches step 5.
  5. Stops Jellyfin, scans its log for Babelfin errors, and prints ALL PASS or the failure count.
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import time
import traceback
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def env_seconds(name, default):
    """A timeout in seconds from the environment; the default when the variable is unset or empty."""
    value = os.environ.get(name, "").strip()
    return float(value) if value else default


STARTUP_TIMEOUT = env_seconds("BABELFIN_RIG_STARTUP_TIMEOUT", 120)
SCAN_TIMEOUT = env_seconds("BABELFIN_RIG_SCAN_TIMEOUT", 180)
STOP_TIMEOUT = env_seconds("BABELFIN_RIG_STOP_TIMEOUT", 15)
DOCKER_STOP_TIMEOUT = env_seconds("BABELFIN_RIG_DOCKER_STOP_TIMEOUT", 20)
REQUEST_TIMEOUT = env_seconds("BABELFIN_RIG_REQUEST_TIMEOUT", 60)
# Inside the official image (verified in the 12.2 and 12.4 image configs: JELLYFIN_WEB_DIR and JELLYFIN_FFMPEG).
IMAGE_WEB_DIR = "/jellyfin/jellyfin-web"
IMAGE_FFMPEG = "/usr/lib/jellyfin-ffmpeg/ffmpeg"
# The item types of the sample library; each gets a TypeOptions entry with no online metadata or image fetcher.
OFFLINE_TYPES = ("Series", "Season", "Episode", "Movie")
failures = 0


def check(ok, what):
    global failures
    print(("PASS " if ok else "FAIL ") + what, flush=True)
    if not ok:
        failures += 1


class Api:
    def __init__(self, base):
        self.base = base.rstrip("/")
        self.token = None
        self.user_id = None

    def auth_header(self):
        h = 'MediaBrowser Client="BabelfinRig", Device="rig", DeviceId="babelfin-rig", Version="1.0"'
        if self.token:
            h += f', Token="{self.token}"'
        return h

    def call(self, method, path, body=None, params=None, headers=None, raw=False, timeout=None):
        url = self.base + path
        if params:
            url += ("&" if "?" in url else "?") + urllib.parse.urlencode(params)
        data = None
        hdrs = {"Authorization": self.auth_header(), "Accept": "application/json"}
        if body is not None:
            data = json.dumps(body).encode("utf-8")
            hdrs["Content-Type"] = "application/json"
        if headers:
            hdrs.update(headers)
        req = urllib.request.Request(url, data=data, method=method, headers=hdrs)
        try:
            with urllib.request.urlopen(req, timeout=REQUEST_TIMEOUT if timeout is None else timeout) as r:
                payload = r.read()
                return r.status, (payload if raw else (json.loads(payload) if payload.strip() else None)), dict(r.headers)
        except urllib.error.HTTPError as e:
            payload = e.read()
            try:
                parsed = json.loads(payload) if payload.strip() else None
            except json.JSONDecodeError:
                parsed = payload.decode("utf-8", "replace")
            return e.code, parsed, dict(e.headers)

    def get(self, path, **params):
        return self.call("GET", path, params=params or None)

    def post(self, path, body=None, **params):
        return self.call("POST", path, body=body, params=params or None)

    def put(self, path, body=None, **params):
        return self.call("PUT", path, body=body, params=params or None)

    def delete(self, path, **params):
        return self.call("DELETE", path, params=params or None)


def wait_healthy(api, timeout):
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            status, body, _ = api.call("GET", "/health", raw=True, timeout=5)
            if status == 200 and b"Healthy" in body:
                return True
        except (urllib.error.URLError, ConnectionError, TimeoutError, OSError):
            pass
        time.sleep(2)
    return False


def plugin_version(dll_folder):
    meta = dll_folder / "meta.json"
    if meta.is_file():
        return json.loads(meta.read_text(encoding="utf-8"))["version"]
    text = (ROOT / "plugin/src/Jellyfin.Plugin.Babelfin/Jellyfin.Plugin.Babelfin.csproj").read_text(encoding="utf-8")
    return re.search(r"<Version>([^<]+)</Version>", text).group(1)


def install_plugin(data_dir, plugin_folder):
    version = plugin_version(plugin_folder)
    target = data_dir / "plugins" / f"Babelfin_{version}"
    target.mkdir(parents=True)
    shutil.copy2(plugin_folder / "Jellyfin.Plugin.Babelfin.dll", target)
    meta = plugin_folder / "meta.json"
    if meta.is_file():
        shutil.copy2(meta, target)
    else:
        (target / "meta.json").write_text(json.dumps({
            "category": "General", "changelog": "rig", "description": "rig", "guid": "dc7f86a9-90f3-4282-93d9-424fb4c64b4d",
            "name": "Babelfin", "overview": "rig", "owner": "rig", "targetAbi": "12.0.0.0", "timestamp": "2026-01-01T00:00:00Z",
            "version": version, "status": "Active", "autoUpdate": False, "imagePath": "", "assemblies": []}, indent=2), encoding="utf-8")
    return version


def container_name(data_dir):
    """Unique to this run folder and rig process; the CI clean-up step removes every container named babelfin-rig*."""
    return f"babelfin-rig-{data_dir.name}-{os.getpid()}"


def docker_command(image, data_dir, mounts, name):
    """docker run for an official Jellyfin image. Host networking keeps network.xml's port and the loopback address the checks use;
    each folder is mounted at the same path, so the host paths the rig writes and sends (plugins, library folders) are valid inside."""
    # ASSUMPTION: a Linux Docker host, as on GitHub's ubuntu-latest; a Windows path such as C:\x cannot be mounted at the same path.
    # ASSUMPTION: Jellyfin, behind --init, stops on the SIGTERM that docker stop sends.
    # ASSUMPTION: the image runs as root (no User in the 12.2 and 12.4 image configs); files it writes stay readable (0644) for the log scan.
    config_dir = data_dir / "config"
    command = ["docker", "run", "--rm", "--init", "--name", name, "--network", "host", "--no-healthcheck"]
    for folder in [data_dir, *mounts]:
        command += ["-v", f"{folder}:{folder}"]
    # Command-line folders override the image's JELLYFIN_* variables (Jellyfin's StartupHelpers: option ?? environment variable).
    command += [image, "--datadir", str(data_dir), "--configdir", str(config_dir), "--cachedir", str(data_dir / "cache"),
                "--logdir", str(data_dir / "log"), "--webdir", IMAGE_WEB_DIR, "--ffmpeg", IMAGE_FFMPEG]
    return command


def start_jellyfin(jellyfin_dir, data_dir, port, image=None, mounts=()):
    config_dir = data_dir / "config"
    config_dir.mkdir(parents=True, exist_ok=True)
    (config_dir / "network.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<NetworkConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n'
        f'  <InternalHttpPort>{port}</InternalHttpPort>\n  <InternalHttpsPort>{port + 1}</InternalHttpsPort>\n  <PublicHttpPort>{port}</PublicHttpPort>\n  <PublicHttpsPort>{port + 1}</PublicHttpsPort>\n'
        '  <EnableHttps>false</EnableHttps>\n  <AutoDiscovery>false</AutoDiscovery>\n  <EnableUPnP>false</EnableUPnP>\n  <EnableRemoteAccess>false</EnableRemoteAccess>\n</NetworkConfiguration>\n',
        encoding="utf-8")
    if image:
        name = container_name(data_dir)
        log = open(data_dir / "stdout.log", "w", encoding="utf-8")
        proc = subprocess.Popen(docker_command(image, data_dir, mounts, name), stdout=log, stderr=subprocess.STDOUT, cwd=str(data_dir))
        proc.container = name  # finish() stops it with docker stop; main() removes it with docker rm -f
        return proc
    exe = jellyfin_dir / "jellyfin.exe"
    web = jellyfin_dir / "jellyfin-web"
    ffmpeg = next(iter(jellyfin_dir.rglob("ffmpeg.exe")), None)
    args = [str(exe), "--datadir", str(data_dir), "--configdir", str(config_dir), "--cachedir", str(data_dir / "cache"), "--logdir", str(data_dir / "log"), "--webdir", str(web), "--nowebclient"]
    if ffmpeg:
        args += ["--ffmpeg", str(ffmpeg)]
    args.remove("--nowebclient")  # the web client is needed for the index.html injection check
    log = open(data_dir / "stdout.log", "w", encoding="utf-8")
    proc = subprocess.Popen(args, stdout=log, stderr=subprocess.STDOUT, cwd=str(jellyfin_dir))
    return proc


def docker(*args, timeout):
    """Runs a docker command for clean-up; never raises (a missing docker CLI or a timeout is reported, not fatal)."""
    try:
        return subprocess.run(["docker", *args], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=timeout, check=False).returncode
    except (OSError, subprocess.SubprocessError) as ex:
        print(f"rig: docker {' '.join(args)} failed: {ex!r}", flush=True)
        return None


def complete_wizard(api):
    api.post("/Startup/Configuration", {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
    api.get("/Startup/User")
    api.post("/Startup/User", {"Name": "rigadmin", "Password": "rig-pass-1"})
    api.post("/Startup/RemoteAccess", {"EnableRemoteAccess": False, "EnableAutomaticPortMapping": False})
    status, _, _ = api.post("/Startup/Complete")
    return status in (200, 204)


def login(api, name, password):
    status, body, _ = api.post("/Users/AuthenticateByName", {"Username": name, "Pw": password})
    if status != 200:
        return False
    api.token = body["AccessToken"]
    api.user_id = body["User"]["Id"]
    return True


def offline_type_options():
    """A TypeOptions entry per type with no metadata or image fetcher. Without an entry, Jellyfin enables every online fetcher the
    server's metadata options don't disable, and EnableInternetProviders is not consulted (BaseItemManager, v12.4). Local readers
    (embedded stream information, NFO) and local images are not fetchers and still run."""
    return [{"Type": t, "MetadataFetchers": [], "MetadataFetcherOrder": [], "ImageFetchers": [], "ImageFetcherOrder": [], "ImageOptions": []}
            for t in OFFLINE_TYPES]


def add_library(api, name, collection_type, path):
    options = {
        "LibraryOptions": {
            "EnableRealtimeMonitor": False, "EnableInternetProviders": False, "EnableAutomaticSeriesGrouping": False,
            "SaveLocalMetadata": False, "EnableChapterImageExtraction": False, "ExtractChapterImagesDuringLibraryScan": False,
            "EnableTrickplayImageExtraction": False, "ExtractTrickplayImagesDuringLibraryScan": False, "SkipSubtitlesIfEmbeddedSubtitlesPresent": False,
            "SkipSubtitlesIfAudioTrackMatches": False, "RequirePerfectSubtitleMatch": False, "SaveSubtitlesWithMedia": True,
            "PathInfos": [{"Path": str(path)}],
            "TypeOptions": offline_type_options(), "DisabledLocalMetadataReaders": [], "DisabledSubtitleFetchers": [], "SubtitleFetcherOrder": [],
            "MetadataSavers": [], "DisabledMediaSegmentProviders": [], "MediaSegmentProviderOrder": [],
        }
    }
    status, _, _ = api.call("POST", "/Library/VirtualFolders", body=options, params={"name": name, "collectionType": collection_type, "refreshLibrary": "false"})
    return status in (200, 204)


def wait_for_scan(api, expected_files, timeout):
    api.post("/Library/Refresh")
    deadline = time.time() + timeout
    while time.time() < deadline:
        status, body, _ = api.get("/Items", userId=api.user_id, IncludeItemTypes="Episode,Movie", Recursive="true", Limit=1)
        if status == 200 and isinstance(body, dict) and body.get("TotalRecordCount", 0) >= expected_files:
            status, tasks, _ = api.get("/ScheduledTasks")
            scanning = any(t.get("Key") == "RefreshLibrary" and t.get("State") != "Idle" for t in (tasks if isinstance(tasks, list) else []))
            if not scanning:
                return True
        time.sleep(3)
    return False


def parse_args(argv=None):
    ap = argparse.ArgumentParser()
    runtime = ap.add_mutually_exclusive_group(required=True)
    runtime.add_argument("--jellyfin", help="a Windows portable Jellyfin runtime folder (jellyfin.exe, jellyfin-web, ffmpeg.exe)")
    runtime.add_argument("--docker-image", help="an official Jellyfin image, pinned by digest (needs a Linux Docker host)")
    ap.add_argument("--plugin", default=str(ROOT / "plugin/src/Jellyfin.Plugin.Babelfin/bin/Release/net10.0"))
    ap.add_argument("--media", default=None)
    ap.add_argument("--port", type=int, default=8097)
    ap.add_argument("--keep", action="store_true", help="keep Jellyfin running after the checks (for a look in the browser)")
    ap.add_argument("--e2e", action="store_true", help="after the API checks pass, run the browser tests (tools/rig/e2e/run.js) against this Jellyfin")
    ap.add_argument("--e2e-arg", action="append", default=[], metavar="ARG",
                    help="one more argument for the browser tests (repeatable); write --e2e-arg=--serial for values that start with '-'")
    return ap.parse_args(argv)


def run_session(api, args, media, version):
    """Everything after a healthy start: wizard, libraries, scan, metadata, the checks and the optional browser tests."""
    check(complete_wizard(api), "startup wizard completed through the API")
    check(login(api, "rigadmin", "rig-pass-1"), "admin signed in")
    status, ping, _ = api.get("/Babelfin/Ping")
    check(status == 200 and isinstance(ping, dict) and ping.get("version") == version and ping.get("wrapped") is True, f"GET /Babelfin/Ping: {status} {ping}")

    for name, ctype, sub in (("Anime", "tvshows", "Anime"), ("TV Shows", "tvshows", "TV Shows"), ("Movies", "movies", "Movies")):
        check(add_library(api, name, ctype, media / sub), f"library {name} added")
    expected = sum(1 for p in media.rglob("*") if p.suffix in (".mkv", ".mp4"))
    check(wait_for_scan(api, expected, SCAN_TIMEOUT), f"library scan found all {expected} sample files")

    # Original language on the test series (no internet metadata in the rig).
    status, series, _ = api.get("/Items", userId=api.user_id, IncludeItemTypes="Series", Recursive="true", Fields="OriginalLanguage")
    by_name = {s["Name"]: s for s in ((series if isinstance(series, dict) else {}).get("Items") or [])}
    for sname, lang in (("Astercoil Test", "ja"), ("Velmora Test", "ja"), ("Quorim Test", "ja"), ("Untagged Test", "ja"), ("Commentary Test", "ja"), ("Plain Test", "en")):
        s = by_name.get(sname)
        if s is None:
            check(False, f"series {sname} present after the scan")
            continue
        status, full, _ = api.get(f"/Users/{api.user_id}/Items/{s['Id']}")
        if not isinstance(full, dict):
            check(False, f"series {sname} readable to set its original language ({status})")
            continue
        full["OriginalLanguage"] = lang
        status, _, _ = api.post(f"/Items/{s['Id']}", full)
        check(status in (200, 204), f"original language of {sname} set to {lang} ({status})")

    from checks import run_checks  # noqa: E402  (sibling file; keeps the driver readable)
    run_checks(api, check, media)
    if args.e2e:
        run_e2e(api.base, args.e2e_arg)


def main(argv=None):
    global failures
    args = parse_args(argv)

    jellyfin_dir = Path(args.jellyfin).resolve() if args.jellyfin else None
    plugin_folder = Path(args.plugin).resolve()
    base_tmp = Path(os.environ.get("BABELFIN_RIG_TEMP") or os.environ.get("TEMP", "/tmp")) / "babelfin-rig"
    base_tmp.mkdir(parents=True, exist_ok=True)
    media = Path(args.media).resolve() if args.media else base_tmp / "media"
    if not media.is_dir():
        subprocess.run([sys.executable, "-I", str(ROOT / "tools/rig/make_media.py"), str(media)], check=True)
    run_no = len([p for p in base_tmp.iterdir() if p.name.startswith("run-")]) + 1
    data_dir = base_tmp / f"run-{run_no}"
    data_dir.mkdir()
    version = install_plugin(data_dir, plugin_folder)
    print(f"rig: Jellyfin {'image ' + args.docker_image if args.docker_image else 'at ' + str(jellyfin_dir)}, plugin {version}, data {data_dir}, port {args.port}")

    if args.docker_image:
        proc = start_jellyfin(None, data_dir, args.port, image=args.docker_image, mounts=(media,))
    else:
        proc = start_jellyfin(jellyfin_dir, data_dir, args.port)
    api = Api(f"http://127.0.0.1:{args.port}")
    try:
        healthy = wait_healthy(api, STARTUP_TIMEOUT)
        check(healthy and proc.poll() is None, f"Jellyfin reports Healthy within {STARTUP_TIMEOUT:g} s with the plugin loaded (a hung startup fails here)")
        if not healthy:
            return finish(proc, data_dir, args.keep)
        try:
            run_session(api, args, media, version)
        except Exception as ex:  # noqa: BLE001  (a server error must become a FAIL; the log scan and summary still run)
            traceback.print_exc()
            check(False, f"rig checks crashed: {ex!r}")
        return finish(proc, data_dir, args.keep)
    finally:
        if not args.keep:
            if proc.poll() is None:
                proc.kill()
            container = getattr(proc, "container", None)
            if container:
                docker("rm", "-f", container, timeout=DOCKER_STOP_TIMEOUT + 30)


def run_e2e(base, extra_args=()):
    """The browser tests (tools/rig/e2e/run.js), run once the API checks passed and while Jellyfin still runs; they fail the rig run if they fail.
    The browser comes from CHROME_PATH (inherited by node)."""
    if failures:
        print(f"rig: browser tests not run: {failures} API check(s) failed", flush=True)
        return
    node = shutil.which("node")
    if node is None:
        check(False, "browser tests: node is on the PATH")
        return
    print(f"rig: browser tests against {base}", flush=True)
    result = subprocess.run([node, str(ROOT / "tools/rig/e2e/run.js"), "--base", base, *extra_args], cwd=str(ROOT))
    check(result.returncode == 0, f"browser tests (tools/rig/e2e/run.js) pass (exit code {result.returncode})")


def finish(proc, data_dir, keep):
    container = getattr(proc, "container", None)
    if keep:
        print(f"rig: Jellyfin left running (pid {proc.pid}{', container ' + container if container else ''}); data in {data_dir}")
    else:
        if container:
            # proc is the docker CLI; killing it would leave Jellyfin running, so stop the container itself.
            docker("stop", "-t", f"{DOCKER_STOP_TIMEOUT:g}", container, timeout=DOCKER_STOP_TIMEOUT + 30)
        if proc.poll() is None:
            if not container:
                proc.terminate()
            try:
                proc.wait(STOP_TIMEOUT)
            except subprocess.TimeoutExpired:
                proc.kill()
    log_text = ""
    for f in sorted((data_dir / "log").glob("*.log")) if (data_dir / "log").is_dir() else []:
        log_text += f.read_text(encoding="utf-8", errors="replace")
    stdout = data_dir / "stdout.log"
    if stdout.is_file():
        log_text += stdout.read_text(encoding="utf-8", errors="replace")
    errors = [l for l in log_text.splitlines() if "Babelfin" in l and ("[ERR]" in l or "[FTL]" in l or "Unhandled" in l)]
    check(not errors, "no Babelfin errors in the server log" + ("" if not errors else ": " + errors[0][:200]))
    print("ALL PASS" if failures == 0 else f"{failures} FAILURES")
    return 0 if failures == 0 else 1


if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    sys.exit(main())
