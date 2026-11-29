"""Check and ratchet per-file uncovered C# lines and branches using Coverlet."""
import argparse
import json
from pathlib import Path
import subprocess
import sys
import tempfile

REPO = Path(__file__).resolve().parents[2]
PLUGIN_SRC = REPO / "plugin" / "src" / "Jellyfin.Plugin.Babelfin"
TEST_PROJECT = REPO / "plugin" / "tests" / "Babelfin.Engine.Tests" / "Babelfin.Engine.Tests.csproj"
BASELINE_PATH = REPO / "tools" / "coverage" / "uncovered-baseline.json"
COVERLET_EXE = REPO / "tools" / "test-deps" / "dotnet" / ("coverlet.exe" if sys.platform == "win32" else "coverlet")


def run_coverlet(tmp_dir: Path) -> Path:
    """Build tests into a temporary folder and collect Coverlet JSON output."""
    if not COVERLET_EXE.is_file():
        raise RuntimeError(
            f"Coverlet CLI not found at {COVERLET_EXE}. "
            "Install it with: dotnet tool install coverlet.console --tool-path tools/test-deps/dotnet --version 6.0.4"
        )

    build_dir = tmp_dir / "build"
    cov_prefix = tmp_dir / "coverage"
    build_cmd = [
        "dotnet",
        "build",
        str(TEST_PROJECT),
        "-c",
        "Release",
        "--artifacts-path",
        str(build_dir),
        "-p:DebugType=portable",
        "-p:DebugSymbols=true",
        "-v:q",
    ]
    build_res = subprocess.run(build_cmd, cwd=REPO, capture_output=True, text=True, check=False)
    if build_res.returncode != 0:
        raise RuntimeError(f"Test build failed:\n{build_res.stdout}\n{build_res.stderr}")

    unit_dll = build_dir / "bin" / "Babelfin.Engine.Tests" / "release" / "Babelfin.Engine.Tests.dll"
    cov_cmd = [
        str(COVERLET_EXE),
        str(unit_dll),
        "--target",
        "dotnet",
        "--targetargs",
        f'vstest "{unit_dll}"',
        "--include",
        "[Jellyfin.Plugin.Babelfin]*",
        "--format",
        "json",
        "--output",
        str(cov_prefix),
    ]
    cov_res = subprocess.run(cov_cmd, cwd=REPO, capture_output=True, text=True, check=False)
    cov_json = tmp_dir / "coverage.json"
    if cov_res.returncode != 0 or not cov_json.is_file():
        raise RuntimeError(f"Coverlet execution failed:\n{cov_res.stdout}\n{cov_res.stderr}")
    return cov_json


def normalize_source_path(file_path: str, repo_root: Path) -> str | None:
    """Resolve both SourceLink '/_/' paths and filesystem paths to repo-relative POSIX paths."""
    normalized = file_path.replace("\\", "/")
    if normalized.startswith("/_/"):
        rel = normalized[3:]
    else:
        resolved = Path(file_path).resolve()
        if not resolved.is_relative_to(repo_root):
            return None
        rel = resolved.relative_to(repo_root).as_posix()

    if not rel.startswith("plugin/src/Jellyfin.Plugin.Babelfin/"):
        return None
    if rel.endswith(".g.cs"):
        return None
    return rel


def summarize(cov_json: Path) -> dict:
    """Aggregate deduplicated line and branch coverage counts per source file."""
    raw = json.loads(cov_json.read_text(encoding="utf-8"))
    files: dict[str, dict[str, int]] = {}
    repo_root = REPO.resolve()

    for module in raw.values():
        for file_path, classes in module.items():
            rel = normalize_source_path(file_path, repo_root)
            if rel is None:
                continue
            lines: dict[str, bool] = {}
            branches: dict[tuple[int, int, int], bool] = {}
            for members in classes.values():
                for method in members.values():
                    for line, hits in method.get("Lines", {}).items():
                        lines[line] = lines.get(line, False) or hits > 0
                    for br in method.get("Branches", []):
                        key = (int(br.get("Line", 0)), int(br.get("Offset", 0)), int(br.get("Path", 0)))
                        branches[key] = branches.get(key, False) or int(br.get("Hits", 0)) > 0

            covered_lines = sum(1 for hit in lines.values() if hit)
            covered_branches = sum(1 for hit in branches.values() if hit)
            entry = {
                "lines": len(lines),
                "covered_lines": covered_lines,
                "uncovered_lines": len(lines) - covered_lines,
                "branches": len(branches),
                "covered_branches": covered_branches,
                "uncovered_branches": len(branches) - covered_branches,
            }
            if rel in files:
                for key, value in entry.items():
                    files[rel][key] += value
            else:
                files[rel] = entry

    if not files:
        raise RuntimeError("Coverlet produced zero plugin source files in summary.")

    ordered = {k: files[k] for k in sorted(files)}
    totals = {
        "files": len(ordered),
        "lines": sum(v["lines"] for v in ordered.values()),
        "covered_lines": sum(v["covered_lines"] for v in ordered.values()),
        "uncovered_lines": sum(v["uncovered_lines"] for v in ordered.values()),
        "branches": sum(v["branches"] for v in ordered.values()),
        "covered_branches": sum(v["covered_branches"] for v in ordered.values()),
        "uncovered_branches": sum(v["uncovered_branches"] for v in ordered.values()),
    }
    return {"totals": totals, "files": ordered}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--update", action="store_true", help="Write the measured uncovered counts as the baseline.")
    args = parser.parse_args()

    with tempfile.TemporaryDirectory(prefix="babelfin-coverlet-") as tmp:
        cov_json = run_coverlet(Path(tmp))
        summary = summarize(cov_json)

    if args.update:
        BASELINE_PATH.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8", newline="\n")
        t = summary["totals"]
        print(
            f"Updated {BASELINE_PATH.relative_to(REPO).as_posix()}: "
            f"{t['files']} files, {t['uncovered_lines']} uncovered lines ({t['covered_lines']}/{t['lines']}), "
            f"{t['uncovered_branches']} uncovered branches ({t['covered_branches']}/{t['branches']})"
        )
        return 0

    if not BASELINE_PATH.is_file():
        print(f"Missing baseline {BASELINE_PATH}; run with --update first.", file=sys.stderr)
        return 1

    baseline = json.loads(BASELINE_PATH.read_text(encoding="utf-8"))
    base_files = baseline.get("files", {})
    base_totals = baseline.get("totals", {})
    cur_files = summary["files"]
    cur_totals = summary["totals"]

    regressions: list[str] = []
    improvements: list[str] = []
    for path_key, counts in cur_files.items():
        if path_key not in base_files:
            if counts["uncovered_lines"] > 0:
                regressions.append(f"  new file {path_key}: {counts['uncovered_lines']} uncovered lines")
            continue
        prev = base_files[path_key]["uncovered_lines"]
        curr = counts["uncovered_lines"]
        if curr > prev:
            regressions.append(f"  {path_key}: uncovered lines {prev} -> {curr}")
        elif curr < prev:
            improvements.append(f"  {path_key}: uncovered lines {prev} -> {curr}")

    prev_total = base_totals.get("uncovered_lines", 0)
    curr_total = cur_totals["uncovered_lines"]
    if curr_total > prev_total:
        regressions.append(f"  TOTAL uncovered lines: {prev_total} -> {curr_total}")

    if regressions:
        print("Uncovered line ratchet failed:", file=sys.stderr)
        for line in regressions:
            print(line, file=sys.stderr)
        return 1

    print(
        f"Uncovered line ratchet passed: {curr_total}/{prev_total} uncovered lines across {cur_totals['files']} files "
        f"({cur_totals['covered_lines']}/{cur_totals['lines']} lines covered, "
        f"{cur_totals['covered_branches']}/{cur_totals['branches']} branches covered)."
    )
    if improvements:
        print("Coverage improvements ready to ratchet with --update:")
        for line in improvements[:10]:
            print(line)
    return 0


if __name__ == "__main__":
    sys.exit(main())
