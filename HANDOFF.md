# Handoff: Mealie v3.28.0 → v3.32.0

Where this round stands, so a later round can pick it up. Updated 2026-12-08.

## Done

- Compatibility (PR #2, merged): [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) lists what changed in Mealie v3.29.0
  to v3.32.0 for the endpoints we call. Fixed, with unit tests: recipe times (structured seconds), cook time
  (`performTime`), week meal plan entries, and meal plan order. Added the `--full` smoke mode and `scripts/` to run a
  throwaway Mealie in WSL ([docs/UPGRADING.md](docs/UPGRADING.md)). The upgrade migrations ran cleanly on a local
  copy of the Pi's 2026-12-07 backup (since deleted).
- Homelab PR #1 (branch `mealie-v3.32`, open): pins `pi4/mealie/compose.yaml` to v3.32.0 and adds the upgrade and
  rollback runbook `pi4/mealie/UPGRADING.md`. **Merge it only once the Pi is upgraded, and upgrade the Pi only after
  the user's go-ahead in chat.**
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
  - Unit tests: 90 pass. Full smoke: 90 of 90 checks on v3.28.0, 105 of 105 on v3.32.0, with
    `scripts/throwaway-mealie/fake-ai.py` standing in for the AI provider.

## Left to do

1. With the user's go-ahead only: upgrade the Pi with the homelab runbook, republish `publish/MealieMcp.exe` from
   `main` (quit Claude Desktop first), check the tools against the real data, then merge homelab PR #1.
   Republishing is also safe before the upgrade: on v3.28 the new tools do what that version allows and say
   what needs a newer one.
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
- From Git Bash, use `wsl.exe -d Ubuntu --exec bash -c '...'`, not `wsl.exe -- ...`, which re-expands `$VARS`.
- Keep `/mnt/c/...` and `/root/...` paths inside that quoted string, or set `MSYS_NO_PATHCONV=1`: Git Bash rewrites
  bare path arguments.
- Processes started in WSL die when the `wsl.exe` that started them exits, and when the app restarts. Run servers as
  background tasks and check they still answer before a smoke run.
