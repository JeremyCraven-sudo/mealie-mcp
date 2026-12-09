using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MealieMcp.Mealie;
using ModelContextProtocol.Server;
using static MealieMcp.Tools.ToolHelpers;

namespace MealieMcp.Tools;

[McpServerToolType]
public static class RecipeDiscoveryTools
{
    private static readonly Dictionary<string, (string OrderBy, string Direction)> Sorts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["name"] = ("name", "asc"),
        ["random"] = ("random", "asc"),
        ["rating"] = ("rating", "desc"),
        ["newest"] = ("created_at", "desc"),
        ["quickest"] = ("total_time_seconds", "asc"),
        ["lastMade"] = ("last_made", "asc"),
    };

    [McpServerTool(Name = "find_recipes", Title = "Find recipes", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds recipes by filters: tags, categories, tools, foods they use or avoid, total time, rating, " +
                 "favorites, or not made lately, e.g. \"a dinner under 30 minutes without mushrooms that we haven't had " +
                 "in two weeks\". Every filter given must match. A food name matches every Mealie food containing those " +
                 "words (\"chicken\" also matches \"chicken breast\" and \"chicken broth\"); foodsMatched shows which. " +
                 "Food filters only see parsed ingredients (see parse_recipe_ingredients). For a plain text search, " +
                 "search_recipes is enough.")]
    public static Task<string> FindRecipes(
        MealieClient mealie,
        [Description("Text to look for in names, descriptions and ingredients.")] string? text = null,
        [Description("Tag names; recipes must have all of them.")] string[]? tags = null,
        [Description("Category names, e.g. [\"Dinner\"]; recipes must be in all of them.")] string[]? categories = null,
        [Description("Tool names, e.g. [\"Instant Pot\"]; recipes must use all of them.")] string[]? tools = null,
        [Description("Foods the recipe must use, e.g. [\"chicken\", \"rice\"].")] string[]? withFoods = null,
        [Description("Foods the recipe must not use, e.g. for an allergy: [\"peanut\"].")] string[]? withoutFoods = null,
        [Description("Longest total time in minutes (Mealie v3.29+). Recipes with no time are left out.")] int? maxTotalMinutes = null,
        [Description("Lowest rating, 1 to 5.")] double? minRating = null,
        [Description("Only the token user's favorites.")] bool favoritesOnly = false,
        [Description("Only recipes not made in this many days; recipes never made count.")] int? notMadeInDays = null,
        [Description("Order: name (default), random, rating, newest, quickest, or lastMade (longest ago first).")] string sort = "name",
        [Description("How many recipes to return, up to 50.")] int limit = 20,
        CancellationToken ct = default) => Run(async () =>
    {
        if (!Sorts.TryGetValue(sort.Trim(), out var order))
        {
            throw new MealieApiException($"sort must be one of: {string.Join(", ", Sorts.Keys)}.");
        }

        var filters = new List<string>();
        await AddOrganizerFilterAsync(mealie, filters, "tags", "tags.id", "tag", tags, ct);
        await AddOrganizerFilterAsync(mealie, filters, "categories", "recipe_category.id", "category", categories, ct);
        await AddOrganizerFilterAsync(mealie, filters, "tools", "tools.id", "tool", tools, ct);

        var foodsMatched = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var name in Clean(withFoods))
        {
            var foods = await MatchFoodsAsync(mealie, name, ct);
            if (foods.Count == 0)
            {
                throw new MealieApiException($"No food in Mealie matches '{name}', so no recipe can use it.");
            }

            foodsMatched[name] = foods.Select(f => f.Name).ToList();
            filters.Add($"recipe_ingredient.food.id IN {IdList(foods.Select(f => f.Id))}");
        }

        var avoided = new List<string>();
        var notInMealie = new List<string>();
        foreach (var name in Clean(withoutFoods))
        {
            var foods = await MatchFoodsAsync(mealie, name, ct);
            if (foods.Count == 0)
            {
                notInMealie.Add(name);
                continue;
            }

            foodsMatched[name] = foods.Select(f => f.Name).ToList();
            avoided.AddRange(foods.Select(f => f.Id));
        }

        if (avoided.Count > 0)
        {
            filters.Add($"recipe_ingredient.food.id NOT IN {IdList(avoided.Distinct())}");
        }

        if (maxTotalMinutes is not null || order.OrderBy == "total_time_seconds")
        {
            await mealie.RequireVersionAsync(3, 29, "Filtering or sorting by total time", ct);
        }

        if (maxTotalMinutes is { } minutes)
        {
            filters.Add($"total_time_seconds <= {Math.Max(0, minutes) * 60}");
        }

        if (minRating is { } rating)
        {
            filters.Add($"rating >= {rating.ToString(CultureInfo.InvariantCulture)}");
        }

        if (favoritesOnly)
        {
            filters.Add($"favorited_by.id = \"{await mealie.GetCurrentUserIdAsync(ct)}\"");
        }

        if (notMadeInDays is { } days)
        {
            var cutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-Math.Max(0, days));
            filters.Add($"(last_made IS NULL OR last_made < \"{cutoff:yyyy-MM-dd}\")");
        }

        var result = await mealie.QueryRecipesAsync(
            text, filters.Count == 0 ? null : string.Join(" AND ", filters), order.OrderBy, order.Direction,
            page: 1, perPage: Math.Clamp(limit, 1, 50), ct);

        return ToJson(new
        {
            result.Total,
            recipes = result.Items.Select(r => new
            {
                r.Slug,
                r.Name,
                description = Truncate(r.Description, 120),
                totalTime = r.TotalTimeDisplay,
                rating = r.Rating is > 0 ? r.Rating : null,
                tags = r.Tags is { Count: > 0 } t ? t.Select(x => x.Name) : null,
            }),
            foodsMatched = foodsMatched.Count > 0 ? foodsMatched : null,
            notInMealie = notInMealie.Count > 0 ? notInMealie : null,
        });
    });

    [McpServerTool(Name = "suggest_recipes", Title = "Suggest recipes from what's on hand", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Suggests recipes to make with the foods at hand, e.g. \"what can I make with chicken, rice and " +
                 "broccoli?\". Recipes that use more of those foods come first, then those missing the fewest " +
                 "ingredients. Foods marked on hand in Mealie (see set_food_on_hand) don't count as missing. Each " +
                 "suggestion lists which of the foods it uses, every ingredient still missing, substitutions Mealie " +
                 "knows, and missing tools. A food covers kinds of it (\"chicken\": chicken breast, rotisserie " +
                 "chicken) but not things made from it (chicken broth). A recipe needs at least one ingredient " +
                 "linked to a food to be suggested (see parse_recipe_ingredients).")]
    public static Task<string> SuggestRecipes(
        MealieClient mealie,
        [Description("Foods at hand, e.g. [\"chicken\", \"rice\", \"broccoli\"].")] string[] foods,
        [Description("Most missing ingredients a suggestion may need, up to 20. Staples like salt and oil count as " +
                     "missing unless they're marked on hand in Mealie.")] int maxMissingFoods = 5,
        [Description("How many suggestions, up to 30.")] int limit = 10,
        CancellationToken ct = default) => Run(async () =>
    {
        var names = Clean(foods);
        var mine = new Dictionary<string, string>();
        // Which of the foods asked about each matching Mealie food is ("chicken" for chicken thigh).
        var askedFor = new Dictionary<string, List<string>>();
        var foodsMatched = new Dictionary<string, IReadOnlyList<string>>();
        var notInMealie = new List<string>();
        foreach (var name in names)
        {
            var matches = (await MatchFoodsAsync(mealie, name, ct)).Where(f => !IsMadeFrom(f.Name, name)).ToList();
            if (matches.Count == 0)
            {
                notInMealie.Add(name);
                continue;
            }

            foodsMatched[name] = matches.Select(f => f.Name).ToList();
            foreach (var (id, food) in matches)
            {
                mine.TryAdd(id, food);
                if (!askedFor.TryGetValue(id, out var asked))
                {
                    askedFor[id] = asked = [];
                }

                AddOnce(asked, name);
            }
        }

        if (mine.Count == 0)
        {
            throw new MealieApiException("None of those foods are in Mealie, so nothing can be matched.");
        }

        // Mealie only compares ingredient lines linked to a food and skips the rest, so its counts can be too low:
        // it is asked for extra candidates with room to spare, and their unlinked lines are counted here.
        // Tools rarely get tracked in Mealie, so they don't limit suggestions; missing ones are reported instead.
        var allowedMissing = Math.Clamp(maxMissingFoods, 0, 20);
        var wanted = Math.Clamp(limit, 1, 30);
        var candidates = (await mealie.SuggestRecipesAsync(
                mine.Keys.ToList(), [], Math.Min(wanted * 3, 60), allowedMissing + 10,
                maxMissingTools: 20, includeOnHand: true, ct))
            .OfType<JsonObject>()
            .Where(item => Str(item["recipe"], "slug") is not null)
            .ToList();
        var recipes = await GetRecipesAsync(mealie, candidates.Select(item => Str(item["recipe"], "slug")!), ct);
        var lines = await ReadUnlinkedLinesAsync(mealie, recipes.Values.SelectMany(UnlinkedLines), mine, askedFor, names, ct);

        var suggestions = candidates
            .Select((item, order) =>
            {
                var recipe = recipes[Str(item["recipe"], "slug")!];
                var uses = new List<string>();
                var usesAsked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var food in LinkedFoods(recipe).Where(f => mine.ContainsKey(f.Id)))
                {
                    AddOnce(uses, food.Name);
                    usesAsked.UnionWith(askedFor[food.Id]);
                }

                var missing = Names(item["missingFoods"]);
                var unlinked = UnlinkedLines(recipe).ToList();
                foreach (var line in unlinked.Select(text => lines[text]))
                {
                    switch (line.Kind)
                    {
                        case LineKind.Uses:
                            AddOnce(uses, line.Name);
                            usesAsked.UnionWith(line.AskedFor);
                            break;
                        case LineKind.Missing:
                            AddOnce(missing, line.Name);
                            break;
                    }
                }

                return (item, order, uses, usesAsked: usesAsked.Count, missing, readAsText: unlinked.Count > 0);
            })
            .Where(s => s.missing.Count <= allowedMissing)
            // Recipes using more of the foods asked about come first, so "chicken, rice, onion, garlic" puts chicken
            // and rice ahead of a pulled pork that shares only the onion and garlic, even if it misses fewer foods.
            .OrderByDescending(s => s.usesAsked).ThenBy(s => s.missing.Count).ThenByDescending(s => s.uses.Count)
            .ThenBy(s => s.order)
            .Take(wanted)
            .ToList();

        var readAsText = suggestions.Where(s => s.readAsText).Select(s => Str(s.item["recipe"], "name")).OfType<string>().ToList();
        return ToJson(new
        {
            note = suggestions.Count == 0 ? NothingSuggested(allowedMissing)
                : readAsText.Count > 0 ? "Some ingredient lines aren't linked to a food in Mealie, so they were read from " +
                                         $"their text ({string.Join(", ", readAsText)}); parse_recipe_ingredients links them."
                : null,
            suggestions = suggestions.Select(s => new
            {
                slug = Str(s.item["recipe"], "slug"),
                name = Str(s.item["recipe"], "name"),
                totalTime = RecipeTimes.Display(
                    s.item["recipe"]?["totalTimeSeconds"] is JsonValue secs && secs.TryGetValue<int>(out var seconds) ? seconds : null,
                    Str(s.item["recipe"], "totalTime")),
                uses = s.uses.Count > 0 ? s.uses : null,
                missingFoods = s.missing,
                substitutions = s.item["substitutedFoods"]?.AsArray().OfType<JsonObject>()
                    .Select(sub => $"{Str(sub["substituteFood"], "name")} for {Str(sub["food"], "name")}").ToList() is { Count: > 0 } subs
                    ? subs : null,
                missingTools = Names(s.item["missingTools"]) is { Count: > 0 } toolsNeeded ? toolsNeeded : null,
            }),
            foodsMatched,
            notInMealie = notInMealie.Count > 0 ? notInMealie : null,
        });
    });

    /// <summary>
    /// Why suggest_recipes came back empty. Real recipes list staples (salt, oil, spices) that count as missing unless
    /// they're marked on hand, so a small limit often finds nothing.
    /// </summary>
    internal static string NothingSuggested(int allowedMissing)
    {
        var none = allowedMissing == 0
            ? "No recipe can be made with just these foods."
            : $"No recipe is missing {allowedMissing} or fewer foods.";
        return allowedMissing < 20
            ? $"{none} Staples like salt, oil and spices count as missing unless they're marked on hand in Mealie " +
              "(set_food_on_hand), so try a higher maxMissingFoods (up to 20)."
            : $"{none} A recipe needs at least one ingredient linked to a food to be suggested; see parse_recipe_ingredients.";
    }

    /// <summary>
    /// Words that, after a food's name, make something made from that food rather than a kind of it: having chicken,
    /// onions or rice doesn't mean having chicken broth, onion powder or rice vinegar.
    /// </summary>
    private static readonly string[] MadeFromWords =
    [
        "base", "bouillon", "bread", "broth", "butter", "cake", "cheese", "chip", "cracker", "cream", "dressing",
        "extract", "flake", "flour", "glaze", "gravy", "jam", "jelly", "jerky", "ketchup", "meal", "milk", "mix",
        "noodle", "nugget", "oil", "paper", "paste", "pasta", "pie", "powder", "puree", "salt", "sauce", "sausage",
        "seasoning", "seed", "soup", "spice", "spread", "starch", "stock", "syrup", "vinegar", "water", "wine",
    ];

    /// <summary>
    /// Whether <paramref name="foodName"/> is made from <paramref name="query"/> rather than a kind of it: a word like
    /// "broth" or "powder" comes after the query's last word ("chicken broth", "red pepper flakes") or before an "of"
    /// leading to it ("cream of chicken"), while "chicken breast", "red onion" and "leg of lamb" are kinds of chicken,
    /// onion and lamb.
    /// </summary>
    internal static bool IsMadeFrom(string foodName, string query)
    {
        var have = Words(foodName);
        var wanted = Words(query);
        var first = have.FindIndex(IsQueryWord);
        if (first < 0)
        {
            return false;
        }

        var of = have.LastIndexOf("of", first);
        return have.Skip(have.FindLastIndex(IsQueryWord) + 1).Any(IsMadeFromWord)
               || (of > 0 && have.Take(of).Any(IsMadeFromWord));

        bool IsQueryWord(string word) => wanted.Any(w => IngredientParsing.SameFood(word, w));
        static bool IsMadeFromWord(string word) => MadeFromWords.Any(m => IngredientParsing.SameFood(word, m));
    }

    private enum LineKind
    {
        /// <summary>The line is one of the foods at hand.</summary>
        Uses,
        /// <summary>The line's food is marked on hand in Mealie.</summary>
        OnHand,
        Missing,
    }

    /// <param name="AskedFor">For a line that uses one of the foods at hand, which of the foods asked about it is.</param>
    private sealed record Line(LineKind Kind, string Name, IReadOnlyList<string> AskedFor);

    /// <summary>
    /// What each ingredient line without a food means for the foods at hand. Mealie's parser, which saves nothing,
    /// finds each line's food: one of the foods at hand is used, a food on hand is covered, and anything else is
    /// missing. If the parser fails, each line's text is compared with the foods at hand instead.
    /// </summary>
    private static async Task<Dictionary<string, Line>> ReadUnlinkedLinesAsync(
        MealieClient mealie, IEnumerable<string> lines, IReadOnlyDictionary<string, string> mine,
        IReadOnlyDictionary<string, List<string>> askedFor, IReadOnlyList<string> names, CancellationToken ct)
    {
        var texts = lines.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Dictionary<string, Line>(StringComparer.OrdinalIgnoreCase);
        if (texts.Count == 0)
        {
            return result;
        }

        JsonArray? parsed = null;
        string? household = null;
        try
        {
            parsed = await mealie.ParseIngredientsAsync(texts.Select(IngredientParsing.WithoutPrices).ToList(), ct);
            household = await mealie.GetHouseholdSlugAsync(ct);
        }
        catch (MealieApiException)
        {
            // Compare the text instead.
        }

        for (var i = 0; i < texts.Count; i++)
        {
            var parse = parsed is not null && i < parsed.Count ? parsed[i] as JsonObject : null;
            var confident = parse?["confidence"]?["average"]?.GetValue<double>() >= IngredientParsing.MinimumConfidence;
            var food = confident ? parse!["ingredient"]?["food"] as JsonObject : null;
            var foodName = Str(food, "name");
            var said = foodName ?? texts[i];
            result[texts[i]] =
                Str(food, "id") is { } id && mine.TryGetValue(id, out var myFood)
                    ? new Line(LineKind.Uses, myFood, askedFor[id])
                : names.FirstOrDefault(n => ContainsWords(said, n) && !IsMadeFrom(said, n)) is { } name
                    ? new Line(LineKind.Uses, foodName ?? name, [name])
                : household is not null && food?["householdsWithIngredientFood"] is JsonArray households
                                        && households.Any(h => h?.GetValue<string>() == household)
                    ? new Line(LineKind.OnHand, said, [])
                : new Line(LineKind.Missing, foodName ?? Truncate(texts[i], 60)!, []);
        }

        return result;
    }

    /// <summary>Ingredient lines with no food, which Mealie's suggestions skip, leaving out section headings and sub-recipes.</summary>
    private static IEnumerable<string> UnlinkedLines(JsonObject recipe) =>
        (recipe["recipeIngredient"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(ing => Str(ing["food"], "id") is null && ing["referencedRecipe"] is not JsonObject)
            .Select(ing => new[] { "originalText", "note", "display" }
                .Select(key => Str(ing, key)?.Trim()).FirstOrDefault(text => !string.IsNullOrEmpty(text)))
            .OfType<string>()
            .Where(text => !text.EndsWith(':') && !RecipeTools.IsPlaceholder(text));

    private static IEnumerable<(string Id, string Name)> LinkedFoods(JsonObject recipe) =>
        (recipe["recipeIngredient"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(ing => (Id: Str(ing["food"], "id"), Name: Str(ing["food"], "name")))
            .Where(f => f.Id is not null && f.Name is not null)
            .Select(f => (f.Id!, f.Name!));

    /// <summary>The recipes' full JSON by slug, fetched a few at a time.</summary>
    private static async Task<Dictionary<string, JsonObject>> GetRecipesAsync(
        MealieClient mealie, IEnumerable<string> slugs, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(4);
        var recipes = await Task.WhenAll(slugs.Distinct().Select(async slug =>
        {
            await gate.WaitAsync(ct);
            try
            {
                return (Slug: slug, Recipe: await mealie.GetRecipeJsonAsync(slug, ct));
            }
            finally
            {
                gate.Release();
            }
        }));
        return recipes.ToDictionary(r => r.Slug, r => r.Recipe);
    }

    private static void AddOnce(List<string> names, string name)
    {
        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            names.Add(name);
        }
    }

    /// <summary>
    /// Mealie foods whose names contain every word of <paramref name="name"/> (singular or plural), so "chicken"
    /// finds "chicken breast" and "pepper" finds "black pepper" but "egg" doesn't find "eggplant".
    /// </summary>
    internal static async Task<IReadOnlyList<(string Id, string Name)>> MatchFoodsAsync(
        MealieClient mealie, string name, CancellationToken ct) =>
        (await mealie.SearchFoodsAsync(name, ct, perPage: 100))
            .Select(f => (Id: Str(f, "id"), Name: Str(f, "name")))
            .Where(f => f.Id is not null && f.Name is not null && ContainsWords(f.Name, name))
            .Select(f => (f.Id!, f.Name!))
            .ToList();

    internal static bool ContainsWords(string foodName, string query)
    {
        var have = Words(foodName);
        return Words(query) is { Count: > 0 } wanted && wanted.All(w => have.Any(h => IngredientParsing.SameFood(h, w)));
    }

    private static List<string> Words(string text) =>
        Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0).ToList();

    private static async Task AddOrganizerFilterAsync(
        MealieClient mealie, List<string> filters, string kind, string field, string noun, string[]? names, CancellationToken ct)
    {
        var wanted = Clean(names);
        if (wanted.Count == 0)
        {
            return;
        }

        var all = await mealie.GetOrganizersAsync(kind, ct);
        var ids = new List<string>();
        foreach (var name in wanted)
        {
            var match = all.FirstOrDefault(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)
                                                || string.Equals(o.Slug, name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new MealieApiException(all.Count == 0
                            ? $"There are no {kind} in Mealie, so no {noun} named '{name}'."
                            : $"No {noun} named '{name}'. {char.ToUpperInvariant(kind[0])}{kind[1..]}: " +
                              string.Join(", ", all.Select(o => o.Name).Take(60)) + (all.Count > 60 ? ", …" : "") + ".");
            ids.Add(match.Id);
        }

        filters.Add($"{field} CONTAINS ALL {IdList(ids)}");
    }

    private static List<string> Clean(string[]? values) =>
        (values ?? []).Select(v => v.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string IdList(IEnumerable<string> ids) => "[" + string.Join(", ", ids.Select(id => $"\"{id}\"")) + "]";

    private static string? Str(JsonNode? node, string key) => node?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static List<string> Names(JsonNode? array) =>
        array?.AsArray().Select(n => Str(n, "name")).OfType<string>().ToList() ?? [];
}
