FROM python:3.15-slim
WORKDIR /app
COPY node.py .
RUN useradd --uid 10001 --no-create-home mock && mkdir /data && chown mock /data
USER mock
ENV PORT=9000 PYTHONUNBUFFERED=1 STATE_FILE=/data/registration.json
EXPOSE 9000
HEALTHCHECK --interval=5s --timeout=3s --retries=12 \
  CMD ["python", "-c", "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://127.0.0.1:9000/health', timeout=2).status == 200 else 1)"]
CMD ["python", "node.py"]
