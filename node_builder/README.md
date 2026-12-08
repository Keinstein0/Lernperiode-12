# UniSKv2 Node Builder (`node_builder`)

Standalone packaging tool that wraps any existing A2A server Docker image with the UniSKv2 `node_wrapper` binary (`/unisk-wrapper`) into a single deployable container image.

## Usage

```bash
./node_builder/unisk-wrap.sh <base-a2a-image> <target-tag> [options]
```

### Example

```bash
# Wrap a third-party A2A server image (uses local/published unisk-wrapper image)
./node_builder/unisk-wrap.sh \
  ghcr.io/inference-gateway/mock-agent:latest \
  unisk-mock-agent:latest \
  --upstream-port 8080

# Or point to a published wrapper image in CI/CD
./node_builder/unisk-wrap.sh \
  my-org/coder-a2a:1.0 \
  my-org/coder-a2a:1.0-unisk \
  --wrapper-image ghcr.io/my-org/unisk-wrapper:latest \
  --upstream-port 9100 \
  --workspace-modes git,files
```

## Options

| Flag | Default | Description |
|---|---|---|
| `--wrapper-image <img\|tag>` | `unisk-wrapper:latest` (or `$UNISK_WRAPPER_IMAGE`) | Wrapper image containing `/unisk-wrapper` and `/unisk-wrapper-musl` |
| `--libc auto\|glibc\|musl` | `auto` | Which wrapper binary goes into the image. `auto` looks for the musl loader in the base image's filesystem (no shell needed): Alpine/musl bases get the musl build, everything else the glibc build |
| `--upstream-port <port>` | `8000` | Port the native A2A server listens on inside the container |
| `--listen-port <port>` | `9000` | Port `/unisk-wrapper` exposes to the UniSKv2 Router |
| `--upstream-rpc-path <path>` | auto from `agent-card.json` | Explicit upstream JSON-RPC path override (e.g. `/a2a`) |
| `--workspace-modes <csv>` | — | Default `NODE_WORKSPACE_MODES` baked into the image |
| `--capabilities <csv>` | — | Default `NODE_CAPABILITIES` baked into the image |
| `--version` | — | Print the script's version (set by the release) and exit |

## Safety

Every option is validated before anything runs (ports numeric, the RPC path and lists from a safe
character set, image names without whitespace), and values are written quoted, so an option can't
add instructions to the generated Dockerfile. Its tests run without Docker: `bash node_builder/tests/wrap_script_test.sh`.
