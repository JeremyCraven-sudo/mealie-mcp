#!/usr/bin/env bash
# Stop a throwaway Mealie started by run-mealie.sh: kill every process whose root is that rootfs.
# Usage: stop-mealie.sh <image-dir>
set -uo pipefail
ROOT="$(readlink -f "$1/rootfs")"
pids=()
for p in /proc/[0-9]*; do
  [ "$(readlink "$p/root" 2>/dev/null)" = "$ROOT" ] && pids+=("${p#/proc/}")
done
if [ ${#pids[@]} -eq 0 ]; then echo "nothing running in $ROOT"; exit 0; fi
kill "${pids[@]}" 2>/dev/null
for _ in $(seq 1 30); do
  alive=0
  for pid in "${pids[@]}"; do [ -d "/proc/$pid" ] && alive=1; done
  [ $alive = 0 ] && break
  sleep 1
done
for pid in "${pids[@]}"; do [ -d "/proc/$pid" ] && kill -9 "$pid" 2>/dev/null; done
echo "stopped ${#pids[@]} processes in $ROOT"
