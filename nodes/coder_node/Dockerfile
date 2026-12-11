# Coder node: Claude Code (signed in with a Claude account) behind an A2A server, plus the toolchains
# the demo projects need: .NET 10 SDK, Node.js 22 + npm, Python 3, Playwright with Chromium, git.
#
# This builds the plain A2A agent. Wrap it for UniSK with ./build.sh (runs node_builder/unisk-wrap.sh).

ARG NODE_IMAGE=node:22-bookworm-slim
FROM ${NODE_IMAGE} AS nodejs

FROM mcr.microsoft.com/dotnet/sdk:10.0
ENV DEBIAN_FRONTEND=noninteractive NODE_PATH=/usr/local/lib/node_modules \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    PLAYWRIGHT_BROWSERS_PATH=/ms-playwright PIP_BREAK_SYSTEM_PACKAGES=1 PYTHONUNBUFFERED=1

RUN apt-get update \
 && apt-get install -y --no-install-recommends python3 python3-venv python3-pip build-essential zip unzip \
 && rm -rf /var/lib/apt/lists/*

# Node.js from the official image (same glibc family, no extra apt repository needed)
COPY --from=nodejs /usr/local/bin/node /usr/local/bin/node
COPY --from=nodejs /usr/local/lib/node_modules /usr/local/lib/node_modules
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
 && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx \
 && node --version && npm --version

# Playwright + Chromium (system libraries installed as root); set INSTALL_PLAYWRIGHT=0 to skip
ARG INSTALL_PLAYWRIGHT=1
RUN mkdir -p /ms-playwright \
 && if [ "$INSTALL_PLAYWRIGHT" = "1" ]; then \
      npm install -g playwright && playwright install --with-deps chromium && rm -rf /var/lib/apt/lists/*; \
    fi

# Claude Code runs as this user; the server (root) drops to it with setpriv for every task.
RUN useradd -m -u 10001 -s /bin/bash agent \
 && mkdir -p /work && chmod 755 /work \
 && chown -R agent:agent /ms-playwright

COPY requirements.txt /app/requirements.txt
RUN python3 -m venv /opt/coder-node \
 && /opt/coder-node/bin/pip install --no-cache-dir -r /app/requirements.txt
COPY node.py /app/node.py

ENV PORT=8000 WORK_ROOT=/work AGENT_USER=agent
WORKDIR /app
EXPOSE 8000
HEALTHCHECK --interval=10s --timeout=3s --retries=12 CMD ["curl", "-fsS", "http://127.0.0.1:8000/health"]
CMD ["/opt/coder-node/bin/python", "/app/node.py"]
