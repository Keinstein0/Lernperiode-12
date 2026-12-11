#!/usr/bin/env bash
# Native AOT needs clang and zlib headers. GitHub's Ubuntu runners usually have both, so only
# install them (apt-get update + install costs ~30 s) when one is missing.
set -euo pipefail
if command -v clang >/dev/null && dpkg -s zlib1g-dev >/dev/null 2>&1; then
    echo "clang and zlib1g-dev already installed"
else
    sudo apt-get update -qq
    sudo apt-get install -y -qq clang zlib1g-dev >/dev/null
fi
