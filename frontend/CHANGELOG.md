# Frontend changelog

The UniSK operator UI (`frontend/`, image `uniskv2-frontend`). Tag `frontend-vX.Y.Z` to
release version X.Y.Z (see `.github/workflows/release-frontend.yml`); the section for that
version below becomes the release notes.

## [1.0.0] - 2026-12-11

First release of the UniSKv2 frontend. It talks to the router's MCP endpoint (`/mcp`) only.

### Added
- **Sign-in:** connect to the router with a caller token (from `integration_tests/get_token.py`)
  or to the local mock server; the token stays in the browser tab only.
- **Agents:** nodes you may use, ranked by a task description; AgentCard, skills, heartbeat.
- **Tasks:** start tasks with an agent suggestion, follow their state, answer agents that
  ask a question (`input-required`), cancel, and download a Markdown report.
- **Projects:** group work into projects; the conversation tab turns each message into a
  task and keeps follow-ups in the same A2A context.
- **Permissions:** admin page to grant and revoke one-way node permissions, promote and
  delete identities.
- **Notifications:** toasts when a task finishes, fails or waits for an answer, on every
  page; optional desktop notifications while the tab is in the background.
- **Docker image:** static build served by nginx (non-root, port 8080) that forwards `/mcp`
  to `ROUTER_URL`; amd64 and arm64.

### Known limitations
- The router has no login route and no task list yet: tokens come from `get_token.py`, and
  the task list holds the tasks started in this browser.
- Projects are stored in the browser (`localStorage`), not on the router.
- Loading an extended agent card fails on the router (`A2AProxyService` deserializes the
  card with case-sensitive names; tracked in `integration_tests/test_known_router_issues.py`).
