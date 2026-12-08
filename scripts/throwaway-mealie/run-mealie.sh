#!/usr/bin/env bash
# Run an unpacked Mealie image (from fetch-image.sh) without a container runtime:
# chroot into its rootfs inside a private mount + PID namespace, so every mount made
# here disappears when the server exits. All data stays in <image-dir>/rootfs/app/data.
# Usage: run-mealie.sh <image-dir> <port>
set -euo pipefail
DIR="$1"
PORT="$2"
ROOT="$DIR/rootfs"

python3 -I - "$DIR/config.json" > "$DIR/env.list" <<'EOF'
import json, sys
c = json.load(open(sys.argv[1]))["config"]
for e in c.get("Env", []):
    print(e)
EOF
ENTRY=$(python3 -I -c 'import json,sys; c=json.load(open(sys.argv[1]))["config"]; print(" ".join((c.get("Entrypoint") or []) + (c.get("Cmd") or [])))' "$DIR/config.json")

cp /etc/resolv.conf "$ROOT/etc/resolv.conf"
mkdir -p "$ROOT/run/secrets"

exec unshare --mount --pid --fork --propagation private /bin/bash -c '
  set -e
  ROOT="$1"; PORT="$2"; ENVFILE="$3"; ENTRY="$4"
  mount --rbind /dev "$ROOT/dev"
  mount -t proc proc "$ROOT/proc"
  mount -t sysfs sysfs "$ROOT/sys" || true
  mount -t tmpfs tmpfs "$ROOT/tmp"
  mapfile -t ENVS < "$ENVFILE"
  exec chroot "$ROOT" /usr/bin/env -i "${ENVS[@]}" \
    API_PORT="$PORT" APP_PORT="$PORT" BASE_URL="http://localhost:$PORT" \
    ALLOW_SIGNUP=false TZ=America/New_York \
    $ENTRY
' _ "$ROOT" "$PORT" "$DIR/env.list" "$ENTRY"
