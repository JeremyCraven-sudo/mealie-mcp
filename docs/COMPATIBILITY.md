# Mealie v3.28.0 → v3.32.0 compatibility

mealie-mcp was written against Mealie v3.28.0. This lists what changed in v3.29.0 through v3.32.0 for the endpoints it
calls, what broke, and how it was fixed. Checked on 2026-12-07.

**Verdict:** four changes broke tools: recipe times, cook time, week meal plan entries and meal plan order. The fixed
server works with both v3.28.0 and v3.32.0, so it can be published before or after the Pi is upgraded.

## How it was checked

- The release notes for v3.29.0, v3.30.0, v3.31.0 and v3.32.0, and the PRs behind each change below.
- A diff of Mealie's OpenAPI spec ([v3.28.0](mealie-openapi-v3.28.0.json) → [v3.32.0](mealie-openapi-v3.32.0.json)) for
  every endpoint the client calls (`scripts/openapi_diff.py`): recipes (search, get, patch, create from URL), the
  ingredient parser, foods and labels, shopping lists and items, and meal plans.
- Unit tests, and the new full smoke test (`--full`, see [UPGRADING.md](UPGRADING.md)), which calls every tool against a
  throwaway Mealie. The v3.32.0 runs used a server started on data created by v3.28.0, so the migrations ran first.
- The upgrade migrations, run on a local copy of the Pi's 2026-12-07 nightly backup. The copy was deleted afterwards.

| Server build | Mealie v3.28.0 | Mealie v3.32.0 |
|---|---|---|
| main (before) | 1 of 65 checks fail (cook time) | 8 of 71 checks fail |
| this branch | all 65 checks pass | all 71 checks pass |

v3.28.0 runs skip the checks for features it doesn't have (week entries and saved order). On v3.28.0 the test recipe
gets text times, as the UI saved them then; on v3.32.0 it gets structured ones.

## Breaking changes (fixed)

| Change | Release | What broke | Fix |
|---|---|---|---|
| **Structured recipe times** (#8539). Times are stored as seconds in `totalTimeSeconds`, `prepTimeSeconds` and `performTimeSeconds`. The upgrade parses the old text and clears it when it can. | v3.29.0 | `search_recipes` and `get_recipe` showed no time for any recipe the migration converted. On the Pi that is every recipe with a time. | Show the seconds as text ("1 hour 10 minutes"). Fall back to the text Mealie keeps for times it couldn't parse. |
| **`cookTime` removed** (#9011). Mealie's "Cook Time" has always been `performTime`; the upgrade moves any legacy `cookTime` there. | v3.31.0 | `get_recipe` read the legacy field, which the UI never fills, so cook times were already missing on v3.28.0. | `cookTime` now comes from `performTime`, falling back to the legacy field on older servers. |
| **Week meal plan entries** (#8836). An entry can cover a whole week (`endDate` is `date` + 6 days). The list endpoint hides them unless asked with `include_week_entries=true`. | v3.30.0 | `get_meal_plan` didn't show them. Moving one with `update_meal_plan_entry` failed with a 422 (`end_date` must be empty or 6 days after `date`). | Ask for week entries and mark them `forWeek` with their `endDate`. Giving a week entry a date plans it for that day. |
| **Meal plan order** (#8749). Entries keep a `position` within a day and meal, set by drag and drop in Mealie. | v3.32.0 | `get_meal_plan` didn't follow the order set in Mealie. | Sort by date, then week entries first, then position. |

## Behavior changes (no code change needed)

- **Serving scale** (#8701, v3.29.0). Meal plan entries have a `recipeScale`, and a PUT without it resets it to 1.
  `update_meal_plan_entry` sends back the whole entry, so the scale survives (tested). `get_meal_plan` now shows `scale`
  when it isn't 1.
- **Scaled merges** (#8764, v3.30.0). When a recipe is added to a list with a scale, merged duplicate ingredients are
  scaled too, so `add_recipe_to_shopping_list` gets the amounts right.
- **Permissions** (#8783, v3.30.0). Managing units, tools and labels needs `can_organize`. mealie-mcp only reads labels,
  and editing foods already needed it.
- **Household isolation** (#8965, #8967, #8968, v3.31.0). Writes can't move rows to another household or target its
  lists. The tools only touch the token user's household.
- **No placeholder lines in new recipes** (#9041, v3.31.0). `import_recipe_from_url` still tells an empty page from a
  recipe, and a page without a recipe is still a 400 `BAD_RECIPE_DATA`.
- **Strict response schemas** (#9046, v3.31.0). Many response fields became required or non-null, and schemas were
  renamed. The client ignores fields it doesn't use, and fields added since v3.28.0 are nullable in its models.
- **Parser confidence** (#9208, v3.32.0). Lines with an extra amount such as `(30 ml)` no longer get a low confidence,
  so `parse_recipe_ingredients` keeps fewer lines as text.
- No endpoint mealie-mcp calls was removed. Parser, label, shopping list and item shapes are unchanged for the fields
  it uses. Foods gain `recipeCount`, and recipe steps gain `durationSeconds`.

## Server changes to know before upgrading the Pi

- **The migrations are one-way.** v3.32.0 applies 14 migrations. On the backup copy they took under a second and
  logged "Converted 37 recipe times to structured durations and cleared 2 empty ones across 18 recipes". The two
  cleared ones were the text `none`, and no time was left unparsed. All 45 meal plan entries were kept, with a scale
  of 1. Rolling back means restoring the backup taken before the upgrade.
- **Memory.** On x86-64, v3.32.0 used about 290 MiB right after starting on the backup copy and about 430 MiB after the
  full smoke test runs; v3.28.0 used about 390 MiB after the same runs. That is well within the 1000M limit, but check
  it on the Pi.
- **New settings.** `MAX_UPLOAD_SIZE_MB` (default 1024, #9116), `PASSWORD_RESET_TOKEN_TIME` (default 1 hour, #9045)
  and `APPRISE_ALLOWED_SCHEMAS` for notifiers (#9052). `OPENAI_CUSTOM_PROMPT_DIR` was removed in v3.30.0; prompts are
  now edited in the app. The Pi's compose file sets none of these.
- Mealie now listens on IPv4 and IPv6 (#8569, v3.30.0). The published port works as before.

## New API, and the tools built on it

- `PUT /api/households/mealplans/reorder` (#8749) saves the order of a day's entries. Each call must list every entry
  of the day and meal it touches, or it fails with a 409. Used by `reorder_meal_plan_entries`, which fills in the rest.
- `POST /api/recipes/create/ai` accepts documents (PDF, Word, ODT, text) as well as images (#8536). It needs an AI
  provider set up in Mealie. Used by `import_recipe_from_file`. Mealie reads an upload's type from its file name, so the
  tool sends names in ASCII ("Crêpes.pdf" goes up as "Crepes.pdf").
- Recipe query filters can use `total_time_seconds`, relative dates such as `$NOW-14d`, and fields such as `tags.id`,
  `tools.id`, `recipe_ingredient.food.id`, `rating`, `last_made` and `favorited_by.id` (#9290, #9327). Used by
  `find_recipes`. Checked on v3.32: `NOT IN` on food IDs leaves out recipes that use any of them; `last_made IS NULL`
  matches nothing (recipes never made carry an old default date), so "not made lately" is
  `(last_made IS NULL OR last_made < "date")`; `orderBy=random` needs a `paginationSeed`.
- Week entries and `recipeScale` on meal plan entries can be set when an entry is created (#8836, #8701). Used by
  `add_meal_plan_entry`, `update_meal_plan_entry` and `add_meal_plan_to_shopping_list`. A week starts on the
  household's `firstDayOfWeek` (Sunday by default).
- Recipe PDF export (`GET /api/recipes/{slug}/exports/pdf`, v3.32). Used by `export_recipe_pdf`.
- Cookbook PDF export (`GET /api/households/cookbooks/{id}/pdf?include_images=`, v3.31): a cover, a table of contents,
  then every recipe in the cookbook, sorted by name. Used by `export_cookbook_pdf`. It finds the cookbook by name or
  slug in `GET /api/households/cookbooks`, and counts its recipes first (`GET /api/recipes?cookbook=<id>`) so it can
  refuse an empty one.
- A meal plan iCal feed (v3.29). `GET`, `POST` and `DELETE /api/households/mealplans/ical` read, create or replace, and
  remove the household's token; from v3.30, `POST` and `DELETE` need a user who can manage the household. The feed is
  `GET /api/households/mealplans/ical/{token}`, with no sign-in: the last 90 days and every later entry. Its options
  are `types` (repeated), `includeNotes`, a start time per meal type (`dinner=18:30`) with `tz`, and from v3.30
  `duration` in minutes. Used by `get_meal_plan_calendar_feed` and `set_meal_plan_calendar_feed`. Checked on v3.32:
  Mealie reads the camelCase `includeNotes`, and a new token stops the old address at once.
- `GET /api/recipes/suggestions` predates v3.28; `suggest_recipes` uses it.
- Also new, not used yet: merging labels and tools, and AI prompt overrides.

The tools check the server's version (`/api/app/about`) before using a newer feature and say which release it needs,
so they keep working, with less, against v3.28. The full smoke test passes on v3.28.0 (110 checks) and v3.32.0 (133).
