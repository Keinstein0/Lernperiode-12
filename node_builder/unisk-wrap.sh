#!/usr/bin/env bash
set -euo pipefail

# UniSKv2 Node Builder (`unisk-wrap.sh`)
# Wraps any existing A2A Docker image with /unisk-wrapper in single-container (--exec) mode.
#
# Usage:
#   ./unisk-wrap.sh <base-image> <target-tag> [options]
#
# Options:
#   --wrapper-image <image>   Wrapper image containing /unisk-wrapper (default: unisk-wrapper:latest)
#   --upstream-port <port>    Port the native A2A server listens on (default: 8000)
#   --listen-port <port>      Port unisk-wrapper exposes to the Router (default: 9000)
#   --upstream-rpc-path <p>   Optional override for upstream JSON-RPC path (e.g. /a2a)
#   --workspace-modes <csv>   Optional default NODE_WORKSPACE_MODES (e.g. git,files)
#   --capabilities <csv>      Optional default NODE_CAPABILITIES
#   --libc auto|glibc|musl    Which wrapper binary to use (default: auto, detected from the base image:
#                             Alpine/musl bases get /unisk-wrapper-musl, everything else /unisk-wrapper)
#   --version                 Print the version and exit

UNISK_VERSION="dev"   # stamped by the release workflow

if [[ "${1:-}" == "--version" ]]; then
    echo "unisk-wrap.sh ${UNISK_VERSION}"
    exit 0
fi

if [[ $# -lt 2 ]]; then
    echo "Usage: $0 <base-image> <target-tag> [--wrapper-image IMG] [--upstream-port 8000] [--listen-port 9000]" >&2
    exit 1
fi

BASE_IMAGE="$1"
TARGET_TAG="$2"
shift 2

WRAPPER_IMAGE="${UNISK_WRAPPER_IMAGE:-unisk-wrapper:latest}"
UPSTREAM_PORT="8000"
LISTEN_PORT="9000"
UPSTREAM_RPC_PATH=""
WORKSPACE_MODES=""
CAPABILITIES=""
LIBC="auto"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --wrapper-image) WRAPPER_IMAGE="$2"; shift 2 ;;
        --libc) LIBC="$2"; shift 2 ;;
        --upstream-port) UPSTREAM_PORT="$2"; shift 2 ;;
        --listen-port) LISTEN_PORT="$2"; shift 2 ;;
        --upstream-rpc-path) UPSTREAM_RPC_PATH="$2"; shift 2 ;;
        --workspace-modes) WORKSPACE_MODES="$2"; shift 2 ;;
        --capabilities) CAPABILITIES="$2"; shift 2 ;;
        *) echo "Unknown option: $1" >&2; exit 1 ;;
    esac
done

# Every value ends up in a generated Dockerfile: refuse anything that could add instructions
# (newlines) or break out of a value, before docker is touched.
fail() { echo "Invalid $1: '$2' ($3)" >&2; exit 1; }
image_re='^[A-Za-z0-9][A-Za-z0-9._/:@-]*$'
[[ "$BASE_IMAGE" =~ $image_re ]]    || fail "base image" "$BASE_IMAGE" "letters, digits and ._/:@- only"
[[ "$TARGET_TAG" =~ $image_re ]]    || fail "target tag" "$TARGET_TAG" "letters, digits and ._/:@- only"
[[ "$WRAPPER_IMAGE" =~ $image_re ]] || fail "wrapper image" "$WRAPPER_IMAGE" "letters, digits and ._/:@- only"
for port in "$UPSTREAM_PORT" "$LISTEN_PORT"; do
    [[ "$port" =~ ^[0-9]{1,5}$ ]] && (( port >= 1 && port <= 65535 )) || fail "port" "$port" "1-65535"
done
[[ -z "$UPSTREAM_RPC_PATH" || "$UPSTREAM_RPC_PATH" =~ ^/[A-Za-z0-9._~/-]*$ ]] || fail "upstream rpc path" "$UPSTREAM_RPC_PATH" "a path like /a2a"
csv_re='^[A-Za-z0-9._-]+(,[A-Za-z0-9._-]+)*$'
[[ -z "$WORKSPACE_MODES" || "$WORKSPACE_MODES" =~ $csv_re ]] || fail "workspace modes" "$WORKSPACE_MODES" "comma-separated words"
[[ -z "$CAPABILITIES" || "$CAPABILITIES" =~ $csv_re ]]       || fail "capabilities" "$CAPABILITIES" "comma-separated words"
[[ "$LIBC" =~ ^(auto|glibc|musl)$ ]] || fail "libc" "$LIBC" "auto, glibc or musl"

if ! docker image inspect "$BASE_IMAGE" >/dev/null 2>&1; then
    echo "Pulling base image $BASE_IMAGE..."
    docker pull "$BASE_IMAGE"
fi

if ! docker image inspect "$WRAPPER_IMAGE" >/dev/null 2>&1; then
    SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
    SIBLING_WRAPPER_DIR="$(cd "$SCRIPT_DIR/.." && pwd)/node_wrapper"
    if [[ -f "$SIBLING_WRAPPER_DIR/Dockerfile" && "$WRAPPER_IMAGE" == "unisk-wrapper:"* ]]; then
        echo "Wrapper image '$WRAPPER_IMAGE' not found locally; building from $SIBLING_WRAPPER_DIR..."
        docker build -t "$WRAPPER_IMAGE" "$SIBLING_WRAPPER_DIR"
    else
        echo "Pulling wrapper image $WRAPPER_IMAGE..."
        docker pull "$WRAPPER_IMAGE"
    fi
fi

# glibc or musl? A glibc binary can't start on a musl (Alpine) base ("exec /unisk-wrapper: no such
# file or directory"). Look for the musl loader in the image's filesystem; this works without a
# shell in the image (distroless, scratch).
if [[ "$LIBC" == "auto" ]]; then
    CID="$(docker create "$BASE_IMAGE" 2>/dev/null || docker create --entrypoint /unisk-none "$BASE_IMAGE")"
    if ( set +o pipefail; docker export "$CID" | tar -t 2>/dev/null | grep -qE '^(\./)?(usr/)?lib/ld-musl-' ); then
        LIBC="musl"
    else
        LIBC="glibc"
    fi
    docker rm "$CID" >/dev/null
    echo "Base image libc: $LIBC"
fi
if [[ "$LIBC" == "musl" ]]; then WRAPPER_BINARY="/unisk-wrapper-musl"; else WRAPPER_BINARY="/unisk-wrapper"; fi

RAW_ENTRYPOINT="$(docker inspect --format '{{json .Config.Entrypoint}}' "$BASE_IMAGE")"
RAW_CMD="$(docker inspect --format '{{json .Config.Cmd}}' "$BASE_IMAGE")"

COMBINED_ENTRYPOINT="$(python3 - "$RAW_ENTRYPOINT" "$RAW_CMD" <<'PY'
import json, sys
ep = json.loads(sys.argv[1]) or []
cmd = json.loads(sys.argv[2]) or []
full = ep + cmd
if not full:
    sys.stderr.write("Error: base image has neither ENTRYPOINT nor CMD.\n")
    sys.exit(1)
print(json.dumps(["/unisk-wrapper", "--exec", "--"] + full))
PY
)"

TMPDIR="$(mktemp -d)"
trap 'rm -rf "$TMPDIR"' EXIT

{
    echo "FROM ${BASE_IMAGE}"
    echo "COPY --from=${WRAPPER_IMAGE} ${WRAPPER_BINARY} /unisk-wrapper"
    echo "LABEL org.unisk.type=\"a2a-node\" \\"
    echo "      org.unisk.wrapped-from=\"${BASE_IMAGE}\" \\"
    echo "      org.unisk.wrapper-libc=\"${LIBC}\""
    echo "ENV UPSTREAM_A2A_URL=\"http://127.0.0.1:${UPSTREAM_PORT}\" LISTEN_PORT=\"${LISTEN_PORT}\""
    if [[ -n "$UPSTREAM_RPC_PATH" ]]; then
        echo "ENV UPSTREAM_RPC_PATH=\"${UPSTREAM_RPC_PATH}\""
    fi
    if [[ -n "$WORKSPACE_MODES" ]]; then
        echo "ENV NODE_WORKSPACE_MODES=\"${WORKSPACE_MODES}\""
    fi
    if [[ -n "$CAPABILITIES" ]]; then
        echo "ENV NODE_CAPABILITIES=\"${CAPABILITIES}\""
    fi
    echo "EXPOSE ${LISTEN_PORT}"
    echo "ENTRYPOINT ${COMBINED_ENTRYPOINT}"
    echo "CMD []"
} > "$TMPDIR/Dockerfile"

echo "Generated wrapper Dockerfile for $BASE_IMAGE -> $TARGET_TAG:"
cat "$TMPDIR/Dockerfile"
echo ""

docker build -t "$TARGET_TAG" -f "$TMPDIR/Dockerfile" "$TMPDIR"
echo "Built wrapped image: $TARGET_TAG"
