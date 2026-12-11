# The images of the UniSKv2 stack, built with one command and shared build cache.
#
#   docker buildx bake stack --load          # router, auth node, mock node, tests (what docker-compose.v2.yml uses)
#   docker buildx bake --load                # everything, incl. the node wrapper
#
# Tags match docker-compose.v2.yml and the scripts, so `docker compose up` (without --build) uses them.
# CI sets CACHE=gha to keep layers in the GitHub Actions cache; locally it's off.

variable "CACHE" {
  default = ""
}

function "cache_from" {
  params = [scope]
  result = CACHE == "gha" ? ["type=gha,scope=${scope}"] : []
}

function "cache_to" {
  params = [scope]
  result = CACHE == "gha" ? ["type=gha,scope=${scope},mode=max"] : []
}

group "default" {
  targets = ["router", "auth-node", "mock-a2a-node", "tests", "wrapper"]
}

group "stack" {
  targets = ["router", "auth-node", "mock-a2a-node", "tests"]
}

target "router" {
  context    = "newrouter"
  # second tag: the name node_wrapper/tests/blackbox/docker-compose.e2e.yml uses
  tags       = ["uniskv2/router:dev", "blackbox-newrouter:latest"]
  cache-from = cache_from("router")
  cache-to   = cache_to("router")
}

target "auth-node" {
  context    = "auth_node"
  tags       = ["uniskv2/auth-node:dev"]
  cache-from = cache_from("auth-node")
  cache-to   = cache_to("auth-node")
}

target "mock-a2a-node" {
  context    = "mock-a2a-node"
  tags       = ["uniskv2/mock-a2a-node:dev"]
  cache-from = cache_from("mock-a2a-node")
  cache-to   = cache_to("mock-a2a-node")
}

target "tests" {
  context    = "integration_tests"
  tags       = ["uniskv2/integration-tests:dev"]
  cache-from = cache_from("tests")
  cache-to   = cache_to("tests")
}

# Both wrapper binaries (glibc + musl, Native AOT); node_builder/unisk-wrap.sh copies from this image.
target "wrapper" {
  context    = "node_wrapper"
  tags       = ["unisk-wrapper:latest"]
  cache-from = cache_from("wrapper")
  cache-to   = cache_to("wrapper")
}
