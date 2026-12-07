# unisk-wrapper changelog

The node wrapper (`node_wrapper/`, image `unisk-wrapper`) and the node builder
(`node_builder/unisk-wrap.sh`) are released together. Tag `wrapper-vX.Y.Z` to release
version X.Y.Z (see `.github/workflows/release.yml`); the section for that version
below becomes the release notes.

## [1.0.0] - 2026-12-07

First release. Turns any native A2A agent image into a UniSKv2 node: it registers the
agent with the router, keeps it alive with heartbeats, verifies the router's ES256 tokens
and proxies A2A JSON-RPC (incl. SSE) to the agent.

### Added
- **Alpine support:** the image ships a glibc build (`/unisk-wrapper`) and a musl build
  (`/unisk-wrapper-musl`), for amd64 and arm64. `unisk-wrap.sh` picks the right one from
  the base image (`--libc auto|glibc|musl`).
- **Survives restarts:** node id, router token and the node's secret are kept in
  `STATE_FILE` (mode 600). A restarted wrapper resumes with its saved token, re-registers
  with its secret when the router no longer accepts the token, and keeps a router-assigned
  id when `NODE_ID` isn't set.
- **Waits for the router:** a router (or agent) that isn't up yet is retried with backoff
  (1 s doubling to 30 s) instead of exiting.
- **Recovers while running:** a heartbeat answered with `401`/`404` makes the wrapper stop
  serving (`503`) and re-register with its secret.
- **Busy while working:** `Busy` also covers tasks the agent reported as
  `submitted`/`working` that haven't ended (polled with `tasks/get`).
- **`--version`** on both `unisk-wrapper` and `unisk-wrap.sh`.

### Security
- Each router invoke token is accepted once (by `jti`), so a captured token can't be replayed.
- `unisk-wrap.sh` validates every option and quotes the values it writes into the generated
  Dockerfile.

### Fixed
- A failed start exits with `1` and a logged reason instead of crashing with `139`.

### Compatibility
- Needs a router that hands out node secrets and rotates heartbeat tokens
  (`newrouter` from main at `2c5e16b` or later).
