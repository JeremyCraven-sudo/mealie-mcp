using System.ComponentModel;
using System.Globalization;
using System.Net;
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

    [McpServerTool(Name = "get_meal_plan_calendar_feed", Title = "Get meal plan calendar feed", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets the address of the meal plan's calendar feed (iCal, Mealie v3.29+), for subscribing to the meal plan " +
                 "in a calendar app, and checks that the feed answers. Each planned meal is an all-day event unless a start " +
                 "time is given for its meal type. Anyone who has the address and can reach Mealie can read the meal plan " +
                 "without signing in. Says so if the feed is off; set_meal_plan_calendar_feed turns it on.")]
    public static Task<string> GetMealPlanCalendarFeed(
        MealieClient mealie,
        [Description("Meal types to include, e.g. [\"dinner\"]. Defaults to all: breakfast, lunch, dinner, side, snack, drink, dessert.")]
        string[]? mealTypes = null,
        [Description("Start times by meal type, e.g. {\"dinner\": \"18:00\"}, in this computer's time zone. Meals of a type " +
                     "without a time are all-day events.")]
        Dictionary<string, string>? times = null,
        [Description("Length of the timed events in minutes (Mealie v3.30+). Mealie's default is 60.")] int? durationMinutes = null,
        [Description("Include entries with no recipe, such as \"Leftovers\".")] bool includeNotes = true,
        [Description("The address calendar apps should use to reach Mealie, e.g. the https address phones open Mealie at. " +
                     "Defaults to the address this computer uses.")]
        string? address = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var types = (mealTypes ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select(ParseEntryType).Distinct().ToList();
        var startTimes = new Dictionary<string, string>();
        foreach (var (type, time) in times ?? [])
        {
            startTimes[ParseEntryType(type)] = ParseTime(time, type.Trim());
        }

        if (durationMinutes is < 1 or > 24 * 60)
        {
            throw new MealieApiException("durationMinutes must be between 1 and 1440.");
        }

        var origin = Origin(address, mealie.BaseUrl);
        await mealie.RequireVersionAsync(3, 29, "The meal plan calendar feed", ct);
        if (durationMinutes is not null)
        {
            await mealie.RequireVersionAsync(3, 30, "Setting how long the calendar's events are", ct);
        }

        var token = await mealie.GetMealPlanFeedTokenAsync(ct);
        if (token is null)
        {
            return ToJson(new
            {
                on = false,
                message = "The meal plan calendar feed is off. set_meal_plan_calendar_feed with on=true turns it on.",
            });
        }

        var timeZone = startTimes.Count > 0 ? LocalIanaTimeZone() : null;
        var pathAndQuery = FeedPathAndQuery(token, types, startTimes, timeZone, durationMinutes, includeNotes);
        int? events = null;
        string? problem = null;
        try
        {
            var feed = await mealie.GetMealPlanFeedAsync(pathAndQuery, ct);
            if (feed.StartsWith("BEGIN:VCALENDAR", StringComparison.Ordinal))
            {
                events = feed.Split('\n').Count(line => line.TrimEnd('\r') == "BEGIN:VEVENT");
            }
            else
            {
                problem = "Mealie answered the feed's address with something other than a calendar.";
            }
        }
        catch (MealieApiException ex)
        {
            problem = "The feed didn't answer: " + ex.Message;
        }

        return ToJson(new
        {
            on = true,
            url = new Uri(origin, pathAndQuery).AbsoluteUri,
            events,
            timeZone,
            problem,
            note = "Calendar apps fetch the feed themselves, some only every few hours. Apps that fetch it from their " +
                   "own servers, such as Google Calendar, can only reach a Mealie that's on the public internet.",
        });
    });

    [McpServerTool(Name = "set_meal_plan_calendar_feed", Title = "Turn meal plan calendar feed on or off", Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Turns the meal plan's calendar feed (iCal, Mealie v3.29+) on or off, or gives it a new address. While it's " +
                 "on, anyone who has its address and can reach Mealie can read the meal plan without signing in. Turning " +
                 "it off or giving it a new address stops the old address working, so calendars subscribed to it stop " +
                 "updating. From Mealie v3.30 only household managers can do this. get_meal_plan_calendar_feed gives the " +
                 "address.")]
    public static Task<string> SetMealPlanCalendarFeed(
        MealieClient mealie,
        [Description("true to turn the feed on, false to turn it off.")] bool on,
        [Description("With on=true, replace the feed's address with a new one, e.g. after the old one was shared too widely.")]
        bool newAddress = false,
        CancellationToken ct = default) => Run(async () =>
    {
        if (newAddress && !on)
        {
            throw new MealieApiException("newAddress goes with on=true; turning the feed off already stops its address working.");
        }

        await mealie.RequireVersionAsync(3, 29, "The meal plan calendar feed", ct);
        var wasOn = await mealie.GetMealPlanFeedTokenAsync(ct) is not null;
        if (on == wasOn && !newAddress)
        {
            return ToJson(new
            {
                on,
                changed = false,
                message = on ? "The feed was already on; its address is unchanged." : "The feed was already off.",
            });
        }

        try
        {
            if (on)
            {
                await mealie.CreateMealPlanFeedTokenAsync(ct);
            }
            else
            {
                await mealie.DeleteMealPlanFeedTokenAsync(ct);
            }
        }
        catch (MealieApiException ex) when (ex.Status == HttpStatusCode.Forbidden)
        {
            throw new MealieApiException(
                "Only a household manager can turn the calendar feed on or off or change its address. Ask one to do " +
                "it in Mealie, or use a manager's API token.");
        }

        return ToJson(new
        {
            on,
            changed = true,
            oldAddressStopped = wasOn ? true : (bool?)null,
            next = on ? "get_meal_plan_calendar_feed gives the address." : null,
        });
    });

    /// <summary>
    /// The feed's path and query: meal types, a start time per type (in <paramref name="timeZone"/>), event length,
    /// and whether entries without a recipe are included. Options left at Mealie's defaults stay out of the address.
    /// </summary>
    internal static string FeedPathAndQuery(
        string token, IReadOnlyList<string> types, IReadOnlyDictionary<string, string> startTimes, string? timeZone,
        int? durationMinutes, bool includeNotes)
    {
        var query = types.Select(t => "types=" + t).ToList();
        if (!includeNotes)
        {
            query.Add("includeNotes=false");
        }

        query.AddRange(EntryTypes.Where(startTimes.ContainsKey).Select(t => $"{t}={startTimes[t]}"));
        if (timeZone is not null)
        {
            query.Add("tz=" + Uri.EscapeDataString(timeZone));
        }

        if (durationMinutes is not null)
        {
            query.Add("duration=" + durationMinutes.Value.ToString(CultureInfo.InvariantCulture));
        }

        var path = "api/households/mealplans/ical/" + Uri.EscapeDataString(token);
        return query.Count == 0 ? path : path + "?" + string.Join("&", query);
    }

    // "%H" is the hour alone: a one-letter format without the % would be read as a standard format and throw.
    private static readonly string[] TimeFormats = ["H:mm", "HH:mm", "%H", "h:mm tt", "h:mmtt", "h tt", "htt"];

    /// <summary>A time of day as Mealie's feed takes it ("18:00"), from "18:00", "6:30 PM", "6pm" and the like.</summary>
    internal static string ParseTime(string? value, string mealType)
    {
        var text = (value ?? "").Trim().ToUpperInvariant().Replace(".", "");
        return TimeOnly.TryParseExact(text, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToString("HH:mm", CultureInfo.InvariantCulture)
            : throw new MealieApiException($"The time for {mealType} must look like 18:00 or 6:00 PM, got '{value}'.");
    }

    /// <summary>
    /// The scheme, host and port of the address calendar apps should use: the one given, or this client's own. Mealie
    /// is served from the root of its address, so a pasted page address works too.
    /// </summary>
    internal static Uri Origin(string? address, Uri fallback)
    {
        var uri = fallback;
        if (!string.IsNullOrWhiteSpace(address))
        {
            if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var given) || given.Scheme is not ("http" or "https"))
            {
                throw new MealieApiException(
                    $"address must be a full http or https address, e.g. https://mealie.example.com, got '{address}'.");
            }

            uri = given;
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }

    /// <summary>This computer's time zone as an IANA name (e.g. America/New_York), which Mealie's feed takes, or null.</summary>
    internal static string? LocalIanaTimeZone()
    {
        var local = TimeZoneInfo.Local;
        if (local.HasIanaId)
        {
            return local.Id;
        }

        return TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out var iana) ? iana : null;
    }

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
