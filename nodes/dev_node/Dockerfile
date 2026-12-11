# DevNode: changes the live demo site with Claude Code and deploys it to GitHub Pages.
# Build context is nodes/ (it reuses nodes/coder_node/node.py):
#   docker build -f nodes/dev_node/Dockerfile -t uniskv2/dev-node-agent:dev nodes
# or just run nodes/dev_node/build.sh, which also wraps it for UniSK.

FROM node:22-bookworm-slim
ENV DEBIAN_FRONTEND=noninteractive PYTHONUNBUFFERED=1 \
    PLAYWRIGHT_BROWSERS_PATH=/ms-playwright NODE_PATH=/usr/local/lib/node_modules

RUN apt-get update \
 && apt-get install -y --no-install-recommends python3 python3-venv git curl ca-certificates util-linux \
 && rm -rf /var/lib/apt/lists/* \
 && command -v setpriv

# Playwright + Chromium: Claude checks its pages with it, the node takes the screenshot after a deploy
ARG INSTALL_PLAYWRIGHT=1
RUN mkdir -p /ms-playwright \
 && if [ "$INSTALL_PLAYWRIGHT" = "1" ]; then \
      npm install -g playwright && playwright install --with-deps chromium && rm -rf /var/lib/apt/lists/*; \
    fi

RUN useradd -m -u 10001 -s /bin/bash agent \
 && mkdir -p /work /data && chmod 755 /work && chown -R agent:agent /ms-playwright

COPY coder_node/requirements.txt /app/requirements.txt
RUN python3 -m venv /opt/dev-node && /opt/dev-node/bin/pip install --no-cache-dir -r /app/requirements.txt
COPY coder_node/node.py /app/node.py
COPY dev_node/dev_node.py /app/dev_node.py
COPY dev_node/site_template /app/site_template

ENV PORT=8000 WORK_ROOT=/work AGENT_USER=agent REPO_DIR=/data/repo CODER_NODE_DIR=/app \
    SITE_TEMPLATE_DIR=/app/site_template MAX_CONCURRENT_TASKS=1
WORKDIR /app
EXPOSE 8000
HEALTHCHECK --interval=10s --timeout=3s --retries=12 CMD ["curl", "-fsS", "http://127.0.0.1:8000/health"]
CMD ["/opt/dev-node/bin/python", "/app/dev_node.py"]
