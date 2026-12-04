"""
Prints a token for calling the router from outside the stack (Postman, the frontend, ...).
The router has no login route yet, so this logs in at the auth node from inside the network.

  docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py
      -> token of the bootstrap admin (valid 15 min)
  docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py --new my-client
      -> creates identity "my-client" (no permissions; grant some with admin_update_node_permissions)
         and prints its secret and a token
  ... python get_token.py --login my-client <secret>
      -> a fresh token for an existing identity
"""
import sys

from conftest import ADMIN_SECRET_FILE, Stack

stack = Stack()
args = sys.argv[1:]
if not args:
    print(stack.login("admin", open(ADMIN_SECRET_FILE).read().strip()))
elif args[0] == "--new" and len(args) == 2:
    status, body = stack.auth("POST", "/auth/nodes", {"nodeId": args[1]})
    if status != 201:
        sys.exit(f"could not create {args[1]}: HTTP {status} {body}")
    print(f"nodeId: {body['nodeId']}\nsecret: {body['oneTimeSecret']}   (shown once; keep it)\n"
          f"token:  {stack.login(body['nodeId'], body['oneTimeSecret'])}")
elif args[0] == "--login" and len(args) == 3:
    print(stack.login(args[1], args[2]))
else:
    sys.exit(__doc__)
