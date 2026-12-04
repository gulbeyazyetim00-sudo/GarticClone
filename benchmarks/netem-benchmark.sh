#!/usr/bin/env bash

set -euo pipefail

INTERFACE="${1:-eth0}"

cleanup() {
  sudo tc qdisc del dev "$INTERFACE" root 2>/dev/null || true
}

trap cleanup EXIT
cleanup

run_profile() {
  name="$1"
  netem="$2"

  echo "Running $name: $netem"
  if [ -n "$netem" ]; then
    sudo tc qdisc add dev "$INTERFACE" root netem $netem
  fi

  curl -fsS http://localhost:8080/telemetry
  sleep 30
  curl -fsS http://localhost:8080/telemetry

  if [ -n "$netem" ]; then
    cleanup
  fi
  echo
}

run_profile baseline ""
run_profile "medium-delay" "delay 100ms 10ms"
run_profile "high-latency" "delay 300ms 30ms"
run_profile "hostile-loss" "delay 100ms 10ms loss 5%"
