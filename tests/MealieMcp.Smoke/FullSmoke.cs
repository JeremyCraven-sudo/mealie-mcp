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
        "set_food_on_hand",
        "list_shopping_lists", "create_shopping_list", "rename_shopping_list", "get_shopping_list",
        "add_shopping_list_items", "update_shopping_list_items", "add_recipe_to_shopping_list",
        "set_shopping_list_items_checked", "set_shopping_list_items_skipped",
        "get_meal_plan", "add_meal_plan_entry", "update_meal_plan_entry", "remove_meal_plan_entry",
        "find_recipes", "suggest_recipes", "reorder_meal_plan_entries", "add_meal_plan_to_shopping_list",
        "import_recipe_from_file", "export_recipe_pdf", "export_cookbook_pdf",
        "get_meal_plan_calendar_feed", "set_meal_plan_calendar_feed",
    ];

    /// <summary>A 16×16 PNG, for the photo import.</summary>
    private const string TinyPng =
        "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAFklEQVR42mN4cWICSYhhVMOohuGrAQCOvkAf2mZTAQAAAABJRU5ErkJggg==";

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

    /// <param name="fakeAiUrl">
    /// Base URL, as Mealie sees it, of scripts/throwaway-mealie/fake-ai.py. When given, the test points Mealie's AI
    /// provider at it and imports recipes from files; otherwise it only checks the errors.
    /// </param>
    public static async Task<int> RunAsync(McpClient client, string? importUrl, string? fakeAiUrl = null)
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

        // useFoods links a line to a food Mealie already has (here the food another line matched), by the food name
        // the parser gives the line. Preview only.
        var previewLines = preview?.GetProperty("lines").EnumerateArray().ToList() ?? [];
        var target = previewLines.FirstOrDefault(l => l.Str("outcome") == "Matched").Str("food") ?? "none";
        var lineIndex = previewLines.FindIndex(l => l.Str("food") is { } f && f != target && (l.Num("confidence") ?? 0) >= 0.5);
        var lineFood = lineIndex >= 0 ? previewLines[lineIndex].Str("food")! : "none";
        var relinked = await s.Call("parse_recipe_ingredients", new()
        {
            ["slug"] = slug, ["useFoods"] = new Dictionary<string, string> { [lineFood] = target },
        });
        var relinkedLines = relinked?.GetProperty("lines").EnumerateArray().ToList() ?? [];
        s.Check(relinked?.Bool("applied") == false && lineIndex >= 0 && relinkedLines.Count > lineIndex
                && relinkedLines[lineIndex].Str("food") == target && relinkedLines[lineIndex].Str("outcome") == "Matched",
            $"parse_recipe_ingredients useFoods links \"{lineFood}\" to {target} (preview)");
        await s.CallExpectingError("parse_recipe_ingredients",
            new() { ["slug"] = slug, ["useFoods"] = new Dictionary<string, string> { [lineFood] = "no-such-food-xyz" } },
            "no food named");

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

        // ---- Finding recipes (the test recipe's ingredients are parsed by now, so the food filters see them)
        var foods = await api.RecipeFoodsAsync(slug);
        s.Check(foods.Count >= 3, $"the parsed test recipe links foods ({string.Join(", ", foods)})");
        var food = foods.FirstOrDefault(f => f.Equals("garlic", StringComparison.OrdinalIgnoreCase)) ?? foods.LastOrDefault() ?? "garlic";
        bool Finds(JsonElement? result) =>
            result is { } r && r.TryGetProperty("recipes", out var found) && found.EnumerateArray().Any(x => x.Str("slug") == slug);

        var withFood = await s.Call("find_recipes", new() { ["text"] = recipeName, ["withFoods"] = new[] { food }, ["notMadeInDays"] = 7, ["limit"] = 50 });
        s.Check(Finds(withFood), $"find_recipes finds the recipe by a food it uses ({food}) and as not made lately");
        var withoutFood = await s.Call("find_recipes", new() { ["text"] = recipeName, ["withoutFoods"] = new[] { food }, ["limit"] = 50 });
        s.Check(withoutFood is not null && !Finds(withoutFood), $"find_recipes leaves it out when avoiding {food}");

        await api.TagRecipeAsync(slug, "MCP Smoke");
        var tagged = await s.Call("find_recipes", new() { ["tags"] = new[] { "mcp smoke" }, ["sort"] = "newest", ["limit"] = 50 });
        s.Check(Finds(tagged), "find_recipes finds the recipe by tag");
        await s.CallExpectingError("find_recipes", new() { ["tags"] = new[] { "no-such-tag-mcp-smoke" } }, "No tag named");

        var notFavorite = await s.Call("find_recipes", new() { ["text"] = recipeName, ["favoritesOnly"] = true, ["sort"] = "random" });
        s.Check(notFavorite is not null && !Finds(notFavorite), "find_recipes favoritesOnly leaves out a recipe that isn't a favorite (random order)");
        await api.RateAsync(slug, rating: 5, favorite: true);
        var favorite = await s.Call("find_recipes", new() { ["text"] = recipeName, ["favoritesOnly"] = true, ["minRating"] = 4, ["sort"] = "rating" });
        s.Check(Finds(favorite), "find_recipes finds it once it's a 5-star favorite");

        if (version >= new Version(3, 29))
        {
            var quick = await s.Call("find_recipes", new() { ["text"] = recipeName, ["maxTotalMinutes"] = 60, ["sort"] = "quickest" });
            s.Check(quick is not null && !Finds(quick), "find_recipes maxTotalMinutes 60 leaves out the 70-minute recipe");
            var slower = await s.Call("find_recipes", new() { ["text"] = recipeName, ["maxTotalMinutes"] = 75, ["sort"] = "quickest" });
            s.Check(Finds(slower), "find_recipes maxTotalMinutes 75 finds it");
        }
        else
        {
            await s.CallExpectingError("find_recipes", new() { ["maxTotalMinutes"] = 60 }, "v3.29.0");
        }

        // ---- Suggestions and foods on hand (an earlier run that stopped halfway may have left foods on hand)
        await s.Call("set_food_on_hand", new() { ["foods"] = new[] { food, "salt" }, ["onHand"] = false });
        var onHand = foods.Where(f => !f.Equals(food, StringComparison.OrdinalIgnoreCase)).ToArray();
        var suggested = await s.Call("suggest_recipes", new() { ["foods"] = onHand, ["maxMissingFoods"] = 1, ["limit"] = 30 });
        var chili = SmokeChili(suggested);
        s.Check(chili?.Strings("missingFoods") is [var missing] && missing.Equals(food, StringComparison.OrdinalIgnoreCase),
            $"suggest_recipes suggests a smoke chili that only lacks {food}");
        s.Check(chili?.Strings("uses").Count == onHand.Length, $"suggest_recipes says the chili uses {string.Join(", ", onHand)}");

        var marked = await s.Call("set_food_on_hand", new() { ["foods"] = new[] { food, "no-such-food-xyz" } });
        s.Check(marked?.Strings("changed") is [var markedFood] && markedFood.Equals(food, StringComparison.OrdinalIgnoreCase)
                && marked?.Len("notFound") == 1, $"set_food_on_hand marks {food} on hand and reports the unknown food");
        var listed = await s.Call("set_food_on_hand");
        s.Check(listed?.Strings("onHand").Contains(food, StringComparer.OrdinalIgnoreCase) == true, $"set_food_on_hand lists {food}");
        var cookable = await s.Call("suggest_recipes", new() { ["foods"] = onHand, ["maxMissingFoods"] = 0, ["limit"] = 30 });
        s.Check(SmokeChili(cookable)?.Len("missingFoods") == 0, $"suggest_recipes counts {food} as on hand");
        var notOnHand = await s.Call("set_food_on_hand", new() { ["foods"] = new[] { food }, ["onHand"] = false });
        s.Check(notOnHand?.Strings("changed") is [_], $"set_food_on_hand clears {food}");

        var spices = await s.Call("set_food_on_hand", new() { ["section"] = "Spices" });
        var spiceCount = spices?.Len("changed") ?? 0;
        s.Check(spiceCount > 10, $"set_food_on_hand marks the Spices section on hand ({spiceCount} foods)");
        var allSpices = await s.Call("set_food_on_hand");
        s.Check(allSpices?.Len("onHand") == spiceCount, "set_food_on_hand lists them");
        var unspiced = await s.Call("set_food_on_hand", new() { ["section"] = "Spices", ["onHand"] = false });
        s.Check(unspiced?.Len("changed") == spiceCount, "set_food_on_hand clears the Spices section");

        // A recipe with lines Mealie's suggestions don't compare: they aren't linked to a food.
        var unlinkedName = "MCP Smoke Unlinked " + Guid.NewGuid().ToString("N")[..6];
        await api.CreateRecipeWithFoodAsync(unlinkedName, "ground beef", "1 cup shredded cheddar", "salt to taste");
        List<string> Lacking(JsonElement? result) => result?.GetProperty("suggestions").EnumerateArray()
            .FirstOrDefault(x => x.Str("name") == unlinkedName).Strings("missingFoods") ?? [];
        var beef = new Dictionary<string, object?> { ["foods"] = new[] { "ground beef" }, ["maxMissingFoods"] = 5, ["limit"] = 30 };
        var withText = await s.Call("suggest_recipes", beef);
        var lacking = Lacking(withText);
        s.Check(lacking is [var cheese, var salt] && cheese.Contains("cheddar", StringComparison.OrdinalIgnoreCase)
                && salt.Contains("salt", StringComparison.OrdinalIgnoreCase),
            $"suggest_recipes counts unlinked lines as missing ({string.Join(", ", lacking)})");
        s.Check(withText?.Str("note")?.Contains(unlinkedName) == true, "suggest_recipes says which recipes it read as text");
        await s.Call("set_food_on_hand", new() { ["foods"] = new[] { "salt" } });
        lacking = Lacking(await s.Call("suggest_recipes", beef));
        s.Check(lacking is [var onlyCheese] && onlyCheese.Contains("cheddar", StringComparison.OrdinalIgnoreCase),
            $"suggest_recipes reads an unlinked \"salt to taste\" as on hand ({string.Join(", ", lacking)})");
        await s.Call("set_food_on_hand", new() { ["foods"] = new[] { "salt" }, ["onHand"] = false });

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

        if (version >= new Version(3, 29))
        {
            await CheckCalendarFeedAsync(s, api, version, recipeName, today.AddDays(1));
        }
        else
        {
            await s.CallExpectingError("get_meal_plan_calendar_feed", new(), "v3.29.0");
            await s.CallExpectingError("set_meal_plan_calendar_feed", new() { ["on"] = true }, "v3.29.0");
        }

        var moved = await s.Call("update_meal_plan_entry", new() { ["entryId"] = dinnerId, ["date"] = Day(3), ["entryType"] = "lunch" });
        s.Check(moved?.Str("date") == Day(3) && moved?.Str("entryType") == "lunch", "update_meal_plan_entry moves the entry");
        var swapped = await s.Call("update_meal_plan_entry", new() { ["entryId"] = leftoversId, ["recipeSlug"] = slug });
        s.Check(swapped?.Str("recipe") == recipeName, "update_meal_plan_entry puts a recipe on a text entry");
        var cleared = await s.Call("update_meal_plan_entry", new() { ["entryId"] = leftoversId, ["clearRecipe"] = true, ["title"] = "Leftovers again" });
        s.Check(cleared?.Str("recipe") is null && cleared?.Str("title") == "Leftovers again", "update_meal_plan_entry clears the recipe");
        await s.CallExpectingError("update_meal_plan_entry", new() { ["entryId"] = leftoversId, ["clearRecipe"] = true, ["title"] = " " }, "needs a title");

        var toRemove = new List<int> { dinnerId, leftoversId };

        // A second meal of the recipe on day 4, then days 2-4 of the plan onto a new list: the recipe goes on once at the
        // summed scale (v3.29+ stores a scale per entry), and the text entry on day 2 is reported as skipped.
        var expectedScale = 2.0;
        if (version >= new Version(3, 29))
        {
            var scaled = await s.Call("add_meal_plan_entry", new() { ["date"] = Day(4), ["entryType"] = "dinner", ["recipeSlug"] = slug, ["scale"] = 2 });
            var scaledId = scaled?.GetProperty("id").GetInt32() ?? -1;
            toRemove.Add(scaledId);
            s.Check(scaled?.Num("scale") == 2, "add_meal_plan_entry sets a scale");
            var rescaled = await s.Call("update_meal_plan_entry", new() { ["entryId"] = scaledId, ["scale"] = 3 });
            s.Check(rescaled?.Num("scale") == 3, "update_meal_plan_entry changes the scale");
            expectedScale = 4;
        }
        else
        {
            await s.CallExpectingError("add_meal_plan_entry", new() { ["date"] = Day(4), ["recipeSlug"] = slug, ["scale"] = 2 }, "v3.29.0");
            var again2 = await s.Call("add_meal_plan_entry", new() { ["date"] = Day(4), ["entryType"] = "dinner", ["recipeSlug"] = slug });
            toRemove.Add(again2?.GetProperty("id").GetInt32() ?? -1);
        }

        var planList = await s.Call("create_shopping_list", new() { ["name"] = "MCP Smoke plan " + Guid.NewGuid().ToString("N")[..6] });
        var planListId = planList?.Str("id");
        var shopped = await s.Call("add_meal_plan_to_shopping_list", new() { ["listId"] = planListId, ["startDate"] = Day(2), ["endDate"] = Day(4) });
        var shoppedChili = shopped?.GetProperty("recipes").EnumerateArray().FirstOrDefault(r => r.Str("recipe") == recipeName);
        s.Check(shoppedChili?.Num("scale") == expectedScale && shoppedChili?.Len("meals") == 2,
            $"add_meal_plan_to_shopping_list adds the recipe once, at scale {expectedScale}, for its 2 meals");
        s.Check(shopped?.Strings("skipped").Any(t => t.Contains("Leftovers again")) == true,
            "add_meal_plan_to_shopping_list reports the text entry as skipped");
        var planItems = Items(await s.Call("get_shopping_list", new() { ["listId"] = planListId }));
        var pounds = $"{2 * expectedScale:0.##}";
        s.Check(planItems.Any(i => i.Text.Contains(pounds) && i.Text.Contains("beef", StringComparison.OrdinalIgnoreCase)),
            $"the list asks for {pounds} lb of beef ({string.Join("; ", planItems.Select(i => i.Text))})");

        if (version >= new Version(3, 32))
        {
            // Entries on one day keep the order set in Mealie (v3.32 stores a position per entry), and the tool sets it.
            var first = await s.Call("add_meal_plan_entry", new() { ["date"] = Day(5), ["entryType"] = "dinner", ["title"] = "Order A" });
            var second = await s.Call("add_meal_plan_entry", new() { ["date"] = Day(5), ["entryType"] = "dinner", ["title"] = "Order B" });
            var (a, b) = (first?.GetProperty("id").GetInt32() ?? -1, second?.GetProperty("id").GetInt32() ?? -1);
            toRemove.AddRange([a, b]);
            await api.ReorderAsync(today.AddDays(5), b, a);
            var order = Ids(await s.Call("get_meal_plan", new() { ["startDate"] = Day(5), ["endDate"] = Day(5) }));
            s.Check(order.IndexOf(b) >= 0 && order.IndexOf(b) < order.IndexOf(a), "get_meal_plan keeps the order set in Mealie");

            var reordered = await s.Call("reorder_meal_plan_entries", new() { ["entryIds"] = new[] { a } });
            s.Check(reordered?.Bool("reordered") == true, "reorder_meal_plan_entries reorders");
            order = Ids(await s.Call("get_meal_plan", new() { ["startDate"] = Day(5), ["endDate"] = Day(5) }));
            s.Check(order.IndexOf(a) >= 0 && order.IndexOf(a) < order.IndexOf(b), "reorder_meal_plan_entries puts the given entry first");
            await s.CallExpectingError("reorder_meal_plan_entries", new() { ["entryIds"] = new[] { a, dinnerId } }, "aren't planned for");
        }
        else
        {
            await s.CallExpectingError("reorder_meal_plan_entries", new() { ["entryIds"] = new[] { dinnerId } }, "v3.32.0");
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

            // And the tools make week entries themselves, starting on the household's first day of the week.
            var weekly = await s.Call("add_meal_plan_entry", new() { ["date"] = Day(1), ["entryType"] = "dinner", ["title"] = "MCP smoke week", ["forWeek"] = true });
            var weeklyId = weekly?.GetProperty("id").GetInt32() ?? -1;
            toRemove.Add(weeklyId);
            var weekStart = DateOnly.TryParseExact(weekly?.Str("date"), "yyyy-MM-dd", out var start) ? start : DateOnly.MinValue;
            s.Check(weekly?.Bool("forWeek") == true && weekStart >= today.AddDays(-5) && weekStart <= today.AddDays(1)
                    && weekly?.Str("endDate") == weekStart.AddDays(6).ToString("yyyy-MM-dd"),
                $"add_meal_plan_entry plans a meal for the week ({weekly?.Str("date")} to {weekly?.Str("endDate")})");
            var unpinned = await s.Call("update_meal_plan_entry", new() { ["entryId"] = weekId, ["forWeek"] = true });
            s.Check(unpinned?.Bool("forWeek") == true && unpinned?.Str("endDate") is not null, "update_meal_plan_entry turns a day entry into a week entry");

            // Mealie orders a week's entries apart from its days' entries (v3.32).
            if (version >= new Version(3, 32) && unpinned?.Str("date") is { } sameWeek && sameWeek == weekly?.Str("date"))
            {
                List<int> WeekOrder(JsonElement? p) =>
                    p?.EnumerateArray().Where(e => e.Bool("forWeek") == true).Select(e => e.GetProperty("id").GetInt32()).ToList() ?? [];

                await s.Call("reorder_meal_plan_entries", new() { ["entryIds"] = new[] { weekId, weeklyId } });
                var weekOrder = WeekOrder(await s.Call("get_meal_plan", new() { ["startDate"] = sameWeek, ["endDate"] = sameWeek }));
                var firstPass = weekOrder.IndexOf(weekId) >= 0 && weekOrder.IndexOf(weekId) < weekOrder.IndexOf(weeklyId);
                var reorderedWeek = await s.Call("reorder_meal_plan_entries", new() { ["entryIds"] = new[] { weeklyId } });
                weekOrder = WeekOrder(await s.Call("get_meal_plan", new() { ["startDate"] = sameWeek, ["endDate"] = sameWeek }));
                s.Check(firstPass && reorderedWeek?.Bool("forWeek") == true
                        && weekOrder.IndexOf(weeklyId) >= 0 && weekOrder.IndexOf(weeklyId) < weekOrder.IndexOf(weekId),
                    $"reorder_meal_plan_entries orders the entries planned for a week ({string.Join(", ", weekOrder)})");
            }
        }
        else
        {
            await s.CallExpectingError("add_meal_plan_entry", new() { ["date"] = Day(1), ["title"] = "MCP smoke week", ["forWeek"] = true }, "v3.30.0");
        }

        foreach (var id in toRemove)
        {
            var removed = await s.Call("remove_meal_plan_entry", new() { ["entryId"] = id });
            s.Check(removed?.Bool("removed") == true, $"remove_meal_plan_entry removes entry {id}");
        }

        plan = await s.Call("get_meal_plan", new() { ["startDate"] = Day(0), ["endDate"] = Day(6) });
        s.Check(plan?.EnumerateArray().All(e => !toRemove.Contains(e.GetProperty("id").GetInt32())) == true, "removed entries are gone");

        // ---- Files
        var folder = Directory.CreateTempSubdirectory("mcp-smoke-").FullName;
        try
        {
            await CheckFilesAsync(s, api, version, slug, folder, fakeAiUrl);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        return s.Finish();
    }

    /// <summary>
    /// The calendar feed, read the way a calendar app reads it (no sign-in): on with Mealie's defaults (all-day events,
    /// text entries included), then dinner only at a time in this PC's zone, then a new address, then off. The dinner
    /// entry with the recipe is planned on <paramref name="dinnerDay"/> and a "Leftovers" lunch the day after.
    /// </summary>
    private static async Task CheckCalendarFeedAsync(Session s, Fixtures api, Version version, string recipeName, DateOnly dinnerDay)
    {
        await s.Call("set_meal_plan_calendar_feed", new() { ["on"] = false });   // an earlier run may have left it on
        var off = await s.Call("get_meal_plan_calendar_feed");
        s.Check(off?.Bool("on") == false && off?.Str("url") is null, "get_meal_plan_calendar_feed says the feed is off");

        var turnedOn = await s.Call("set_meal_plan_calendar_feed", new() { ["on"] = true });
        var unchanged = await s.Call("set_meal_plan_calendar_feed", new() { ["on"] = true });
        s.Check(turnedOn?.Bool("changed") == true && unchanged?.Bool("changed") == false,
            "set_meal_plan_calendar_feed turns the feed on, and leaves it alone once it's on");

        var plain = await s.Call("get_meal_plan_calendar_feed");
        var url = plain?.Str("url");
        var (status, feed) = url is null ? (0, "") : await api.GetFeedAsync(url);
        s.Check(status == 200 && feed.StartsWith("BEGIN:VCALENDAR") && feed.Contains("Dinner: " + recipeName)
                && feed.Contains("Lunch: Leftovers") && feed.Contains($"DTSTART;VALUE=DATE:{dinnerDay:yyyyMMdd}")
                && plain?.Num("events") > 0,
            "the feed's address works without signing in and lists both meals as all-day events");

        // Both meal types, but text entries left out, so the "Leftovers" lunch goes; dinner at a time.
        var options = new Dictionary<string, object?>
        {
            ["mealTypes"] = new[] { "dinner", "lunch" },
            ["times"] = new Dictionary<string, string> { ["dinner"] = "6:30 PM" },
            ["includeNotes"] = false,
        };
        if (version >= new Version(3, 30))
        {
            options["durationMinutes"] = 90;
        }

        var timed = await s.Call("get_meal_plan_calendar_feed", options);
        var start = TimeZoneInfo.ConvertTimeToUtc(dinnerDay.ToDateTime(new TimeOnly(18, 30)), TimeZoneInfo.Local);
        var end = start.AddMinutes(version >= new Version(3, 30) ? 90 : 60);
        var (timedStatus, timedFeed) = timed?.Str("url") is { } timedUrl ? await api.GetFeedAsync(timedUrl) : (0, "");
        s.Check(timedStatus == 200 && timedFeed.Contains("Dinner: " + recipeName) && !timedFeed.Contains("Leftovers")
                && timedFeed.Contains($"DTSTART:{start:yyyyMMdd'T'HHmmss'Z'}") && timedFeed.Contains($"DTEND:{end:yyyyMMdd'T'HHmmss'Z'}"),
            $"get_meal_plan_calendar_feed options give dinner at 6:30 PM {timed?.Str("timeZone")} and leave out the text entry");

        var lunches = await s.Call("get_meal_plan_calendar_feed", new() { ["mealTypes"] = new[] { "lunch" } });
        var (lunchStatus, lunchFeed) = lunches?.Str("url") is { } lunchUrl ? await api.GetFeedAsync(lunchUrl) : (0, "");
        s.Check(lunchStatus == 200 && lunchFeed.Contains("Lunch: Leftovers") && !lunchFeed.Contains(recipeName),
            "get_meal_plan_calendar_feed mealTypes leaves out the other meal types");

        var elsewhere = await s.Call("get_meal_plan_calendar_feed", new() { ["address"] = "https://mealie.example.test:8443/g/home" });
        s.Check(elsewhere?.Str("url")?.StartsWith("https://mealie.example.test:8443/api/households/mealplans/ical/") == true
                && elsewhere?.Num("events") > 0,
            "get_meal_plan_calendar_feed gives the address calendar apps should use, and checks the feed on this PC's");

        var renewed = await s.Call("set_meal_plan_calendar_feed", new() { ["on"] = true, ["newAddress"] = true });
        var newUrl = (await s.Call("get_meal_plan_calendar_feed"))?.Str("url");
        s.Check(renewed?.Bool("oldAddressStopped") == true && newUrl is not null && newUrl != url
                && (await api.GetFeedAsync(url ?? newUrl)).Status == 404 && (await api.GetFeedAsync(newUrl)).Status == 200,
            "set_meal_plan_calendar_feed newAddress replaces the address, and the old one stops working");

        var turnedOff = await s.Call("set_meal_plan_calendar_feed", new() { ["on"] = false });
        s.Check(turnedOff?.Bool("changed") == true && newUrl is not null && (await api.GetFeedAsync(newUrl)).Status == 404
                && (await s.Call("get_meal_plan_calendar_feed"))?.Bool("on") == false,
            "set_meal_plan_calendar_feed turns the feed off, and its address stops working");
        await s.CallExpectingError("set_meal_plan_calendar_feed", new() { ["on"] = false, ["newAddress"] = true }, "goes with on=true");
    }

    private static async Task CheckFilesAsync(Session s, Fixtures api, Version version, string slug, string folder, string? fakeAiUrl)
    {
        if (version >= new Version(3, 32))
        {
            var pdf = await s.Call("export_recipe_pdf", new() { ["slug"] = slug, ["folder"] = folder });
            var copy = await s.Call("export_recipe_pdf", new() { ["slug"] = slug, ["folder"] = folder, ["includeImages"] = false });
            var (path, copyPath) = (pdf?.Str("path"), copy?.Str("path"));
            s.Check(path is not null && File.Exists(path) && File.ReadAllBytes(path).AsSpan().StartsWith("%PDF-"u8),
                "export_recipe_pdf saves a PDF");
            s.Check(copyPath is not null && copyPath != path && Path.GetFileName(copyPath).Contains("(2)") && File.Exists(path),
                "export_recipe_pdf saves a second copy beside the first, never over it");

            // A cookbook holding just the test recipe, made through the API and deleted afterwards.
            var cookbookName = "MCP Smoke Cookbook " + Guid.NewGuid().ToString("N")[..6];
            var cookbookId = await api.CreateCookbookAsync(cookbookName, $"slug = \"{slug}\"");
            try
            {
                var book = await s.Call("export_cookbook_pdf", new() { ["cookbook"] = cookbookName.ToUpperInvariant(), ["folder"] = folder });
                var bookPath = book?.Str("path");
                s.Check(bookPath is not null && File.Exists(bookPath) && File.ReadAllBytes(bookPath).AsSpan().StartsWith("%PDF-"u8)
                        && book?.Num("recipeCount") == 1,
                    "export_cookbook_pdf saves a PDF of a cookbook, found by name, holding its 1 recipe");
                await s.CallExpectingError("export_cookbook_pdf", new() { ["cookbook"] = "No Such Cookbook", ["folder"] = folder }, cookbookName);
            }
            finally
            {
                await api.DeleteCookbookAsync(cookbookId);
            }
        }
        else
        {
            await s.CallExpectingError("export_recipe_pdf", new() { ["slug"] = slug, ["folder"] = folder }, "v3.32.0");
            await s.CallExpectingError("export_cookbook_pdf", new() { ["cookbook"] = "Dinners", ["folder"] = folder }, "v3.31.0");
        }

        await s.CallExpectingError("import_recipe_from_file", new() { ["paths"] = new[] { Path.Combine(folder, "missing.pdf") } }, "no file");

        // A PDF with a text layer and a text file make one recipe; the fake AI reads the Title/Ingredient/Step lines.
        var title = "MCP Smoke PDF Lasagna " + Guid.NewGuid().ToString("N")[..6];
        var pdfPath = Path.Combine(folder, "Grandma’s lasagna – card.pdf");
        await File.WriteAllBytesAsync(pdfPath, TextPdf(
            $"Title: {title}", "Ingredient: 12 lasagna noodles", "Ingredient: 1 lb ricotta",
            "Step: Layer the noodles and ricotta.", "Step: Bake for 45 minutes."));
        var notesPath = Path.Combine(folder, "lasagna notes.txt");
        await File.WriteAllTextAsync(notesPath, "Ingredient: 2 cups marinara\n");
        var photoPath = Path.Combine(folder, "recipe card.png");
        await File.WriteAllBytesAsync(photoPath, Convert.FromBase64String(TinyPng));

        if (fakeAiUrl is null)
        {
            if (await api.AiEnabledAsync())
            {
                Console.WriteLine("\nimport_recipe_from_file: not run; Mealie has an AI provider and no --fake-ai was given.");
                return;
            }

            await s.CallExpectingError("import_recipe_from_file", new() { ["paths"] = new[] { notesPath } },
                version >= new Version(3, 32) ? "no AI provider" : "v3.32.0");
            return;
        }

        await api.UseFakeAiAsync(fakeAiUrl);
        var photo = await s.Call("import_recipe_from_file", new() { ["paths"] = new[] { photoPath } });
        s.Check(photo?.Str("name")?.StartsWith("MCP Smoke Photo Card", StringComparison.Ordinal) == true
                && photo?.Num("ingredientCount") == 2 && photo?.Num("stepCount") == 1,
            "import_recipe_from_file imports a photo through Mealie's AI");

        if (version >= new Version(3, 32))
        {
            var doc = await s.Call("import_recipe_from_file", new() { ["paths"] = new[] { pdfPath, notesPath } });
            s.Check(doc?.Str("name") == title && doc?.Num("ingredientCount") == 3 && doc?.Num("stepCount") == 2,
                "import_recipe_from_file makes one recipe from a PDF and a text file");
            var lines = (await s.Call("get_recipe", new() { ["slug"] = doc?.Str("slug") ?? "" }))?.Strings("ingredients") ?? [];
            s.Check(lines.Any(l => l.Contains("ricotta")) && lines.Any(l => l.Contains("marinara")),
                "the imported recipe has the ingredients of both files");
        }
        else
        {
            await s.CallExpectingError("import_recipe_from_file", new() { ["paths"] = new[] { pdfPath } }, "v3.32.0");
        }
    }

    /// <summary>A one-page PDF with the lines as real text, so Mealie can read it without OCR.</summary>
    private static byte[] TextPdf(params string[] lines)
    {
        var text = new System.Text.StringBuilder("BT /F1 12 Tf 16 TL 72 720 Td\n");
        foreach (var line in lines)
        {
            text.Append('(').Append(line.Replace(@"\", @"\\").Replace("(", @"\(").Replace(")", @"\)")).Append(") Tj T*\n");
        }

        text.Append("ET");
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {text.Length} >>\nstream\n{text}\nendstream",
        ];

        var pdf = new System.Text.StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append($"{offset:D10} 00000 n \n");
        }

        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return System.Text.Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private static List<int> Ids(JsonElement? plan) =>
        plan?.EnumerateArray().Select(e => e.GetProperty("id").GetInt32()).ToList() ?? [];

    private static JsonElement? SmokeChili(JsonElement? suggested) =>
        suggested?.GetProperty("suggestions").EnumerateArray()
            .FirstOrDefault(x => x.Str("name")?.StartsWith("MCP Smoke Chili", StringComparison.Ordinal) == true);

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

        /// <summary>A recipe whose first ingredient is linked to a seeded food and whose other lines are free text.</summary>
        public async Task CreateRecipeWithFoodAsync(string name, string foodName, params string[] lines)
        {
            var created = await _http.PostAsJsonAsync("api/recipes", new { name });
            created.EnsureSuccessStatusCode();
            var slug = (await created.Content.ReadFromJsonAsync<string>())!;
            var foods = await _http.GetFromJsonAsync<JsonObject>($"api/foods?search={Uri.EscapeDataString(foodName)}&perPage=50");
            var food = foods!["items"]!.AsArray().OfType<JsonObject>()
                .First(f => string.Equals(f["name"]?.GetValue<string>(), foodName, StringComparison.OrdinalIgnoreCase));
            var ingredients = new JsonArray(new JsonObject
            {
                ["quantity"] = 1,
                ["food"] = new JsonObject { ["id"] = food["id"]!.GetValue<string>(), ["name"] = food["name"]!.GetValue<string>() },
                ["note"] = "",
            });
            foreach (var line in lines)
            {
                ingredients.Add(new JsonObject { ["note"] = line, ["quantity"] = 0, ["originalText"] = line });
            }

            (await _http.PatchAsJsonAsync($"api/recipes/{slug}", new JsonObject { ["recipeIngredient"] = ingredients }))
                .EnsureSuccessStatusCode();
        }

        /// <summary>A cookbook of the recipes the Mealie query filter matches. Returns its id.</summary>
        public async Task<string> CreateCookbookAsync(string name, string queryFilter)
        {
            var response = await _http.PostAsJsonAsync("api/households/cookbooks", new { name, queryFilterString = queryFilter });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        }

        public async Task DeleteCookbookAsync(string id) =>
            (await _http.DeleteAsync($"api/households/cookbooks/{id}")).EnsureSuccessStatusCode();

        /// <summary>Reads a calendar feed the way a calendar app does, without signing in. Folded lines are unfolded.</summary>
        public async Task<(int Status, string Text)> GetFeedAsync(string url)
        {
            using var anonymous = new HttpClient();
            using var response = await anonymous.GetAsync(url);
            return ((int)response.StatusCode, (await response.Content.ReadAsStringAsync()).Replace("\r\n ", ""));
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

        /// <summary>Names of the foods the recipe's parsed ingredients link to.</summary>
        public async Task<List<string>> RecipeFoodsAsync(string slug)
        {
            var recipe = await _http.GetFromJsonAsync<JsonObject>($"api/recipes/{slug}");
            return recipe!["recipeIngredient"]!.AsArray()
                .Select(i => i?["food"]?["name"]?.GetValue<string>())
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async Task TagRecipeAsync(string slug, string tagName)
        {
            var tags = await _http.GetFromJsonAsync<JsonObject>("api/organizers/tags?page=1&perPage=-1");
            var tag = tags!["items"]!.AsArray().OfType<JsonObject>().FirstOrDefault(t => t["name"]?.GetValue<string>() == tagName);
            if (tag is null)
            {
                var created = await _http.PostAsJsonAsync("api/organizers/tags", new { name = tagName });
                created.EnsureSuccessStatusCode();
                tag = (await created.Content.ReadFromJsonAsync<JsonObject>())!;
            }

            var body = new JsonObject
            {
                ["tags"] = new JsonArray(new JsonObject
                {
                    ["id"] = tag["id"]!.GetValue<string>(),
                    ["name"] = tag["name"]!.GetValue<string>(),
                    ["slug"] = tag["slug"]!.GetValue<string>(),
                }),
            };
            (await _http.PatchAsJsonAsync($"api/recipes/{slug}", body)).EnsureSuccessStatusCode();
        }

        /// <summary>Rates the recipe as the token's user, which also sets whether it's a favorite.</summary>
        public async Task RateAsync(string slug, int rating, bool favorite)
        {
            var me = await _http.GetFromJsonAsync<JsonObject>("api/users/self");
            var response = await _http.PostAsJsonAsync($"api/users/{me!["id"]!.GetValue<string>()}/ratings/{slug}",
                new { rating, isFavorite = favorite });
            response.EnsureSuccessStatusCode();
        }

        public async Task<bool> AiEnabledAsync()
        {
            var settings = await _http.GetFromJsonAsync<JsonObject>("api/groups/ai-providers/settings");
            return settings?["aiEnabled"]?.GetValue<bool>() == true;
        }

        /// <summary>Adds a provider at <paramref name="baseUrl"/> and makes it Mealie's text and image provider.</summary>
        public async Task UseFakeAiAsync(string baseUrl)
        {
            var created = await _http.PostAsJsonAsync("api/groups/ai-providers/providers", new
            {
                name = "MCP smoke fake AI " + Guid.NewGuid().ToString("N")[..6],
                baseUrl,
                apiKey = "not-a-real-key",
                model = "fake",
                timeout = 60,
            });
            created.EnsureSuccessStatusCode();
            var id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
            var settings = await _http.PutAsJsonAsync("api/groups/ai-providers/settings",
                new { defaultProviderId = id, audioProviderId = (string?)null, imageProviderId = id });
            settings.EnsureSuccessStatusCode();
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

    private static double? Num(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static List<string> Strings(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];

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
