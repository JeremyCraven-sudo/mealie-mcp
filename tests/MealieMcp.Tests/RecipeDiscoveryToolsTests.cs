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

        var query = Uri.UnescapeDataString(handler.Requests.Single(r => r.PathAndQuery.StartsWith("/api/recipes/suggestions")).PathAndQuery);
        Assert.Contains("foods=f1&foods=f2", query);
        Assert.Contains("maxMissingFoods=5", query);
        Assert.Null(json["note"]);

        var suggestion = Assert.Single(json["suggestions"]!.AsArray())!;
        Assert.Equal("chili", suggestion["slug"]!.GetValue<string>());
        Assert.Equal("1 hour 10 minutes", suggestion["totalTime"]!.GetValue<string>());
        Assert.Equal(["onion"], suggestion["missingFoods"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["margarine for butter"], suggestion["substitutions"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Null(suggestion["missingTools"]);
        Assert.Equal(["durian"], json["notInMealie"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Theory]
    [InlineData(3, 3, "No recipe is missing 3 or fewer foods.", true)]
    [InlineData(0, 0, "No recipe can be made with just these foods.", true)]
    [InlineData(25, 20, "No recipe is missing 20 or fewer foods.", false)]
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
