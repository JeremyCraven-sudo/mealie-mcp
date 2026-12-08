using System.ComponentModel;
using System.Globalization;
using MealieMcp.Mealie;
using ModelContextProtocol.Server;
using static MealieMcp.Tools.ToolHelpers;

namespace MealieMcp.Tools;

[McpServerToolType]
public static class MealPlanTools
{
    public static readonly string[] EntryTypes = ["breakfast", "lunch", "dinner", "side", "snack", "drink", "dessert"];

    [McpServerTool(Name = "get_meal_plan", Title = "Get meal plan", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets meal plan entries between two dates (inclusive). Defaults to the next 7 days. " +
                 "Each entry's id is what update_meal_plan_entry and remove_meal_plan_entry take. Entries planned for a " +
                 "whole week rather than a day come back with forWeek=true and the week's endDate. scale is the servings " +
                 "multiplier set on the entry (e.g. 2 for a double batch), shown only when it isn't 1.")]
    public static Task<string> GetMealPlan(
        MealieClient mealie,
        [Description("Start date, yyyy-MM-dd. Defaults to today.")] string? startDate = null,
        [Description("End date, yyyy-MM-dd. Defaults to 6 days after the start date.")] string? endDate = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var (start, end) = ParseRange(startDate, endDate);
        var entries = await mealie.GetMealPlanAsync(start, end, ct);
        return ToJson(entries.Select(e => new
        {
            e.Id,
            date = e.Date.ToString("yyyy-MM-dd"),
            day = e.IsWeekEntry ? null : e.Date.DayOfWeek.ToString(),
            forWeek = e.IsWeekEntry ? true : (bool?)null,
            endDate = e.EndDate?.ToString("yyyy-MM-dd"),
            e.EntryType,
            recipe = e.Recipe?.Name,
            recipeSlug = e.Recipe?.Slug,
            scale = Scale(e),
            title = string.IsNullOrWhiteSpace(e.Title) ? null : e.Title,
            note = string.IsNullOrWhiteSpace(e.Text) ? null : e.Text,
        }));
    });

    [McpServerTool(Name = "add_meal_plan_entry", Title = "Add meal plan entry", Destructive = false, OpenWorld = false)]
    [Description("Adds a recipe (or a free-text meal like \"Leftovers\") to the meal plan on a given date. forWeek=true " +
                 "plans it for that date's week instead of a day, for a meal to make sometime that week (Mealie v3.30+). " +
                 "scale sets the servings multiplier, e.g. 2 for a double batch (v3.29+); add_meal_plan_to_shopping_list " +
                 "uses it.")]
    public static Task<string> AddMealPlanEntry(
        MealieClient mealie,
        [Description("Date, yyyy-MM-dd. With forWeek, any day of that week.")] string date,
        [Description("One of: breakfast, lunch, dinner, side, snack, drink, dessert.")] string entryType = "dinner",
        [Description("Recipe slug from search_recipes. Omit to add a free-text entry.")] string? recipeSlug = null,
        [Description("Text for the entry when no recipe is given.")] string? title = null,
        [Description("Plan it for the whole week that contains date, rather than that day.")] bool forWeek = false,
        [Description("Servings multiplier for the recipe, e.g. 2 for a double batch. Defaults to 1.")] double? scale = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var day = ParseDate(date, nameof(date)) ?? throw new MealieApiException("date is required.");
        var type = ParseEntryType(entryType);

        if (string.IsNullOrWhiteSpace(recipeSlug) && string.IsNullOrWhiteSpace(title))
        {
            throw new MealieApiException("Provide either recipeSlug or title.");
        }

        if (scale is not null)
        {
            ValidateScale(scale.Value);
            if (string.IsNullOrWhiteSpace(recipeSlug))
            {
                throw new MealieApiException("scale only applies to an entry with a recipe.");
            }

            await mealie.RequireVersionAsync(3, 29, "Setting a meal plan entry's scale", ct);
        }

        DateOnly? weekEnd = null;
        if (forWeek)
        {
            await mealie.RequireVersionAsync(3, 30, "Planning a meal for a whole week", ct);
            day = WeekStart(day, await mealie.GetFirstDayOfWeekAsync(ct));
            weekEnd = day.AddDays(6);
        }

        string? recipeId = null;
        string? recipeName = null;
        if (!string.IsNullOrWhiteSpace(recipeSlug))
        {
            var recipe = await mealie.GetRecipeAsync(recipeSlug, ct);
            (recipeId, recipeName) = (recipe.Id, recipe.Name);
        }

        var entry = await mealie.CreateMealPlanEntryAsync(day, type, recipeId, title, weekEnd, scale, ct);
        return ToJson(new
        {
            added = true,
            entry.Id,
            date = entry.Date.ToString("yyyy-MM-dd"),
            forWeek = entry.IsWeekEntry ? true : (bool?)null,
            endDate = entry.EndDate?.ToString("yyyy-MM-dd"),
            entryType = type,
            recipe = recipeName,
            scale = Scale(entry),
            title,
        });
    });

    [McpServerTool(Name = "update_meal_plan_entry", Title = "Change meal plan entry", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Changes a meal plan entry: move it to another date or meal, swap its recipe, change its text or its " +
                 "servings multiplier (scale), or plan it for a whole week or a single day. Fields left out are unchanged. " +
                 "Giving a date to an entry planned for a whole week plans it for that day, unless forWeek=true.")]
    public static Task<string> UpdateMealPlanEntry(
        MealieClient mealie,
        [Description("Entry id from get_meal_plan.")] int entryId,
        [Description("New date, yyyy-MM-dd.")] string? date = null,
        [Description("New meal: breakfast, lunch, dinner, side, snack, drink, or dessert.")] string? entryType = null,
        [Description("Recipe slug from search_recipes to put on the entry instead.")] string? recipeSlug = null,
        [Description("New text for the entry.")] string? title = null,
        [Description("Remove the recipe, leaving a free-text entry (needs a title if the entry has none).")] bool clearRecipe = false,
        [Description("true: plan it for the whole week containing its date (or the new date). false: plan a week entry " +
                     "for a single day (its date, or the new date).")] bool? forWeek = null,
        [Description("New servings multiplier for the recipe, e.g. 2 for a double batch.")] double? scale = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var day = ParseDate(date, nameof(date));
        var type = entryType is null ? null : ParseEntryType(entryType);
        if (clearRecipe && !string.IsNullOrWhiteSpace(recipeSlug))
        {
            throw new MealieApiException("Pass either recipeSlug or clearRecipe, not both.");
        }

        if (scale is not null)
        {
            ValidateScale(scale.Value);
            await mealie.RequireVersionAsync(3, 29, "Setting a meal plan entry's scale", ct);
        }

        var firstDay = DayOfWeek.Sunday;
        if (forWeek == true)
        {
            await mealie.RequireVersionAsync(3, 30, "Planning a meal for a whole week", ct);
            firstDay = await mealie.GetFirstDayOfWeekAsync(ct);
        }

        string? recipeId = null;
        if (!string.IsNullOrWhiteSpace(recipeSlug))
        {
            recipeId = (await mealie.GetRecipeAsync(recipeSlug, ct)).Id;
        }

        var entry = await mealie.UpdateMealPlanEntryAsync(entryId, e =>
        {
            var target = day ?? ParseDate(e["date"]?.GetValue<string>(), "date") ?? throw new MealieApiException("The entry has no date.");
            if (forWeek == true)
            {
                var start = WeekStart(target, firstDay);
                e["date"] = start.ToString("yyyy-MM-dd");
                e["endDate"] = start.AddDays(6).ToString("yyyy-MM-dd");
            }
            else if (day is not null || forWeek == false)
            {
                e["date"] = target.ToString("yyyy-MM-dd");
                // A week entry (v3.30+) must end 6 days after its date; given a day, it becomes that day's meal,
                // like Mealie's "Cooking it today".
                if (e["endDate"] is not null)
                {
                    e["endDate"] = null;
                }
            }

            if (type is not null) e["entryType"] = type;
            if (recipeId is not null) e["recipeId"] = recipeId;
            if (clearRecipe) e["recipeId"] = null;
            if (title is not null) e["title"] = title.Trim();

            if (e["recipeId"] is null && string.IsNullOrWhiteSpace(e["title"]?.GetValue<string>()))
            {
                throw new MealieApiException("Without a recipe the entry needs a title.");
            }

            if (scale is not null)
            {
                if (e["recipeId"] is null)
                {
                    throw new MealieApiException("scale only applies to an entry with a recipe.");
                }

                e["recipeScale"] = scale.Value;
            }
        }, ct);

        return ToJson(new
        {
            updated = true,
            entry.Id,
            date = entry.Date.ToString("yyyy-MM-dd"),
            forWeek = entry.IsWeekEntry ? true : (bool?)null,
            endDate = entry.EndDate?.ToString("yyyy-MM-dd"),
            entry.EntryType,
            recipe = entry.Recipe?.Name,
            scale = Scale(entry),
            title = string.IsNullOrWhiteSpace(entry.Title) ? null : entry.Title,
        });
    });

    [McpServerTool(Name = "remove_meal_plan_entry", Title = "Remove meal plan entry", Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Removes an entry from the meal plan. Only the plan entry is removed; the recipe itself is not affected.")]
    public static Task<string> RemoveMealPlanEntry(
        MealieClient mealie,
        [Description("Entry id from get_meal_plan.")] int entryId,
        CancellationToken ct = default) => Run(async () =>
    {
        var entry = await mealie.DeleteMealPlanEntryAsync(entryId, ct);
        return ToJson(new
        {
            removed = true,
            entry.Id,
            date = entry.Date.ToString("yyyy-MM-dd"),
            entry.EntryType,
            recipe = entry.Recipe?.Name,
            title = string.IsNullOrWhiteSpace(entry.Title) ? null : entry.Title,
        });
    });

    [McpServerTool(Name = "reorder_meal_plan_entries", Title = "Reorder meal plan entries", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Sets the order of meal plan entries within their day, or within their week for entries planned for a " +
                 "whole week, like dragging them in Mealie (v3.32+). Give entry IDs from get_meal_plan in the order wanted; " +
                 "they must all be on the same day (or the same week). Entries of that day not listed follow, in their " +
                 "current order.")]
    public static Task<string> ReorderMealPlanEntries(
        MealieClient mealie,
        [Description("Entry IDs in the order wanted.")] int[] entryIds,
        CancellationToken ct = default) => Run(async () =>
    {
        var wanted = entryIds.Distinct().ToList();
        if (wanted.Count == 0)
        {
            throw new MealieApiException("No entry IDs given.");
        }

        await mealie.RequireVersionAsync(3, 32, "Reordering meal plan entries", ct);
        var first = await mealie.GetMealPlanEntryAsync(wanted[0], ct);
        var group = (await mealie.GetMealPlanAsync(first.Date, first.Date, ct))
            .Where(e => e.Date == first.Date && e.IsWeekEntry == first.IsWeekEntry)
            .ToList();

        var where = first.IsWeekEntry ? $"the week of {first.Date:yyyy-MM-dd}" : $"{first.Date:yyyy-MM-dd}";
        var strays = wanted.Where(id => group.All(e => e.Id != id)).ToList();
        if (strays.Count > 0)
        {
            throw new MealieApiException(
                $"Entries {string.Join(", ", strays)} aren't planned for {where}, where entry {first.Id} is. " +
                $"Entries there: {string.Join("; ", group.Select(Describe))}.");
        }

        var order = wanted.Concat(group.Select(e => e.Id).Where(id => !wanted.Contains(id))).ToList();
        await mealie.ReorderMealPlanAsync(first.Date, first.IsWeekEntry ? first.EndDate : null, order, ct);

        var byId = group.ToDictionary(e => e.Id);
        return ToJson(new
        {
            reordered = true,
            date = first.Date.ToString("yyyy-MM-dd"),
            forWeek = first.IsWeekEntry ? true : (bool?)null,
            order = order.Select(id => new
            {
                id,
                byId[id].EntryType,
                recipe = byId[id].Recipe?.Name,
                title = string.IsNullOrWhiteSpace(byId[id].Title) ? null : byId[id].Title,
            }),
        });
    });

    [McpServerTool(Name = "add_meal_plan_to_shopping_list", Title = "Add meal plan to shopping list", Destructive = false, OpenWorld = false)]
    [Description("Adds the ingredients of every recipe on the meal plan between two dates (default: the next 7 days) to " +
                 "a shopping list, each multiplied by its entry's scale, merging duplicates with items already on the list. " +
                 "Entries planned for a whole week count when their week overlaps the dates. Free-text entries have no " +
                 "ingredients and are listed as skipped.")]
    public static Task<string> AddMealPlanToShoppingList(
        MealieClient mealie,
        [Description("Shopping list ID from list_shopping_lists.")] string listId,
        [Description("Start date, yyyy-MM-dd. Defaults to today.")] string? startDate = null,
        [Description("End date, yyyy-MM-dd. Defaults to 6 days after the start date.")] string? endDate = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var (start, end) = ParseRange(startDate, endDate);
        var entries = await mealie.GetMealPlanAsync(start, end, ct);
        var recipes = entries
            .Where(e => !string.IsNullOrEmpty(e.RecipeId))
            .GroupBy(e => e.RecipeId!)
            .Select(g => new
            {
                RecipeId = g.Key,
                Name = g.First().Recipe?.Name ?? g.Key,
                Scale = g.Sum(e => e.RecipeScale is > 0 ? e.RecipeScale.Value : 1),
                Meals = g.Select(e => e.IsWeekEntry
                    ? $"week of {e.Date:yyyy-MM-dd} {e.EntryType}"
                    : $"{e.Date:yyyy-MM-dd} {e.EntryType}").ToList(),
            })
            .ToList();

        if (recipes.Count == 0)
        {
            throw new MealieApiException($"No recipes are planned between {start:yyyy-MM-dd} and {end:yyyy-MM-dd}.");
        }

        await mealie.AddRecipesToShoppingListAsync(listId, recipes.Select(r => (r.RecipeId, r.Scale)).ToList(), ct);
        return ToJson(new
        {
            added = recipes.Count,
            recipes = recipes.Select(r => new { recipe = r.Name, scale = r.Scale, meals = r.Meals }),
            skipped = entries
                .Where(e => string.IsNullOrEmpty(e.RecipeId))
                .Select(e => $"{e.Date:yyyy-MM-dd} {e.EntryType}: {(string.IsNullOrWhiteSpace(e.Title) ? "(no title)" : e.Title)}")
                .ToList() is { Count: > 0 } textEntries ? textEntries : null,
        });
    });

    /// <summary>The first day of the week containing <paramref name="date"/>, as Mealie's planner lays weeks out.</summary>
    internal static DateOnly WeekStart(DateOnly date, DayOfWeek firstDay) =>
        date.AddDays(-(((int)date.DayOfWeek - (int)firstDay + 7) % 7));

    private static string Describe(MealPlanEntry e) =>
        $"{e.Id} ({e.EntryType}: {e.Recipe?.Name ?? (string.IsNullOrWhiteSpace(e.Title) ? "no title" : e.Title)})";

    private static double? Scale(MealPlanEntry e) => e.RecipeScale is { } s && Math.Abs(s - 1) > 1e-9 ? s : null;

    private static void ValidateScale(double scale)
    {
        if (!(scale > 0) || double.IsInfinity(scale))
        {
            throw new MealieApiException("scale must be greater than zero.");
        }
    }

    private static string ParseEntryType(string value)
    {
        var type = value.Trim().ToLowerInvariant();
        return EntryTypes.Contains(type)
            ? type
            : throw new MealieApiException($"entryType must be one of: {string.Join(", ", EntryTypes)}.");
    }

    private static (DateOnly Start, DateOnly End) ParseRange(string? startDate, string? endDate)
    {
        var start = ParseDate(startDate, nameof(startDate)) ?? DateOnly.FromDateTime(DateTime.Now);
        var end = ParseDate(endDate, nameof(endDate)) ?? start.AddDays(6);
        return end < start ? throw new MealieApiException("endDate must be on or after startDate.") : (start, end);
    }

    internal static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : throw new MealieApiException($"{name} must be in yyyy-MM-dd format, got '{value}'.");
    }
}
