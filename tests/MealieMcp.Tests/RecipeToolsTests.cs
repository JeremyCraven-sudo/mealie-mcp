using System.Net;
using System.Text.Json.Nodes;
using MealieMcp.Mealie;
using MealieMcp.Tools;

namespace MealieMcp.Tests;

public class RecipeToolsTests
{
    private static (MealieClient Client, FakeHttpHandler Handler) Create(string recipeJson)
    {
        var handler = new FakeHttpHandler(req => req.Method == HttpMethod.Post
            ? (HttpStatusCode.Created, "\"imported-slug\"")
            : (HttpStatusCode.OK, recipeJson));
        return (new MealieClient(new HttpClient(handler), new MealieOptions(new Uri("http://mealie.test/"), "t")), handler);
    }

    [Fact]
    public async Task Import_DoesNotRequestTags_ByDefault()
    {
        var (client, handler) = Create("""
            {"id":"r","slug":"imported-slug","name":"Chili",
             "recipeIngredient":[{"display":"1 lb beef"}],"recipeInstructions":[{"text":"Brown the beef."}]}
            """);

        var json = JsonNode.Parse(await RecipeTools.ImportRecipeFromUrl(client, "https://example.com/chili"))!;

        var post = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        Assert.False(JsonNode.Parse(post.Body!)!["includeTags"]!.GetValue<bool>());
        Assert.True(json["imported"]!.GetValue<bool>());
        Assert.Equal(1, json["ingredientCount"]!.GetValue<int>());
    }

    [Fact]
    public async Task GetRecipe_ShowsHowLongEachStepTakes()
    {
        var (client, _) = Create("""
            {"id":"r","slug":"chili","name":"Chili","recipeIngredient":[],
             "recipeInstructions":[
               {"title":"Brown","text":"Brown the beef.","durationSeconds":600},
               {"text":"Simmer.","durationSeconds":5400},
               {"text":"Serve."}]}
            """);

        var json = JsonNode.Parse(await RecipeTools.GetRecipe(client, "chili"))!;

        Assert.Equal(
            ["Brown: Brown the beef. (10 minutes)", "Simmer. (1 hour 30 minutes)", "Serve."],
            json["instructions"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Import_WarnsWhenPageHadNoRecipe()
    {
        var (client, _) = Create("""
            {"id":"r","slug":"imported-slug","name":"Some Store",
             "recipeIngredient":[{"display":"","note":"Could not detect ingredients"}],
             "recipeInstructions":[{"text":"Could not detect instructions"}]}
            """);

        var json = JsonNode.Parse(await RecipeTools.ImportRecipeFromUrl(client, "https://example.com/store"))!;

        Assert.False(json["imported"]!.GetValue<bool>());
        Assert.Contains("no recipe", json["warning"]!.GetValue<string>());
    }

    /// <summary>
    /// Kosher salt isn't on hand yet, cumin already is for this household, and smoked paprika is on hand for
    /// another household only.
    /// </summary>
    private static (MealieClient Client, FakeHttpHandler Handler) Pantry() =>
        TestMealie.Routed(req => (req.Method.Method, req.Path()) switch
        {
            ("GET", "/api/users/self") => """{"id":"u1","householdSlug":"family"}""",
            ("GET", "/api/foods") when req.Query().Contains("search=kosher salt", StringComparison.OrdinalIgnoreCase) =>
                """{"items":[{"id":"s1","name":"kosher salt"},{"id":"s2","name":"kosher salt flakes"}]}""",
            ("GET", "/api/foods") when req.Query().Contains("search=cumin") => """{"items":[{"id":"c1","name":"cumin"}]}""",
            ("GET", "/api/foods") when req.Query().Contains("queryFilter=label_id = \"L1\"") =>
                """{"items":[{"id":"c1","name":"cumin"},{"id":"p1","name":"smoked paprika"}]}""",
            ("GET", "/api/foods") when req.Query().Contains("queryFilter=households_with_ingredient_food.slug = \"family\"") =>
                """{"items":[{"id":"c1","name":"cumin"},{"id":"s1","name":"kosher salt"}]}""",
            ("GET", "/api/foods") => """{"items":[]}""",
            ("GET", "/api/foods/s1") =>
                """{"id":"s1","name":"kosher salt","labelId":"L1","label":{"id":"L1","name":"Spices"},"householdsWithIngredientFood":[]}""",
            ("GET", "/api/foods/c1") => """{"id":"c1","name":"cumin","labelId":"L1","householdsWithIngredientFood":["family"]}""",
            ("GET", "/api/foods/p1") => """{"id":"p1","name":"smoked paprika","labelId":"L1","householdsWithIngredientFood":["other"]}""",
            ("PUT", _) => "{}",
            ("GET", "/api/groups/labels") => """{"page":1,"per_page":200,"total":2,"total_pages":1,"items":[{"id":"L0","name":"Produce"},{"id":"L1","name":"Spices"}]}""",
            _ => null,
        });

    private static List<(string Path, JsonObject Body)> Puts(FakeHttpHandler handler) =>
        handler.Requests.Where(r => r.Method == HttpMethod.Put).Select(r => (r.PathAndQuery, JsonNode.Parse(r.Body!)!.AsObject())).ToList();

    private static List<string> Strings(JsonNode? array) => array!.AsArray().Select(n => n!.GetValue<string>()).ToList();

    [Fact]
    public async Task SetFoodOnHand_MarksTheNamedFoods_AndReportsTheRest()
    {
        var (client, handler) = Pantry();

        var json = JsonNode.Parse(await RecipeTools.SetFoodOnHand(client, foods: ["Kosher Salt", "cumin", "unobtainium"]))!;

        var (path, body) = Assert.Single(Puts(handler));
        Assert.Equal("/api/foods/s1", path);
        Assert.Equal(["family"], Strings(body["householdsWithIngredientFood"]));
        Assert.Equal("L1", body["labelId"]!.GetValue<string>());
        Assert.False(body.ContainsKey("label"));
        Assert.Equal(["kosher salt"], Strings(json["changed"]));
        Assert.Equal(["cumin"], Strings(json["unchanged"]));
        Assert.Equal(["unobtainium"], Strings(json["notFound"]));
    }

    [Fact]
    public async Task SetFoodOnHand_ClearsAWholeSection_LeavingOtherHouseholdsAlone()
    {
        var (client, handler) = Pantry();

        var json = JsonNode.Parse(await RecipeTools.SetFoodOnHand(client, section: "spices", onHand: false))!;

        var (path, body) = Assert.Single(Puts(handler));
        Assert.Equal("/api/foods/c1", path);
        Assert.Empty(body["householdsWithIngredientFood"]!.AsArray());
        Assert.Equal(["cumin"], Strings(json["changed"]));
        Assert.Equal(["smoked paprika"], Strings(json["unchanged"]));
        Assert.False(json["onHand"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SetFoodOnHand_WithNothingToChange_ListsTheFoodsOnHand()
    {
        var (client, handler) = Pantry();

        var json = JsonNode.Parse(await RecipeTools.SetFoodOnHand(client))!;

        Assert.Equal(["cumin", "kosher salt"], Strings(json["onHand"]));
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task SetFoodOnHand_UnknownSection_ListsTheSections()
    {
        var (client, _) = Pantry();

        var ex = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => RecipeTools.SetFoodOnHand(client, section: "Spice Rack"));

        Assert.Contains("No section named 'Spice Rack'. Available: Produce, Spices.", ex.Message);
    }
}
