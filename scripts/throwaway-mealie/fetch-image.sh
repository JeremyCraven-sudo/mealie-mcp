#!/usr/bin/env bash
# Fetch an image from ghcr.io without a container runtime and unpack it into a rootfs.
# Usage: fetch-image.sh <tag> <dest-dir> [arch]
#   <dest-dir>/blobs   downloaded, digest-verified layer and config blobs
#   <dest-dir>/rootfs  the unpacked filesystem
#   <dest-dir>/config.json  the image config (Env, Entrypoint, Cmd, ...)
set -euo pipefail
TAG="$1"
DEST="$2"
ARCH="${3:-amd64}"
REPO=mealie-recipes/mealie

mkdir -p "$DEST/blobs" "$DEST/rootfs"
TOKEN=$(curl -fsSL "https://ghcr.io/token?scope=repository:$REPO:pull" |
  python3 -I -c 'import sys,json;print(json.load(sys.stdin)["token"])')
ACCEPT='application/vnd.oci.image.index.v1+json,application/vnd.docker.distribution.manifest.list.v2+json,application/vnd.oci.image.manifest.v1+json,application/vnd.docker.distribution.manifest.v2+json'

get() { curl -fsSL -H "Authorization: Bearer $TOKEN" -H "Accept: $ACCEPT" "$@"; }

get "https://ghcr.io/v2/$REPO/manifests/$TAG" > "$DEST/index.json"
DIGEST=$(python3 -I - "$DEST/index.json" "$ARCH" <<'EOF'
import json, sys
d = json.load(open(sys.argv[1]))
arch = sys.argv[2]
if "manifests" in d:
    for m in d["manifests"]:
        p = m.get("platform", {})
        if p.get("architecture") == arch and p.get("os") == "linux":
            print(m["digest"])
            break
else:
    print("SELF")
EOF
)
if [ "$DIGEST" = "SELF" ]; then
  cp "$DEST/index.json" "$DEST/manifest.json"
else
  get "https://ghcr.io/v2/$REPO/manifests/$DIGEST" > "$DEST/manifest.json"
fi

python3 -I - "$DEST/manifest.json" > "$DEST/layers.txt" <<'EOF'
import json, sys
m = json.load(open(sys.argv[1]))
print("config", m["config"]["digest"], m["config"].get("size", 0))
for l in m["layers"]:
    print("layer", l["digest"], l.get("size", 0), l.get("mediaType", ""))
EOF

total=$(awk '$1=="layer"{s+=$3} END{print s}' "$DEST/layers.txt")
echo "$TAG/$ARCH: $(grep -c '^layer' "$DEST/layers.txt") layers, $((total / 1024 / 1024)) MiB compressed"

fetch_blob() {
  local digest="$1" out="$DEST/blobs/${1#sha256:}"
  if [ ! -s "$out" ] || [ "$(sha256sum "$out" | cut -d' ' -f1)" != "${digest#sha256:}" ]; then
    get -o "$out" "https://ghcr.io/v2/$REPO/blobs/$digest"
    [ "$(sha256sum "$out" | cut -d' ' -f1)" = "${digest#sha256:}" ] || { echo "digest mismatch for $digest" >&2; exit 1; }
  fi
  echo "$out"
}

cfg=$(fetch_blob "$(awk '$1=="config"{print $2}' "$DEST/layers.txt")")
cp "$cfg" "$DEST/config.json"

ROOT="$DEST/rootfs"
while read -r kind digest size media; do
  [ "$kind" = layer ] || continue
  blob=$(fetch_blob "$digest")
  # Apply whiteouts from this layer before unpacking it (OCI layer semantics).
  tar -tf "$blob" > "$DEST/list.txt"
  if grep -qE '(^|/)\.\.(/|$)' "$DEST/list.txt"; then
    echo "refusing layer $digest: member path contains '..'" >&2; exit 1
  fi
  { grep -E '(^|/)\.wh\.\.wh\.\.opq$' "$DEST/list.txt" || true; } | while read -r p; do
    d=$(dirname "$p"); if [ -n "$d" ] && [ "$d" != "." ]; then rm -rf --one-file-system "${ROOT:?}/$d"; fi
  done
  { grep -E '(^|/)\.wh\.[^/]+$' "$DEST/list.txt" || true; } | { grep -vE '\.wh\.\.wh\.\.opq$' || true; } | while read -r p; do
    d=$(dirname "$p"); b=$(basename "$p"); rm -rf --one-file-system "${ROOT:?}/$d/${b#.wh.}"
  done
  tar -xf "$blob" -C "$ROOT" --numeric-owner --exclude='.wh.*'
  echo "  unpacked ${digest:7:12} ($((size / 1024 / 1024)) MiB)"
done < "$DEST/layers.txt"
rm -f "$DEST/list.txt"
echo "done: $ROOT"
