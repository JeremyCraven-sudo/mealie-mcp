#!/usr/bin/env bash
# Prepare a fresh, throwaway local Mealie for the smoke test:
# log in as the default admin, create an API token (written to <token-file>, never printed),
# seed foods/units/labels, and create a recipe with free-text ingredients and text times.
# Usage: setup-mealie.sh <port> <token-file>
set -euo pipefail
PORT="$1"
TOKEN_FILE="$2"
BASE="http://127.0.0.1:$PORT"

case "$BASE" in http://127.0.0.1:*|http://localhost:*) ;; *) echo "refusing non-local base $BASE" >&2; exit 2 ;; esac

for i in $(seq 1 90); do
  curl -fs "$BASE/api/app/about" >/dev/null 2>&1 && break
  sleep 2
done
echo "about: $(curl -fsS "$BASE/api/app/about" | python3 -I -c 'import json,sys; d=json.load(sys.stdin); print(d.get("version"))')"

json() { python3 -I -c "import json,sys; d=json.load(sys.stdin); print($1)"; }

ACCESS=$(curl -fsS -X POST "$BASE/api/auth/token" \
  --form-string username=changeme@example.com --form-string password=MyPassword | json 'd["access_token"]')
auth=(-H "Authorization: Bearer $ACCESS")

curl -fsS "${auth[@]}" -H 'Content-Type: application/json' -X POST "$BASE/api/users/api-tokens" \
  -d '{"name":"mcp-smoke"}' | json 'd["token"]' > "$TOKEN_FILE"
chmod 600 "$TOKEN_FILE"
echo "api token written to $TOKEN_FILE"

for what in foods units labels; do
  code=$(curl -s -o /dev/null -w '%{http_code}' "${auth[@]}" -H 'Content-Type: application/json' \
    -X POST "$BASE/api/groups/seeders/$what" -d '{"locale":"en-US"}')
  echo "seed $what: $code"
done

# Give a few common foods a store section, like the live instance has.
python3 -I - "$BASE" "$ACCESS" <<'EOF'
import json, sys, urllib.request, urllib.parse
base, token = sys.argv[1], sys.argv[2]
def call(method, path, body=None):
    req = urllib.request.Request(base + path, method=method,
        data=None if body is None else json.dumps(body).encode(),
        headers={"Authorization": "Bearer " + token, "Content-Type": "application/json"})
    with urllib.request.urlopen(req) as r:
        raw = r.read()
        return json.loads(raw) if raw else None
labels = {l["name"]: l["id"] for l in call("GET", "/api/groups/labels?perPage=200")["items"]}
print("labels:", len(labels), sorted(labels)[:8])
want = {"onion": "Produce", "garlic": "Produce", "ground beef": "Meat", "chicken breast": "Meat",
        "milk": "Dairy", "kidney bean": "Canned Goods", "egg": "Dairy"}
for food, label in want.items():
    if label not in labels:
        continue
    items = call("GET", "/api/foods?search=" + urllib.parse.quote(food) + "&perPage=20")["items"]
    match = next((f for f in items if f["name"].lower() in (food, food + "s")), None)
    if match:
        match["labelId"] = labels[label]
        match.pop("label", None)
        call("PUT", "/api/foods/" + match["id"], match)
        print(f"  {match['name']} -> {label}")
EOF

# A recipe with free-text ingredients (for the parser) and text times.
SLUG=$(curl -fsS "${auth[@]}" -H 'Content-Type: application/json' -X POST "$BASE/api/recipes" \
  -d '{"name":"Smoke Test Chili"}' | json 'd')
curl -fsS "${auth[@]}" -H 'Content-Type: application/json' -X PATCH "$BASE/api/recipes/$SLUG" -d '{
  "description": "Throwaway recipe for the MCP smoke test.",
  "recipeYield": "4 servings", "recipeServings": 4,
  "totalTime": "1 hour 10 minutes", "prepTime": "15 minutes", "performTime": "55 minutes",
  "recipeIngredient": [
    {"note": "2 lb ground beef", "quantity": 0, "display": "", "title": "", "originalText": "2 lb ground beef"},
    {"note": "1 large onion, diced", "quantity": 0},
    {"note": "3 cloves garlic", "quantity": 0},
    {"note": "2 cans kidney beans", "quantity": 0},
    {"note": "salt to taste", "quantity": 0}
  ],
  "recipeInstructions": [
    {"text": "Brown the beef with the onion and garlic."},
    {"text": "Add the beans and simmer for 45 minutes."}
  ]}' > /dev/null
echo "recipe: $SLUG"
