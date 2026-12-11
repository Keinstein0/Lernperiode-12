# syntax=docker/dockerfile:1
# Production image of the UniSK frontend: static build served by nginx (non-root, port 8080),
# which also forwards /mcp to the router.
#
#   docker build -t uniskv2/frontend --build-arg VERSION=1.0.0 frontend
#   docker run -p 5173:8080 -e ROUTER_URL=http://router:8080 uniskv2/frontend
#
# The build stage runs on the build machine's platform: its output is plain files,
# so multi-arch images need no emulation.

FROM --platform=$BUILDPLATFORM node:22.17-bookworm-slim AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY . .
ARG VERSION=0.0.0-dev
ENV VITE_APP_VERSION=$VERSION
RUN npm run build

FROM nginxinc/nginx-unprivileged:1.27-alpine
ARG VERSION=0.0.0-dev
LABEL org.opencontainers.image.title="UniSK frontend" \
      org.opencontainers.image.description="Operator UI for UniSKv2 (static SPA + /mcp proxy to the router)" \
      org.opencontainers.image.version=$VERSION
# Router base URL without a trailing slash (the /mcp path is kept as is).
ENV ROUTER_URL=http://router:8080 \
    ROUTER_RESOLVER=127.0.0.11 \
    NGINX_ENVSUBST_FILTER=^ROUTER_
COPY nginx/default.conf.template /etc/nginx/templates/default.conf.template
COPY --from=build /app/build /usr/share/nginx/html
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=3s --start-period=5s \
  CMD wget -q -O /dev/null http://127.0.0.1:8080/healthz || exit 1
