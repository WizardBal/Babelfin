# Contributing

Report reproducible problems with the bug-report template. Include Jellyfin, Babelfin and app versions, player mode, expected and actual tracks, and a sanitized selection explanation. Remove tokens, names, addresses, paths and real library titles before sharing logs or screenshots. See [SECURITY.md](SECURITY.md) for suspected vulnerabilities.

Discuss substantial behavior changes in an issue before implementing them. Keep pull requests focused, explain the behavior they change, and include a regression that fails before the fix. Follow the existing formatting and run the relevant checks listed under [Build and test](#build-and-test). For playback changes, include the app and version, player mode, expected and actual tracks, and results from a disposable Jellyfin server.

The integration rig (`tools/rig/rig.py`) runs on Windows with a local portable Jellyfin runtime, selected with `--jellyfin` (the ignored `.rig/` directory is the usual place for it), or on any Linux host with Docker, using an official Jellyfin image selected with `--docker-image`. The Jellyfin integration workflow runs the rig nightly on Jellyfin 12.2 and 12.4 containers and can be started by hand; it is not a required check for pull requests. Keep downloaded runtimes, generated media, release output and test reports out of commits. Public ignore rules cover the standard local runtime and verification directories. Put private planning notes in `.private/` and machine-specific configuration in `*.local.*` files; check `git status` before committing. Machine-specific locations can also be ignored in `.git/info/exclude`.

## Build and test

Requires the **.NET 10 SDK pinned in [global.json](global.json)** (latest patch within that feature band). The checks use **Node.js 24**, as CI does, and **Python 3.9+**.

From the repository root, run the four checks:

```sh
dotnet build plugin/src/Jellyfin.Plugin.Babelfin/Jellyfin.Plugin.Babelfin.csproj -c Release --warnaserror
dotnet test plugin/tests/Babelfin.Engine.Tests/Babelfin.Engine.Tests.csproj -c Release
dotnet run --project plugin/bindtest/app/App.csproj -c Release
python -X utf8 tools/tests/ui-smoke/run.py
```

The binding check loads Jellyfin 12.2 assemblies. The UI smoke suites use fake DOMs and APIs; see their [instructions](tools/tests/ui-smoke/README.md). The [HTTP harness](plugin/harness/Program.cs) uses loopback, fake server services and a self-contained companion middleware fixture to check script injection, compression and caching together. These commands do not install anything on a server.

## Translations

All translations were initially machine-drafted. Native-speaker corrections are welcome. The “Machine translated: help improve it” link leads here because that notice is an invitation to review wording, not a claim of human translation.

Person/client strings live in `plugin/src/Jellyfin.Plugin.Babelfin/Assets/i18n/`; administrator strings live in `Assets/i18n-admin/`. Compare a locale with `en.json`, keep its keys and placeholders such as `{name}` unchanged, and use natural wording for the setting's actual behavior. Refer to “My languages” and “Languages for subtitles”; do not describe the person as “understanding” or “reading” languages. Leave `_machineTranslated` set until the complete locale has had a documented human review.

Describe the correction and locale in a pull request or issue. Run `python -X utf8 tools/tests/ui-smoke/run.py` to check keys, placeholders and affected UI. Do not include real server addresses, account names or file paths in issues or fixtures.

## Releases

See [Building and releasing Babelfin](docs/RELEASING.md) for source archives and reproducible release files.

The project file `plugin/src/Jellyfin.Plugin.Babelfin/Jellyfin.Plugin.Babelfin.csproj` holds the version, and the `source_url` in `release-config.json` names the release tag, either `vX.Y.Z` or `vX.Y.Z-beta.N`. The workflow reads both when it runs, so it needs no edit for a new version.

1. From a clean checkout, run `python tools/bump_version.py OLD NEW --tag NEWTAG`, for example `python tools/bump_version.py 1.2.0.0 1.3.0.0 --tag v1.3.0-beta.1`. It rewrites the version and tag in the project file, `client.js`, the README, the manual installation and release documents in `docs/`, `release-config.json`, the bug-report template, the HTTP harness and the test fixtures, and prints each file with its number of changes. If any of those files has no occurrence, it stops without changing anything. It adds a `CHANGELOG.md` heading for the new tag and keeps the older sections; write those notes, and the `changelog` in `release-config.json`, by hand. `release-config.json` is the only copy of that summary: `tools/package.py` uses it when `--changelog` is not given.
2. The bump ends by listing tracked text files outside `CHANGELOG.md` that still name the old version or tag. After further edits, run `python tools/bump_version.py OLD --check --old-tag OLDTAG`; it fails while any remain.
3. Merge to main, then push the tag named in `release-config.json`. For that tag, CI builds and tests on Linux and Windows, requires identical DLLs, checks the recorded hashes of the Linux release package again and creates a **draft** GitHub release with exactly those seven files and the release summary. Other tags, such as `catalog`, do not create a release, and CI never publishes one.
4. Review the draft, its checksums and its notes, then publish it by hand.
5. Update the separate `catalog` release by hand. To keep older versions available for rollback, download its current `manifest.json` and, from a clean checkout of the tag, run `tools/package.py` with the DLL from the draft's plugin ZIP, `--config release-config.json`, the tagged commit's time as `--timestamp`, a new `--output` directory and `--previous-manifest PATH` pointing at the downloaded file. The older versions follow the new one, newest first; an entry for the new version is replaced, and a manifest for another plugin GUID or with a newer version is refused. The tool reads that file locally and downloads nothing. Because ZIP members are stored uncompressed, the generated plugin ZIP must have the same SHA-256 as the draft's; if it does, upload only the generated `manifest.json` to the `catalog` release.

## AI tools and attribution

AI tools are used for development, review and all translations. Tested with Jellyfin 12.4 and the Jellyfin Android app on Google Pixel 11 Pro XL. Automated integration tests use Jellyfin Web on a disposable Jellyfin 12.2 test instance. Android TV, Swiftfin, Streamyfin and physical TVs have not been tested.

Disclose substantial AI-generated contributions and explain how you checked them. Tool output still needs review, relevant tests and accurate attribution. Preserve third-party licenses and contributor credit; do not submit code you cannot explain or claim that a native app was tested when it was not.

Contributions to original Babelfin code are under GPL-3.0-only. Preserve upstream notices and document any adapted code in NOTICE, with an immutable source reference and its license.
