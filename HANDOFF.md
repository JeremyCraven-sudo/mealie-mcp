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
  next restart; until then it runs the old one, which works on v3.32.0 but shows no recipe times. `publish/` now
  holds the build of `main` after PR #6 (3ee1f79). The read-only smoke passes on those exact files (25 tools).
- Live checks with the new build (read-only, from the user's terminal): the smoke test passes (24 tools);
  `get_recipe` shows times again; `find_recipes` (45 minutes or less, quickest first) found 6; `export_recipe_pdf`
  saved a 129 KB PDF in about 3 seconds. `suggest_recipes` found nothing at its first default of 2 missing foods:
  Mealie counts staples like salt and oil as missing unless they're marked on hand, and the closest recipe for
  "chicken, rice, onion, garlic" missed 4.
- `suggest_recipes` fix (PR #5, with the user's OK): the default is now 5 missing foods, Mealie's own default, and an
  empty result carries a `note` that staples count unless marked on hand and suggests a higher `maxMissingFoods`. On
  the real data the default now finds a recipe for that query, and a limit of 2 returns the note.
- **`suggest_recipes` counts every ingredient line (PR #6, merged as 3ee1f79).** The user asked why "chicken, rice,
  onion, garlic" suggested Salt & Pepper Ribs with Mac. Mealie's suggestions only compare lines linked to a food, and
  that recipe's ribs, macaroni and cheeses were free text.
  - `suggest_recipes` runs each candidate's unlinked lines through Mealie's parser (saving nothing) and counts them.
    Each suggestion lists the foods it `uses`. "chicken" no longer covers chicken broth or cream of chicken soup.
  - New `set_food_on_hand`: marks foods or a whole section on hand for the household, clears them, or lists them.
  - Prices like "($0.08)" are stripped before parsing, so they no longer end up in food names.
  - `parse_recipe_ingredients` takes `createFoods=false` to link only lines that match a food Mealie already has.
  - Unit tests: 125 pass. Full smoke: 117 of 117 checks on v3.32.0, 102 of 102 on v3.28.0.
- **Live data changed, with the user's OK** ("We do keep the general house staples of seasonings"). 54 foods are on
  hand for household `family`: every food in the Spices section except galangal, curry leaf, kaffir lime leaf, Thai
  red curry paste and tom yum paste, plus "Dried thyme", which has no section.
  - Suggestions don't count them as missing. Mealie leaves them off a shopping list when a whole recipe is added,
    but only for lines linked to those foods.
  - To undo, call `set_food_on_hand` with the names in `TestResults/live-check/onhand.json` (gitignored) and
    `onHand=false`.
- Live read-only checks with the PR #6 build, for "chicken, rice, onion, garlic":
  - Allowing up to 20 missing foods, Santa Fe Skillet Chicken and Pork Belly Fried Rice miss 6 each, and Ribs & Mac
    misses 10 (last).
  - At the default of 5, nothing qualifies. Oil, butter, flour, sugar, milk, eggs and broth aren't on hand.
  - Mealie never offers a recipe with no linked lines, such as One Pot Chicken and Rice.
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
2. **Waiting on the user: link the recipes' ingredients.** 15 of the 19 recipes have unlinked lines, 190 in all.
   Read-only previews are in `TestResults/live-check/out/parse*` (gitignored).
   - 143 lines match a food Mealie already has.
   - 40 would create 36 new foods. About two-thirds are variants of existing ones: "ground cumin" next to cumin,
     "barbecue sauce" next to bbq sauce, "pepper" next to black pepper.
   - 7 stay as text.

   Recommended steps:
   1. Take a Pi backup (homelab `start_backup`).
   2. For each slug in `TestResults/live-check/slugs.txt`, call `parse_recipe_ingredients` with `apply=true` and
      `createFoods=false`.
   3. Check that "chicken, rice, onion" now suggests One Pot Chicken and Rice.

   Linking also lets Mealie skip the on-hand spices when a whole recipe goes on a shopping list.
3. Maybe, if the user wants: mark more staples on hand (oil, butter, flour, sugar, milk, eggs, broth). Or add the
   variants as aliases of existing foods, so the parser matches them.
4. Ideas not built: a `mark_recipe_made` tool (`PATCH /api/recipes/{slug}/last-made`), cookbook PDF export, the meal
   plan iCal feed (only reachable on the tailnet).

## Resuming the test setup

WSL (Ubuntu) has `/root/mealie-smoke/v3.28.0` and `/root/mealie-smoke/v3.32.0`, unpacked images with throwaway data.
The tokens are in `token-9928` and `token-9932`. The v3.32.0 data is v3.28.0 smoke data after the upgrade; fresh
v3.32.0 data is in `rootfs/app/data.fresh`. Both now have a "MCP smoke fake AI" provider pointing at
`http://127.0.0.1:9940/v1`. Start a server with `scripts/throwaway-mealie/run-mealie.sh <dir> <port>` and the fake AI
with `python3 -I scripts/throwaway-mealie/fake-ai.py 9940`. Test with `scripts/throwaway-mealie/smoke.sh` (see
docs/UPGRADING.md). Delete `/root/mealie-smoke` when it's no longer needed (about 3 GiB).

`TestResults/live-check/` (gitignored) has the read-only scripts used against the real Mealie:
- `read-foods.ps1` lists the foods with their on-hand state, and each recipe's linked and unlinked lines.
- `preview-parse.ps1 [-MatchesOnly]` previews every slug in `slugs.txt` with the test build in `C:\temp\mcp-test`.

Run them in the user's terminal, where the real token is set. They never print it.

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
