using System.Net;
using System.Text.Json.Nodes;
using MealieMcp.Mealie;
using MealieMcp.Tools;

namespace MealieMcp.Tests;

/// <summary>
/// Mealie v3.29 moved recipe times it could read into <c>*TimeSeconds</c> fields and cleared the text; v3.31 dropped
/// <c>cookTime</c> (the UI's "Cook Time" has always been <c>performTime</c>).
/// </summary>
public class RecipeTimesTests
{
    private static MealieClient Client(string json) =>
        new(new HttpClient(new FakeHttpHandler(_ => (HttpStatusCode.OK, json))),
            new MealieOptions(new Uri("http://mealie.test/"), "t"));

    [Theory]
    [InlineData(4200, "1 hour 10 minutes")]
    [InlineData(900, "15 minutes")]
    [InlineData(3600, "1 hour")]
    [InlineData(90061, "1 day 1 hour 1 minute 1 second")]
    [InlineData(0, "0 minutes")]
    public void Format_WritesTimesTheWayMealieDoes(int seconds, string expected) =>
        Assert.Equal(expected, RecipeTimes.Format(seconds));

    [Fact]
    public void Display_PrefersSeconds_ThenTheFirstNonEmptyText()
    {
        Assert.Equal("15 minutes", RecipeTimes.Display(900, "ignored"));
        Assert.Equal("about an hour", RecipeTimes.Display(null, "  ", "about an hour"));
        Assert.Equal("1 hr", RecipeTimes.Display(0, "1 hr"));
        Assert.Null(RecipeTimes.Display(null, null, ""));
    }

    [Fact]
    public async Task GetRecipe_ShowsStructuredTimes_AfterTheV329Migration()
    {
        var client = Client("""
            {"id":"r","slug":"chili","name":"Chili","totalTime":null,"prepTime":null,"performTime":null,
             "totalTimeSeconds":4200,"prepTimeSeconds":900,"performTimeSeconds":3300,
             "recipeIngredient":[],"recipeInstructions":[]}
            """);

        var json = JsonNode.Parse(await RecipeTools.GetRecipe(client, "chili"))!;

        Assert.Equal("1 hour 10 minutes", json["totalTime"]!.GetValue<string>());
        Assert.Equal("15 minutes", json["prepTime"]!.GetValue<string>());
        Assert.Equal("55 minutes", json["cookTime"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetRecipe_UsesText_ForTimesMealieCouldNotParse_AndOlderServers()
    {
        // v3.28 shape: text only, and the UI's "Cook Time" is performTime.
        var client = Client("""
            {"id":"r","slug":"bread","name":"Bread","totalTime":"overnight","prepTime":"15 minutes",
             "performTime":"40 minutes","cookTime":null}
            """);

        var json = JsonNode.Parse(await RecipeTools.GetRecipe(client, "bread"))!;

        Assert.Equal("overnight", json["totalTime"]!.GetValue<string>());
        Assert.Equal("15 minutes", json["prepTime"]!.GetValue<string>());
        Assert.Equal("40 minutes", json["cookTime"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetRecipe_FallsBackToLegacyCookTime()
    {
        var client = Client("""{"id":"r","slug":"stew","name":"Stew","cookTime":"2 hours"}""");

        var json = JsonNode.Parse(await RecipeTools.GetRecipe(client, "stew"))!;

        Assert.Equal("2 hours", json["cookTime"]!.GetValue<string>());
        Assert.Null(json["totalTime"]);
    }

    [Fact]
    public async Task SearchRecipes_ShowsStructuredTotalTime()
    {
        var client = Client("""
            {"page":1,"per_page":20,"total":2,"total_pages":1,"items":[
              {"slug":"chili","name":"Chili","totalTime":null,"totalTimeSeconds":1800},
              {"slug":"bread","name":"Bread","totalTime":"overnight"}
            ]}
            """);

        var json = JsonNode.Parse(await RecipeTools.SearchRecipes(client))!;

        var recipes = json["recipes"]!.AsArray();
        Assert.Equal("30 minutes", recipes[0]!["totalTime"]!.GetValue<string>());
        Assert.Equal("overnight", recipes[1]!["totalTime"]!.GetValue<string>());
    }
}
