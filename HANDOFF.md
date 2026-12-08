# Handoff: Mealie v3.28.0 → v3.32.0

Where this round stands, so a later round can pick it up. Updated 2026-12-07.

## Done (branch `mealie-v3.32`, pushed, no PR yet)

- [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md): what changed in Mealie v3.29.0 to v3.32.0 for the endpoints we call.
- Fixes, with unit tests: recipe times (structured seconds), cook time (`performTime`), week meal plan entries, and
  meal plan order. Unit tests: 45 pass.
- New `--full` smoke mode, plus `scripts/` to run a throwaway Mealie in WSL ([docs/UPGRADING.md](docs/UPGRADING.md)).
  The fixed build passes all 65 checks on v3.28.0 and all 71 on v3.32.0. The old build fails 8 checks on v3.32.0.
- The upgrade migrations ran cleanly on a local copy of the Pi's 2026-12-07 backup. The copy is deleted.

## Left to do

1. Open the PR for `mealie-v3.32`, get CI green, and merge it (no auto-merge).
2. Homelab repo: on a new branch, in a separate worktree so the main checkout stays on `main` (another session has a
   worktree there on `homelab-mcp-access`):
   - Bump `pi4/mealie/compose.yaml` to `ghcr.io/mealie-recipes/mealie:v3.32.0`.
   - Write a short runbook in `pi4/mealie/UPGRADING.md`:
     - Run `sudo pi4-backup` first.
     - Copy the compose file to `pi4:~/mealie/compose.yaml`, then run `sudo docker compose pull` and
       `sudo docker compose up -d`.
     - Check the logs for "Converted N recipe times" and check memory against the 1000M limit.
     - Republish `publish/MealieMcp.exe` from the merged code (quit Claude Desktop first). Then check
       `get_recipe` times and `get_meal_plan` through the MCP.
     - Rollback: run `docker compose down`, restore `mealie.db` from the pre-upgrade backup ("Restore only Mealie" in
       `pi4/RESTORE.md`), pin `v3.28.0`, and bring it back up. The migrations are one-way, and changes made after
       the upgrade are lost.
   - **Do not upgrade the live Pi without the user's go-ahead in chat.**
3. Ask the user which new tools to build (2 to 4), then build those with unit tests and smoke checks (add them to
   `FullSmoke.ExpectedTools`):
   - A. `import_recipe_from_file`: import a PDF, Word, ODT or text file, or a photo, through `/api/recipes/create/ai`.
     This needs an AI provider set up in Mealie.
   - B. `reorder_meal_plan_entries`: save the order of a day's entries (`PUT /api/households/mealplans/reorder`). The
     call must list every entry of the day.
   - C. `find_recipes`: filter by tags, categories, tools, foods to include or exclude, maximum total time, minimum
     rating, favorites, or recipes not made in N days (`queryFilter`).
   - D. Week and servings planning: `forWeek` and `scale` on add and update, and `add_meal_plan_to_shopping_list` to
     add every planned recipe in a date range at its scale.
4. Clean up WSL `/root/mealie-smoke` when testing is finished.

## Resuming the test setup

WSL (Ubuntu) has `/root/mealie-smoke/v3.28.0` and `/root/mealie-smoke/v3.32.0`, unpacked images with throwaway data.
The tokens are in `token-9928` and `token-9932`. The v3.32.0 data is v3.28.0 smoke data after the upgrade; fresh
v3.32.0 data is in `rootfs/app/data.fresh`. Start a server with `scripts/throwaway-mealie/run-mealie.sh <dir> <port>`.
Test it with `scripts/throwaway-mealie/smoke.sh` (see docs/UPGRADING.md).

Gotchas:

- Publish test builds outside `publish/`, because Claude Desktop runs `publish/MealieMcp.exe`.
- From Git Bash, use `wsl.exe -d Ubuntu --exec bash -c '...'`, not `wsl.exe -- ...`, which re-expands `$VARS`.
- Keep `/mnt/c/...` and `/root/...` paths inside that quoted string. Git Bash rewrites bare path arguments.
