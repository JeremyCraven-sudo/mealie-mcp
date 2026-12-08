#!/usr/bin/env bash
# Print the processes and total resident memory of a throwaway Mealie started by run-mealie.sh.
# Usage: mem-mealie.sh <image-dir>
set -uo pipefail
ROOT="$(readlink -f "$1/rootfs")"
total=0
for p in /proc/[0-9]*; do
  [ "$(readlink "$p/root" 2>/dev/null)" = "$ROOT" ] || continue
  rss=$(awk '/^VmRSS:/ {print $2}' "$p/status" 2>/dev/null)
  [ -n "$rss" ] || continue
  cmd=$(tr '\0' ' ' < "$p/cmdline" 2>/dev/null | cut -c1-80)
  printf '%8s kB  %s\n' "$rss" "$cmd"
  total=$((total + rss))
done
echo "total RSS: $((total / 1024)) MiB"
