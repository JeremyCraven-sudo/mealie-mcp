using System.Text.Json.Nodes;
using MealieMcp.Mealie;
using MealieMcp.Tools;
using ModelContextProtocol;

namespace MealieMcp.Tests;

public class RecipeDiscoveryToolsTests
{
    private const string Recipes = """
        {"page":1,"per_page":20,"total":1,"total_pages":1,"items":[
          {"id":"r1","slug":"chicken-stir-fry","name":"Chicken Stir Fry","description":"Weeknight dinner.",
           "totalTimeSeconds":1500,"rating":4.5,"tags":[{"id":"t1","name":"Quick","slug":"quick"}]}
        ]}
        """;

    private static (MealieClient Client, FakeHttpHandler Handler) Server(string version = "v3.32.0") =>
        TestMealie.Routed(req => req.Path() switch
        {
            "/api/app/about" => TestMealie.About(version),
            "/api/organizers/tags" => """
                {"page":1,"per_page":-1,"total":2,"total_pages":1,"items":[
                  {"id":"t1","name":"Quick","slug":"quick"},{"id":"t2","name":"Vegetarian","slug":"vegetarian"}]}
                """,
            "/api/foods" when req.Query().Contains("search=chicken") => """
                {"items":[{"id":"f1","name":"chicken breast"},{"id":"f2","name":"chicken broth"},{"id":"f3","name":"chickpea"}]}
                """,
            "/api/foods" when req.Query().Contains("search=mushroom") => """{"items":[{"id":"f9","name":"mushrooms"}]}""",
            "/api/foods" => """{"items":[]}""",
            "/api/users/self" => """{"id":"u1","username":"me"}""",
            "/api/recipes" => Recipes,
            "/api/recipes/chili" => """
                {"slug":"chili","name":"Chili","recipeIngredient":[
                  {"food":{"id":"f1","name":"chicken breast"}},{"food":{"id":"f5","name":"onion"}}]}
                """,
            "/api/recipes/suggestions" => """
                {"items":[{"recipe":{"slug":"chili","name":"Chili","totalTimeSeconds":4200},
                  "missingFoods":[{"id":"f5","name":"onion"}],
                  "substitutedFoods":[{"food":{"name":"butter"},"substituteFood":{"name":"margarine"}}],
                  "missingTools":[]}]}
                """,
            _ => null,
        });

    private static string RecipeQuery(FakeHttpHandler handler) =>
        Uri.UnescapeDataString(handler.Requests.Single(r => r.PathAndQuery.StartsWith("/api/recipes?")).PathAndQuery);

    [Fact]
    public async Task FindRecipes_TurnsEveryFilterIntoOneQueryFilter()
    {
        var (client, handler) = Server();

        var json = JsonNode.Parse(await RecipeDiscoveryTools.FindRecipes(client,
            tags: ["quick"], withFoods: ["chicken"], withoutFoods: ["mushroom"], maxTotalMinutes: 30, minRating: 4,
            favoritesOnly: true, notMadeInDays: 14, sort: "quickest"))!;

        var query = RecipeQuery(handler);
        var cutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-14).ToString("yyyy-MM-dd");
        Assert.Contains("tags.id CONTAINS ALL [\"t1\"]", query);
        Assert.Contains("recipe_ingredient.food.id IN [\"f1\", \"f2\"]", query);
        Assert.Contains("recipe_ingredient.food.id NOT IN [\"f9\"]", query);
        Assert.Contains("total_time_seconds <= 1800", query);
        Assert.Contains("rating >= 4", query);
        Assert.Contains("favorited_by.id = \"u1\"", query);
        Assert.Contains($"(last_made IS NULL OR last_made < \"{cutoff}\")", query);
        Assert.Contains("orderBy=total_time_seconds&orderDirection=asc", query);

        var recipe = Assert.Single(json["recipes"]!.AsArray())!;
        Assert.Equal("25 minutes", recipe["totalTime"]!.GetValue<string>());
        Assert.Equal(["chicken breast", "chicken broth"], json["foodsMatched"]!["chicken"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task FindRecipes_WithNoFilters_SendsNoQueryFilter_AndSkipsTheVersionCheck()
    {
        var (client, handler) = Server();

        await RecipeDiscoveryTools.FindRecipes(client, text: "stir fry");

        var query = RecipeQuery(handler);
        Assert.DoesNotContain("queryFilter", query);
        Assert.Contains("search=stir fry", query);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/api/app/about"));
    }

    [Fact]
    public async Task FindRecipes_UnknownTag_ListsTheTags()
    {
        var (client, _) = Server();

        var ex = await Assert.ThrowsAsync<McpException>(() => RecipeDiscoveryTools.FindRecipes(client, tags: ["spicy"]));

        Assert.Contains("No tag named 'spicy'", ex.Message);
        Assert.Contains("Quick, Vegetarian", ex.Message);
    }

    [Fact]
    public async Task FindRecipes_WithAFoodMealieDoesntHave_SaysNothingCanMatch()
    {
        var (client, _) = Server();

        var ex = await Assert.ThrowsAsync<McpException>(() => RecipeDiscoveryTools.FindRecipes(client, withFoods: ["durian"]));

        Assert.Contains("durian", ex.Message);
    }

    [Fact]
    public async Task FindRecipes_Random_SendsASeed()
    {
        var (client, handler) = Server();

        await RecipeDiscoveryTools.FindRecipes(client, sort: "random");

        Assert.Contains("orderBy=random", RecipeQuery(handler));
        Assert.Contains("paginationSeed=", RecipeQuery(handler));
    }

    [Fact]
    public async Task FindRecipes_MaxTime_OnAnOlderMealie_SaysWhichVersionItNeeds()
    {
        var (client, _) = Server(version: "v3.28.0");

        var ex = await Assert.ThrowsAsync<McpException>(() => RecipeDiscoveryTools.FindRecipes(client, maxTotalMinutes: 30));

        Assert.Contains("v3.29.0", ex.Message);
    }

    [Theory]
    [InlineData("chicken breast", "chicken", true)]
    [InlineData("chickpea", "chicken", false)]
    [InlineData("eggplant", "egg", false)]
    [InlineData("eggs", "egg", true)]
    [InlineData("Tomatoes", "tomato", true)]
    [InlineData("black pepper", "pepper", true)]
    [InlineData("lean ground beef", "ground beef", true)]
    [InlineData("beef broth", "ground beef", false)]
    [InlineData("peanut butter", "peanuts", true)]
    public void ContainsWords_MatchesWholeWords_SingularOrPlural(string food, string query, bool expected) =>
        Assert.Equal(expected, RecipeDiscoveryTools.ContainsWords(food, query));

    [Fact]
    public async Task SuggestRecipes_ListsWhatsMissing_AndSubstitutions()
    {
        var (client, handler) = Server();

        var json = JsonNode.Parse(await RecipeDiscoveryTools.SuggestRecipes(client, ["chicken", "durian"]))!;

        // Chicken broth is made from chicken, not a kind of it, so having chicken doesn't cover it.
        var query = Uri.UnescapeDataString(handler.Requests.Single(r => r.PathAndQuery.StartsWith("/api/recipes/suggestions")).PathAndQuery);
        Assert.Contains("foods=f1", query);
        Assert.DoesNotContain("foods=f2", query);
        Assert.Contains("limit=30&maxMissingFoods=15&", query);
        Assert.Equal(["chicken breast"], Strings(json["foodsMatched"]!["chicken"]));
        Assert.Null(json["note"]);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/api/parser"));

        var suggestion = Assert.Single(json["suggestions"]!.AsArray())!;
        Assert.Equal("chili", suggestion["slug"]!.GetValue<string>());
        Assert.Equal("1 hour 10 minutes", suggestion["totalTime"]!.GetValue<string>());
        Assert.Equal(["chicken breast"], Strings(suggestion["uses"]));
        Assert.Equal(["onion"], Strings(suggestion["missingFoods"]));
        Assert.Equal(["margarine for butter"], Strings(suggestion["substitutions"]));
        Assert.Null(suggestion["missingTools"]);
        Assert.Equal(["durian"], Strings(json["notInMealie"]));
    }

    /// <summary>
    /// Mealie's own count skips ingredient lines that aren't linked to a food, which is how "Ribs and Mac" came up
    /// for chicken, rice and garlic: Mealie only saw its garlic and pepper (on hand), not the ribs, pasta or cheese.
    /// </summary>
    private static (MealieClient Client, FakeHttpHandler Handler) UnlinkedServer(bool parserWorks = true) =>
        TestMealie.Routed(req => req.Path() switch
        {
            "/api/foods" when req.Query().Contains("search=chicken") =>
                """{"items":[{"id":"f1","name":"chicken breast"},{"id":"f2","name":"chicken broth"}]}""",
            "/api/foods" when req.Query().Contains("search=rice") =>
                """{"items":[{"id":"f4","name":"rice"},{"id":"f6","name":"rice vinegar"}]}""",
            "/api/foods" when req.Query().Contains("search=garlic") =>
                """{"items":[{"id":"f7","name":"garlic"},{"id":"f8","name":"garlic powder"}]}""",
            "/api/recipes/suggestions" => """
                {"items":[
                  {"recipe":{"slug":"ribs","name":"Ribs and Mac"},"missingFoods":[],"missingTools":[]},
                  {"recipe":{"slug":"pilaf","name":"Chicken Pilaf"},"missingFoods":[{"id":"f2","name":"chicken broth"}],"missingTools":[]}]}
                """,
            "/api/recipes/ribs" => """
                {"slug":"ribs","name":"Ribs and Mac","recipeIngredient":[
                  {"food":{"id":"f7","name":"garlic"}},
                  {"food":{"id":"f9","name":"black pepper"}},
                  {"note":"3 racks spareribs","originalText":"3 racks spareribs"},
                  {"note":"16 ounces elbow macaroni"},
                  {"note":"12 ounces sharp cheddar"},
                  {"note":"Salt to taste"},
                  {"note":"For the sauce:"}]}
                """,
            "/api/recipes/pilaf" => """
                {"slug":"pilaf","name":"Chicken Pilaf","recipeIngredient":[
                  {"food":{"id":"f1","name":"chicken breast"}},
                  {"food":{"id":"f4","name":"rice"}},
                  {"food":{"id":"f2","name":"chicken broth"}},
                  {"note":"2 cloves garlic, minced"},
                  {"note":"","display":""},
                  {"title":"Garnish","note":"parsley"}]}
                """,
            "/api/parser/ingredients" when parserWorks => ParserAnswer(req),
            "/api/users/self" => """{"id":"u1","householdSlug":"family"}""",
            _ => null,
        });

    private static string ParserAnswer(HttpRequestMessage req)
    {
        var foods = new Dictionary<string, string>
        {
            ["3 racks spareribs"] = """{"id":null,"name":"spareribs"}""",
            ["16 ounces elbow macaroni"] = """{"id":null,"name":"elbow macaroni"}""",
            ["12 ounces sharp cheddar"] = """{"id":"f10","name":"cheddar","householdsWithIngredientFood":[]}""",
            ["Salt to taste"] = """{"id":"f11","name":"salt","householdsWithIngredientFood":["family"]}""",
            ["2 cloves garlic, minced"] = """{"id":"f7","name":"garlic","householdsWithIngredientFood":[]}""",
            ["parsley"] = """{"id":null,"name":"parsley"}""",
        };
        var lines = JsonNode.Parse(req.Content!.ReadAsStringAsync().Result)!["ingredients"]!.AsArray();
        return new JsonArray(lines.Select(l => l!.GetValue<string>()).Select(line => (JsonNode)new JsonObject
        {
            ["input"] = line,
            ["confidence"] = new JsonObject { ["average"] = 0.9 },
            ["ingredient"] = new JsonObject { ["food"] = JsonNode.Parse(foods[line]) },
        }).ToArray()).ToJsonString();
    }

    [Fact]
    public async Task SuggestRecipes_CountsLinesMealieCantCompare_AndShowsTheFoodsUsed()
    {
        var (client, handler) = UnlinkedServer();

        var json = JsonNode.Parse(await RecipeDiscoveryTools.SuggestRecipes(client, ["chicken", "rice", "garlic"]))!;

        var query = Uri.UnescapeDataString(handler.Requests.Single(r => r.PathAndQuery.StartsWith("/api/recipes/suggestions")).PathAndQuery);
        Assert.EndsWith("&foods=f1&foods=f4&foods=f7", query);

        // The headings and the empty line aren't sent to the parser, and each line is sent once.
        var parsed = JsonNode.Parse(handler.Requests.Single(r => r.PathAndQuery == "/api/parser/ingredients").Body!)!;
        Assert.Equal(6, parsed["ingredients"]!.AsArray().Count);

        var suggestions = json["suggestions"]!.AsArray();
        Assert.Equal(["pilaf", "ribs"], suggestions.Select(s => s!["slug"]!.GetValue<string>()));
        Assert.Equal(["chicken breast", "rice", "garlic"], Strings(suggestions[0]!["uses"]));
        Assert.Equal(["chicken broth", "parsley"], Strings(suggestions[0]!["missingFoods"]));
        // Salt is on hand; the ribs, pasta and cheese are what Mealie missed.
        Assert.Equal(["garlic"], Strings(suggestions[1]!["uses"]));
        Assert.Equal(["spareribs", "elbow macaroni", "cheddar"], Strings(suggestions[1]!["missingFoods"]));
        Assert.Contains("read from their text (Chicken Pilaf, Ribs and Mac)", json["note"]!.GetValue<string>());
    }

    /// <summary>
    /// Mealie lists the pulled pork first because it misses the fewest foods, but it shares only the onion and garlic
    /// with "chicken, rice, onion, garlic", while the chicken and rice uses three of them (its rice from the text).
    /// </summary>
    [Fact]
    public async Task SuggestRecipes_PutsRecipesUsingMoreOfTheFoodsFirst()
    {
        var (client, _) = TestMealie.Routed(req => req.Path() switch
        {
            "/api/foods" when req.Query().Contains("search=chicken") => """{"items":[{"id":"f1","name":"chicken thigh"}]}""",
            "/api/foods" when req.Query().Contains("search=rice") => """{"items":[{"id":"f4","name":"rice"}]}""",
            "/api/foods" when req.Query().Contains("search=onion") => """{"items":[{"id":"f5","name":"yellow onion"}]}""",
            "/api/foods" when req.Query().Contains("search=garlic") => """{"items":[{"id":"f7","name":"garlic"}]}""",
            "/api/recipes/suggestions" => """
                {"items":[
                  {"recipe":{"slug":"pork","name":"Pulled Pork"},"missingFoods":[{"name":"pork butt"},{"name":"brown sugar"}]},
                  {"recipe":{"slug":"stew","name":"Onion Stew"},"missingFoods":[{"name":"beef"},{"name":"potato"}]},
                  {"recipe":{"slug":"soup","name":"Garlic Soup"},"missingFoods":[{"name":"bread"},{"name":"cheese"},{"name":"stock"}]},
                  {"recipe":{"slug":"one-pot","name":"One Pot Chicken and Rice"},
                   "missingFoods":[{"name":"vegetable broth"},{"name":"parsley"},{"name":"oregano"}]}]}
                """,
            "/api/recipes/pork" => """
                {"slug":"pork","recipeIngredient":[{"food":{"id":"f5","name":"yellow onion"}},{"food":{"id":"f7","name":"garlic"}}]}
                """,
            "/api/recipes/stew" => """{"slug":"stew","recipeIngredient":[{"food":{"id":"f5","name":"yellow onion"}}]}""",
            "/api/recipes/soup" => """
                {"slug":"soup","recipeIngredient":[{"food":{"id":"f5","name":"yellow onion"}},{"food":{"id":"f7","name":"garlic"}}]}
                """,
            "/api/recipes/one-pot" => """
                {"slug":"one-pot","recipeIngredient":[
                  {"food":{"id":"f1","name":"chicken thigh"}},{"food":{"id":"f5","name":"yellow onion"}},
                  {"note":"1 cup long-grain white rice"}]}
                """,
            "/api/parser/ingredients" => """
                [{"input":"1 cup long-grain white rice","confidence":{"average":0.99},
                  "ingredient":{"food":{"id":null,"name":"long-grain white rice"}}}]
                """,
            "/api/users/self" => """{"id":"u1","householdSlug":"family"}""",
            _ => null,
        });

        var json = JsonNode.Parse(await RecipeDiscoveryTools.SuggestRecipes(client, ["chicken", "rice", "onion", "garlic"]))!;

        // Three of the foods, then two (fewer missing first), then one.
        var suggestions = json["suggestions"]!.AsArray();
        Assert.Equal(["one-pot", "pork", "soup", "stew"], suggestions.Select(s => s!["slug"]!.GetValue<string>()));
        Assert.Equal(["chicken thigh", "yellow onion", "long-grain white rice"], Strings(suggestions[0]!["uses"]));
    }

    [Fact]
    public async Task SuggestRecipes_LeavesOutRecipesMissingTooMuch_OnceUnlinkedLinesCount()
    {
        var (client, _) = UnlinkedServer();

        var json = JsonNode.Parse(await RecipeDiscoveryTools.SuggestRecipes(client, ["chicken", "rice", "garlic"], maxMissingFoods: 2))!;

        Assert.Equal(["pilaf"], json["suggestions"]!.AsArray().Select(s => s!["slug"]!.GetValue<string>()));
    }

    [Fact]
    public async Task SuggestRecipes_WhenTheParserFails_ComparesTheLinesText()
    {
        var (client, _) = UnlinkedServer(parserWorks: false);

        var json = JsonNode.Parse(await RecipeDiscoveryTools.SuggestRecipes(client, ["chicken", "rice", "garlic"], maxMissingFoods: 10))!;

        var suggestions = json["suggestions"]!.AsArray();
        var pilaf = suggestions.Single(s => s!["slug"]!.GetValue<string>() == "pilaf")!;
        Assert.Equal(["chicken breast", "rice", "garlic"], Strings(pilaf["uses"]));
        Assert.Equal(["chicken broth", "parsley"], Strings(pilaf["missingFoods"]));
        var ribs = suggestions.Single(s => s!["slug"]!.GetValue<string>() == "ribs")!;
        Assert.Equal(
            ["3 racks spareribs", "16 ounces elbow macaroni", "12 ounces sharp cheddar", "Salt to taste"],
            Strings(ribs["missingFoods"]));
    }

    [Theory]
    [InlineData("chicken broth", "chicken", true)]
    [InlineData("chicken breast", "chicken", false)]
    [InlineData("boneless, skinless chicken breasts", "chicken", false)]
    [InlineData("rotisserie chicken", "chicken", false)]
    [InlineData("onion powder", "onions", true)]
    [InlineData("green onion", "onion", false)]
    [InlineData("rice wine vinegar", "rice", true)]
    [InlineData("rice noodles", "rice", true)]
    [InlineData("brown rice", "rice", false)]
    [InlineData("red pepper flakes", "red pepper", true)]
    [InlineData("chicken broth", "chicken broth", false)]
    [InlineData("3 cloves garlic, minced", "garlic", false)]
    [InlineData("cream of chicken", "chicken", true)]
    [InlineData("leg of lamb", "lamb", false)]
    [InlineData("chicken", "pepper", false)]
    public void IsMadeFrom_TellsThingsMadeFromAFoodFromKindsOfIt(string food, string query, bool expected) =>
        Assert.Equal(expected, RecipeDiscoveryTools.IsMadeFrom(food, query));

    private static List<string> Strings(JsonNode? array) => array!.AsArray().Select(n => n!.GetValue<string>()).ToList();

    // Mealie is asked with 10 to spare: its count leaves out unlinked lines, which are counted afterwards.
    [Theory]
    [InlineData(3, 13, "No recipe is missing 3 or fewer foods.", true)]
    [InlineData(0, 10, "No recipe can be made with just these foods.", true)]
    [InlineData(25, 30, "No recipe is missing 20 or fewer foods.", false)]
    public async Task SuggestRecipes_WhenNothingMatches_SaysWhy(
        int maxMissingFoods, int sent, string expected, bool suggestsHigherLimit)
    {
        var (client, handler) = TestMealie.Routed(req => req.Path() switch
        {
            "/api/foods" => """{"items":[{"id":"f1","name":"chicken breast"}]}""",
            "/api/recipes/suggestions" => """{"items":[]}""",
            _ => null,
        });

        var json = JsonNode.Parse(await RecipeDiscoveryTools.SuggestRecipes(client, ["chicken"], maxMissingFoods))!;

        Assert.Contains($"maxMissingFoods={sent}&", handler.Requests.Single(r => r.PathAndQuery.StartsWith("/api/recipes/suggestions")).PathAndQuery);
        Assert.Empty(json["suggestions"]!.AsArray());
        var note = json["note"]!.GetValue<string>();
        Assert.StartsWith(expected, note);
        Assert.Equal(suggestsHigherLimit, note.Contains("marked on hand") && note.Contains("higher maxMissingFoods"));
    }
}
