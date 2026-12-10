# Handoff: Mealie v3.28.0 → v3.32.0

Where this round stands, so a later round can pick it up. Updated 2026-12-09.

Merged into `main`: mealie-mcp PRs #2 to #17 and homelab PR #1. This HANDOFF update is PR #18. Desktop runs the build
of `main` after PR #14 since its restart on 2026-12-09 at 21:00.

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
- **Claude Desktop's build is republished from `main`** without quitting Desktop. Windows lets you rename a running
  exe but not overwrite it, and only `MealieMcp.exe`, `.dll` and `.pdb` change between builds (the other 37 files are
  identical). So the running three move into a `publish/previous-…/` folder and the new ones are copied in. Desktop
  starts the new build on its next restart.
  - `publish/` holds the build of `main` after PR #14 (84475b2), swapped in on 2026-12-09 at 20:47 with the user's
    OK ("Merge and rebuild"). Its files say 5d6a565, the branch commit with the same tree. The read-only smoke
    passes on them (28 tools).
  - The user restarted Desktop at 21:00. Both MealieMcp processes then ran from the new files, and the connector
    offered the three new tools. The PR #11 build (ee7dd6c), which had run since 06:46, went from
    `publish/previous-ee7dd6c/` to the Recycle Bin with the user's OK (`remove-old-builds.ps1 -Names
    previous-ee7dd6c`). `publish/` now holds only the current build and `runtimes/`.
  - The older builds in `publish/previous-95e35c6/`, `previous-3ee1f79/` and `previous-2026-10-17/` went to the
    Recycle Bin on 2026-12-09, with the user's OK (`TestResults/live-check/remove-old-builds.ps1`, gitignored, which
    first checked that no running connector used them).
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
- **15 more staples on hand** (2026-12-09, the user asked), after backup `pi4-2026-12-09_0651.tar.gz`: oil, Neutral
  oil, vegetable oil, canola oil, olive oil, extra-virgin olive oil, butter, flour, All-purpose flour, sugar, milk,
  egg, broth, chicken broth and water.
  - Left off on purpose, because on-hand foods are also skipped when a whole recipe goes onto a shopping list:
    specialty oils, nut and apple butters, other flours, brown and confectioners sugar, plant and condensed milks,
    vegetable and beef broth.
  - To undo, call `set_food_on_hand` with those names and `onHand=false`.
- Live read-only checks with the PR #6 build, for "chicken, rice, onion, garlic":
  - Allowing up to 20 missing foods, Santa Fe Skillet Chicken and Pork Belly Fried Rice miss 6 each, and Ribs & Mac
    misses 10 (last).
  - At the default of 5, nothing qualifies. Oil, butter, flour, sugar, milk, eggs and broth aren't on hand.
  - Mealie never offers a recipe with no linked lines. One Pot Chicken and Rice had none until the linking below.
- **Ingredients linked, with the user's OK** ("Yes, link them"), after backup `pi4-2026-12-08_1906.tar.gz`.
  `TestResults/live-check/apply-link.ps1` ran `parse_recipe_ingredients` with `apply=true` and `createFoods=false` on
  the 15 recipes in `slugs.txt`, using the `publish/` build.
  - 143 lines in 14 recipes now link to foods Mealie already had, and every line matched the read-only preview. No
    foods or units were created (still 600 foods). Read back from the API, 165 of the 212 lines are linked.
  - 47 lines stay text. 40 name a food Mealie doesn't have, mostly a variant ("ground cumin", "dried oregano",
    "pork butt"), and the parser was unsure of 7. 38 of them were linked later (see "Variant lines linked" below).
  - Each recipe as it was is in `TestResults/live-check/out/before-link-2026-12-08_190741/` (gitignored). To undo
    one, PATCH `api/recipes/<slug>` with that file's `recipeIngredient`. Restoring the backup also works, but loses
    later changes.
  - Afterwards, read-only, `suggest_recipes` for "chicken, rice, onion, garlic" at the default of 5 missing finds two
    recipes. Slow Cooker Pulled Pork misses brown sugar and pork butt. One Pot Chicken and Rice misses vegetable
    broth, parsley, dried oregano and cooking oil.
  - Allowing 20 missing, 18 recipes qualify instead of 6.
  - Variants of on-hand spices still count as missing, because their lines aren't linked (until the second linking
    below). So does water, which is a food but isn't on hand.
  - Adding a whole recipe to a shopping list should now leave its on-hand spices off: 6 of the 7 spice lines in One
    Pot Chicken and Rice (all but dried oregano). Not tried, so the lists stay as they were.
- **Suggestions ranked by the named foods (PR #9, merged as 95e35c6, with the user's OK).** After the linking, Slow
  Cooker Pulled Pork came first for "chicken, rice, onion, garlic". It missed only 2 foods, but it shared just the
  onion and garlic, and one of the missing foods was the pork.
  - Suggestions are now ordered by how many of the named foods each recipe uses, then by fewest missing. Linked lines
    and lines read from their text both count ("long-grain white rice" counts as rice).
  - Unit tests: 126 pass. Full smoke: 117 of 117 checks on v3.32.0, 102 of 102 on v3.28.0.
  - Live, read-only: at the default of 5 missing, One Pot Chicken and Rice (chicken, onion, rice) now comes before
    the pulled pork. Allowing 20 missing, the five recipes that use three of the foods come first, and Ribs & Mac is
    11th of 18.
- **Variant lines linked to existing foods (PR #11, merged as ee7dd6c), with the user's OK** ("Yes, link them", to
  linking the remaining text lines to foods Mealie already has, like "ground cumin" to cumin).
  - `parse_recipe_ingredients` takes `useFoods`, which maps the food name the parser reads to an existing food. When
    the existing food's whole name is inside the parsed one, the extra words go in the note ("ground cumin" becomes
    cumin with the note "ground"). Only the foods a recipe's lines need are looked up, and an unknown one fails the
    call before anything is saved. Nothing is created.
  - Unit tests: 136 pass. Full smoke: 119 of 119 checks on v3.32.0, 104 of 104 on v3.28.0.
  - After backup `pi4-2026-12-08_2238.tar.gz`, `apply-link.ps1 -UseFoods use-foods.json` linked 38 lines in 14
    recipes, using the `publish/` build. Every recipe matched the read-only preview, and no foods were created
    (still 600, 54 on hand). Read back from the API, 203 of the 212 lines are linked, and a fresh preview finds
    nothing left to link.
  - Compared with the copy taken just before, only those 38 lines changed, each keeping its text in
    `originalText`. Mealie also gave the 14 saved recipes' steps new ids, as it does on every save; the steps' text
    and ingredient references are unchanged.
  - The 34 choices are in `TestResults/live-check/use-foods.json` (gitignored). Worth knowing: cooking oil went to
    Neutral oil (three other recipes use it), tortillas to flour tortilla (as in the quesadillas), stone ground
    mustard to wholegrain mustard, and pork butt to pork shoulder.
  - 9 lines stayed text (linked later, see below). Anaheim green chilis, chili sauce, coconut aminos, frozen
    vegetables, hamburger buns and pepper jack had no matching food. Canned diced tomatoes would lose "diced" as
    canned tomato and mean fresh as tomato, "3 racks spareribs" would read "3 pork rib", and the parser was unsure
    of the sriracha line.
  - Each recipe as it was is in `TestResults/live-check/out/before-link-2026-12-08_223821/`; undo one as above.
  - Afterwards, read-only, for "chicken, rice, onion, garlic" at the default of 5 missing: One Pot Chicken and Rice
    misses 3 (Neutral oil, vegetable broth, parsley; its oregano is on hand now), and Slow Cooker Pulled Pork misses
    pork shoulder and brown sugar. Allowing 20 missing, the chili, quesadillas, Korean beef bowls and kielbasa each
    miss 1 or 2 fewer, because their spice lines now link to foods on hand.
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
- **Mealie's own AI import runs on Gemini (2026-12-09)**, so recipes can be imported from a phone without Claude
  Desktop. The user added the provider in Mealie (the key lives only there): `gemini-3.8-flash` through
  `https://generativelanguage.googleapis.com/v1beta/openai/`, as both the default and the image provider.
  - Not Claude: Mealie's build-recipe step sends `OpenAIRecipe`, which has 20 nullable (union-type) fields, and
    Anthropic documents a limit of 16 per request, so imports would likely fail with a 400 (not tried live). Chat
    subscriptions (Claude, ChatGPT, Gemini) include no API keys. Not built, but possible: a tool on
    `POST /api/recipes/create/html-or-json`, where Claude reads the photo and saves the recipe without Mealie's AI.
  - The Gemini project is on prepaid billing. Per Google's docs, an HTTP 402 means the prepaid balance is empty: the
    API stops until credits are added, with no automatic charges unless auto-reload is set up. That happened for a
    few minutes before the first credits landed.
  - Measured cost: one photo import (read the photo, build, step details, plus the optional AI parse) is about
    $0.013, roughly 390 per $5. Google's listed price for this model doubles on 2027-01-01.
  - Checks that save nothing, `TestResults/live-check/ai-test-scrape.ps1` (gitignored; `-Step test|import|parser`):
    - Mealie's provider test passes, text and image.
    - An AI import of a recipe page runs every step in about 45 s. It returned no times for that busy page, though
      a clean source gets all three; link imports try Mealie's regular reader first anyway.
    - The AI parser read 7 of 7 sample lines right; 6 matched existing foods.
  - **Prompt additions**, in append mode: Mealie's own prompts stay (and keep getting Mealie's updates), and ours
    follow them under "Additional instructions". Each was tested unsaved first, composed the way Mealie composes
    prompts, then saved after backups `pi4-2026-12-09_1901` and `_1943`. The texts are
    `TestResults/live-check/prompt-parse-ingredients.txt` and `prompt-build-recipe.txt` (gitignored); save them with
    `set-ai-prompts.ps1`, or remove both with `-Reset`.
    - Parse Ingredients: food names as the household's food list has them (singular and lowercase, variety kept,
      size and prep in the note, "ground" left off spices); "pepper" alone is black pepper; a list of different
      ingredients is never substitutes, so the whole line stays in the note to split by hand.
    - Build Recipe: a line listing several ingredients without amounts becomes one line per ingredient, with a label
      like "Seasonings" as the first one's title. Alternatives ("and/or", "or") and lines with one shared amount
      stay whole.
  - First real import, from a phone over Tailscale: a cookbook PDF, "Southern Fried Chicken with Mashed Potatoes,
    Gravy, & Collards" (about 50 s, 3 Gemini calls). Parsing made its "Seasonings: salt, pepper, …" line one new
    catch-all food, "Seasonings", with the other spices as substitutes. That led to the last two prompt rules above.
    With the user's OK, both copies imported and the "Seasonings" food were deleted
    (`TestResults/live-check/delete-test-import.ps1`, after backup `pi4-2026-12-09_1952`), so it can be re-imported.
  - Imports don't link ingredients. Each imported recipe needs a Parse pass with the AI parser before suggestions
    and shopping lists see its foods.
- **The Southern Fried Chicken re-import, checked read-only (2026-12-09).** The PDF was imported again and parsed.
  The seasonings arrive as 7 lines, the first titled "Seasonings", each linked to its existing food (salt, black
  pepper, italian seasoning, garlic powder, onion powder, chili powder, paprika), so the Build Recipe addition works.
  All 17 lines link to a food. Two needed a fix, made with the user's OK ("Yes, fix both") after backup
  `pi4-2026-12-09_2051`:
  - "Chicken broth, 3 cups" was saved as 2 cups; the steps use 2 cups for the collards and 1 for the gravy.
    `TestResults/live-check/fix-fried-chicken-broth.ps1` (gitignored) set it to 3 and changed nothing else. The
    recipe's lines before and after are in `out/fix-broth-2026-12-09_205210/`.
  - "Texas Pete pepper sauce" links to "Pepper sauce", with the unit "Bottle" and no amount. No other recipe uses
    that food, and it had no store section, so `set_food_section` filed it under Condiments, beside "hot sauce".
    "Pepper sauce" and "Bottle" were made by hand during the first import and kept on purpose when it was deleted.
- **The last 9 text lines linked, with the user's OK** ("Finish the 9 items", 2026-12-09), after backup
  `pi4-2026-12-09_2013`. `TestResults/live-check/link-nine-lines.ps1` (gitignored) made 6 foods with store sections:
  chili sauce and coconut aminos (Condiments), anaheim pepper (Produce), pepper jack cheese (Dairy Products), frozen
  mixed vegetables (Frozen Foods) and hamburger bun (Baked Goods), plus the unit "rack". Then it saved each line with
  its text kept in `originalText` and the rest in the note, e.g. canned tomato "diced, 14.5 oz, with juices", 3 racks
  pork rib "spareribs", and sriracha "optional, or chili-garlic sauce, to taste".
  - Compared with the copies saved just before, in `out/link-nine-2026-12-09_201506/`, only those 9 lines changed.
  - All 275 lines of the 20 recipes now link to a food (counted read-only in the Pi's database).
- **Cookbook PDFs and the meal plan calendar feed (PR #14, merged as 84475b2)**, the user's picks from the ideas list:
  - `export_cookbook_pdf` (v3.31+) saves a cookbook's PDF the way `export_recipe_pdf` does: a cover, the contents,
    then each recipe. The household has no cookbooks yet. One is made in Mealie, from a name and the categories, tags
    or other filters its recipes match.
  - `get_meal_plan_calendar_feed` (v3.29+) gives the feed's address after checking that it answers, optionally for
    some meal types, with start times in this PC's time zone and (v3.30+) how long each event lasts.
    `set_meal_plan_calendar_feed` turns the feed on or off, or gives it a new address. It's annotated destructive,
    since turning it off or a new address cuts off the calendars subscribed to it.
  - **The feed is on** since 2026-12-09 at about 20:53, with the user's OK ("the calendar feed with test link"). The
    script `TestResults/live-check/feed-on.ps1` (gitignored) turned it on through the `publish/` build. While it's
    on, anyone with the address who can reach Mealie can read the meal plan without signing in. The address isn't
    written here, because the repo is public. `get_meal_plan_calendar_feed` with the tailnet `address` gives it.
  - Fetched from the PC through that address with no sign-in, it returned 51 meals as all-day events, over a valid
    certificate, with a one-hour refresh hint. The calendar is named "Mealie - Family".
  - The user subscribed with ICSx⁵ on Android, then asked for every meal at 6 AM, "so when I wake up I know what to
    lay out". `get_meal_plan_calendar_feed` with `times` set to 06:00 for all seven meal types gives that link (the
    zone is America/New_York). Fetched the same way, all 51 meals start at 6:00 AM Eastern and last an hour, on
    either side of the daylight saving change.
  - The user switched the subscription to that link. The meals showed in the phone's calendar app only after they
    allowed "External Calendar connections" there. ICSx⁵ keeps the calendar on the phone, so it never appears in
    Google Calendar on the web or on other devices.
  - To tell a fetch problem from a display one: Mealie's log has a line for each feed fetch, with the device's
    tailnet address (`docker logs mealie | grep ical` on the Pi). The phone's fetches were all 200 OK.
  - If the address leaks, `set_meal_plan_calendar_feed` with `newAddress=true` replaces it, and every link then
    needs the new token. `on=false` turns the feed off.
  - For a phone, pass Mealie's own address, `https://pi4.<tailnet>.ts.net:8443` (its `BASE_URL`, which the API
    doesn't report), as `address`. A subscription added on the phone (Apple Calendar, or ICSx⁵ on Android) works
    while Tailscale is on. Google Calendar fetches feeds from Google's servers, which can't reach the tailnet.
  - Unit tests: 165 pass. Full smoke: 133 of 133 checks on v3.32.0, 110 of 110 on v3.28.0. The read-only smoke
    against the Pi passes with the test build (28 tools).

## Left to do

1. Keep an eye on Gemini: the prepaid balance in AI Studio, and the price doubling on 2027-01-01. Its
   OpenAI-compatible endpoint is still beta; if imports start failing, run Mealie's provider Test or
   `ai-test-scrape.ps1 -Step test`.
2. After a Mealie upgrade, look at the AI Prompts page. Our additions are appended, so they keep working, but Mealie
   flags (`defaultChanged`) a prompt whose default text changed since the addition was saved.
3. Ideas not built: a `mark_recipe_made` tool (`PATCH /api/recipes/{slug}/last-made`), a `create_cookbook` tool
   (`POST /api/households/cookbooks` with a name and `queryFilterString`, as the smoke test does), and the
   `html-or-json` import tool above.

## Resuming the test setup

WSL (Ubuntu) has `/root/mealie-smoke/v3.28.0` and `/root/mealie-smoke/v3.32.0`, unpacked images with throwaway data.
The tokens are in `token-9928` and `token-9932`. The v3.32.0 data is v3.28.0 smoke data after the upgrade; fresh
v3.32.0 data is in `rootfs/app/data.fresh`. Both now have a "MCP smoke fake AI" provider pointing at
`http://127.0.0.1:9940/v1`. Start a server with `scripts/throwaway-mealie/run-mealie.sh <dir> <port>` and the fake AI
with `python3 -I scripts/throwaway-mealie/fake-ai.py 9940`. Test with `scripts/throwaway-mealie/smoke.sh` (see
docs/UPGRADING.md). Delete `/root/mealie-smoke` when it's no longer needed (about 3 GiB).

`TestResults/live-check/` (gitignored) has the scripts used against the real Mealie. These are read-only unless marked:
- `read-foods.ps1` lists the foods with their on-hand state, and each recipe's linked and unlinked lines.
- `preview-parse.ps1 [-MatchesOnly | -UseFoods <file>] [-Exe <path>] [-Name <folder>]` previews every slug in
  `slugs.txt`, by default with the test build in `C:\temp\mcp-test`. `-UseFoods use-foods.json` previews with the
  34 name-to-food choices and `createFoods=false`.
- `snapshot-recipes.ps1` saves each recipe in `slugs.txt` as Mealie returns it, in a new
  `out/before-link-<date>_<time>/` folder.
- `apply-link.ps1 -Snapshot <that folder> [-UseFoods <file> -Preview <folder>]` **writes to Mealie**. It links the
  lines that match an existing food (`createFoods=false`) using the `publish/` build, and refuses a snapshot over an
  hour old. With `-UseFoods` it also links the names in that file, and stops if a recipe's saved lines differ from
  the preview in `-Preview`.
- `link-nine-lines.ps1 [-DryRun]` **wrote to Mealie** once: the 6 foods, the unit and the 9 lines above. It saves each
  recipe before and after in `out/link-nine-<date>_<time>/`, a pattern for linking single lines by hand.
- `check-after-link.ps1` previews every recipe again and runs `suggest_recipes` with `suggest-default.json` and
  `suggest-20.json`.
- `suggest-check.ps1 [-Exe <path>] [-Name <folder>]` runs `suggest_recipes` with those two files and prints the
  order. By default it uses the test build in `C:\temp\mcp-test` and saves to `out/suggest-test/`.

Run them in the user's terminal, where the real token is set. That shell won't run scripts directly, so use
`powershell -NoProfile -ExecutionPolicy Bypass -File <script>`. They never print the token.

Gotchas:

- Publish test builds outside `publish/`, because Claude Desktop runs `publish/MealieMcp.exe`.
- To republish while Desktop runs, publish elsewhere, compare with `publish/`, move the changed files out of
  `publish/` (renaming a running exe or DLL works, overwriting it doesn't), then copy the new ones in. Only do this
  when the dependency DLLs are identical; otherwise the running server could load a mismatched one. Otherwise quit
  Desktop and `dotnet publish src/MealieMcp -c Release -o publish`.
- Saving a recipe through the API gives its steps new ids (text and ingredient references stay). Nothing here refers
  to step ids, but compare steps without them.
- The terminal panel can show a run's output minutes late. The files a script writes have the real times.
- From Git Bash, use `wsl.exe -d Ubuntu --exec bash -c '...'`, not `wsl.exe -- ...`, which re-expands `$VARS`.
- Keep `/mnt/c/...` and `/root/...` paths inside that quoted string, or set `MSYS_NO_PATHCONV=1`: Git Bash rewrites
  bare path arguments.
- Processes started in WSL die when the `wsl.exe` that started them exits, and when the app restarts. Run servers as
  background tasks and check they still answer before a smoke run.
