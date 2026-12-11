#!/usr/bin/env bash
# Builds the DevNode and wraps it for UniSK.
#   nodes/dev_node/build.sh                          -> uniskv2/dev-node:dev
#   INSTALL_PLAYWRIGHT=0 nodes/dev_node/build.sh     (no screenshots / browser checks)
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
AGENT_TAG="${AGENT_TAG:-uniskv2/dev-node-agent:dev}"
NODE_TAG="${NODE_TAG:-uniskv2/dev-node:dev}"

docker build --build-arg "INSTALL_PLAYWRIGHT=${INSTALL_PLAYWRIGHT:-1}" \
    -f "$HERE/Dockerfile" -t "$AGENT_TAG" "$HERE/.."
"$HERE/../../node_builder/unisk-wrap.sh" "$AGENT_TAG" "$NODE_TAG" \
    --upstream-port 8000 --listen-port 9000 \
    --capabilities deploy,web,site --workspace-modes git
