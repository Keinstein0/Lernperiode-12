#!/usr/bin/env python3
"""Decides which CI jobs a pull request needs, from the files it changes.

  python3 .github/scripts/ci_changes.py                 # in CI: writes key=true|false lines to stdout
  python3 .github/scripts/ci_changes.py --files a b c   # try it with a list of paths
  python3 .github/scripts/ci_changes.py --self-test

Everything runs (all keys true) when:
  - the event isn't a pull request (pushes to main, manual runs, releases via workflow_call),
  - the diff can't be computed,
  - anything under .github/ changed (the CI itself).
Skipped jobs count as passed for required status checks.
"""
from __future__ import annotations

import os
import re
import subprocess
import sys

FILTERS: dict[str, list[str]] = {
    # .NET 8: router + wrapper unit tests, wrapper AOT publish
    "dotnet": [r"^newrouter/", r"^newrouter\.Tests/", r"^node_wrapper/", r"^Lernperiode-12\.sln$"],
    # .NET 10 auth node
    "auth": [r"^auth_node/"],
    "mcp": [r"^mock-mcp-server/"],
    "frontend": [r"^frontend/"],
    # Docker stack + interaction tests
    "stack": [r"^newrouter/", r"^auth_node/", r"^mock-a2a-node/", r"^integration_tests/", r"^scripts/",
              r"^node_wrapper/", r"^node_builder/", r"^nodes/", r"^docker-compose[^/]*\.yml$", r"^docker-bake\.hcl$"],
    # the wrapper around a third-party A2A image
    "blackbox": [r"^newrouter/", r"^node_wrapper/", r"^node_builder/", r"^docker-bake\.hcl$"],
    # coder node + DevNode: unit tests, their images, their stack tests
    "nodes": [r"^nodes/", r"^node_wrapper/", r"^node_builder/", r"^docker-compose\.(coder|devnode)\.yml$",
              r"^integration_tests/(test_coder_node|test_dev_node|send_prompt)\.py$"],
}
RUN_ALL = [r"^\.github/"]


def decide(files: list[str] | None) -> dict[str, bool]:
    if files is None or any(re.search(p, f) for f in files for p in RUN_ALL):
        return {k: True for k in FILTERS}
    return {k: any(re.search(p, f) for f in files for p in pats) for k, pats in FILTERS.items()}


def changed_files() -> list[str] | None:
    """Files changed by the pull request, or None (= run everything)."""
    if os.getenv("EVENT_NAME") != "pull_request":
        return None
    base, head = os.getenv("BASE_SHA", ""), os.getenv("HEAD_SHA", "")
    try:
        merge_base = subprocess.run(["git", "merge-base", base, head], check=True, capture_output=True,
                                    text=True).stdout.strip()
        out = subprocess.run(["git", "diff", "--name-only", merge_base, head], check=True, capture_output=True,
                             text=True).stdout
    except (subprocess.CalledProcessError, OSError) as e:
        print(f"::warning::could not diff the pull request ({e}); running everything", file=sys.stderr)
        return None
    return [f for f in out.splitlines() if f.strip()]


def self_test() -> None:
    cases = {
        ("README.md",): set(),
        ("frontend/src/app.css",): {"frontend"},
        ("auth_node/src/AuthNode/Program.cs",): {"auth", "stack"},
        ("newrouter/Program.cs",): {"dotnet", "stack", "blackbox"},
        ("node_wrapper/src/NodeWrapper/Config.cs",): {"dotnet", "stack", "blackbox", "nodes"},
        ("nodes/dev_node/dev_node.py",): {"stack", "nodes"},
        ("docker-compose.coder.yml",): {"stack", "nodes"},
        ("integration_tests/test_router_auth.py",): {"stack"},
        ("integration_tests/test_dev_node.py",): {"stack", "nodes"},
        ("mock-mcp-server/src/index.ts", "STACK.md"): {"mcp"},
        (".github/workflows/ci.yml",): set(FILTERS),
    }
    for files, want in cases.items():
        got = {k for k, v in decide(list(files)).items() if v}
        assert got == want, (files, got, want)
    assert all(decide(None).values())
    print(f"ci_changes self-test: {len(cases)} cases ok")


def main(argv: list[str]) -> None:
    if argv[1:2] == ["--self-test"]:
        self_test()
        return
    files = argv[2:] if argv[1:2] == ["--files"] else changed_files()
    for key, value in decide(files).items():
        print(f"{key}={'true' if value else 'false'}")
    if files is not None:
        print(f"{len(files)} changed file(s): " + ", ".join(files[:30]), file=sys.stderr)


if __name__ == "__main__":
    main(sys.argv)
