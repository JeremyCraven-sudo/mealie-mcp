using System.Net;
using System.Text.Json.Nodes;
using MealieMcp.Mealie;
using MealieMcp.Tools;
using ModelContextProtocol;

namespace MealieMcp.Tests;

public class MealPlanToolsTests
{
    private static (MealieClient Client, FakeHttpHandler Handler) Create(string json)
    {
        var handler = new FakeHttpHandler(_ => (HttpStatusCode.OK, json));
        return (new MealieClient(new HttpClient(handler), new MealieOptions(new Uri("http://mealie.test/"), "t")), handler);
    }

    // Out of order on purpose: a v3.30+ week entry (endDate set), and v3.32+ positions within a day.
    private const string Plan = """
        {"page":1,"per_page":200,"total":4,"total_pages":1,"items":[
          {"id":3,"date":"2026-12-08","entryType":"dinner","title":"","text":"","position":1,"recipeScale":1},
          {"id":2,"date":"2026-12-08","entryType":"lunch","title":"Leftovers","text":"","position":0,"recipeScale":1},
          {"id":5,"date":"2026-12-07","endDate":"2026-12-13","entryType":"dinner","title":"","text":"","position":0,
           "recipeId":"r1","recipeScale":2,"recipe":{"slug":"chili","name":"Chili"}},
          {"id":4,"date":"2026-12-07","entryType":"dinner","title":"Tacos","text":"","position":0,"recipeScale":1}
        ]}
        """;

    [Fact]
    public async Task GetMealPlan_AsksForWeekEntries_AndKeepsMealiesOrder()
    {
        var (client, handler) = Create(Plan);

        var entries = await client.GetMealPlanAsync(new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 13), CancellationToken.None);

        Assert.Contains("include_week_entries=true", Assert.Single(handler.Requests).PathAndQuery);
        Assert.Equal([5, 4, 2, 3], entries.Select(e => e.Id));
    }

    [Fact]
    public async Task GetMealPlanTool_MarksWeekEntries_AndShowsScaleOnlyWhenNotOne()
    {
        var (client, _) = Create(Plan);

        var json = JsonNode.Parse(await MealPlanTools.GetMealPlan(client, "2026-12-07", "2026-12-13"))!.AsArray();

        var week = json[0]!;
        Assert.Equal(5, week["id"]!.GetValue<int>());
        Assert.True(week["forWeek"]!.GetValue<bool>());
        Assert.Equal("2026-12-13", week["endDate"]!.GetValue<string>());
        Assert.Null(week["day"]);
        Assert.Equal(2, week["scale"]!.GetValue<double>());

        var day = json[1]!;
        Assert.Equal("Monday", day["day"]!.GetValue<string>());
        Assert.Null(day["forWeek"]);
        Assert.Null(day["scale"]);
    }

    private const string WeekEntry = """
        {"id":5,"date":"2026-12-07","endDate":"2026-12-13","entryType":"dinner","title":"","text":"","recipeId":"r1",
         "recipeScale":2,"groupId":"g","userId":"u","householdId":"h","position":0,"recipe":{"slug":"chili","name":"Chili"}}
        """;

    [Fact]
    public async Task UpdateMealPlanEntry_MovingAWeekEntryToADate_PlansItForThatDay()
    {
        var (client, handler) = Create(WeekEntry);

        await MealPlanTools.UpdateMealPlanEntry(client, 5, date: "2026-12-09");

        var sent = JsonNode.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Put).Body!)!.AsObject();
        Assert.Equal("2026-12-09", sent["date"]!.GetValue<string>());
        Assert.True(sent.ContainsKey("endDate"));
        Assert.Null(sent["endDate"]);
        Assert.Equal(2, sent["recipeScale"]!.GetValue<double>());
        Assert.Equal("r1", sent["recipeId"]!.GetValue<string>());
    }

    [Fact]
    public async Task UpdateMealPlanEntry_OtherEdits_KeepTheWeek()
    {
        var (client, handler) = Create(WeekEntry);

        var json = JsonNode.Parse(await MealPlanTools.UpdateMealPlanEntry(client, 5, entryType: "lunch"))!;

        var sent = JsonNode.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Put).Body!)!.AsObject();
        Assert.Equal("2026-12-07", sent["date"]!.GetValue<string>());
        Assert.Equal("2026-12-13", sent["endDate"]!.GetValue<string>());
        Assert.Equal("lunch", sent["entryType"]!.GetValue<string>());
        Assert.True(json["forWeek"]!.GetValue<bool>());
    }

    [Fact]
    public async Task UpdateMealPlanEntry_OnAnOlderServer_DoesNotAddEndDate()
    {
        var (client, handler) = Create("""
            {"id":7,"date":"2026-10-14","entryType":"dinner","title":"","text":"","recipeId":"r1","groupId":"g","userId":"u"}
            """);

        await MealPlanTools.UpdateMealPlanEntry(client, 7, date: "2026-10-16");

        var sent = JsonNode.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Put).Body!)!.AsObject();
        Assert.False(sent.ContainsKey("endDate"));
    }

    private const string DayEntry = """
        {"id":8,"date":"2026-12-10","entryType":"dinner","title":"","text":"","recipeId":"r1","recipeScale":1,
         "groupId":"g","userId":"u","householdId":"h","position":0,"recipe":{"slug":"chili","name":"Chili"}}
        """;

    private static (MealieClient Client, FakeHttpHandler Handler) Server(
        string version = "v3.32.0", int firstDayOfWeek = 0, string? entry = null, string? plan = null) =>
        TestMealie.Routed(req => req.Path() switch
        {
            "/api/app/about" => TestMealie.About(version),
            "/api/households/preferences" => $$"""{"firstDayOfWeek":{{firstDayOfWeek}}}""",
            "/api/recipes/chili" => """{"id":"r1","slug":"chili","name":"Chili"}""",
            "/api/households/mealplans" when req.Method == HttpMethod.Post => """
                {"id":9,"date":"2026-12-07","endDate":"2026-12-13","entryType":"dinner","title":"","text":"",
                 "recipeId":"r1","recipeScale":2,"recipe":{"slug":"chili","name":"Chili"}}
                """,
            "/api/households/mealplans" => plan,
            "/api/households/mealplans/reorder" => "",
            var p when p.StartsWith("/api/households/mealplans/") => entry,
            var p when p.StartsWith("/api/households/shopping/lists/") => "{}",
            _ => null,
        });

    private static JsonObject Sent(FakeHttpHandler handler, HttpMethod method, string path) =>
        JsonNode.Parse(handler.Requests.Single(r => r.Method == method && r.PathAndQuery.StartsWith(path)).Body!)!.AsObject();

    [Fact]
    public async Task AddMealPlanEntry_ForWeek_StartsOnTheHouseholdsFirstDay_WithScale()
    {
        var (client, handler) = Server(firstDayOfWeek: 1); // weeks start on Monday

        var json = JsonNode.Parse(await MealPlanTools.AddMealPlanEntry(
            client, "2026-12-10", recipeSlug: "chili", forWeek: true, scale: 2))!; // a Thursday

        var sent = Sent(handler, HttpMethod.Post, "/api/households/mealplans");
        Assert.Equal("2026-12-07", sent["date"]!.GetValue<string>());
        Assert.Equal("2026-12-13", sent["endDate"]!.GetValue<string>());
        Assert.Equal(2, sent["recipeScale"]!.GetValue<double>());
        Assert.True(json["forWeek"]!.GetValue<bool>());
        Assert.Equal(2, json["scale"]!.GetValue<double>());
    }

    [Fact]
    public async Task AddMealPlanEntry_ADayEntry_SendsNoEndDateOrScale()
    {
        var (client, handler) = Server();

        await MealPlanTools.AddMealPlanEntry(client, "2026-12-10", recipeSlug: "chili");

        var sent = Sent(handler, HttpMethod.Post, "/api/households/mealplans");
        Assert.Equal("2026-12-10", sent["date"]!.GetValue<string>());
        Assert.False(sent.ContainsKey("endDate"));
        Assert.False(sent.ContainsKey("recipeScale"));
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/api/app/about"));
    }

    [Fact]
    public async Task AddMealPlanEntry_ForWeek_OnAnOlderMealie_SaysWhichVersionItNeeds()
    {
        var (client, handler) = Server(version: "v3.28.0");

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            MealPlanTools.AddMealPlanEntry(client, "2026-12-10", recipeSlug: "chili", forWeek: true));

        Assert.Contains("v3.30.0", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task AddMealPlanEntry_ScaleWithoutARecipe_IsRejected()
    {
        var (client, _) = Server();

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            MealPlanTools.AddMealPlanEntry(client, "2026-12-10", title: "Leftovers", scale: 2));

        Assert.Contains("recipe", ex.Message);
    }

    [Fact]
    public async Task UpdateMealPlanEntry_ForWeek_PlansADayEntryForItsWeek()
    {
        var (client, handler) = Server(entry: DayEntry); // weeks start on Sunday

        await MealPlanTools.UpdateMealPlanEntry(client, 8, forWeek: true);

        var sent = Sent(handler, HttpMethod.Put, "/api/households/mealplans/8");
        Assert.Equal("2026-12-06", sent["date"]!.GetValue<string>());
        Assert.Equal("2026-12-12", sent["endDate"]!.GetValue<string>());
    }

    [Fact]
    public async Task UpdateMealPlanEntry_NotForWeek_KeepsTheWeekEntrysDate()
    {
        var (client, handler) = Server(entry: WeekEntry);

        await MealPlanTools.UpdateMealPlanEntry(client, 5, forWeek: false);

        var sent = Sent(handler, HttpMethod.Put, "/api/households/mealplans/5");
        Assert.Equal("2026-12-07", sent["date"]!.GetValue<string>());
        Assert.Null(sent["endDate"]);
    }

    [Fact]
    public async Task UpdateMealPlanEntry_Scale_SetsTheRecipeScale()
    {
        var (client, handler) = Server(entry: DayEntry);

        await MealPlanTools.UpdateMealPlanEntry(client, 8, scale: 1.5);

        var sent = Sent(handler, HttpMethod.Put, "/api/households/mealplans/8");
        Assert.Equal(1.5, sent["recipeScale"]!.GetValue<double>());
        Assert.Equal("2026-12-10", sent["date"]!.GetValue<string>());
    }

    private const string PlanWithRepeats = """
        {"page":1,"per_page":200,"total":4,"total_pages":1,"items":[
          {"id":1,"date":"2026-12-08","entryType":"dinner","title":"","text":"","recipeId":"r1","recipeScale":1,
           "recipe":{"slug":"chili","name":"Chili"}},
          {"id":2,"date":"2026-12-07","endDate":"2026-12-13","entryType":"lunch","title":"","text":"","recipeId":"r1",
           "recipeScale":2,"recipe":{"slug":"chili","name":"Chili"}},
          {"id":3,"date":"2026-12-09","entryType":"dinner","title":"","text":"","recipeId":"r2",
           "recipe":{"slug":"tacos","name":"Tacos"}},
          {"id":4,"date":"2026-12-10","entryType":"dinner","title":"Leftovers","text":""}
        ]}
        """;

    [Fact]
    public async Task AddMealPlanToShoppingList_AddsEachRecipeOnce_AtItsTotalScale()
    {
        var (client, handler) = Server(plan: PlanWithRepeats);

        var json = JsonNode.Parse(await MealPlanTools.AddMealPlanToShoppingList(client, "L1", "2026-12-07", "2026-12-13"))!;

        var post = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        Assert.Equal("/api/households/shopping/lists/L1/recipe", post.PathAndQuery);
        var sent = JsonNode.Parse(post.Body!)!.AsArray();
        Assert.Equal(2, sent.Count);
        Assert.Equal(("r1", 3.0), (sent[0]!["recipeId"]!.GetValue<string>(), sent[0]!["recipeIncrementQuantity"]!.GetValue<double>()));
        Assert.Equal(("r2", 1.0), (sent[1]!["recipeId"]!.GetValue<string>(), sent[1]!["recipeIncrementQuantity"]!.GetValue<double>()));
        Assert.Equal(2, json["added"]!.GetValue<int>());
        Assert.Contains("Leftovers", Assert.Single(json["skipped"]!.AsArray())!.GetValue<string>());
        Assert.Contains("week of 2026-12-07 lunch", json["recipes"]![0]!["meals"]!.AsArray().Select(m => m!.GetValue<string>()));
    }

    [Fact]
    public async Task AddMealPlanToShoppingList_WithNoRecipesPlanned_SaysSo()
    {
        var (client, handler) = Server(plan: """{"page":1,"per_page":200,"total":0,"total_pages":0,"items":[]}""");

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            MealPlanTools.AddMealPlanToShoppingList(client, "L1", "2026-12-07", "2026-12-13"));

        Assert.Contains("No recipes", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    private const string Dec8 = """
        {"page":1,"per_page":200,"total":5,"total_pages":1,"items":[
          {"id":5,"date":"2026-12-07","endDate":"2026-12-13","entryType":"dinner","title":"Soup","text":"","position":0},
          {"id":2,"date":"2026-12-08","entryType":"breakfast","title":"Eggs","text":"","position":0},
          {"id":3,"date":"2026-12-08","entryType":"dinner","title":"Pasta","text":"","position":1},
          {"id":6,"date":"2026-12-08","entryType":"dessert","title":"Pie","text":"","position":2},
          {"id":4,"date":"2026-12-09","entryType":"dinner","title":"Tacos","text":"","position":0}
        ]}
        """;

    [Fact]
    public async Task ReorderMealPlanEntries_PutsTheGivenEntriesFirst_AndKeepsTheRestInOrder()
    {
        var (client, handler) = Server(plan: Dec8,
            entry: """{"id":6,"date":"2026-12-08","entryType":"dessert","title":"Pie","text":"","position":2}""");

        var json = JsonNode.Parse(await MealPlanTools.ReorderMealPlanEntries(client, [6]))!;

        var sent = JsonNode.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Put).Body!)!.AsArray();
        var day = Assert.Single(sent)!;
        Assert.Equal("2026-12-08", day["date"]!.GetValue<string>());
        Assert.Null(day["endDate"]);
        Assert.Equal([6, 2, 3], day["entryIds"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.Equal(["Pie", "Eggs", "Pasta"], json["order"]!.AsArray().Select(n => n!["title"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ReorderMealPlanEntries_RejectsEntriesFromAnotherDay()
    {
        var (client, handler) = Server(plan: Dec8,
            entry: """{"id":3,"date":"2026-12-08","entryType":"dinner","title":"Pasta","text":"","position":1}""");

        var ex = await Assert.ThrowsAsync<McpException>(() => MealPlanTools.ReorderMealPlanEntries(client, [3, 4]));

        Assert.Contains("4", ex.Message);
        Assert.Contains("2026-12-08", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task ReorderMealPlanEntries_OnAnOlderMealie_SaysWhichVersionItNeeds()
    {
        var (client, _) = Server(version: "v3.30.0", plan: Dec8);

        var ex = await Assert.ThrowsAsync<McpException>(() => MealPlanTools.ReorderMealPlanEntries(client, [3]));

        Assert.Contains("v3.32.0", ex.Message);
    }

    [Theory]
    [InlineData("2026-12-10", DayOfWeek.Sunday, "2026-12-06")]
    [InlineData("2026-12-10", DayOfWeek.Monday, "2026-12-07")]
    [InlineData("2026-12-07", DayOfWeek.Monday, "2026-12-07")]
    [InlineData("2026-12-06", DayOfWeek.Monday, "2026-11-30")]
    public void WeekStart_FollowsTheFirstDayOfTheWeek(string date, DayOfWeek firstDay, string expected) =>
        Assert.Equal(DateOnly.Parse(expected), MealPlanTools.WeekStart(DateOnly.Parse(date), firstDay));
}
