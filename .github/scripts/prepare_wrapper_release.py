#!/usr/bin/env python3
"""Prepares the files of a unisk-wrapper GitHub Release (used by .github/workflows/release.yml).

usage: prepare_wrapper_release.py --version X.Y.Z --image ghcr.io/owner/unisk-wrapper --repo owner/name --dist DIR

Into DIR (which already holds the binary archives):
  unisk-wrap.sh      the node builder, with its version and default wrapper image set to this release
  SHA256SUMS         checksums of every file in DIR
  release-notes.md   the version's section of node_wrapper/CHANGELOG.md, plus how to get the release
Fails if the changelog has no section for the version.
"""
import argparse
import hashlib
import re
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SEMVER = re.compile(r"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$")


def changelog_section(version: str) -> str:
    text = (REPO / "node_wrapper" / "CHANGELOG.md").read_text(encoding="utf-8")
    m = re.search(rf"^## \[{re.escape(version)}\][^\n]*\n(.*?)(?=^## \[|\Z)", text, re.S | re.M)
    if not m or not m.group(1).strip():
        sys.exit(f"node_wrapper/CHANGELOG.md has no section for [{version}]")
    return m.group(1).strip()


def stamped_wrap_script(version: str, image: str) -> str:
    script = (REPO / "node_builder" / "unisk-wrap.sh").read_text(encoding="utf-8")
    replacements = {
        'UNISK_VERSION="dev"': f'UNISK_VERSION="{version}"',
        'WRAPPER_IMAGE="${UNISK_WRAPPER_IMAGE:-unisk-wrapper:latest}"':
            f'WRAPPER_IMAGE="${{UNISK_WRAPPER_IMAGE:-{image}:{version}}}"',
    }
    for old, new in replacements.items():
        if script.count(old) != 1:
            sys.exit(f"unisk-wrap.sh: expected exactly one '{old}'")
        script = script.replace(old, new)
    return script


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--version", required=True)
    ap.add_argument("--image", required=True)
    ap.add_argument("--repo", required=True, help="owner/name, for download links")
    ap.add_argument("--dist", required=True, type=Path)
    a = ap.parse_args()
    if not SEMVER.match(a.version):
        sys.exit(f"not a version: {a.version!r} (expected X.Y.Z or X.Y.Z-suffix)")

    dist: Path = a.dist
    dist.mkdir(parents=True, exist_ok=True)
    notes = changelog_section(a.version)

    wrap = dist / "unisk-wrap.sh"
    wrap.write_text(stamped_wrap_script(a.version, a.image), encoding="utf-8", newline="\n")
    wrap.chmod(0o755)

    files = sorted(p for p in dist.iterdir() if p.is_file() and p.name not in ("SHA256SUMS", "release-notes.md"))
    sums = "".join(f"{hashlib.sha256(p.read_bytes()).hexdigest()}  {p.name}\n" for p in files)
    (dist / "SHA256SUMS").write_text(sums, encoding="utf-8", newline="\n")

    archives = "\n".join(f"| `{p.name}` |" for p in files if p.name.endswith(".tar.gz"))
    (dist / "release-notes.md").write_text(f"""{notes}

## Get it

**Image** (amd64 + arm64): `docker pull {a.image}:{a.version}`

**Wrap an agent image** (this release's `unisk-wrap.sh` uses that image by default):

```bash
curl -fsSLO https://github.com/{a.repo}/releases/download/wrapper-v{a.version}/unisk-wrap.sh
chmod +x unisk-wrap.sh
./unisk-wrap.sh my-agent:latest my-agent-node:latest --upstream-port 8000
```

**Binaries** (Native AOT, single file; `musl` = Alpine):

| File |
|---|
{archives}

Verify downloads with `sha256sum -c SHA256SUMS`.
""", encoding="utf-8", newline="\n")
    print(f"prepared {len(files)} files in {dist}")


if __name__ == "__main__":
    main()
