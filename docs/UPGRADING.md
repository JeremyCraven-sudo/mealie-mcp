# Testing a new Mealie release

How to check mealie-mcp against a new Mealie version before the Pi is upgraded. [COMPATIBILITY.md](COMPATIBILITY.md)
has the results for v3.28.0 → v3.32.0. Upgrading the Pi itself (backup, pull, rollback) is covered by
`pi4/mealie/UPGRADING.md` in the homelab repo.

1. Read the release notes for every version in between, and the PRs that touch recipes, foods, the parser, shopping
   lists or meal plans.
2. Save the new API spec next to the old one, then diff the endpoints mealie-mcp calls:

   ```bash
   curl -s http://localhost:9932/openapi.json > docs/mealie-openapi-v3.32.0.json
   python3 -I scripts/openapi_diff.py docs/mealie-openapi-v3.28.0.json docs/mealie-openapi-v3.32.0.json
   ```

   The script flattens schemas into `field: type` lines, so renamed schema classes don't show up as changes. Keep its
   `USED` list in step with the requests in `MealieClient.cs`.
3. Run the unit tests: `dotnet test`.
4. Run the full smoke test (below) against the current version, against the new version on fresh data, and against the
   new version started on data the current version created, which runs the migrations.

## A throwaway Mealie

With Docker:

```powershell
docker run --rm -d --name mealie-test -p 9932:9000 -e ALLOW_SIGNUP=false ghcr.io/mealie-recipes/mealie:v3.32.0
```

Without Docker, `scripts/throwaway-mealie` runs the image in WSL (Ubuntu, as root). It unpacks the image into a folder and
runs it there with `chroot`, in its own mount and PID namespaces, so everything stays in that folder:

```bash
# In WSL, as root, from scripts/throwaway-mealie in this repo
bash fetch-image.sh v3.32.0 /root/mealie-smoke/v3.32.0      # about 375 MiB download, 1.1 GiB unpacked
bash run-mealie.sh /root/mealie-smoke/v3.32.0 9932 > /root/mealie-smoke/server-9932.log 2>&1 &
bash setup-mealie.sh 9932 /root/mealie-smoke/token-9932     # admin login, API token, seeded foods, units and labels
bash mem-mealie.sh /root/mealie-smoke/v3.32.0               # resident memory, to compare with the Pi's limit
bash stop-mealie.sh /root/mealie-smoke/v3.32.0
```

`setup-mealie.sh` logs in as the default admin that a new instance starts with, creates an API token, and writes it to
the token file without printing it. To test an upgrade, copy `rootfs/app/data` from the old version's folder into the
new version's folder before starting it. Mealie migrates the data on start.

## The full smoke test

`--full` calls every tool, the destructive ones included, and checks the results. It refuses to run unless
`MEALIE_BASE_URL` is a loopback address and `MEALIE_API_TOKEN` is set in the process environment, so it can't fall back
to the user-level token for the real instance. It creates its own recipe, shopping list and meal plan entries, and
removes the meal plan entries at the end. It skips checks for features an older Mealie doesn't have.

From Git Bash on Windows, `smoke.sh` reads the token from WSL and runs the test:

```bash
dotnet publish src/MealieMcp -c Release -o /c/temp/mcp-test    # not publish/: Claude Desktop may be running that exe
bash scripts/throwaway-mealie/smoke.sh 9932 /c/temp/mcp-test/MealieMcp.exe smoke.txt --full [--import-url <recipe page>]
```

The output ends with `FULL SMOKE OK (n checks)` or `FULL SMOKE FAILED (f of n checks)`. `--import-url` adds a check that
imports a real recipe page.

`import_recipe_from_file` needs an AI provider in Mealie. `fake-ai.py` stands in for one, with no API key and nothing
leaving the machine: it answers the two steps every AI import needs from `Title:`, `Ingredient:` and `Step:` lines in the
source, and turns down the optional steps, which Mealie then skips. Start it in WSL and pass its URL, as Mealie sees it:

```bash
python3 -I scripts/throwaway-mealie/fake-ai.py 9940 &      # in WSL
bash scripts/throwaway-mealie/smoke.sh 9932 /c/temp/mcp-test/MealieMcp.exe smoke.txt --full --fake-ai http://127.0.0.1:9940/v1
```

With `--fake-ai`, the test adds a provider pointing there and makes it Mealie's text and image provider, then imports a
photo and, on v3.32+, a PDF with a text file. Without it, the test only checks that the tool says what's missing.
