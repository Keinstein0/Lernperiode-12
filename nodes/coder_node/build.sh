#!/usr/bin/env bash
# Builds the coder node and wraps it for UniSK.
#   nodes/coder_node/build.sh                 -> uniskv2/coder-node:dev (wrapped, ready for compose)
#   INSTALL_PLAYWRIGHT=0 nodes/coder_node/build.sh   (smaller image, no browser tests)
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
AGENT_TAG="${AGENT_TAG:-uniskv2/coder-node-agent:dev}"
NODE_TAG="${NODE_TAG:-uniskv2/coder-node:dev}"

docker build --build-arg "INSTALL_PLAYWRIGHT=${INSTALL_PLAYWRIGHT:-1}" -t "$AGENT_TAG" "$HERE"
"$HERE/../../node_builder/unisk-wrap.sh" "$AGENT_TAG" "$NODE_TAG" \
    --upstream-port 8000 --listen-port 9000 \
    --capabilities code,web,dotnet,node --workspace-modes files
