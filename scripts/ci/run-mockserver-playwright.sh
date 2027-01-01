#!/usr/bin/env bash
set -euo pipefail

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
results="$root/artifacts/mockserver-playwright"
mkdir -p "$results"

container=$(docker run --detach --publish 127.0.0.1::1080 \
  --env MOCKSERVER_ATTEMPT_TO_PROXY_IF_NO_MATCHING_EXPECTATION=false \
  --env MOCKSERVER_FORWARD_PROXY_BLOCK_PRIVATE_NETWORKS=true \
  --env MOCKSERVER_FORWARD_PROXY_TLS_X509_CERTIFICATES_TRUST_MANAGER_TYPE=JVM \
  --env MOCKSERVER_LOG_LEVEL=WARN \
  mockserver/mockserver:9.4.1@sha256:26fbb78c1b86815981867bcf202f5c9d35ab4b6aa8102e7a786f8ba21b6799f2)
cleanup() {
  docker logs "$container" > "$results/mockserver.log" 2>&1 || true
  docker rm -f "$container" >/dev/null || true
}
trap cleanup EXIT

address=$(docker port "$container" 1080/tcp)
export AGENTSTRATION_PLAYWRIGHT_POC_OLLAMA_ENDPOINT="http://$address"
curl --noproxy 127.0.0.1 --fail --silent --show-error --retry 20 --retry-all-errors \
  --retry-delay 1 --max-time 2 --request PUT "$AGENTSTRATION_PLAYWRIGHT_POC_OLLAMA_ENDPOINT/mockserver/status" >/dev/null

cd "$root/automation/playwright"
npm exec playwright -- test tests/mockserver-managed-agent.spec.ts --project desktop-chromium "$@"
