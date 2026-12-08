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
    [Description("Suggests recipes to make with the foods at hand, fewest missing ingredients first, e.g. \"what can I " +
                 "make with chicken, rice and broccoli?\". Foods marked on hand in Mealie count too. Each suggestion lists " +
                 "the foods and tools still missing, and substitutions Mealie knows. A food name matches every Mealie " +
                 "food containing those words. Only parsed ingredients are compared (see parse_recipe_ingredients).")]
    public static Task<string> SuggestRecipes(
        MealieClient mealie,
        [Description("Foods at hand, e.g. [\"chicken\", \"rice\", \"broccoli\"].")] string[] foods,
        [Description("Most missing foods a suggestion may need, up to 20. Staples like salt and oil count as missing " +
                     "unless they're marked on hand in Mealie.")] int maxMissingFoods = 5,
        [Description("How many suggestions, up to 30.")] int limit = 10,
        CancellationToken ct = default) => Run(async () =>
    {
        var foodIds = new List<string>();
        var foodsMatched = new Dictionary<string, IReadOnlyList<string>>();
        var notInMealie = new List<string>();
        foreach (var name in Clean(foods))
        {
            var matches = await MatchFoodsAsync(mealie, name, ct);
            if (matches.Count == 0)
            {
                notInMealie.Add(name);
                continue;
            }

            foodsMatched[name] = matches.Select(f => f.Name).ToList();
            foodIds.AddRange(matches.Select(f => f.Id));
        }

        if (foodIds.Count == 0)
        {
            throw new MealieApiException("None of those foods are in Mealie, so nothing can be matched.");
        }

        // Tools rarely get tracked in Mealie, so they don't limit suggestions; missing ones are reported instead.
        var allowedMissing = Math.Clamp(maxMissingFoods, 0, 20);
        var items = await mealie.SuggestRecipesAsync(
            foodIds.Distinct().ToList(), [], Math.Clamp(limit, 1, 30), allowedMissing,
            maxMissingTools: 20, includeOnHand: true, ct);

        return ToJson(new
        {
            note = items.Count > 0 ? null : NothingSuggested(allowedMissing),
            suggestions = items.OfType<JsonObject>().Select(item => new
            {
                slug = Str(item["recipe"], "slug"),
                name = Str(item["recipe"], "name"),
                totalTime = RecipeTimes.Display(
                    item["recipe"]?["totalTimeSeconds"] is JsonValue secs && secs.TryGetValue<int>(out var s) ? s : null,
                    Str(item["recipe"], "totalTime")),
                missingFoods = Names(item["missingFoods"]),
                substitutions = item["substitutedFoods"]?.AsArray().OfType<JsonObject>()
                    .Select(s => $"{Str(s["substituteFood"], "name")} for {Str(s["food"], "name")}").ToList() is { Count: > 0 } subs
                    ? subs : null,
                missingTools = Names(item["missingTools"]) is { Count: > 0 } toolsNeeded ? toolsNeeded : null,
            }),
            foodsMatched,
            notInMealie = notInMealie.Count > 0 ? notInMealie : null,
        });
    });

    /// <summary>
    /// Why suggest_recipes came back empty. Real recipes list staples (salt, oil, spices) that Mealie counts as
    /// missing unless they're marked on hand, so a small limit often finds nothing.
    /// </summary>
    internal static string NothingSuggested(int allowedMissing)
    {
        var none = allowedMissing == 0
            ? "No recipe can be made with just these foods."
            : $"No recipe is missing {allowedMissing} or fewer foods.";
        return allowedMissing < 20
            ? $"{none} Mealie counts staples like salt, oil and spices as missing unless they're marked on hand in " +
              "Mealie, so try a higher maxMissingFoods (up to 20)."
            : $"{none} Only parsed ingredients are compared; see parse_recipe_ingredients.";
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
