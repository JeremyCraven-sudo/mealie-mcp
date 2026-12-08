# Handoff: Mealie v3.28.0 → v3.32.0

Where this round stands, so a later round can pick it up. Updated 2026-12-08.

## Done

- Compatibility (PR #2, merged): [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) lists what changed in Mealie v3.29.0
  to v3.32.0 for the endpoints we call. Fixed, with unit tests: recipe times (structured seconds), cook time
  (`performTime`), week meal plan entries, and meal plan order. Added the `--full` smoke mode and `scripts/` to run a
  throwaway Mealie in WSL ([docs/UPGRADING.md](docs/UPGRADING.md)). The upgrade migrations ran cleanly on a local
  copy of the Pi's 2026-12-07 backup (since deleted).
- Homelab PR #1: pins `pi4/mealie/compose.yaml` to v3.32.0 and adds the upgrade and rollback runbook
  `pi4/mealie/UPGRADING.md`. Rebase-merged as 851d44c after the upgrade below, so the repo matches the Pi.
- **The Pi runs Mealie v3.32.0** (2026-12-08, with the user's go-ahead), following that runbook:
  - Backup `pi4-2026-12-08_1136.tar.gz` (homelab MCP `start_backup`), copied to the PC by the "Pull Pi4 backups"
    task. Its database passed `integrity_check`: 19 recipes, 51 meal plan entries, 7 lists, 255 items, 2 users.
  - The image was pulled while Mealie ran; `docker compose up -d --wait` had it healthy in 40 seconds.
  - 14 migrations, no errors: 40 recipe times converted, 2 empty ones cleared, no cook times to move. Same row
    counts afterwards, `integrity_check` ok. Memory: 332 MiB after start, 457 MiB after a PDF export (limit 1000M).
  - Rollback is in the runbook; it needs that backup and loses changes made since.
- **Claude Desktop's build is republished from `main`**, without quitting Desktop: only `MealieMcp.exe`, `.dll` and
  `.pdb` differed from the old build (the other 35 files are identical), and Windows lets you rename a running exe
  but not overwrite it. The old three are in `publish/previous-2026-10-17/`. Desktop starts the new build on its
  next restart; until then it runs the old one, which works on v3.32.0 but shows no recipe times.
- Live checks with the new build (read-only, from the user's terminal): the smoke test passes (24 tools);
  `get_recipe` shows times again; `find_recipes` (45 minutes or less, quickest first) found 6; `export_recipe_pdf`
  saved a 129 KB PDF in about 3 seconds. `suggest_recipes` found nothing at its first default of 2 missing foods:
  Mealie counts staples like salt and oil as missing unless they're marked on hand, and the closest recipe for
  "chicken, rice, onion, garlic" missed 4.
- `suggest_recipes` fix (PR #5, with the user's OK): the default is now 5 missing foods, Mealie's own default, and an
  empty result carries a `note` that staples count unless marked on hand and suggests a higher `maxMissingFoods`. On
  the real data the default now finds a recipe for that query, and a limit of 2 returns the note.
- New tools (PR #3): the user picked all four proposals plus "any other cool ones".
  - `find_recipes`: tags, categories, tools, foods used or avoided, total time, rating, favorites, not made lately.
  - `suggest_recipes`: what to make with the foods at hand (`/api/recipes/suggestions`).
  - `add_meal_plan_entry` / `update_meal_plan_entry`: `forWeek` and `scale`.
  - `add_meal_plan_to_shopping_list`: every planned recipe in a date range, once each at its total scale.
  - `reorder_meal_plan_entries`: order within a day or week (v3.32).
  - `import_recipe_from_file`: PDF, Word, ODT, RTF, text, Markdown or HTML (v3.32), or photos, via Mealie's AI import.
  - `export_recipe_pdf`: a recipe's PDF saved to a local folder, never overwriting (v3.32).
  - `get_recipe` shows each step's time when the recipe has one.
  - Tools that need a newer Mealie check `/api/app/about` and say which version they need.
  - Unit tests: 93 pass. Full smoke: 90 of 90 checks on v3.28.0, 105 of 105 on v3.32.0, with
    `scripts/throwaway-mealie/fake-ai.py` standing in for the AI provider.

## Left to do

1. The user: quit Claude Desktop fully (tray icon too) and reopen it, so it starts the new build, then ask it for a
   recipe and this week's meal plan. Once that works, `publish/previous-2026-10-17/` can go (to roll back before
   then, move its three files back into `publish/` while Desktop is quit).
2. Ideas not built: a `mark_recipe_made` tool (`PATCH /api/recipes/{slug}/last-made`), cookbook PDF export, the meal
   plan iCal feed (only reachable on the tailnet).

## Resuming the test setup

WSL (Ubuntu) has `/root/mealie-smoke/v3.28.0` and `/root/mealie-smoke/v3.32.0`, unpacked images with throwaway data.
The tokens are in `token-9928` and `token-9932`. The v3.32.0 data is v3.28.0 smoke data after the upgrade; fresh
v3.32.0 data is in `rootfs/app/data.fresh`. Both now have a "MCP smoke fake AI" provider pointing at
`http://127.0.0.1:9940/v1`. Start a server with `scripts/throwaway-mealie/run-mealie.sh <dir> <port>` and the fake AI
with `python3 -I scripts/throwaway-mealie/fake-ai.py 9940`. Test with `scripts/throwaway-mealie/smoke.sh` (see
docs/UPGRADING.md). Delete `/root/mealie-smoke` when it's no longer needed (about 3 GiB).

Gotchas:

- Publish test builds outside `publish/`, because Claude Desktop runs `publish/MealieMcp.exe`.
- To republish while Desktop runs, publish elsewhere, compare with `publish/`, move the changed files out of
  `publish/` (renaming a running exe or DLL works, overwriting it doesn't), then copy the new ones in. Only do this
  when the dependency DLLs are identical; otherwise the running server could load a mismatched one. Otherwise quit
  Desktop and `dotnet publish src/MealieMcp -c Release -o publish`.
- From Git Bash, use `wsl.exe -d Ubuntu --exec bash -c '...'`, not `wsl.exe -- ...`, which re-expands `$VARS`.
- Keep `/mnt/c/...` and `/root/...` paths inside that quoted string, or set `MSYS_NO_PATHCONV=1`: Git Bash rewrites
  bare path arguments.
- Processes started in WSL die when the `wsl.exe` that started them exits, and when the app restarts. Run servers as
  background tasks and check they still answer before a smoke run.
