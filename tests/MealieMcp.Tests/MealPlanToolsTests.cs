using System.Net;
using System.Text.Json.Nodes;
using MealieMcp.Mealie;
using MealieMcp.Tools;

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
}
