using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MealieMcp.Mealie;

public sealed class MealieApiException(string message, HttpStatusCode? status = null) : Exception(message)
{
    /// <summary>The status Mealie answered with, when the failure is an error response.</summary>
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>Thin typed wrapper over the parts of the Mealie v3 REST API the tools need.</summary>
public sealed class MealieClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>How long a request may take unless the call asks for longer (AI imports and PDFs can be slow).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly MealieOptions _options;

    public MealieClient(HttpClient http, MealieOptions options)
    {
        _http = http;
        _options = options;
        _http.BaseAddress ??= options.BaseUrl;
        if (options.ApiToken is not null)
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiToken);
        }
    }

    /// <summary>The Mealie address this client talks to.</summary>
    public Uri BaseUrl => _http.BaseAddress!;

    /// <summary>
    /// Mealie's version (from the public about endpoint), or null if it isn't a plain release number (e.g. a
    /// nightly build), in which case callers should assume every feature is there.
    /// </summary>
    public async Task<Version?> GetVersionAsync(CancellationToken ct)
    {
        var about = await GetAsync<JsonObject>("api/app/about", ct);
        var text = about["version"]?.GetValue<string>() ?? "";
        return Version.TryParse(text.TrimStart('v', 'V').Split('-', '+')[0], out var version) ? version : null;
    }

    /// <summary>Fails with a clear message when the server is older than the release that added a feature.</summary>
    public async Task RequireVersionAsync(int major, int minor, string feature, CancellationToken ct)
    {
        var version = await GetVersionAsync(ct);
        if (version is not null && version < new Version(major, minor))
        {
            throw new MealieApiException(
                $"{feature} needs Mealie v{major}.{minor}.0 or later; this server runs v{version.ToString(3)}.");
        }
    }

    public Task<Page<RecipeSummary>> SearchRecipesAsync(string? search, int page, int perPage, CancellationToken ct) =>
        QueryRecipesAsync(search, queryFilter: null, "name", "asc", page, perPage, ct);

    /// <summary>
    /// Lists recipes matching a text search and/or a Mealie query filter, in the given order. Recipes with no value
    /// for the sort field go last.
    /// </summary>
    public Task<Page<RecipeSummary>> QueryRecipesAsync(
        string? search, string? queryFilter, string orderBy, string orderDirection, int page, int perPage,
        CancellationToken ct)
    {
        var query = $"page={page}&perPage={perPage}&orderBy={Uri.EscapeDataString(orderBy)}&orderDirection={orderDirection}" +
                    "&orderByNullPosition=last";
        if (orderBy == "random")
        {
            // Mealie requires a seed for random order; a fresh one gives a new shuffle each call.
            query += "&paginationSeed=" + Guid.NewGuid().ToString("N");
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query += "&search=" + Uri.EscapeDataString(search);
        }

        if (!string.IsNullOrWhiteSpace(queryFilter))
        {
            query += "&queryFilter=" + Uri.EscapeDataString(queryFilter);
        }

        return GetAsync<Page<RecipeSummary>>("api/recipes?" + query, ct);
    }

    /// <summary>Tags, categories or tools ("tags", "categories", "tools"), with their IDs and slugs.</summary>
    public async Task<IReadOnlyList<Organizer>> GetOrganizersAsync(string kind, CancellationToken ct) =>
        (await GetAsync<Page<Organizer>>($"api/organizers/{kind}?page=1&perPage=-1&orderBy=name", ct)).Items;

    /// <summary>The ID of the user the API token belongs to.</summary>
    public async Task<string> GetCurrentUserIdAsync(CancellationToken ct) =>
        (await GetAsync<JsonObject>("api/users/self", ct))["id"]?.GetValue<string>()
        ?? throw new MealieApiException("Mealie didn't return the current user's ID.");

    /// <summary>The slug of the token user's household. Foods are on hand per household, listed by slug.</summary>
    public async Task<string> GetHouseholdSlugAsync(CancellationToken ct) =>
        (await GetAsync<JsonObject>("api/users/self", ct))["householdSlug"]?.GetValue<string>()
        ?? throw new MealieApiException("Mealie didn't return the current user's household.");

    /// <summary>
    /// Recipes that can be made from the given foods and tools (plus whatever Mealie marks as on hand), each with
    /// the foods and tools it still needs. Raw JSON: items of { recipe, missingFoods, substitutedFoods, missingTools }.
    /// </summary>
    public async Task<JsonArray> SuggestRecipesAsync(
        IReadOnlyList<string> foodIds, IReadOnlyList<string> toolIds, int limit, int maxMissingFoods,
        int maxMissingTools, bool includeOnHand, CancellationToken ct)
    {
        var query = $"limit={limit}&maxMissingFoods={maxMissingFoods}&maxMissingTools={maxMissingTools}" +
                    $"&includeFoodsOnHand={Bool(includeOnHand)}&includeToolsOnHand={Bool(includeOnHand)}" +
                    "&includeSubstitutions=true&orderDirection=desc";
        query += string.Concat(foodIds.Select(id => "&foods=" + Uri.EscapeDataString(id)));
        query += string.Concat(toolIds.Select(id => "&tools=" + Uri.EscapeDataString(id)));
        var result = await GetAsync<JsonObject>("api/recipes/suggestions?" + query, ct);
        return result["items"]?.AsArray() ?? [];

        static string Bool(bool value) => value ? "true" : "false";
    }

    /// <summary>Mealie's printable PDF of a recipe (v3.32+).</summary>
    public async Task<byte[]> GetRecipePdfAsync(string slug, bool includeImages, CancellationToken ct)
    {
        var path = $"api/recipes/{Uri.EscapeDataString(slug)}/exports/pdf?include_images={(includeImages ? "true" : "false")}";
        using var response = await SendAsync(HttpMethod.Get, path, body: null, ct, TimeSpan.FromMinutes(2));
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Every cookbook in the group, from all its households, by name.</summary>
    public async Task<IReadOnlyList<Cookbook>> GetCookbooksAsync(CancellationToken ct) =>
        (await GetAsync<Page<Cookbook>>("api/households/cookbooks?page=1&perPage=-1&orderBy=name&orderDirection=asc", ct)).Items;

    /// <summary>How many recipes a cookbook holds.</summary>
    public async Task<int> CountCookbookRecipesAsync(string cookbookId, CancellationToken ct) =>
        (await GetAsync<Page<RecipeSummary>>($"api/recipes?cookbook={Uri.EscapeDataString(cookbookId)}&page=1&perPage=1", ct)).Total;

    /// <summary>
    /// Mealie's printable PDF of a cookbook (v3.31+): a cover, a table of contents, then each recipe. A big cookbook
    /// on a small server takes a while.
    /// </summary>
    public async Task<byte[]> GetCookbookPdfAsync(string cookbookId, bool includeImages, CancellationToken ct)
    {
        var path = $"api/households/cookbooks/{Uri.EscapeDataString(cookbookId)}/pdf?include_images={(includeImages ? "true" : "false")}";
        using var response = await SendAsync(HttpMethod.Get, path, body: null, ct, TimeSpan.FromMinutes(10));
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>The secret token in the meal plan calendar feed's address, or null while the feed is off (v3.29+).</summary>
    public async Task<string?> GetMealPlanFeedTokenAsync(CancellationToken ct) =>
        (await GetAsync<JsonObject>("api/households/mealplans/ical", ct))["mealplanIcalToken"]?.GetValue<string>();

    /// <summary>Turns the calendar feed on with a new token, replacing any old one, whose address then stops working.</summary>
    public async Task CreateMealPlanFeedTokenAsync(CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Post, "api/households/mealplans/ical", body: null, ct);
    }

    /// <summary>Turns the calendar feed off; its address stops working.</summary>
    public async Task DeleteMealPlanFeedTokenAsync(CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Delete, "api/households/mealplans/ical", body: null, ct);
    }

    /// <summary>
    /// The calendar feed itself (iCalendar text). The feed needs no sign-in; it's read from this client's own Mealie
    /// address, so the API token never goes anywhere else.
    /// </summary>
    public async Task<string> GetMealPlanFeedAsync(string pathAndQuery, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, pathAndQuery, body: null, ct);
        return await response.Content.ReadAsStringAsync(ct);
    }

    /// <summary>Whether an AI provider is set up in Mealie, for text and for images. Null if the server can't say.</summary>
    public async Task<(bool Text, bool Images)?> GetAiStatusAsync(CancellationToken ct)
    {
        try
        {
            var settings = await GetAsync<JsonObject>("api/groups/ai-providers/settings", ct);
            return (settings["aiEnabled"]?.GetValue<bool>() == true, settings["imageProviderEnabled"]?.GetValue<bool>() == true);
        }
        catch (MealieApiException)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates a recipe from uploaded files with Mealie's AI import: documents (PDF, Word, ODT, RTF, text, Markdown,
    /// HTML; v3.32+) and/or images. Returns the new recipe's slug. Can take minutes: the provider reads everything.
    /// </summary>
    public async Task<string> ImportRecipeWithAiAsync(
        IReadOnlyList<UploadFile> files, string? translateLanguage, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        if (!string.IsNullOrWhiteSpace(translateLanguage))
        {
            form.Add(new StringContent(translateLanguage), "translateLanguage");
        }

        foreach (var file in files)
        {
            var part = new ByteArrayContent(file.Bytes);
            part.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);
            form.Add(part, file.IsImage ? "images" : "documents", AsciiFileName(file.FileName));
        }

        using var response = await SendAsync(HttpMethod.Post, "api/recipes/create/ai", form, ct, TimeSpan.FromMinutes(5));
        return (await response.Content.ReadFromJsonAsync<string>(Json, ct))!;
    }

    public Task<Recipe> GetRecipeAsync(string slug, CancellationToken ct) =>
        GetAsync<Recipe>("api/recipes/" + Uri.EscapeDataString(slug), ct);

    /// <summary>Scrapes a recipe page into Mealie and returns the new recipe's slug.</summary>
    public async Task<string> ImportRecipeFromUrlAsync(string url, bool includeTags, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/recipes/create/url",
            new { url, includeTags }, ct);
        return (await response.Content.ReadFromJsonAsync<string>(Json, ct))!;
    }

    public Task<JsonObject> GetRecipeJsonAsync(string slug, CancellationToken ct) =>
        GetAsync<JsonObject>("api/recipes/" + Uri.EscapeDataString(slug), ct);

    /// <summary>Runs Mealie's NLP ingredient parser. Each result has "input", "confidence" and "ingredient".</summary>
    public async Task<JsonArray> ParseIngredientsAsync(IReadOnlyList<string> lines, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/parser/ingredients",
            new { parser = "nlp", ingredients = lines }, ct);
        return (await response.Content.ReadFromJsonAsync<JsonArray>(Json, ct))!;
    }

    public async Task<IReadOnlyList<JsonObject>> SearchFoodsAsync(string search, CancellationToken ct, int perPage = 20)
    {
        var page = await GetAsync<JsonObject>($"api/foods?search={Uri.EscapeDataString(search)}&page=1&perPage={perPage}", ct);
        return page["items"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
    }

    /// <summary>Every food matching a Mealie query filter, by name, e.g. the ones in a store section.</summary>
    public async Task<IReadOnlyList<JsonObject>> GetFoodsAsync(string queryFilter, CancellationToken ct)
    {
        var page = await GetAsync<JsonObject>("api/foods?page=1&perPage=-1&orderBy=name&orderDirection=asc&queryFilter=" +
                                              Uri.EscapeDataString(queryFilter), ct);
        return page["items"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
    }

    public async Task<IReadOnlyList<Label>> GetLabelsAsync(CancellationToken ct) =>
        (await GetAsync<Page<Label>>("api/groups/labels?page=1&perPage=200&orderBy=name", ct)).Items;

    /// <summary>Sets a food's store-section label, round-tripping the rest of the food unchanged.</summary>
    public async Task SetFoodLabelAsync(string foodId, string labelId, CancellationToken ct)
    {
        var path = "api/foods/" + Uri.EscapeDataString(foodId);
        var food = await GetAsync<JsonObject>(path, ct);
        food["labelId"] = labelId;
        food.Remove("label");
        using var _ = await SendAsync(HttpMethod.Put, path, food, ct);
    }

    /// <summary>
    /// Marks a food on hand for a household, or clears it, round-tripping the rest of the food unchanged.
    /// </summary>
    /// <returns>False when the food was already that way, in which case nothing is sent.</returns>
    public async Task<bool> SetFoodOnHandAsync(string foodId, string householdSlug, bool onHand, CancellationToken ct)
    {
        var path = "api/foods/" + Uri.EscapeDataString(foodId);
        var food = await GetAsync<JsonObject>(path, ct);
        var households = (food["householdsWithIngredientFood"] as JsonArray ?? [])
            .Select(h => h?.GetValue<string>()).OfType<string>().ToList();
        if (households.Contains(householdSlug) == onHand)
        {
            return false;
        }

        if (onHand)
        {
            households.Add(householdSlug);
        }
        else
        {
            households.Remove(householdSlug);
        }

        food["householdsWithIngredientFood"] = new JsonArray(households.Select(h => (JsonNode?)h).ToArray());
        food.Remove("label");
        using var _ = await SendAsync(HttpMethod.Put, path, food, ct);
        return true;
    }

    public async Task<JsonObject> CreateFoodAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/foods", new { name }, ct);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Json, ct))!;
    }

    /// <summary>Replaces only the recipe's ingredient list; every other field is left untouched.</summary>
    public async Task UpdateRecipeIngredientsAsync(string slug, JsonArray ingredients, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Patch, "api/recipes/" + Uri.EscapeDataString(slug),
            new JsonObject { ["recipeIngredient"] = ingredients }, ct);
    }

    public async Task<IReadOnlyList<ShoppingListSummary>> GetShoppingListsAsync(CancellationToken ct) =>
        (await GetAsync<Page<ShoppingListSummary>>("api/households/shopping/lists?page=1&perPage=100&orderBy=name", ct)).Items;

    public async Task<ShoppingListSummary> CreateShoppingListAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/households/shopping/lists", new { name }, ct);
        return (await response.Content.ReadFromJsonAsync<ShoppingListSummary>(Json, ct))!;
    }

    public Task<ShoppingList> GetShoppingListAsync(string listId, CancellationToken ct) =>
        GetAsync<ShoppingList>("api/households/shopping/lists/" + Uri.EscapeDataString(listId), ct);

    /// <summary>Renames a list. The update replaces the whole list, so it is round-tripped with only the name changed.</summary>
    public async Task RenameShoppingListAsync(string listId, string name, CancellationToken ct)
    {
        var path = "api/households/shopping/lists/" + Uri.EscapeDataString(listId);
        var list = await GetAsync<JsonObject>(path, ct);
        list["name"] = name;
        using var _ = await SendAsync(HttpMethod.Put, path, list, ct);
    }

    /// <summary>Adds free-text items, each with an optional store-section label.</summary>
    public async Task AddShoppingListItemsAsync(
        string listId, IEnumerable<(string Note, string? LabelId)> items, CancellationToken ct)
    {
        // Free-text items: Mealie shows the note as the item when no food/unit is parsed.
        var body = items.Select(i => new { shoppingListId = listId, note = i.Note, quantity = 0, labelId = i.LabelId }).ToArray();
        using var _ = await SendAsync(HttpMethod.Post, "api/households/shopping/items/create-bulk", body, ct);
    }

    public Task AddRecipeToShoppingListAsync(string listId, string recipeId, double scale, CancellationToken ct) =>
        AddRecipesToShoppingListAsync(listId, [(recipeId, scale)], ct);

    /// <summary>Adds several recipes' ingredients in one request; Mealie merges duplicates across them.</summary>
    public async Task AddRecipesToShoppingListAsync(
        string listId, IReadOnlyList<(string RecipeId, double Scale)> recipes, CancellationToken ct)
    {
        var body = recipes.Select(r => new { recipeId = r.RecipeId, recipeIncrementQuantity = r.Scale }).ToArray();
        using var _ = await SendAsync(HttpMethod.Post,
            $"api/households/shopping/lists/{Uri.EscapeDataString(listId)}/recipe", body, ct);
    }

    /// <summary>Sets the checked state of items, changing nothing else.</summary>
    /// <returns>The IDs that were not found on the list.</returns>
    public Task<IReadOnlyList<string>> SetItemsCheckedAsync(
        string listId, IReadOnlyCollection<string> itemIds, bool isChecked, CancellationToken ct) =>
        UpdateItemsAsync(listId, itemIds, (_, item) => item["checked"] = isChecked, ct);

    /// <summary>
    /// Edits items on a list. Mealie's bulk update replaces whole items, so each item is round-tripped from the
    /// server as raw JSON and passed to <paramref name="edit"/> (with its ID) to change only what it needs to.
    /// </summary>
    /// <returns>The IDs that were not found on the list.</returns>
    public async Task<IReadOnlyList<string>> UpdateItemsAsync(
        string listId, IReadOnlyCollection<string> itemIds, Action<string, JsonObject> edit, CancellationToken ct)
    {
        var list = await GetAsync<JsonObject>("api/households/shopping/lists/" + Uri.EscapeDataString(listId), ct);
        var wanted = itemIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var updates = new JsonArray();

        foreach (var node in list["listItems"]?.AsArray() ?? [])
        {
            if (node is JsonObject item && item["id"]?.GetValue<string>() is { } id && wanted.Remove(id))
            {
                var copy = item.DeepClone().AsObject();
                edit(id, copy);
                updates.Add(copy);
            }
        }

        if (updates.Count > 0)
        {
            using var _ = await SendAsync(HttpMethod.Put, "api/households/shopping/items", updates, ct);
        }

        return wanted.ToList();
    }

    /// <summary>
    /// Meal plan entries overlapping the range. Since v3.30 Mealie leaves out entries planned for a whole week unless
    /// include_week_entries is set (older servers ignore the parameter). Entries come back by date, a week's entries
    /// ahead of that day's, each group in the order set in Mealie (v3.32+ keeps a position per entry).
    /// </summary>
    public async Task<IReadOnlyList<MealPlanEntry>> GetMealPlanAsync(DateOnly start, DateOnly end, CancellationToken ct)
    {
        var query = $"start_date={start:yyyy-MM-dd}&end_date={end:yyyy-MM-dd}&include_week_entries=true" +
                    "&page=1&perPage=200&orderBy=date&orderDirection=asc";
        var items = (await GetAsync<Page<MealPlanEntry>>("api/households/mealplans?" + query, ct)).Items;
        return items
            .OrderBy(e => e.Date)
            .ThenBy(e => e.IsWeekEntry ? 0 : 1)
            .ThenBy(e => e.Position ?? 0)
            .ThenBy(e => e.Id)
            .ToList();
    }

    /// <param name="endDate">For an entry planned for a whole week (v3.30+): 6 days after <paramref name="date"/>.</param>
    /// <param name="scale">Servings multiplier for the recipe (v3.29+); left to Mealie's default of 1 when null.</param>
    public async Task<MealPlanEntry> CreateMealPlanEntryAsync(
        DateOnly date, string entryType, string? recipeId, string? title, DateOnly? endDate, double? scale,
        CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["date"] = date.ToString("yyyy-MM-dd"),
            ["entryType"] = entryType,
            ["recipeId"] = recipeId,
            ["title"] = title ?? "",
            ["text"] = "",
        };
        if (endDate is not null)
        {
            body["endDate"] = endDate.Value.ToString("yyyy-MM-dd");
        }

        if (scale is not null)
        {
            body["recipeScale"] = scale.Value;
        }

        using var response = await SendAsync(HttpMethod.Post, "api/households/mealplans", body, ct);
        return (await response.Content.ReadFromJsonAsync<MealPlanEntry>(Json, ct))!;
    }

    public Task<MealPlanEntry> GetMealPlanEntryAsync(int entryId, CancellationToken ct) =>
        GetAsync<MealPlanEntry>($"api/households/mealplans/{entryId}", ct);

    /// <summary>
    /// Saves the order of one day's entries, or one week's (v3.32+). Mealie keeps a separate order for a day's
    /// entries and for the entries planned for the week starting that day, and rejects the call with a 409 unless
    /// <paramref name="entryIds"/> lists every entry of that group.
    /// </summary>
    public async Task ReorderMealPlanAsync(DateOnly date, DateOnly? weekEndDate, IReadOnlyList<int> entryIds, CancellationToken ct)
    {
        var body = new[]
        {
            new { date = date.ToString("yyyy-MM-dd"), endDate = weekEndDate?.ToString("yyyy-MM-dd"), entryIds },
        };
        using var _ = await SendAsync(HttpMethod.Put, "api/households/mealplans/reorder", body, ct);
    }

    /// <summary>The household's first day of the week, which Mealie's planner starts each week on.</summary>
    public async Task<DayOfWeek> GetFirstDayOfWeekAsync(CancellationToken ct)
    {
        var preferences = await GetAsync<JsonObject>("api/households/preferences", ct);
        var day = preferences["firstDayOfWeek"]?.GetValue<int>() ?? 0;
        return (DayOfWeek)Math.Clamp(day, 0, 6);
    }

    /// <summary>Edits a meal plan entry. The update replaces the whole entry, so it is round-tripped from the server.</summary>
    public async Task<MealPlanEntry> UpdateMealPlanEntryAsync(int entryId, Action<JsonObject> edit, CancellationToken ct)
    {
        var path = $"api/households/mealplans/{entryId}";
        var entry = await GetAsync<JsonObject>(path, ct);
        entry.Remove("recipe");
        edit(entry);
        using var response = await SendAsync(HttpMethod.Put, path, entry, ct);
        return (await response.Content.ReadFromJsonAsync<MealPlanEntry>(Json, ct))!;
    }

    public async Task<MealPlanEntry> DeleteMealPlanEntryAsync(int entryId, CancellationToken ct)
    {
        var path = $"api/households/mealplans/{entryId}";
        var entry = await GetAsync<MealPlanEntry>(path, ct);
        using var _ = await SendAsync(HttpMethod.Delete, path, body: null, ct);
        return entry;
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, body: null, ct);
        return (await response.Content.ReadFromJsonAsync<T>(Json, ct))
               ?? throw new MealieApiException($"Mealie returned an empty response for {path}.");
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body, CancellationToken ct, TimeSpan? timeout = null)
    {
        if (_options.ApiToken is null)
        {
            throw new MealieApiException(
                $"No Mealie API token configured. Set the {MealieOptions.ApiTokenVariable} environment variable.");
        }

        using var request = new HttpRequestMessage(method, path);
        if (body is HttpContent content)
        {
            request.Content = content;
        }
        else if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        var limit = timeout ?? DefaultTimeout;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(limit);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, timer.Token);
        }
        catch (HttpRequestException ex)
        {
            throw new MealieApiException($"Could not reach Mealie at {_http.BaseAddress}: {ex.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MealieApiException($"Mealie didn't answer {method} {path} within {limit.TotalSeconds:0} seconds.");
        }

        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(ct);
            response.Dispose();
            if (detail.Length > 300)
            {
                detail = detail[..300] + "…";
            }

            throw new MealieApiException($"Mealie {method} {path} failed with {(int)response.StatusCode}: {detail}", response.StatusCode);
        }

        return response;
    }

    /// <summary>
    /// The file name with accents dropped and other non-ASCII characters replaced, e.g. "Grandma’s Crêpes.pdf" becomes
    /// "Grandma_s Crepes.pdf". Mealie reads an upload's type from its name, and its form parser can't be relied on to
    /// decode an encoded non-ASCII name.
    /// </summary>
    internal static string AsciiFileName(string name)
    {
        var ascii = new string(name.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
            .Select(c => c is >= ' ' and <= '~' and not ('"' or '\\') ? c : '_')
            .ToArray());
        return Path.GetFileNameWithoutExtension(ascii).Any(char.IsAsciiLetterOrDigit)
            ? ascii
            : "upload" + Path.GetExtension(ascii);
    }
}
