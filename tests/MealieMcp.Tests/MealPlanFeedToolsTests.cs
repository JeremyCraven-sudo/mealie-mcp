using System.Net;
using System.Text.Json.Nodes;
using MealieMcp.Mealie;
using MealieMcp.Tools;
using ModelContextProtocol;

namespace MealieMcp.Tests;

public class MealPlanFeedToolsTests
{
    /// <summary>A fake Mealie with a calendar feed that can be turned on and off.</summary>
    private sealed class FeedServer
    {
        private int _tokensMade;

        public FeedServer(string? token = null, string version = "v3.32.0")
        {
            Token = token;
            Version = version;
            Handler = new FakeHttpHandler(Respond);
            Client = new MealieClient(new HttpClient(Handler), new MealieOptions(new Uri("http://mealie.test/"), "t"));
        }

        public string? Token { get; private set; }
        public string Version { get; }
        public HttpStatusCode WriteStatus { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode FeedStatus { get; init; } = HttpStatusCode.OK;
        public FakeHttpHandler Handler { get; }
        public MealieClient Client { get; }

        public const string Feed =
            "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nX-WR-CALNAME:Mealie - Home\r\n" +
            "BEGIN:VEVENT\r\nSUMMARY:Dinner: Chili\r\nEND:VEVENT\r\n" +
            "BEGIN:VEVENT\r\nSUMMARY:Lunch: Leftovers\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

        public IEnumerable<HttpMethod> Writes =>
            Handler.Requests.Where(r => r.PathAndQuery == "/api/households/mealplans/ical" && r.Method != HttpMethod.Get)
                .Select(r => r.Method);

        private (HttpStatusCode, string) Respond(HttpRequestMessage req)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/app/about")
            {
                return (HttpStatusCode.OK, TestMealie.About(Version));
            }

            if (path == "/api/households/mealplans/ical")
            {
                if (req.Method != HttpMethod.Get)
                {
                    if (WriteStatus != HttpStatusCode.OK)
                    {
                        return (WriteStatus, """{"detail":{"message":"Permission denied"}}""");
                    }

                    Token = req.Method == HttpMethod.Post ? "tok" + ++_tokensMade : null;
                }

                return (HttpStatusCode.OK, Token is null
                    ? """{"householdId":"h1","mealplanIcalToken":null}"""
                    : $$"""{"householdId":"h1","mealplanIcalToken":"{{Token}}"}""");
            }

            return Token is not null && path == "/api/households/mealplans/ical/" + Token
                ? (FeedStatus, FeedStatus == HttpStatusCode.OK ? Feed : """{"detail":"Calendar not found"}""")
                : (HttpStatusCode.NotFound, """{"detail":"not found"}""");
        }
    }

    [Fact]
    public async Task GetFeed_WhenOff_SaysHowToTurnItOn()
    {
        var server = new FeedServer();

        var json = JsonNode.Parse(await MealPlanTools.GetMealPlanCalendarFeed(server.Client))!;

        Assert.False(json["on"]!.GetValue<bool>());
        Assert.Contains("set_meal_plan_calendar_feed", json["message"]!.GetValue<string>());
        Assert.Null(json["url"]);
        Assert.DoesNotContain(server.Handler.Requests, r => r.PathAndQuery.StartsWith("/api/households/mealplans/ical/"));
    }

    [Fact]
    public async Task GetFeed_DefaultsToThisComputersAddress_AndMealiesOwnOptions()
    {
        var server = new FeedServer("tok9");

        var json = JsonNode.Parse(await MealPlanTools.GetMealPlanCalendarFeed(server.Client))!;

        Assert.True(json["on"]!.GetValue<bool>());
        Assert.Equal("http://mealie.test/api/households/mealplans/ical/tok9", json["url"]!.GetValue<string>());
        Assert.Equal(2, json["events"]!.GetValue<int>());
        Assert.Null(json["timeZone"]);
        Assert.Null(json["problem"]);
    }

    [Fact]
    public async Task GetFeed_BuildsTheAddressFromTheOptions_AndChecksItOnThisComputersAddress()
    {
        var server = new FeedServer("tok9");

        var json = JsonNode.Parse(await MealPlanTools.GetMealPlanCalendarFeed(
            server.Client, mealTypes: ["Dinner", "lunch", "dinner"], times: new() { ["dinner"] = "6:30 pm", ["Lunch"] = "12:00" },
            durationMinutes: 90, includeNotes: false, address: "https://pi4.example.ts.net:8443/g/home/recipes"))!;

        var timeZone = MealPlanTools.LocalIanaTimeZone();
        var query = "types=dinner&types=lunch&includeNotes=false&lunch=12:00&dinner=18:30" +
                    (timeZone is null ? "" : "&tz=" + Uri.EscapeDataString(timeZone)) + "&duration=90";
        Assert.Equal("https://pi4.example.ts.net:8443/api/households/mealplans/ical/tok9?" + query, json["url"]!.GetValue<string>());
        Assert.Equal(timeZone, json["timeZone"]?.GetValue<string>());
        Assert.Contains(server.Handler.Requests, r => r.PathAndQuery == "/api/households/mealplans/ical/tok9?" + query);
        Assert.Equal(2, json["events"]!.GetValue<int>());
    }

    [Fact]
    public async Task GetFeed_ReportsAFeedThatDoesntAnswer_ButStillGivesTheAddress()
    {
        var server = new FeedServer("tok9") { FeedStatus = HttpStatusCode.NotFound };

        var json = JsonNode.Parse(await MealPlanTools.GetMealPlanCalendarFeed(server.Client))!;

        Assert.Equal("http://mealie.test/api/households/mealplans/ical/tok9", json["url"]!.GetValue<string>());
        Assert.Null(json["events"]);
        Assert.Contains("didn't answer", json["problem"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("brunch", null, null, null, "must be one of")]
    [InlineData(null, "noonish", null, null, "must look like 18:00")]
    [InlineData(null, null, 0, null, "between 1 and 1440")]
    [InlineData(null, null, null, "pi4:9925", "full http or https address")]
    public async Task GetFeed_RejectsBadOptions_BeforeAskingMealie(
        string? mealType, string? dinnerTime, int? duration, string? address, string message)
    {
        var server = new FeedServer("tok9");

        var ex = await Assert.ThrowsAsync<McpException>(() => MealPlanTools.GetMealPlanCalendarFeed(
            server.Client, mealTypes: mealType is null ? null : [mealType],
            times: dinnerTime is null ? null : new() { ["dinner"] = dinnerTime }, durationMinutes: duration, address: address));

        Assert.Contains(message, ex.Message);
        Assert.Empty(server.Handler.Requests);
    }

    [Theory]
    [InlineData("v3.28.0", null, "v3.29.0")]
    [InlineData("v3.29.0", 90, "v3.30.0")]
    public async Task GetFeed_SaysWhichMealieItNeeds(string version, int? duration, string needed)
    {
        var server = new FeedServer("tok9", version);

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            MealPlanTools.GetMealPlanCalendarFeed(server.Client, durationMinutes: duration));

        Assert.Contains(needed, ex.Message);
    }

    [Theory]
    [InlineData("18:00", "18:00")]
    [InlineData("6:30 PM", "18:30")]
    [InlineData("6pm", "18:00")]
    [InlineData("6 p.m.", "18:00")]
    [InlineData(" 07:05 ", "07:05")]
    [InlineData("7", "07:00")]
    [InlineData("12 am", "00:00")]
    public void ParseTime_ReadsCommonWaysOfWritingATime(string text, string expected) =>
        Assert.Equal(expected, MealPlanTools.ParseTime(text, "dinner"));

    [Fact]
    public async Task SetFeed_TurnsItOn_OnlyWhenItIsOff()
    {
        var server = new FeedServer();

        var first = JsonNode.Parse(await MealPlanTools.SetMealPlanCalendarFeed(server.Client, on: true))!;
        var again = JsonNode.Parse(await MealPlanTools.SetMealPlanCalendarFeed(server.Client, on: true))!;

        Assert.True(first["changed"]!.GetValue<bool>());
        Assert.Null(first["oldAddressStopped"]);
        Assert.Contains("get_meal_plan_calendar_feed", first["next"]!.GetValue<string>());
        Assert.False(again["changed"]!.GetValue<bool>());
        Assert.Equal([HttpMethod.Post], server.Writes);
        Assert.Equal("tok1", server.Token);
    }

    [Fact]
    public async Task SetFeed_NewAddress_ReplacesTheToken()
    {
        var server = new FeedServer("tok0");

        var json = JsonNode.Parse(await MealPlanTools.SetMealPlanCalendarFeed(server.Client, on: true, newAddress: true))!;

        Assert.True(json["changed"]!.GetValue<bool>());
        Assert.True(json["oldAddressStopped"]!.GetValue<bool>());
        Assert.Equal("tok1", server.Token);
    }

    [Fact]
    public async Task SetFeed_TurnsItOff_OnlyWhenItIsOn()
    {
        var server = new FeedServer("tok0");

        var first = JsonNode.Parse(await MealPlanTools.SetMealPlanCalendarFeed(server.Client, on: false))!;
        var again = JsonNode.Parse(await MealPlanTools.SetMealPlanCalendarFeed(server.Client, on: false))!;

        Assert.True(first["changed"]!.GetValue<bool>());
        Assert.True(first["oldAddressStopped"]!.GetValue<bool>());
        Assert.Null(first["next"]);
        Assert.False(again["changed"]!.GetValue<bool>());
        Assert.Equal([HttpMethod.Delete], server.Writes);
        Assert.Null(server.Token);
    }

    [Fact]
    public async Task SetFeed_NewAddressGoesWithOn()
    {
        var server = new FeedServer("tok0");

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            MealPlanTools.SetMealPlanCalendarFeed(server.Client, on: false, newAddress: true));

        Assert.Contains("newAddress goes with on=true", ex.Message);
        Assert.Empty(server.Handler.Requests);
    }

    [Fact]
    public async Task SetFeed_ExplainsThatOnlyAHouseholdManagerCan()
    {
        var server = new FeedServer { WriteStatus = HttpStatusCode.Forbidden };

        var ex = await Assert.ThrowsAsync<McpException>(() => MealPlanTools.SetMealPlanCalendarFeed(server.Client, on: true));

        Assert.Contains("Only a household manager", ex.Message);
        Assert.Null(server.Token);
    }

    [Fact]
    public async Task MealieErrors_CarryTheirStatus()
    {
        var server = new FeedServer { WriteStatus = HttpStatusCode.Forbidden };

        var ex = await Assert.ThrowsAsync<MealieApiException>(() => server.Client.CreateMealPlanFeedTokenAsync(CancellationToken.None));

        Assert.Equal(HttpStatusCode.Forbidden, ex.Status);
        Assert.Contains("failed with 403", ex.Message);
    }
}
