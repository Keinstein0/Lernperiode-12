"""
Sends one prompt to a node through the router and prints every status change until it ends.
Made for the live demo: one command on the projector, the audience watches the steps.

  docker compose -f docker-compose.v2.yml --profile test run --rm tests \
      python send_prompt.py dev-node "Turn the waiting page into a quiz about our class"
  ... python send_prompt.py dev-node --reset          # put the DevNode's waiting page back

Logs in as the bootstrap admin (grant it the node first: python get_token.py --grant admin dev-node).
"""
import sys
import time
import uuid

from conftest import ADMIN_SECRET_FILE, Stack

TERMINAL = {"completed", "failed", "canceled", "rejected"}


def status_text(task: dict) -> str:
    msg = (task.get("status") or {}).get("message") or {}
    return " ".join(p.get("text", "") for p in msg.get("parts", []) if p.get("kind") == "text").strip()


def main(argv: list[str]) -> int:
    if len(argv) < 3:
        sys.exit(__doc__)
    node, rest = argv[1], argv[2:]
    reset = rest == ["--reset"]
    text = "Put the waiting page back." if reset else " ".join(rest)
    stack = Stack()
    token = stack.login("admin", open(ADMIN_SECRET_FILE).read().strip())
    token_time = time.monotonic()
    message = {"kind": "message", "role": "user", "messageId": f"prompt-{uuid.uuid4().hex[:8]}",
               "parts": [{"kind": "text", "text": text}],
               "metadata": {"unisk": {"action": "reset"} if reset else {}}}
    start = time.monotonic()
    sent = stack.tool(token, "send_task", {"node_id": node, "message": message, "configuration": {"blocking": False}})
    if not sent.ok:
        sys.exit(f"send_task failed: {sent}")
    task = sent.data.get("result", sent.data)
    last = None
    while True:
        line = f"{task['status']['state']:<10} {status_text(task)}"
        if line != last:
            print(f"{time.monotonic() - start:6.0f}s  {line}", flush=True)
            last = line
        if task["status"]["state"] in TERMINAL:
            break
        time.sleep(2)
        if time.monotonic() - token_time > 600:            # caller tokens live 15 min
            token, token_time = stack.login("admin", open(ADMIN_SECRET_FILE).read().strip()), time.monotonic()
        got = stack.tool(token, "get_task", {"task_id": task["id"]})
        if got.ok:
            task = got.data
    for artifact in task.get("artifacts", []):
        for part in artifact.get("parts", []):
            if part.get("kind") == "text":
                print("\n" + part["text"])
    return 0 if task["status"]["state"] == "completed" else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
