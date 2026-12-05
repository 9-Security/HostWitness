#!/usr/bin/env python3
"""Refresh HostWitness's built-in Sigma rules from a SigmaHQ checkout.

Selection: rules/windows/**/*.yml with status stable|test and level medium|high|critical, minus every rule
the HostWitness engine cannot load (checked with `HostWitness.Agent --sigma-check`). Rules are copied
unmodified, keeping their author attribution as the Detection Rule License (DRL) 1.1 requires.

Usage (from the repository root):
    git clone https://github.com/SigmaHQ/sigma <dir>; git -C <dir> checkout <release tag>
    python scripts/update-sigma-rules.py <dir>
Then run the tests (SigmaScannerTests.BuiltInRules_AllLoadWithoutIssues checks the result).
"""
import json
import re
import shutil
import subprocess
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
OUT_DIR = REPO_ROOT / "WinDFIR.Core" / "Detection" / "Sigma" / "Rules"
KEEP = {"LICENSE.Detection.Rules.md", "README.md"}
STATUSES = {"stable", "test"}
LEVELS = {"medium", "high", "critical"}
FIELD = re.compile(r"^(status|level):\s*([A-Za-z]+)", re.MULTILINE)


def git(repo: Path, *args: str) -> str:
    return subprocess.run(["git", "-C", str(repo), *args], check=True, capture_output=True, text=True).stdout.strip()


def selected(text: str) -> bool:
    values = dict(FIELD.findall(text))
    return values.get("status") in STATUSES and values.get("level") in LEVELS


def main() -> int:
    if len(sys.argv) != 2:
        print(__doc__)
        return 2
    sigma = Path(sys.argv[1]).resolve()
    source = sigma / "rules" / "windows"
    if not source.is_dir():
        print(f"not a SigmaHQ checkout: {source} missing", file=sys.stderr)
        return 2

    commit = git(sigma, "rev-parse", "HEAD")
    release = git(sigma, "describe", "--tags", "--always")

    for item in OUT_DIR.iterdir() if OUT_DIR.exists() else []:
        if item.name in KEEP:
            continue
        shutil.rmtree(item) if item.is_dir() else item.unlink()
    OUT_DIR.mkdir(parents=True, exist_ok=True)

    copied = 0
    for rule in sorted(source.rglob("*.yml")):
        text = rule.read_text(encoding="utf-8")
        if not selected(text):
            continue
        target = OUT_DIR / rule.relative_to(source)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(rule, target)
        copied += 1

    check = subprocess.run(
        ["dotnet", "run", "--project", str(REPO_ROOT / "WinDFIR.Agent"), "--", f"--sigma-check={OUT_DIR}"],
        capture_output=True, text=True, encoding="utf-8", errors="replace")
    if check.returncode not in (0, 4):
        print(check.stdout + check.stderr, file=sys.stderr)
        return 1
    rejected = [line.split("\t") for line in check.stdout.splitlines() if line.startswith("SKIP\t")]
    for _, path, reason in rejected:
        (OUT_DIR / path).unlink()
        print(f"excluded {path}: {reason}")
    for directory in sorted((d for d in OUT_DIR.rglob("*") if d.is_dir()), reverse=True):
        if not any(directory.iterdir()):
            directory.rmdir()

    count = copied - len(rejected)
    manifest = {
        "source": "https://github.com/SigmaHQ/sigma",
        "release": release,
        "commit": commit,
        "license": "Detection Rule License (DRL) 1.1",
        "licenseUrl": "https://github.com/SigmaHQ/Detection-Rule-License",
        "ruleBaseUrl": f"https://github.com/SigmaHQ/sigma/blob/{commit}/rules/windows/",
        "selection": "rules/windows; status stable|test; level medium|high|critical; loadable by HostWitness",
        "ruleCount": count,
    }
    (OUT_DIR / "ruleset.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"{count} rules from SigmaHQ {release} ({commit[:12]}); {len(rejected)} excluded as unsupported.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
