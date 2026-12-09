using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MealieMcp.Mealie;

public enum ParseOutcome
{
    /// <summary>Food matched one already in Mealie (and so usually has a store-section label).</summary>
    Matched,
    /// <summary>Parser is confident but the food is new; it will be created (without a label).</summary>
    NewFood,
    /// <summary>Line is left as plain text: already structured, a section title, or the parse looked unreliable.</summary>
    KeptAsText,
}

public sealed record ParsedLine(
    int Index,
    string Original,
    ParseOutcome Outcome,
    double? Quantity,
    string? Unit,
    string? Food,
    string? Section,
    string? Note,
    double Confidence)
{
    /// <summary>The parser's raw ingredient object, used when applying the plan.</summary>
    internal JsonObject? Parsed { get; init; }
}

/// <summary>
/// Turns a recipe's free-text ingredient lines into structured Mealie ingredients (quantity, unit, food).
/// Structured ingredients are what let shopping lists group items by store section and merge duplicates.
/// </summary>
public static class IngredientParsing
{
    /// <summary>Minimum parser confidence before a brand-new food is created.</summary>
    public const double NewFoodConfidence = 0.9;

    /// <summary>Minimum parser confidence for using a parse at all.</summary>
    public const double MinimumConfidence = 0.5;

    public static async Task<IReadOnlyList<ParsedLine>> PlanAsync(MealieClient mealie, JsonObject recipe, CancellationToken ct)
    {
        var ingredients = recipe["recipeIngredient"]?.AsArray() ?? [];
        var toParse = new List<(int Index, string Text)>();
        var plan = new ParsedLine?[ingredients.Count];

        for (var i = 0; i < ingredients.Count; i++)
        {
            var ing = ingredients[i]!.AsObject();
            var text = OriginalText(ing);
            if (ing["food"] is JsonObject || !string.IsNullOrWhiteSpace(Str(ing, "title")) || string.IsNullOrWhiteSpace(text))
            {
                // Already structured, a section heading, or empty: leave alone.
                plan[i] = new ParsedLine(i, text, ParseOutcome.KeptAsText, null, null, null, null, null, 1);
            }
            else
            {
                toParse.Add((i, text));
            }
        }

        if (toParse.Count > 0)
        {
            var results = await mealie.ParseIngredientsAsync(toParse.Select(p => WithoutPrices(p.Text)).ToList(), ct);
            for (var k = 0; k < toParse.Count; k++)
            {
                plan[toParse[k].Index] = Classify(toParse[k].Index, toParse[k].Text, results[k]!.AsObject());
            }
        }

        return plan.Select(p => p!).ToList();
    }

    internal static ParsedLine Classify(int index, string original, JsonObject result)
    {
        var ing = result["ingredient"]?.AsObject();
        var confidence = result["confidence"]?["average"]?.GetValue<double>() ?? 0;
        var food = ing?["food"] as JsonObject;
        var foodName = food is null ? null : Str(food, "name");
        var foodId = food is null ? null : Str(food, "id");
        var unit = ing?["unit"] as JsonObject;

        var outcome = foodName is null || confidence < MinimumConfidence ? ParseOutcome.KeptAsText
            : foodId is not null ? ParseOutcome.Matched
            : confidence >= NewFoodConfidence ? ParseOutcome.NewFood
            : ParseOutcome.KeptAsText;

        return new ParsedLine(
            index,
            original,
            outcome,
            ing?["quantity"]?.GetValue<double>(),
            unit is null ? null : Str(unit, "name"),
            foodName,
            food?["label"] is JsonObject label ? Str(label, "name") : null,
            ing is null ? null : Str(ing, "note"),
            Math.Round(confidence, 2))
        {
            Parsed = ing,
        };
    }

    /// <summary>
    /// The plan with lines that would create a food left as text instead, so only lines matching a food Mealie
    /// already has get linked. The parser often names a variant of an existing food ("ground cumin" for cumin).
    /// </summary>
    public static IReadOnlyList<ParsedLine> WithoutNewFoods(IReadOnlyList<ParsedLine> plan) =>
        plan.Select(p => p.Outcome == ParseOutcome.NewFood ? p with { Outcome = ParseOutcome.KeptAsText } : p).ToList();

    /// <summary>
    /// The plan with each line whose parsed food has one of the given names linked to the existing food named for it,
    /// e.g. "ground cumin" to cumin, keeping the words the food's name lacks ("ground") in the note. Lines read with
    /// too little confidence stay as they are. Only the foods this plan's lines need are looked up; throws, changing
    /// nothing, if Mealie has no food by one of those names.
    /// </summary>
    public static async Task<IReadOnlyList<ParsedLine>> WithFoodsAsync(
        MealieClient mealie, IReadOnlyList<ParsedLine> plan, IReadOnlyDictionary<string, string> useFoods,
        CancellationToken ct)
    {
        var nameFor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (parsedName, name) in useFoods)
        {
            nameFor[parsedName.Trim()] = name.Trim();
        }

        bool Linkable(ParsedLine line, out string name)
        {
            name = "";
            return line.Parsed is not null && line.Food is { } food && line.Confidence >= MinimumConfidence
                   && nameFor.TryGetValue(food.Trim(), out name!);
        }

        var existing = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        var needed = plan.Select(line => Linkable(line, out var name) ? name : null).OfType<string>();
        foreach (var name in needed.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var found = await mealie.SearchFoodsAsync(name, ct, perPage: 100);
            var food = found.FirstOrDefault(f => string.Equals(Str(f, "name"), name, StringComparison.OrdinalIgnoreCase))
                       ?? found.FirstOrDefault(f => SameFood(Str(f, "name"), name));
            if (food is null)
            {
                unknown.Add(name);
            }
            else
            {
                existing[name] = food;
            }
        }

        if (unknown.Count > 0)
        {
            throw new MealieApiException($"Mealie has no food named {string.Join(", ", unknown.Select(n => $"'{n}'"))}; " +
                                         "useFoods only links lines to foods Mealie already has.");
        }

        return plan.Select(line =>
        {
            if (!Linkable(line, out var name))
            {
                return line;
            }

            var food = existing[name];
            var foodName = Str(food, "name")!;
            var note = string.Join(", ", new[] { ExtraWords(line.Food!, foodName), line.Note }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var linked = line.Parsed!.DeepClone().AsObject();
            linked["food"] = new JsonObject { ["id"] = Str(food, "id"), ["name"] = foodName };
            linked["note"] = note;
            return line with
            {
                Outcome = ParseOutcome.Matched,
                Food = foodName,
                Section = food["label"] is JsonObject label ? Str(label, "name") : null,
                Note = note.Length > 0 ? note : null,
                Parsed = linked,
            };
        }).ToList();
    }

    /// <summary>
    /// The words of a line's food name that the food it's linked to doesn't have, as written: "ground" for ground
    /// cumin linked to cumin, "center-cut loin (boneless)" for pork center-cut loin chops (boneless) linked to pork
    /// chop. Empty when the food's name isn't all in the line's (barbecue sauce linked to bbq sauce).
    /// </summary>
    internal static string ExtraWords(string lineFood, string food)
    {
        var tokens = lineFood.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = tokens.SelectMany((token, t) => Words(token).Select(word => (Token: t, Word: word))).ToList();
        var used = new HashSet<int>();
        foreach (var wanted in Words(food))
        {
            var hit = words.FindIndex(w => SameFood(w.Word, wanted));
            if (hit < 0)
            {
                return "";
            }

            used.Add(words[hit].Token);
            words.RemoveAt(hit);
        }

        return string.Join(' ', tokens.Where((_, t) => !used.Contains(t)));
    }

    private static List<string> Words(string text) =>
        Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0).ToList();

    /// <summary>
    /// Writes the plan back to the recipe. Matched and new foods become structured ingredients; everything else is
    /// kept exactly as it was. The original line is always preserved in originalText.
    /// </summary>
    public static async Task<JsonArray> ApplyAsync(
        MealieClient mealie, string slug, JsonObject recipe, IReadOnlyList<ParsedLine> plan, CancellationToken ct)
    {
        var current = recipe["recipeIngredient"]?.AsArray() ?? [];
        var createdFoods = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var updated = new JsonArray();

        foreach (var line in plan)
        {
            var existing = current[line.Index]!.DeepClone().AsObject();
            if (line.Outcome == ParseOutcome.KeptAsText)
            {
                updated.Add(existing);
                continue;
            }

            var ing = line.Parsed!;
            var food = ing["food"]!.AsObject();
            if (Str(food, "id") is null)
            {
                var name = Str(food, "name")!;
                if (!createdFoods.TryGetValue(name, out var created))
                {
                    // The parser can miss an existing food over casing or plurals; reuse an exact match if there is one.
                    created = (await mealie.SearchFoodsAsync(name, ct)).FirstOrDefault(f => SameFood(Str(f, "name"), name))
                              ?? await mealie.CreateFoodAsync(name, ct);
                    createdFoods[name] = created;
                }

                food = created;
            }

            // Units the parser couldn't match to an existing unit go into the note rather than being created.
            var unit = ing["unit"] as JsonObject;
            var note = Str(ing, "note");
            if (unit is not null && Str(unit, "id") is null)
            {
                note = string.Join(", ", new[] { Str(unit, "name"), note }.Where(s => !string.IsNullOrWhiteSpace(s)));
                unit = null;
            }

            existing["quantity"] = ing["quantity"]?.GetValue<double>() ?? 0;
            existing["unit"] = unit is null ? null : new JsonObject { ["id"] = Str(unit, "id"), ["name"] = Str(unit, "name") };
            existing["food"] = new JsonObject { ["id"] = Str(food, "id"), ["name"] = Str(food, "name") };
            existing["note"] = note ?? "";
            existing["originalText"] = line.Original;
            existing.Remove("display");
            updated.Add(existing);
        }

        await mealie.UpdateRecipeIngredientsAsync(slug, updated, ct);
        return updated;
    }

    /// <summary>
    /// The line without prices such as "($0.08)", which some recipe sites add to every ingredient. Left in, the
    /// parser can take the price for part of the food's name ("black pepper $0.08").
    /// </summary>
    public static string WithoutPrices(string line)
    {
        var text = Regex.Replace(line, @"\s*\$\s?\d+(?:[.,]\d+)?\**", "");
        text = Regex.Replace(text, @"[,;]\s*\)", ")");
        string before;
        do
        {
            before = text;
            text = Regex.Replace(text, @"\(\s*\)", "");
        }
        while (text != before);

        return Regex.Replace(text, @"\s{2,}", " ").Trim();
    }

    internal static bool SameFood(string? a, string b)
    {
        // Possible singular forms: "oranges" -> orange/orang, "tomatoes" -> tomatoe/tomato.
        static HashSet<string> Forms(string s)
        {
            s = s.Trim().ToLowerInvariant();
            var forms = new HashSet<string> { s };
            if (s.EndsWith('s') && s.Length > 2) forms.Add(s[..^1]);
            if (s.EndsWith("es") && s.Length > 3) forms.Add(s[..^2]);
            return forms;
        }

        return a is not null && Forms(a).Overlaps(Forms(b));
    }

    private static string OriginalText(JsonObject ing) =>
        Str(ing, "originalText") ?? Str(ing, "note") ?? Str(ing, "display") ?? "";

    private static string? Str(JsonObject obj, string name) =>
        obj[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
}
