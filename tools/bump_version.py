"""Move the release version and tag to a new release, or check that none is left behind.

    python tools/bump_version.py OLD NEW --tag NEWTAG
    python tools/bump_version.py OLD --check --old-tag OLDTAG

OLD and NEW are four-part plugin versions such as 1.2.0.0; NEWTAG is vX.Y.Z or
vX.Y.Z-beta.N for NEW. The current tag is read from release-config.json. The
bump refuses a dirty work tree, rewrites every occurrence in FILES, prints each
file and its count, and fails if a listed file has none. CHANGELOG.md keeps its
history: a new section heading for NEWTAG is added above the old one, and its
notes must then be written by hand, together with the changelog in
release-config.json. --check fails while any tracked text file other than
CHANGELOG.md still names OLD or the old tag. Standard library only; nothing is
committed, tagged or published.
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CONFIG = "release-config.json"
CHANGELOG = "CHANGELOG.md"
# Tracked files that name the current version or tag. The workflow reads both at run time.
FILES = (
    "plugin/src/Jellyfin.Plugin.Babelfin/Jellyfin.Plugin.Babelfin.csproj",
    "plugin/src/Jellyfin.Plugin.Babelfin/Assets/client.js",
    "README.md",
    "docs/INSTALL.md",
    "docs/RELEASING.md",
    CHANGELOG,
    CONFIG,
    ".github/ISSUE_TEMPLATE/bug_report.yml",
    "plugin/harness/Program.cs",
    "tools/rig/e2e/run.js",
    "tools/tests/admin-regression.test.js",
    "tools/tests/browser/ui-a11y.spec.mjs",
    "tools/tests/test_package.py",
    "tools/tests/ui-smoke/admin/test.js",
)
# History may keep old tags and versions.
CHECK_EXCLUDED = frozenset({CHANGELOG})
VERSION_RE = re.compile(r"[0-9]+\.[0-9]+\.[0-9]+\.0", re.ASCII)


class BumpError(ValueError):
    """The bump cannot be applied safely."""


def tag_pattern(version: str) -> re.Pattern:
    """Accept vX.Y.Z or vX.Y.Z-beta.N for a four-part version ending in .0."""
    return re.compile(re.escape("v" + version.rsplit(".", 1)[0]) + r"(?:-beta\.[1-9][0-9]*)?", re.ASCII)


def validate_version(version: str, label: str) -> None:
    if not VERSION_RE.fullmatch(version) or any(str(int(part)) != part for part in version.split(".")):
        raise BumpError(f"{label} must be a canonical four-part version ending in .0, such as 1.2.0.0")


def version_rule(version: str) -> re.Pattern:
    return re.compile(r"(?<![0-9.])" + re.escape(version) + r"(?![0-9]|\.[0-9])")


def tag_rule(tag: str) -> re.Pattern:
    # A stable tag such as v1.0.0 must not match the start of v1.0.0-beta.2.
    return re.compile(r"(?<![\w.-])" + re.escape(tag) + r"(?![0-9]|\.[0-9]|-[0-9A-Za-z])")


def git(root: Path, *args: str) -> bytes:
    try:
        return subprocess.run(["git", "-C", str(root), *args], capture_output=True, check=True).stdout
    except FileNotFoundError as exc:
        raise BumpError("Git is required") from exc
    except subprocess.CalledProcessError as exc:
        raise BumpError("git " + " ".join(args) + " failed: " + exc.stderr.decode("utf-8", "replace").strip()) from exc


def require_clean(root: Path) -> None:
    if git(root, "status", "--porcelain", "--untracked-files=all").strip():
        raise BumpError("The work tree has uncommitted or untracked changes; commit or remove them first")


def current_tag(root: Path, old: str) -> str:
    """Read the tag from release-config.json's source_url and require it to name OLD."""
    try:
        source_url = json.loads((root / CONFIG).read_text(encoding="utf-8-sig"))["source_url"]
    except (OSError, UnicodeDecodeError, ValueError, KeyError, TypeError) as exc:
        raise BumpError(f"{CONFIG} has no readable source_url") from exc
    match = re.search(r"/releases/download/([^/]+)/Babelfin-([0-9.]+)\.zip$", str(source_url))
    if not match or match[2] != old or not tag_pattern(old).fullmatch(match[1]):
        raise BumpError(f"{CONFIG} source_url does not name version {old} with a matching tag")
    return match[1]


def read(path: Path) -> str:
    try:
        return path.read_bytes().decode("utf-8")
    except UnicodeDecodeError as exc:
        raise BumpError(f"{path} is not UTF-8 text") from exc


def write(path: Path, text: str) -> None:
    path.write_bytes(text.encode("utf-8"))


def rewrite(text: str, old: str, new: str, old_tag: str, tag: str) -> tuple[str, int]:
    text, tags = tag_rule(old_tag).subn(tag, text)
    text, versions = version_rule(old).subn(new, text)
    return text, tags + versions


def rewrite_release_labels(name: str, text: str, new: str, tag: str) -> str:
    """Keep Beta/Release channel wording aligned with the target tag."""
    is_beta = "-beta." in tag
    if name == "README.md":
        label = "Beta" if is_beta else "Release"
        pattern = re.compile(
            r"\*\*" + re.escape(new) + r" — (?:Beta|Release) \(`" + re.escape(tag) + r"`\)\*\*"
        )
        return pattern.sub(f"**{new} — {label} (`{tag}`)**", text)
    if name == "docs/INSTALL.md":
        link_text = "beta release" if is_beta else "release"
        pattern = re.compile(
            r"\[(?:beta )?release\]\(([^)]+/releases/tag/" + re.escape(tag) + r")\)"
        )
        return pattern.sub(rf"[{link_text}](\1)", text)
    if name == ".github/ISSUE_TEMPLATE/bug_report.yml":
        suffix = " beta" if is_beta else ""
        pattern = re.compile(
            r'(placeholder:\s*"For example,\s*' + re.escape(new) + r')(?:\s+beta)?"'
        )
        return pattern.sub(rf'\1{suffix}"', text)
    return text


def add_changelog_section(text: str, old_tag: str, tag: str) -> tuple[str, int]:
    """Insert a heading for the new tag above the newest section; history keeps the old tag."""
    heading = re.search(r"^## " + re.escape(old_tag) + r"(?= )", text, re.MULTILINE)
    if heading is None:
        return text, 0
    section = f"## {tag} — Release title\n\nDescribe this release.\n\n"
    return text[:heading.start()] + section + text[heading.start():], 1


def bump(root: Path, old: str, new: str, tag: str, files: tuple[str, ...] | list[str] = FILES,
         out=sys.stdout) -> dict[str, int]:
    """Rewrite every listed file or none of them."""
    validate_version(old, "OLD")
    validate_version(new, "NEW")
    if old == new:
        raise BumpError("NEW must differ from OLD")
    if not tag_pattern(new).fullmatch(tag):
        raise BumpError(f"--tag must be v{new.rsplit('.', 1)[0]} or v{new.rsplit('.', 1)[0]}-beta.N")
    require_clean(root)
    old_tag = current_tag(root, old)
    changes: dict[str, tuple[str, int]] = {}
    missing = []
    for name in files:
        path = root / name
        if not path.is_file():
            missing.append(name)
            continue
        text = read(path)
        if name == CHANGELOG:
            updated, count = add_changelog_section(text, old_tag, tag)
        else:
            updated, count = rewrite(text, old, new, old_tag, tag)
            updated = rewrite_release_labels(name, updated, new, tag)
        if not count:
            missing.append(name)
        changes[name] = (updated, count)
    if missing:
        raise BumpError("Expected the old version or tag in: " + ", ".join(missing) + "; nothing was changed")
    for name, (updated, count) in changes.items():
        write(root / name, updated)
        print(f"{name}: {count}", file=out)
    return {name: count for name, (_, count) in changes.items()}


def leftovers(root: Path, old: str, old_tag: str) -> dict[str, int]:
    """Count the old version and tag in tracked UTF-8 text files, outside history."""
    rules = (version_rule(old), tag_rule(old_tag))
    found = {}
    for raw in git(root, "ls-files", "-z").split(b"\0"):
        if not raw:
            continue
        name = raw.decode("utf-8", "surrogateescape")
        path = root / name
        if name in CHECK_EXCLUDED or not path.is_file():
            continue
        content = path.read_bytes()
        if b"\0" in content:
            continue
        try:
            text = content.decode("utf-8")
        except UnicodeDecodeError:
            continue
        count = sum(len(rule.findall(text)) for rule in rules)
        if count:
            found[name] = count
    return found


def check(root: Path, old: str, old_tag: str, out=sys.stdout) -> bool:
    validate_version(old, "OLD")
    if not tag_pattern(old).fullmatch(old_tag):
        raise BumpError(f"The old tag must be a tag of version {old}")
    found = leftovers(root, old, old_tag)
    for name, count in sorted(found.items()):
        print(f"{name}: {count} occurrence(s) of {old} or {old_tag}", file=out)
    if not found:
        print(f"No tracked text file outside {CHANGELOG} names {old} or {old_tag}.", file=out)
    return not found


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("old", metavar="OLD")
    parser.add_argument("new", metavar="NEW", nargs="?")
    parser.add_argument("--tag", help="New release tag, vX.Y.Z or vX.Y.Z-beta.N")
    parser.add_argument("--check", action="store_true", help="Only report tracked files that still name OLD or the old tag")
    parser.add_argument("--old-tag", help="Tag to look for with --check (default: the tag in release-config.json)")
    parser.add_argument("--root", type=Path, default=ROOT)
    args = parser.parse_args(argv)
    root = args.root.resolve()
    try:
        if args.check:
            if args.new is not None or args.tag is not None:
                parser.error("--check takes OLD and optionally --old-tag")
            old_tag = args.old_tag or current_tag(root, args.old)
            return 0 if check(root, args.old, old_tag) else 1
        if args.new is None or args.tag is None or args.old_tag is not None:
            parser.error("a bump needs OLD NEW --tag NEWTAG")
        old_tag = current_tag(root, args.old)
        bump(root, args.old, args.new, args.tag)
        print(f"Write the {args.tag} notes in {CHANGELOG} and the changelog in {CONFIG}.")
        if not check(root, args.old, old_tag):
            print(f"Replace the remaining occurrences, then run: python tools/bump_version.py {args.old} --check --old-tag {old_tag}")
            return 1
        return 0
    except (BumpError, OSError) as exc:
        parser.exit(1, f"Version bump failed: {exc}\n")


if __name__ == "__main__":
    raise SystemExit(main())
