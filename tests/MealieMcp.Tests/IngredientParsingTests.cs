using System.Net;
using System.Text.Json.Nodes;
using MealieMcp.Mealie;
using MealieMcp.Tools;
using ModelContextProtocol;

namespace MealieMcp.Tests;

public class IngredientParsingTests
{
    private static JsonObject Result(string? foodId, string foodName, double confidence, string? unitId = "u1", string? label = null)
    {
        var food = new JsonObject { ["id"] = foodId, ["name"] = foodName };
        if (label is not null)
        {
            food["label"] = new JsonObject { ["id"] = "l", ["name"] = label };
        }

        return new JsonObject
        {
            ["input"] = "x",
            ["confidence"] = new JsonObject { ["average"] = confidence },
            ["ingredient"] = new JsonObject
            {
                ["quantity"] = 2.0,
                ["note"] = "chopped",
                ["unit"] = new JsonObject { ["id"] = unitId, ["name"] = "cup" },
                ["food"] = food,
            },
        };
    }

    [Theory]
    [InlineData("f1", 0.6, ParseOutcome.Matched)]      // known food, decent confidence
    [InlineData(null, 0.95, ParseOutcome.NewFood)]     // unknown food, very confident
    [InlineData(null, 0.8, ParseOutcome.KeptAsText)]   // unknown food, not confident enough to create
    [InlineData("f1", 0.3, ParseOutcome.KeptAsText)]   // known food but unreliable parse
    public void Classify_AppliesConfidenceRules(string? foodId, double confidence, ParseOutcome expected)
    {
        var line = IngredientParsing.Classify(0, "2 cups onion, chopped", Result(foodId, "onion", confidence));

        Assert.Equal(expected, line.Outcome);
    }

    [Theory]
    [InlineData("Orange", "oranges", true)]
    [InlineData("tomatoes", "tomato", true)]
    [InlineData("ginger root", "ginger", false)]
    [InlineData(null, "ginger", false)]
    public void SameFood_IgnoresCaseAndPlurals_ButNotDifferentFoods(string? a, string b, bool expected)
    {
        Assert.Equal(expected, IngredientParsing.SameFood(a, b));
    }

    [Fact]
    public void Classify_ReportsSectionFromFoodLabel()
    {
        var line = IngredientParsing.Classify(3, "2 oranges", Result("f1", "orange", 0.9, label: "Produce"));

        Assert.Equal("Produce", line.Section);
        Assert.Equal(3, line.Index);
        Assert.Equal(2, line.Quantity);
    }

    [Fact]
    public async Task Apply_CreatesNewFood_MovesUnknownUnitToNote_KeepsOtherLinesAndOriginalText()
    {
        var recipe = JsonNode.Parse("""
            {"slug":"r","recipeIngredient":[
              {"note":"2 cups mystery grain","display":"2 cups mystery grain","referenceId":"ref-1"},
              {"title":"For the sauce","note":"","referenceId":"ref-2"}
            ]}
            """)!.AsObject();
        var plan = new[]
        {
            IngredientParsing.Classify(0, "2 cups mystery grain", Result(null, "mystery grain", 0.95, unitId: null)),
            new ParsedLine(1, "", ParseOutcome.KeptAsText, null, null, null, null, null, 1),
        };

        var handler = new FakeHttpHandler(req => req.RequestUri!.AbsolutePath == "/api/foods"
            ? (HttpStatusCode.Created, """{"id":"new-food","name":"mystery grain"}""")
            : (HttpStatusCode.OK, "{}"));
        var client = new MealieClient(new HttpClient(handler), new MealieOptions(new Uri("http://mealie.test/"), "t"));

        await IngredientParsing.ApplyAsync(client, "r", recipe, plan, CancellationToken.None);

        var patch = handler.Requests.Single(r => r.Method == HttpMethod.Patch);
        var sent = JsonNode.Parse(patch.Body!)!["recipeIngredient"]!.AsArray();
        var first = sent[0]!.AsObject();
        Assert.Equal("new-food", first["food"]!["id"]!.GetValue<string>());
        Assert.Null(first["unit"]);
        Assert.Equal("cup, chopped", first["note"]!.GetValue<string>());
        Assert.Equal("2 cups mystery grain", first["originalText"]!.GetValue<string>());
        Assert.Equal("ref-1", first["referenceId"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(recipe["recipeIngredient"]![1], sent[1]), "untouched line changed");
    }

    // Lines from a site that prices every ingredient; the parser read the first two foods as "black pepper $0.08"
    // and "garlic $0.12".
    [Theory]
    [InlineData("½ tsp black pepper (freshly cracked, (divided) $0.08)", "½ tsp black pepper (freshly cracked, (divided))")]
    [InlineData("2 garlic cloves (minced, (1 Tbsp) $0.12)", "2 garlic cloves (minced, (1 Tbsp))")]
    [InlineData("1/2 lb. ground beef ($1.99)", "1/2 lb. ground beef")]
    [InlineData("1 15oz. can black beans ( $0.89)", "1 15oz. can black beans")]
    [InlineData("2 Tbsp cooking oil (divided, $0.08)", "2 Tbsp cooking oil (divided)")]
    [InlineData("1 cup shredded cheddar** ($0.75)", "1 cup shredded cheddar**")]
    [InlineData("4 pork center-cut loin chops (boneless, $4.00*)", "4 pork center-cut loin chops (boneless)")]
    [InlineData("1 cup rice (1 cup = 185 g)", "1 cup rice (1 cup = 185 g)")]
    public void WithoutPrices_DropsPricesAndTheParenthesesLeftEmpty(string line, string expected) =>
        Assert.Equal(expected, IngredientParsing.WithoutPrices(line));

    [Fact]
    public async Task ParseTool_WithoutCreatingFoods_LinksOnlyKnownFoods()
    {
        var recipe = """
            {"slug":"r","recipeIngredient":[
              {"note":"1 cup onion, chopped","referenceId":"ref-1"},
              {"note":"1 tsp ground cumin","referenceId":"ref-2"}
            ]}
            """;
        var parsed = new JsonArray(Result("f1", "onion", 0.95), Result(null, "ground cumin", 0.95));
        var (client, handler) = TestMealie.Routed(req => (req.Method.Method, req.Path()) switch
        {
            ("GET", "/api/recipes/r") => recipe,
            ("POST", "/api/parser/ingredients") => parsed.ToJsonString(),
            ("PATCH", "/api/recipes/r") => "{}",
            _ => null,
        });

        var json = JsonNode.Parse(await RecipeTools.ParseRecipeIngredients(client, "r", apply: true, createFoods: false))!;

        Assert.True(json["applied"]!.GetValue<bool>());
        Assert.Equal(1, json["summary"]!["matched"]!.GetValue<int>());
        Assert.Equal(0, json["summary"]!["newFoods"]!.GetValue<int>());
        Assert.Equal(1, json["summary"]!["keptAsText"]!.GetValue<int>());
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/api/foods"));
        var sent = JsonNode.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Patch).Body!)!["recipeIngredient"]!.AsArray();
        Assert.Equal("f1", sent[0]!["food"]!["id"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(recipe)!["recipeIngredient"]![1], sent[1]), "the new-food line changed");
    }

    [Fact]
    public async Task ParseTool_UseFoods_LinksNamesTheParserReadsDifferentlyToExistingFoods()
    {
        var recipe = """
            {"slug":"r","recipeIngredient":[
              {"note":"1 tsp ground cumin","referenceId":"ref-1"},
              {"note":"2 cups crushed Ritz or other crackers","referenceId":"ref-2"},
              {"note":"1 cup onion","referenceId":"ref-3"},
              {"note":"Optional: sriracha, to taste","referenceId":"ref-4"},
              {"note":"4 hamburger buns","referenceId":"ref-5"}
            ]}
            """;
        var parsed = new JsonArray(
            Result(null, "ground cumin", 0.95), Result(null, "Ritz crackers", 0.79), Result("f1", "onion", 0.95),
            Result(null, "sriracha", 0.46), Result(null, "hamburger buns", 0.95));
        var (client, handler) = TestMealie.Routed(req => (req.Method.Method, req.Path()) switch
        {
            ("GET", "/api/recipes/r") => recipe,
            ("POST", "/api/parser/ingredients") => parsed.ToJsonString(),
            ("GET", "/api/foods") when req.Query().Contains("search=cumin") =>
                """{"items":[{"id":"f2","name":"cumin seed"},{"id":"f3","name":"cumin","label":{"name":"Spices"}}]}""",
            ("GET", "/api/foods") when req.Query().Contains("search=cracker") =>
                """{"items":[{"id":"f4","name":"graham cracker"},{"id":"f5","name":"crackers"}]}""",
            ("GET", "/api/foods") when req.Query().Contains("search=sriracha") => """{"items":[{"id":"f6","name":"sriracha"}]}""",
            ("PATCH", "/api/recipes/r") => "{}",
            _ => null,
        });
        var useFoods = new Dictionary<string, string>
        {
            ["Ground Cumin"] = "cumin", ["ritz crackers"] = "cracker", ["sriracha"] = "sriracha", ["hot sauce"] = "tabasco",
        };

        var json = JsonNode.Parse(await RecipeTools.ParseRecipeIngredients(
            client, "r", apply: true, createFoods: false, useFoods: useFoods))!;

        // Cumin and the crackers (a plural of the name asked for) are linked, keeping "ground" and "Ritz" in the note;
        // the onion matched anyway. The sriracha line was read with too little confidence, and nothing was given for
        // the buns, which aren't created.
        var lines = json["lines"]!.AsArray();
        Assert.Equal(["Matched", "Matched", "Matched", "KeptAsText", "KeptAsText"], lines.Select(l => l!["outcome"]!.GetValue<string>()));
        Assert.Equal("cumin", lines[0]!["food"]!.GetValue<string>());
        Assert.Equal("Spices", lines[0]!["section"]!.GetValue<string>());
        Assert.Equal("ground, chopped", lines[0]!["note"]!.GetValue<string>());
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post && r.PathAndQuery.StartsWith("/api/foods"));
        // Only the foods a line needs are looked up: not the sriracha (too unsure a line) or tabasco (no line).
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.Contains("search=sriracha") || r.PathAndQuery.Contains("search=tabasco"));
        var sent = JsonNode.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Patch).Body!)!["recipeIngredient"]!.AsArray();
        Assert.Equal(["f3", "f5", "f1"], sent.Take(3).Select(s => s!["food"]!["id"]!.GetValue<string>()));
        Assert.Equal(["ground, chopped", "Ritz, chopped", "chopped"], sent.Take(3).Select(s => s!["note"]!.GetValue<string>()));
        Assert.Equal("1 tsp ground cumin", sent[0]!["originalText"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(recipe)!["recipeIngredient"]![3], sent[3]), "the sriracha line changed");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(recipe)!["recipeIngredient"]![4], sent[4]), "the buns line changed");
    }

    [Theory]
    [InlineData("ground cumin", "cumin", "ground")]
    [InlineData("pork center-cut loin chops (boneless)", "pork chop", "center-cut loin (boneless)")]
    [InlineData("baby red potatoes", "potato", "baby red")]
    [InlineData("Silver Fern Farms Angus Ground Beef", "ground beef", "Silver Fern Farms Angus")]
    [InlineData("beef broth (low sodium)", "low-sodium beef broth", "")]
    [InlineData("barbecue sauce", "bbq sauce", "")]
    [InlineData("Worcestershire", "worcestershire sauce", "")]
    [InlineData("Cumin", "cumin", "")]
    public void ExtraWords_KeepsWhatTheFoodsNameLacks_OnlyWhenItsNameIsAllInTheLines(string lineFood, string food, string expected) =>
        Assert.Equal(expected, IngredientParsing.ExtraWords(lineFood, food));

    [Fact]
    public async Task ParseTool_UseFoods_WithAFoodMealieDoesntHave_ChangesNothing()
    {
        var (client, handler) = TestMealie.Routed(req => (req.Method.Method, req.Path()) switch
        {
            ("GET", "/api/recipes/r") => """{"slug":"r","recipeIngredient":[{"note":"1 tsp ground cumin"}]}""",
            ("POST", "/api/parser/ingredients") => new JsonArray(Result(null, "ground cumin", 0.95)).ToJsonString(),
            ("GET", "/api/foods") => """{"items":[{"id":"f2","name":"cumin seed"}]}""",
            _ => null,
        });

        var ex = await Assert.ThrowsAsync<McpException>(() => RecipeTools.ParseRecipeIngredients(
            client, "r", apply: true, useFoods: new Dictionary<string, string> { ["ground cumin"] = "cumin" }));

        Assert.Contains("no food named 'cumin'", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Method != HttpMethod.Get && r.PathAndQuery != "/api/parser/ingredients");
    }

    [Fact]
    public async Task Plan_SendsLinesWithoutPrices_AndKeepsTheOriginal()
    {
        var parsed = new JsonArray(Result("f1", "ground beef", 0.95));
        var handler = new FakeHttpHandler(_ => (HttpStatusCode.OK, parsed.ToJsonString()));
        var client = new MealieClient(new HttpClient(handler), new MealieOptions(new Uri("http://mealie.test/"), "t"));
        var recipe = JsonNode.Parse("""{"recipeIngredient":[{"note":"1/2 lb. ground beef ($1.99)"}]}""")!.AsObject();

        var plan = await IngredientParsing.PlanAsync(client, recipe, CancellationToken.None);

        Assert.Equal("1/2 lb. ground beef", JsonNode.Parse(handler.Requests.Single().Body!)!["ingredients"]![0]!.GetValue<string>());
        Assert.Equal("1/2 lb. ground beef ($1.99)", Assert.Single(plan).Original);
    }
}
