# The provisioning agent and the daily export, for the cluster. On a VM of its own, install.sh sets the agent up instead.
FROM docker.io/library/python:3.12-alpine@sha256:3ed2b2d6f92e4b4fce1ae0ea0e6759f05799626387ec288962e947565ab7d3dc
RUN apk upgrade --no-cache \
    && echo 'pika==1.3.2 --hash=sha256:0779a7c1fafd805672796085560d290213a465e4f6f76a6fb19e378d8041a14f' \
    | pip install --no-cache-dir --disable-pip-version-check --only-binary=:all: --require-hashes --no-deps -r /dev/stdin
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
WORKDIR /app
COPY scripts/infra/rabbitmq/agent/provision.py scripts/infra/rabbitmq/agent/ledger.py scripts/infra/rabbitmq/agent/backup.py ./
USER 999:999
CMD ["python", "provision.py"]
