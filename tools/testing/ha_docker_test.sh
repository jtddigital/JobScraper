#!/usr/bin/env bash
# Runs the Home Assistant app's image as the Supervisor would, against simulated Home Assistant parts, and checks it from
# outside with ha_check.py. Synthetic data and dummy keys only. Needs Docker and Python 3 with nothing extra.
#
#   tools/testing/ha_docker_test.sh IMAGE
#
# Network: 172.30.32.0/23 like Home Assistant's. At 172.30.32.2 (the Supervisor's address, which the app trusts for
# ingress and reaches as "supervisor"): the ingress proxy on :8080, the Core API proxy on :80 and the fakes on :5095.
# The app at 172.30.33.10 listens on :8099 with no published port.
set -euo pipefail
IMAGE=$1
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
W=${RUNNER_TEMP:-/tmp}/ha-app-test
SIM=172.30.32.2
APP=172.30.33.10
PREFIX=/api/hassio_ingress/Zk3pQx9tLm2Wv8sR

cleanup() {
  docker logs jobscraper > "$W/app.log" 2>&1 || true
  docker rm -f jobscraper ha-side > /dev/null 2>&1 || true
  docker network rm hassio-sim > /dev/null 2>&1 || true
}
trap cleanup EXIT

rm -rf "$W" && mkdir -p "$W/data" "$W/config"
docker network create --subnet 172.30.32.0/23 hassio-sim > /dev/null
docker run -d --name ha-side --network hassio-sim --ip "$SIM" -e FAKES_HOST=0.0.0.0 -v "$ROOT/tools/testing:/t:ro" python:3.12-slim \
  sh -c "python -u /t/fakes.py 5095 & python -u /t/ingress_sim.py 8080 80 http://$APP:8099 test-supervisor-token" > /dev/null

python3 "$ROOT/tools/testing/ha_check.py" setup "$W/data" "$W/config" "http://$SIM:5095"

# As the Supervisor starts it: /data and /config mapped, SUPERVISOR_TOKEN set, "supervisor" resolving to 172.30.32.2.
docker run -d --name jobscraper --network hassio-sim --ip "$APP" --add-host "supervisor:$SIM" --init \
  -e SUPERVISOR_TOKEN=test-supervisor-token -e TZ=America/New_York \
  -e ANTHROPIC_BASE_URL="http://$SIM:5095" -e Scraper__SitesDirectory=/config/base-sites -e Scraper__TickSeconds=5 -e Scraper__MinIntervalMinutes=1 \
  -v "$W/data:/data" -v "$W/config:/config" "$IMAGE" > /dev/null
(docker logs -f jobscraper > "$W/app.log" 2>&1 &)

python3 "$ROOT/tools/testing/ha_check.py" check --proxy "http://$SIM:8080$PREFIX" --core "http://$SIM:80" --fakes "http://$SIM:5095" \
  --direct "http://$APP:8099" --data "$W/data" --config "$W/config" --log "$W/app.log"

echo "--- memory in the container"
curl -s "http://$SIM:8080$PREFIX/api/scraper" | python3 -c "import json,sys; print(json.load(sys.stdin)['memory'])"
docker stats --no-stream --format '{{.Name}}: {{.MemUsage}}' jobscraper
