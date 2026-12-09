using System.ComponentModel;
using MealieMcp.Mealie;
using ModelContextProtocol.Server;
using static MealieMcp.Tools.ToolHelpers;

namespace MealieMcp.Tools;

[McpServerToolType]
public static class RecipeTools
{
    [McpServerTool(Name = "search_recipes", Title = "Search recipes", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Searches recipes in Mealie by name, description, or ingredient text. Returns slugs to use with get_recipe.")]
    public static Task<string> SearchRecipes(
        MealieClient mealie,
        [Description("Text to search for. Leave empty to list all recipes.")] string? query = null,
        [Description("1-based page number.")] int page = 1,
        [Description("Results per page (max 50).")] int perPage = 20,
        CancellationToken ct = default) => Run(async () =>
    {
        var result = await mealie.SearchRecipesAsync(query, Math.Max(1, page), Math.Clamp(perPage, 1, 50), ct);
        return ToJson(new
        {
            result.Total,
            page = result.PageNumber,
            result.TotalPages,
            recipes = result.Items.Select(r => new
            {
                r.Slug,
                r.Name,
                description = Truncate(r.Description, 160),
                totalTime = r.TotalTimeDisplay,
                r.RecipeYield,
                tags = r.Tags?.Select(t => t.Name),
            }),
        });
    });

    [McpServerTool(Name = "get_recipe", Title = "Get recipe", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets a recipe's ingredients and instructions by its slug.")]
    public static Task<string> GetRecipe(
        MealieClient mealie,
        [Description("Recipe slug, as returned by search_recipes.")] string slug,
        CancellationToken ct = default) => Run(async () =>
    {
        var r = await mealie.GetRecipeAsync(slug, ct);
        return ToJson(new
        {
            r.Id,
            r.Slug,
            r.Name,
            r.Description,
            servings = r.RecipeServings,
            r.RecipeYield,
            totalTime = r.TotalTimeDisplay,
            prepTime = r.PrepTimeDisplay,
            cookTime = r.CookTimeDisplay,
            sourceUrl = r.OrgUrl,
            tags = r.Tags?.Select(t => t.Name),
            ingredients = r.RecipeIngredient?.Select(i =>
                string.IsNullOrWhiteSpace(i.Display) ? i.Note ?? i.OriginalText : i.Display),
            instructions = r.RecipeInstructions?.Select(s =>
                (string.IsNullOrWhiteSpace(s.Title) ? s.Text : $"{s.Title}: {s.Text}") +
                (s.DurationSeconds is > 0 ? $" ({RecipeTimes.Format(s.DurationSeconds.Value)})" : "")),
        });
    });

    [McpServerTool(Name = "import_recipe_from_url", Title = "Import recipe from URL", Destructive = false, OpenWorld = true)]
    [Description("Imports a recipe into Mealie by scraping a recipe web page. Returns the new recipe's slug, " +
                 "and a warning if the page had no recipe data (the empty recipe must then be deleted in Mealie).")]
    public static Task<string> ImportRecipeFromUrl(
        MealieClient mealie,
        [Description("Full URL of the recipe page.")] string url,
        [Description("Also import the page's keywords as tags. Off by default: many sites put the same site-wide keywords on every page.")]
        bool includeTags = false,
        CancellationToken ct = default) => Run(async () =>
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new MealieApiException($"'{url}' is not a valid http(s) URL.");
        }

        var slug = await mealie.ImportRecipeFromUrlAsync(uri.ToString(), includeTags, ct);
        var recipe = await mealie.GetRecipeAsync(slug, ct);
        var ingredientCount = recipe.RecipeIngredient?.Count(i => !IsPlaceholder(i.Display ?? i.Note)) ?? 0;
        var stepCount = recipe.RecipeInstructions?.Count(s => !IsPlaceholder(s.Text)) ?? 0;

        if (ingredientCount == 0 && stepCount == 0)
        {
            return ToJson(new
            {
                imported = false,
                slug,
                recipe.Name,
                warning = "Mealie found no recipe on this page (it may not be a recipe page, or the site blocks scraping). " +
                          "An empty recipe was created; delete it in Mealie.",
            });
        }

        return ToJson(new { imported = true, slug, recipe.Name, ingredientCount, stepCount });
    });

    [McpServerTool(Name = "parse_recipe_ingredients", Title = "Parse recipe ingredients", Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Turns a recipe's free-text ingredient lines into structured ingredients (quantity, unit, food) so " +
                 "shopping lists group items by store section and merge duplicates. Previews by default; pass " +
                 "apply=true to save. Lines matching a known food are converted; confident new foods are created " +
                 "unless createFoods=false; anything uncertain is left as text. useFoods links names the parser reads " +
                 "differently to foods Mealie already has. The original line is always kept.")]
    public static Task<string> ParseRecipeIngredients(
        MealieClient mealie,
        [Description("Recipe slug from search_recipes.")] string slug,
        [Description("Save the result to the recipe. Leave false to preview first.")] bool apply = false,
        [Description("Create foods Mealie doesn't have yet. Pass false to link only lines that match an existing " +
                     "food and leave the rest as text, e.g. when the new foods are variants of existing ones " +
                     "(\"ground cumin\" when Mealie has cumin).")] bool createFoods = true,
        [Description("Existing foods to link lines to, keyed by the food name the parser gives the line (a preview " +
                     "line's food), e.g. {\"ground cumin\": \"cumin\", \"pepper\": \"black pepper\"}. For names that " +
                     "mean a food Mealie already has; words the food's name lacks (\"ground\") go in the note. Lines " +
                     "read with under 0.5 confidence stay as text.")]
        Dictionary<string, string>? useFoods = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var recipe = await mealie.GetRecipeJsonAsync(slug, ct);
        var plan = await IngredientParsing.PlanAsync(mealie, recipe, ct);
        if (useFoods is { Count: > 0 })
        {
            plan = await IngredientParsing.WithFoodsAsync(mealie, plan, useFoods, ct);
        }

        if (!createFoods)
        {
            plan = IngredientParsing.WithoutNewFoods(plan);
        }
        var toChange = plan.Count(p => p.Outcome != ParseOutcome.KeptAsText);

        if (apply && toChange > 0)
        {
            await IngredientParsing.ApplyAsync(mealie, slug, recipe, plan, ct);
        }

        return ToJson(new
        {
            slug,
            applied = apply && toChange > 0,
            summary = new
            {
                matched = plan.Count(p => p.Outcome == ParseOutcome.Matched),
                newFoods = plan.Count(p => p.Outcome == ParseOutcome.NewFood),
                keptAsText = plan.Count(p => p.Outcome == ParseOutcome.KeptAsText),
            },
            lines = plan.Select(p => new
            {
                p.Original,
                outcome = p.Outcome.ToString(),
                p.Quantity,
                p.Unit,
                p.Food,
                section = p.Section ?? (p.Outcome == ParseOutcome.NewFood ? "(none until labeled in Mealie)" : null),
                p.Note,
                p.Confidence,
            }),
        });
    });

    [McpServerTool(Name = "set_food_section", Title = "Set store section for foods", Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Files foods under a store section (Mealie label), e.g. ginger -> Produce, so shopping lists group " +
                 "them correctly. Call with no foods to list the available sections.")]
    public static Task<string> SetFoodSection(
        MealieClient mealie,
        [Description("Store section name, e.g. \"Produce\". Must be an existing section.")] string? section = null,
        [Description("Exact food names to file under the section.")] string[]? foods = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var labels = await mealie.GetLabelsAsync(ct);
        if (foods is not { Length: > 0 } || string.IsNullOrWhiteSpace(section))
        {
            return ToJson(new { sections = labels.Select(l => l.Name) });
        }

        var label = labels.FirstOrDefault(l => string.Equals(l.Name, section.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new MealieApiException(
                        $"No section named '{section}'. Available: {string.Join(", ", labels.Select(l => l.Name))}.");

        var updated = new List<string>();
        var notFound = new List<string>();
        foreach (var name in foods.Select(f => f.Trim()).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var match = (await mealie.SearchFoodsAsync(name, ct))
                .FirstOrDefault(f => IngredientParsing.SameFood(f["name"]?.GetValue<string>(), name));
            if (match?["id"]?.GetValue<string>() is { } id)
            {
                await mealie.SetFoodLabelAsync(id, label.Id, ct);
                updated.Add(match["name"]!.GetValue<string>());
            }
            else
            {
                notFound.Add(name);
            }
        }

        return ToJson(new { section = label.Name, updated, notFound });
    });

    [McpServerTool(Name = "set_food_on_hand", Title = "Mark foods on hand", Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Marks foods the household always keeps, like salt and spices, as on hand, or clears them. " +
                 "suggest_recipes doesn't count foods on hand as missing, and Mealie leaves them off a shopping list " +
                 "when a whole recipe is added. Name the foods, or give a store section (e.g. \"Spices\") to change " +
                 "every food in it. Call with neither to list the foods on hand.")]
    public static Task<string> SetFoodOnHand(
        MealieClient mealie,
        [Description("Exact food names, e.g. [\"kosher salt\", \"cumin\"].")] string[]? foods = null,
        [Description("Store section whose foods all change, e.g. \"Spices\".")] string? section = null,
        [Description("True to mark the foods on hand, false to clear them.")] bool onHand = true,
        CancellationToken ct = default) => Run(async () =>
    {
        var household = await mealie.GetHouseholdSlugAsync(ct);
        var names = (foods ?? []).Select(f => f.Trim()).Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0 && string.IsNullOrWhiteSpace(section))
        {
            var current = await mealie.GetFoodsAsync($"households_with_ingredient_food.slug = \"{household}\"", ct);
            return ToJson(new { onHand = current.Select(f => f["name"]?.GetValue<string>()).OfType<string>() });
        }

        var targets = new List<(string Id, string Name)>();
        if (!string.IsNullOrWhiteSpace(section))
        {
            var labels = await mealie.GetLabelsAsync(ct);
            var label = labels.FirstOrDefault(l => string.Equals(l.Name, section.Trim(), StringComparison.OrdinalIgnoreCase))
                        ?? throw new MealieApiException(
                            $"No section named '{section}'. Available: {string.Join(", ", labels.Select(l => l.Name))}.");
            targets.AddRange((await mealie.GetFoodsAsync($"label_id = \"{label.Id}\"", ct)).Select(IdAndName).OfType<(string, string)>());
        }

        var notFound = new List<string>();
        foreach (var name in names)
        {
            var match = (await mealie.SearchFoodsAsync(name, ct))
                .FirstOrDefault(f => IngredientParsing.SameFood(f["name"]?.GetValue<string>(), name));
            if (match is not null && IdAndName(match) is { } food)
            {
                targets.Add(food);
            }
            else
            {
                notFound.Add(name);
            }
        }

        var changed = new List<string>();
        var unchanged = new List<string>();
        foreach (var (id, name) in targets.DistinctBy(t => t.Id))
        {
            (await mealie.SetFoodOnHandAsync(id, household, onHand, ct) ? changed : unchanged).Add(name);
        }

        return ToJson(new
        {
            onHand,
            changed,
            unchanged = unchanged.Count > 0 ? unchanged : null,
            notFound = notFound.Count > 0 ? notFound : null,
        });

        static (string Id, string Name)? IdAndName(System.Text.Json.Nodes.JsonObject f) =>
            f["id"]?.GetValue<string>() is { } id && f["name"]?.GetValue<string>() is { } name ? (id, name) : null;
    });

    // Mealie fills scrapes that found nothing with these placeholder lines.
    internal static bool IsPlaceholder(string? text) =>
        string.IsNullOrWhiteSpace(text) || text.StartsWith("Could not detect", StringComparison.OrdinalIgnoreCase);
}
