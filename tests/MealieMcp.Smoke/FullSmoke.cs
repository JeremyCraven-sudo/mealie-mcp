using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

/// <summary>
/// --full: calls every tool, destructive ones included, and checks what comes back. Meant for a THROWAWAY Mealie
/// (see docs/UPGRADING.md): it refuses to run unless MEALIE_BASE_URL is a loopback address and MEALIE_API_TOKEN is
/// set in the process environment, so it can never fall back to the user-level token for the real instance.
/// The instance needs Mealie's seeded foods, units and labels (Data Management > seed); the test creates its own recipe
/// and meal plan fixtures through the API.
/// </summary>
internal static class FullSmoke
{
    public static readonly string[] ExpectedTools =
    [
        "search_recipes", "get_recipe", "import_recipe_from_url", "parse_recipe_ingredients", "set_food_section",
        "list_shopping_lists", "create_shopping_list", "rename_shopping_list", "get_shopping_list",
        "add_shopping_list_items", "update_shopping_list_items", "add_recipe_to_shopping_list",
        "set_shopping_list_items_checked", "set_shopping_list_items_skipped",
        "get_meal_plan", "add_meal_plan_entry", "update_meal_plan_entry", "remove_meal_plan_entry",
    ];

    public static string? CheckEnvironment()
    {
        var baseUrl = Environment.GetEnvironmentVariable("MEALIE_BASE_URL");
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback)
        {
            return $"--full only runs against a local throwaway Mealie; MEALIE_BASE_URL is '{baseUrl}'.";
        }

        return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEALIE_API_TOKEN"))
            ? "--full needs MEALIE_API_TOKEN set in the process environment (the throwaway instance's token)."
            : null;
    }

    public static async Task<int> RunAsync(McpClient client, string? importUrl)
    {
        var s = new Session(client);
        var tools = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet();
        foreach (var name in ExpectedTools)
        {
            s.Check(tools.Contains(name), $"tool {name} is listed");
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        string Day(int offset) => today.AddDays(offset).ToString("yyyy-MM-dd");

        using var api = new Fixtures();
        var version = await api.VersionAsync();
        Console.WriteLine($"\nMealie {version}");
        var recipeName = "MCP Smoke Chili " + Guid.NewGuid().ToString("N")[..6];
        await api.CreateRecipeAsync(recipeName, structuredTimes: version >= new Version(3, 29));

        // ---- Recipes
        var search = await s.Call("search_recipes", new() { ["query"] = recipeName });
        var hit = search?.GetProperty("recipes").EnumerateArray().FirstOrDefault(r => r.Str("name") == recipeName);
        s.Check(hit is { ValueKind: JsonValueKind.Object }, "search_recipes finds the test recipe");
        var slug = hit?.Str("slug") ?? "";
        s.Check(hit?.Str("totalTime") == "1 hour 10 minutes", "search_recipes shows the total time");

        var recipe = await s.Call("get_recipe", new() { ["slug"] = slug });
        s.Check(recipe?.Len("ingredients") == 5, "get_recipe returns 5 ingredients");
        s.Check(recipe?.Len("instructions") == 2, "get_recipe returns 2 steps");
        s.Check(recipe?.Str("totalTime") == "1 hour 10 minutes", "get_recipe shows the total time");
        s.Check(recipe?.Str("prepTime") == "15 minutes", "get_recipe shows the prep time");
        s.Check(recipe?.Str("cookTime") == "55 minutes", "get_recipe shows the cook time");

        await s.CallExpectingError("get_recipe", new() { ["slug"] = "no-such-recipe-mcp-smoke" }, "404");

        var preview = await s.Call("parse_recipe_ingredients", new() { ["slug"] = slug });
        s.Check(preview?.Bool("applied") == false, "parse_recipe_ingredients previews by default");
        s.Check(preview?.Len("lines") == 5, "parse_recipe_ingredients plans all 5 lines");
        var matched = preview?.GetProperty("summary").GetProperty("matched").GetInt32() ?? 0;
        s.Check(matched >= 3, $"parser matches at least 3 seeded foods (matched {matched})");

        var applied = await s.Call("parse_recipe_ingredients", new() { ["slug"] = slug, ["apply"] = true });
        s.Check(applied?.Bool("applied") == true, "parse_recipe_ingredients applies");
        var parsed = await s.Call("get_recipe", new() { ["slug"] = slug });
        s.Check(parsed?.GetProperty("ingredients").EnumerateArray().Any(i => i.GetString()?.Contains("beef") == true) == true,
            "parsed recipe still lists the beef");
        var reparse = await s.Call("parse_recipe_ingredients", new() { ["slug"] = slug });
        s.Check(reparse?.GetProperty("summary").GetProperty("keptAsText").GetInt32() == 5,
            "re-parsing leaves already structured lines alone");

        var sections = await s.Call("set_food_section");
        var sectionNames = sections?.GetProperty("sections").EnumerateArray().Select(e => e.GetString()!).ToList() ?? [];
        s.Check(sectionNames.Contains("Produce"), "set_food_section lists the Produce section");
        var filed = await s.Call("set_food_section", new() { ["section"] = "Produce", ["foods"] = new[] { "ginger root", "no-such-food-xyz" } });
        s.Check(filed?.Len("updated") == 1 && filed?.Len("notFound") == 1, "set_food_section files ginger root and reports the unknown food");

        if (importUrl is not null)
        {
            var imported = await s.Call("import_recipe_from_url", new() { ["url"] = importUrl });
            s.Check(imported?.Bool("imported") == true && imported?.GetProperty("ingredientCount").GetInt32() > 0,
                "import_recipe_from_url imports a real recipe page");
        }

        await s.CallExpectingError("import_recipe_from_url", new() { ["url"] = "ftp://example.com/x" }, "not a valid");

        // ---- Shopping lists
        await s.Call("list_shopping_lists");
        var listName = "MCP Smoke " + Guid.NewGuid().ToString("N")[..6];
        var created = await s.Call("create_shopping_list", new() { ["name"] = listName });
        var listId = created?.Str("id");
        s.Check(created?.Bool("created") == true && listId is not null, "create_shopping_list creates a list");
        var again = await s.Call("create_shopping_list", new() { ["name"] = listName.ToUpperInvariant() });
        s.Check(again?.Bool("created") == false && again?.Str("id") == listId, "create_shopping_list is a no-op for an existing name");
        var renamed = await s.Call("rename_shopping_list", new() { ["listId"] = listId, ["name"] = listName + " renamed" });
        s.Check(renamed?.Bool("renamed") == true, "rename_shopping_list renames");
        var lists = await s.Call("list_shopping_lists");
        s.Check(lists?.EnumerateArray().Any(l => l.Str("name") == listName + " renamed") == true, "renamed list is listed");

        var added = await s.Call("add_shopping_list_items", new()
        {
            ["listId"] = listId,
            ["items"] = new[] { "2 lb ground beef", "1 onion", "paper towels" },
        });
        var addedItems = added?.GetProperty("items").EnumerateArray().ToList() ?? [];
        s.Check(addedItems.Count == 3, "add_shopping_list_items adds 3 items");
        s.Check(addedItems.FirstOrDefault(i => i.Str("text") == "1 onion").Str("section") == "Produce",
            "add_shopping_list_items guesses Produce for the onion");
        s.Check(addedItems.FirstOrDefault(i => i.Str("text") == "paper towels").Str("section") == "Other",
            "add_shopping_list_items files an unknown item under Other");

        var otherSection = sectionNames.FirstOrDefault(n => n is not ("Produce" or "Other")) ?? "Produce";
        await s.Call("add_shopping_list_items", new() { ["listId"] = listId, ["items"] = new[] { "MCP smoke milk" }, ["section"] = otherSection });

        var list = await s.Call("get_shopping_list", new() { ["listId"] = listId });
        var items = Items(list);
        s.Check(items.Count == 4, $"get_shopping_list shows 4 unchecked items (got {items.Count})");
        s.Check(items.Any(i => i.Section == otherSection && i.Text == "MCP smoke milk"), "explicit section is kept");
        string? IdOf(string text) => items.FirstOrDefault(i => i.Text.Contains(text, StringComparison.OrdinalIgnoreCase))?.Id;
        var (beefId, onionId, towelsId) = (IdOf("beef"), IdOf("onion"), IdOf("paper towels"));

        var edited = await s.Call("update_shopping_list_items", new()
        {
            ["listId"] = listId,
            ["edits"] = new object[] { new Dictionary<string, object?> { ["itemId"] = towelsId, ["text"] = "Bounty paper towels", ["quantity"] = 2, ["section"] = otherSection } },
        });
        s.Check(edited?.GetProperty("updated").GetInt32() == 1, "update_shopping_list_items updates one item");
        items = Items(await s.Call("get_shopping_list", new() { ["listId"] = listId }));
        s.Check(items.Any(i => i.Id == towelsId && i.Text.Contains("Bounty paper towels") && i.Section == otherSection),
            "edited item has its new text and section");

        var skipped = await s.Call("set_shopping_list_items_skipped", new() { ["listId"] = listId, ["itemIds"] = new[] { onionId }, ["reason"] = "out of stock" });
        s.Check(skipped?.GetProperty("updated").GetInt32() == 1, "set_shopping_list_items_skipped marks one item");
        items = Items(await s.Call("get_shopping_list", new() { ["listId"] = listId, ["includeChecked"] = true }));
        s.Check(items.Any(i => i.Id == onionId && i.Skipped && i.Checked), "skipped item is checked and flagged");
        await s.Call("set_shopping_list_items_skipped", new() { ["listId"] = listId, ["itemIds"] = new[] { onionId }, ["skipped"] = false });
        items = Items(await s.Call("get_shopping_list", new() { ["listId"] = listId }));
        s.Check(items.Any(i => i.Id == onionId && !i.Skipped), "un-skipped item is back on the list");

        var checkedOff = await s.Call("set_shopping_list_items_checked", new() { ["listId"] = listId, ["itemIds"] = new[] { beefId, "no-such-item" } });
        s.Check(checkedOff?.GetProperty("updated").GetInt32() == 1 && checkedOff?.Len("notFound") == 1, "set_shopping_list_items_checked checks one, reports the unknown ID");
        items = Items(await s.Call("get_shopping_list", new() { ["listId"] = listId }));
        s.Check(items.All(i => i.Id != beefId), "checked item drops off the unchecked view");

        var before = items.Count;
        var fromRecipe = await s.Call("add_recipe_to_shopping_list", new() { ["listId"] = listId, ["recipeSlug"] = slug, ["scale"] = 2 });
        s.Check(fromRecipe?.Bool("added") == true, "add_recipe_to_shopping_list adds the recipe");
        items = Items(await s.Call("get_shopping_list", new() { ["listId"] = listId }));
        s.Check(items.Count > before, $"recipe ingredients are on the list ({before} -> {items.Count} items)");
        s.Check(items.Any(i => i.Text.Contains("4") && i.Text.Contains("beef", StringComparison.OrdinalIgnoreCase)),
            "a double batch asks for 4 lb of beef");

        // ---- Meal plan
        var dinner = await s.Call("add_meal_plan_entry", new() { ["date"] = Day(1), ["entryType"] = "dinner", ["recipeSlug"] = slug });
        var leftovers = await s.Call("add_meal_plan_entry", new() { ["date"] = Day(2), ["entryType"] = "lunch", ["title"] = "Leftovers" });
        var dinnerId = dinner?.GetProperty("id").GetInt32() ?? -1;
        var leftoversId = leftovers?.GetProperty("id").GetInt32() ?? -1;
        s.Check(dinnerId > 0 && leftoversId > 0, "add_meal_plan_entry adds a recipe entry and a text entry");

        var plan = await s.Call("get_meal_plan", new() { ["startDate"] = Day(0), ["endDate"] = Day(6) });
        var planned = plan?.EnumerateArray().ToList() ?? [];
        s.Check(planned.Any(e => e.GetProperty("id").GetInt32() == dinnerId && e.Str("recipe") == recipeName), "get_meal_plan shows the recipe entry");
        s.Check(planned.Any(e => e.GetProperty("id").GetInt32() == leftoversId && e.Str("title") == "Leftovers"), "get_meal_plan shows the text entry");

        var moved = await s.Call("update_meal_plan_entry", new() { ["entryId"] = dinnerId, ["date"] = Day(3), ["entryType"] = "lunch" });
        s.Check(moved?.Str("date") == Day(3) && moved?.Str("entryType") == "lunch", "update_meal_plan_entry moves the entry");
        var swapped = await s.Call("update_meal_plan_entry", new() { ["entryId"] = leftoversId, ["recipeSlug"] = slug });
        s.Check(swapped?.Str("recipe") == recipeName, "update_meal_plan_entry puts a recipe on a text entry");
        var cleared = await s.Call("update_meal_plan_entry", new() { ["entryId"] = leftoversId, ["clearRecipe"] = true, ["title"] = "Leftovers again" });
        s.Check(cleared?.Str("recipe") is null && cleared?.Str("title") == "Leftovers again", "update_meal_plan_entry clears the recipe");
        await s.CallExpectingError("update_meal_plan_entry", new() { ["entryId"] = leftoversId, ["clearRecipe"] = true, ["title"] = " " }, "needs a title");

        var toRemove = new List<int> { dinnerId, leftoversId };

        if (version >= new Version(3, 32))
        {
            // Entries on one day keep the order set in Mealie (v3.32 stores a position per entry).
            var first = await s.Call("add_meal_plan_entry", new() { ["date"] = Day(5), ["entryType"] = "dinner", ["title"] = "Order A" });
            var second = await s.Call("add_meal_plan_entry", new() { ["date"] = Day(5), ["entryType"] = "dinner", ["title"] = "Order B" });
            var (a, b) = (first?.GetProperty("id").GetInt32() ?? -1, second?.GetProperty("id").GetInt32() ?? -1);
            toRemove.AddRange([a, b]);
            await api.ReorderAsync(today.AddDays(5), b, a);
            plan = await s.Call("get_meal_plan", new() { ["startDate"] = Day(5), ["endDate"] = Day(5) });
            var order = plan?.EnumerateArray().Select(e => e.GetProperty("id").GetInt32()).ToList() ?? [];
            s.Check(order.IndexOf(b) >= 0 && order.IndexOf(b) < order.IndexOf(a), "get_meal_plan keeps the order set in Mealie");
        }

        if (version >= new Version(3, 30))
        {
            // Week entries are made in Mealie's planner; the tools must see them and be able to move them to a day.
            var weekId = await api.CreateWeekEntryAsync(today, "Some night this week");
            toRemove.Add(weekId);
            plan = await s.Call("get_meal_plan", new() { ["startDate"] = Day(0), ["endDate"] = Day(6) });
            var week = plan?.EnumerateArray().FirstOrDefault(e => e.GetProperty("id").GetInt32() == weekId);
            s.Check(week?.Bool("forWeek") == true && week?.Str("endDate") == Day(6), "get_meal_plan shows week entries");
            var pinned = await s.Call("update_meal_plan_entry", new() { ["entryId"] = weekId, ["date"] = Day(2) });
            s.Check(pinned?.Str("date") == Day(2) && pinned?.Bool("forWeek") is null, "update_meal_plan_entry plans a week entry for a day");
        }

        foreach (var id in toRemove)
        {
            var removed = await s.Call("remove_meal_plan_entry", new() { ["entryId"] = id });
            s.Check(removed?.Bool("removed") == true, $"remove_meal_plan_entry removes entry {id}");
        }

        plan = await s.Call("get_meal_plan", new() { ["startDate"] = Day(0), ["endDate"] = Day(6) });
        s.Check(plan?.EnumerateArray().All(e => !toRemove.Contains(e.GetProperty("id").GetInt32())) == true, "removed entries are gone");

        return s.Finish();
    }

    /// <summary>Direct API calls that set up data the MCP tools can't create (or can't create on every version).</summary>
    private sealed class Fixtures : IDisposable
    {
        private readonly HttpClient _http = new()
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("MEALIE_BASE_URL")!.TrimEnd('/') + "/"),
        };

        public Fixtures() =>
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", Environment.GetEnvironmentVariable("MEALIE_API_TOKEN"));

        public async Task<Version> VersionAsync()
        {
            var about = await _http.GetFromJsonAsync<JsonObject>("api/app/about");
            return Version.Parse(about!["version"]!.GetValue<string>().TrimStart('v').Split('-')[0]);
        }

        /// <summary>A recipe with free-text ingredients. Times are text before v3.29, structured seconds after.</summary>
        public async Task<string> CreateRecipeAsync(string name, bool structuredTimes)
        {
            var created = await _http.PostAsJsonAsync("api/recipes", new { name });
            created.EnsureSuccessStatusCode();
            var slug = (await created.Content.ReadFromJsonAsync<string>())!;
            var body = new JsonObject
            {
                ["description"] = "Throwaway recipe for the MCP smoke test.",
                ["recipeYield"] = "4 servings",
                ["recipeServings"] = 4,
                ["recipeIngredient"] = new JsonArray(
                    new[] { "2 lb ground beef", "1 large onion, diced", "3 cloves garlic", "2 cans kidney beans", "salt to taste" }
                        .Select(line => (JsonNode)new JsonObject { ["note"] = line, ["quantity"] = 0, ["originalText"] = line })
                        .ToArray()),
                ["recipeInstructions"] = new JsonArray(
                    new JsonObject { ["text"] = "Brown the beef with the onion and garlic." },
                    new JsonObject { ["text"] = "Add the beans and simmer for 45 minutes." }),
            };
            if (structuredTimes)
            {
                (body["totalTimeSeconds"], body["prepTimeSeconds"], body["performTimeSeconds"]) = (4200, 900, 3300);
            }
            else
            {
                (body["totalTime"], body["prepTime"], body["performTime"]) = ("1 hour 10 minutes", "15 minutes", "55 minutes");
            }

            (await _http.PatchAsJsonAsync($"api/recipes/{slug}", body)).EnsureSuccessStatusCode();
            return slug;
        }

        public async Task<int> CreateWeekEntryAsync(DateOnly start, string title)
        {
            var response = await _http.PostAsJsonAsync("api/households/mealplans", new
            {
                date = start.ToString("yyyy-MM-dd"),
                endDate = start.AddDays(6).ToString("yyyy-MM-dd"),
                entryType = "dinner",
                title,
            });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<int>();
        }

        /// <summary>Puts <paramref name="first"/> at the top of the day. Mealie wants every entry of the day listed.</summary>
        public async Task ReorderAsync(DateOnly day, params int[] first)
        {
            var date = day.ToString("yyyy-MM-dd");
            var page = await _http.GetFromJsonAsync<JsonObject>($"api/households/mealplans?start_date={date}&end_date={date}&perPage=200");
            var others = page!["items"]!.AsArray()
                .Where(e => e!["date"]!.GetValue<string>() == date && e["endDate"] is null)
                .Select(e => e!["id"]!.GetValue<int>())
                .Except(first);
            var response = await _http.PutAsJsonAsync("api/households/mealplans/reorder",
                new[] { new { date, entryIds = first.Concat(others).ToArray() } });
            response.EnsureSuccessStatusCode();
        }

        public void Dispose() => _http.Dispose();
    }

    private sealed record Item(string Id, string Text, string Section, bool Checked, bool Skipped);

    private static List<Item> Items(JsonElement? list) =>
        list?.GetProperty("sections").EnumerateArray()
            .SelectMany(sec => sec.GetProperty("items").EnumerateArray().Select(i => new Item(
                i.Str("id")!, i.Str("text") ?? "", sec.Str("section")!,
                i.TryGetProperty("checked", out var c) && c.GetBoolean(),
                i.TryGetProperty("skipped", out var k) && k.GetBoolean())))
            .ToList() ?? [];

    private static string? Str(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : null;

    private static int Len(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.GetArrayLength() : -1;

    private sealed class Session(McpClient client)
    {
        private int _failures;
        private int _checks;

        public async Task<JsonElement?> Call(string name, Dictionary<string, object?>? args = null)
        {
            var (text, isError) = await Invoke(name, args);
            Console.WriteLine($"\n{name}{(isError ? " (ERROR)" : "")}: {Shorten(text)}");
            if (isError)
            {
                Check(false, $"{name} succeeds");
                return null;
            }

            return JsonDocument.Parse(text).RootElement.Clone();
        }

        public async Task CallExpectingError(string name, Dictionary<string, object?> args, string expected)
        {
            var (text, isError) = await Invoke(name, args);
            Console.WriteLine($"\n{name} (expecting an error): {Shorten(text)}");
            Check(isError && text.Contains(expected, StringComparison.OrdinalIgnoreCase), $"{name} reports an error mentioning '{expected}'");
        }

        public void Check(bool ok, string what)
        {
            _checks++;
            if (!ok)
            {
                _failures++;
            }

            Console.WriteLine($"  {(ok ? "PASS" : "FAIL")} {what}");
        }

        public int Finish()
        {
            Console.WriteLine(_failures == 0 ? $"\nFULL SMOKE OK ({_checks} checks)" : $"\nFULL SMOKE FAILED ({_failures} of {_checks} checks)");
            return _failures == 0 ? 0 : 1;
        }

        private async Task<(string Text, bool IsError)> Invoke(string name, Dictionary<string, object?>? args)
        {
            var result = await client.CallToolAsync(name, args);
            return (string.Join("", result.Content.OfType<TextContentBlock>().Select(c => c.Text)), result.IsError == true);
        }

        private static string Shorten(string text) => text.Length > 600 ? text[..600] + "…" : text;
    }
}
