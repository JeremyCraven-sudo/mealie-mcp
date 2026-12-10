using System.Text.Json.Serialization;

namespace MealieMcp.Mealie;

// Minimal views of Mealie v3 API payloads (see docs/mealie-openapi-v3.32.0.json; docs/COMPATIBILITY.md lists what
// changed since v3.28.0). Only the fields the tools actually use are modeled; everything else is ignored. Fields added
// in later releases are nullable so older servers still deserialize.

public sealed record Page<T>(
    [property: JsonPropertyName("page")] int PageNumber,
    [property: JsonPropertyName("per_page")] int PerPage,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("total_pages")] int TotalPages,
    [property: JsonPropertyName("items")] IReadOnlyList<T> Items);

public sealed record NamedRef(string? Id, string? Name, string? Slug);

/// <summary>A tag, category or tool.</summary>
public sealed record Organizer(string Id, string Name, string? Slug);

/// <summary>A local file sent to Mealie's AI import.</summary>
public sealed record UploadFile(string FileName, byte[] Bytes, string ContentType, bool IsImage);

public sealed record RecipeSummary(
    string? Id,
    string Slug,
    string? Name,
    string? Description,
    string? TotalTime,
    int? TotalTimeSeconds,
    string? RecipeYield,
    double? Rating,
    IReadOnlyList<NamedRef>? Tags,
    IReadOnlyList<NamedRef>? RecipeCategory)
{
    /// <summary>Total time for display: structured seconds (v3.29+) or the free-text time.</summary>
    public string? TotalTimeDisplay => RecipeTimes.Display(TotalTimeSeconds, TotalTime);
}

public sealed record RecipeIngredient(string? Display, string? Note, string? Title, string? OriginalText);

/// <param name="DurationSeconds">v3.30+: how long the step takes, when the recipe says.</param>
public sealed record RecipeStep(string? Title, string Text, int? DurationSeconds = null);

/// <remarks>
/// Mealie's "Cook Time" is <c>performTime</c>. The UI never used the separate <c>cookTime</c> field, which was
/// dropped in v3.31 (its values moved to performTime); it is only read as a last resort for older servers.
/// </remarks>
public sealed record Recipe(
    string? Id,
    string Slug,
    string? Name,
    string? Description,
    double? RecipeServings,
    string? RecipeYield,
    string? TotalTime,
    string? PrepTime,
    string? PerformTime,
    string? CookTime,
    int? TotalTimeSeconds,
    int? PrepTimeSeconds,
    int? PerformTimeSeconds,
    [property: JsonPropertyName("orgURL")] string? OrgUrl,
    IReadOnlyList<NamedRef>? Tags,
    IReadOnlyList<RecipeIngredient>? RecipeIngredient,
    IReadOnlyList<RecipeStep>? RecipeInstructions)
{
    public string? TotalTimeDisplay => RecipeTimes.Display(TotalTimeSeconds, TotalTime);

    public string? PrepTimeDisplay => RecipeTimes.Display(PrepTimeSeconds, PrepTime);

    public string? CookTimeDisplay => RecipeTimes.Display(PerformTimeSeconds, PerformTime, CookTime);
}

public sealed record ShoppingListSummary(string Id, string? Name);

public sealed record Label(string Id, string Name);

/// <summary>A cookbook: a named page of the recipes that match its filter.</summary>
public sealed record Cookbook(string Id, string Name, string? Slug, string? Description);

public sealed record ShoppingListItem(
    string Id,
    string ShoppingListId,
    string? Display,
    string? Note,
    double Quantity,
    bool Checked,
    int Position,
    Label? Label);

public sealed record ShoppingList(string Id, string? Name, IReadOnlyList<ShoppingListItem>? ListItems);

/// <param name="EndDate">v3.30+: set (always 6 days after <paramref name="Date"/>) when the entry is planned for a whole
/// week rather than a specific day.</param>
/// <param name="RecipeScale">v3.29+: servings multiplier for this entry's recipe (1 = as written).</param>
/// <param name="Position">v3.32+: order of the entry within its day (or week).</param>
public sealed record MealPlanEntry(
    int Id,
    DateOnly Date,
    DateOnly? EndDate,
    string? EntryType,
    string? Title,
    string? Text,
    string? RecipeId,
    double? RecipeScale,
    int? Position,
    RecipeSummary? Recipe)
{
    public bool IsWeekEntry => EndDate is not null;
}
