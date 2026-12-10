# mealie-mcp

[![CI](https://github.com/JeremyCraven-sudo/mealie-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/JeremyCraven-sudo/mealie-mcp/actions/workflows/ci.yml)

An [MCP](https://modelcontextprotocol.io) server, written in C# on .NET 10, that lets Claude work with a self-hosted
[Mealie](https://mealie.io) instance: search recipes, plan meals, and build shopping lists.

It runs locally next to Claude Desktop and talks to Mealie over the LAN or Tailscale, so nothing is exposed to the internet.
It works with Mealie v3.28.0 through v3.32.0; [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) lists what changed between them.

## Tools

| Tool | Kind | What it does |
|---|---|---|
| `search_recipes` | read | Search recipes by text; returns slugs |
| `find_recipes` | read | Find recipes by tags, categories, tools, foods used or avoided, total time, rating, favorites, or not made lately |
| `suggest_recipes` | read | What to make with the foods at hand, recipes using the most of them first: which of them each recipe uses, everything else it needs, and substitutions |
| `get_recipe` | read | Ingredients and instructions for a recipe, with each step's time when the recipe gives one |
| `import_recipe_from_url` | write | Scrape a recipe page into Mealie; warns if the page had no recipe |
| `import_recipe_from_file` | write | Import a recipe from PDF, Word, text or HTML files, or photos of a recipe card, with Mealie's AI |
| `export_recipe_pdf` | write | Save a printable PDF of a recipe to a folder on this PC (Downloads by default); never overwrites a file |
| `export_cookbook_pdf` | write | Save a printable PDF of a Mealie cookbook (cover, contents, then every recipe in it) the same way |
| `parse_recipe_ingredients` | write* | Turn free-text ingredient lines into quantity/unit/food (preview unless `apply=true`) |
| `set_food_section` | write* | File foods under a store section (e.g. ginger → Produce) |
| `set_food_on_hand` | write* | Mark foods the household always keeps (e.g. the Spices section) as on hand, clear them, or list them |
| `list_shopping_lists` | read | Shopping lists and their IDs |
| `create_shopping_list` | write | Create a list (no-op if the name exists) |
| `rename_shopping_list` | write | Rename a list, e.g. for a store or a specific order |
| `get_shopping_list` | read | Items grouped by store section; unchecked only by default |
| `add_shopping_list_items` | write | Add free-text items, filed under a given store section or one guessed from the food |
| `update_shopping_list_items` | write | Change an item's text, quantity or store section (e.g. the exact product bought) |
| `add_recipe_to_shopping_list` | write | Add a recipe's ingredients, with optional scaling |
| `add_meal_plan_to_shopping_list` | write | Add every recipe planned between two dates to a list, each once at its total scale |
| `set_shopping_list_items_checked` | write | Check off / un-check items |
| `set_shopping_list_items_skipped` | write | Mark items skipped / not bought, with an optional reason |
| `get_meal_plan` | read | Meal plan for a date range (default: next 7 days), including entries planned for a whole week |
| `add_meal_plan_entry` | write | Put a recipe or free-text meal on a day, or on a whole week with `forWeek`, optionally scaled |
| `update_meal_plan_entry` | write | Move an entry to another day or meal, swap its recipe, change its text or scale, or switch it between a day and its week |
| `reorder_meal_plan_entries` | write | Set the order of the entries on a day or week, like dragging them in Mealie |
| `remove_meal_plan_entry` | delete | Take an entry off the meal plan (the recipe is not touched) |
| `get_meal_plan_calendar_feed` | read | The address of the meal plan's calendar (iCal) feed, optionally for some meal types or with start times, after checking it answers |
| `set_meal_plan_calendar_feed` | write | Turn the calendar feed on or off, or give it a new address so the old one stops working |

Some tools use features of newer Mealie releases and say so when the server is older: a meal's scale, the total-time
filter and the calendar feed need v3.29, week entries and the feed's event length v3.30, cookbook PDFs v3.31, and
reordering, recipe PDFs and importing documents (rather than photos) v3.32. `import_recipe_from_file` also needs an AI
provider set up in Mealie, and the files' content goes to that provider.

The calendar feed is Mealie's own. While it's on, anyone who has its address and can reach Mealie can read the meal plan
without signing in. Calendar apps fetch the feed themselves: one that fetches it on the device works with a Mealie that
is only on a private network such as a tailnet, but one that fetches it from its own servers, such as Google Calendar,
doesn't. Turning the feed on or off needs a household manager's account (Mealie v3.30+).

Shopping list items are never deleted: an item that wasn't bought is marked skipped instead. It is checked off and its
text gets a `[skipped]` tag (or `[skipped: out of stock]`) so the list still records what happened. The only delete tool
is `remove_meal_plan_entry`, and it is annotated destructive so Claude asks before using it. So is
`set_meal_plan_calendar_feed`, since turning the feed off or giving it a new address cuts off the calendars subscribed
to it. Read tools are annotated read-only. The other write tools are non-destructive, except the three marked * above,
which overwrite existing data.
`parse_recipe_ingredients` keeps every original line in `originalText` and leaves anything it isn't confident about
untouched. With `createFoods=false` it links only lines that match a food Mealie already has, instead of creating
variants such as "ground cumin" next to "cumin". `useFoods` links those variants to the food you mean, keyed by the
name the parser read, e.g. `{"ground cumin": "cumin"}`; words the food's name lacks ("ground") go in the note.

Foods on hand are Mealie's own setting, per household. `suggest_recipes` doesn't count them as missing, and Mealie
leaves them off a shopping list when a whole recipe is added (`add_recipe_to_shopping_list`). Mealie's suggestions only
compare ingredient lines linked to a food, so `suggest_recipes` also runs each candidate's other lines through Mealie's
parser, without saving anything, and counts them too.

Parsing is what makes shopping lists useful: structured ingredients carry a food with a store-section label, so a list
groups by aisle and merges duplicates. For example, orange juice and orange zest become "3 oranges" under Produce.

## Configuration

| Variable | Default | Notes |
|---|---|---|
| `MEALIE_BASE_URL` | `http://pi4:9925` | Mealie's address |
| `MEALIE_API_TOKEN` | *(required)* | Create one in Mealie → profile → API Tokens |

Keep the token out of config files. Store it as a user environment variable instead; the server checks the process
environment first, then the user-level variable:

```powershell
[Environment]::SetEnvironmentVariable('MEALIE_API_TOKEN', '<token>', 'User')
```

## Build and run

```powershell
dotnet test
dotnet publish src/MealieMcp -c Release -o publish
```

Add the server to Claude Desktop's config. The easiest way to open the file is **Settings > Developer > Edit Config**.
Use that rather than a path: the classic installer keeps it at `%APPDATA%\Claude\claude_desktop_config.json`, but the
Microsoft Store install keeps it elsewhere (for example `%LOCALAPPDATA%\Claude-Data\<package>\claude_desktop_config.json`).

```json
{
  "mcpServers": {
    "mealie": {
      "command": "C:\\path\\to\\mealie-mcp\\publish\\MealieMcp.exe",
      "env": { "MEALIE_BASE_URL": "http://pi4:9925" }
    }
  }
}
```

Claude Desktop holds its config in memory and writes it back, so quit it fully (including the tray icon) before editing
the file by hand, or the change can be overwritten. Then reopen it.

Point Desktop at the published `.exe`, not `dotnet run`, because build output written to stdout would corrupt the MCP stream. Quit
Claude Desktop before republishing; it holds a lock on the exe while it runs.

## Testing

- `tests/MealieMcp.Tests`: unit tests that run against a fake HTTP handler (no Mealie needed).
- `tests/MealieMcp.Smoke`: end-to-end check. It launches the published exe over stdio the way Claude Desktop does, lists the
  tools, and calls the read-only ones against a real Mealie. Add `--write` to also exercise the write tools on a "Food Lion"
  list. That mode adds two test items and checks them off.
- `--full` calls every tool, the destructive ones included, and checks the results. It only runs against a local
  throwaway Mealie: [docs/UPGRADING.md](docs/UPGRADING.md) shows how to start one (with or without Docker) and how to
  check a new Mealie release. Add `--fake-ai <url>` to test the file imports against `scripts/throwaway-mealie/fake-ai.py`,
  a stand-in AI provider that needs no API key.

```powershell
dotnet run --project tests/MealieMcp.Smoke -- "$PWD\publish\MealieMcp.exe" [--write]
```

## Repo layout

- `src/MealieMcp`: the server (`Mealie/` is the API client, `Tools/` holds the MCP tools)
- `docs/mealie-openapi-v3.32.0.json`: the Mealie API spec the client targets (`v3.28.0` is kept for diffs)
- `docs/COMPATIBILITY.md`, `docs/UPGRADING.md`: what changed in Mealie since v3.28.0, and how to test a new release
- `scripts/`: the OpenAPI diff and helpers that run a throwaway Mealie in WSL for the smoke test
- `HANDOFF.md`: where the current round of work stands
- The Pi that hosts Mealie is set up from a separate homelab repo.
