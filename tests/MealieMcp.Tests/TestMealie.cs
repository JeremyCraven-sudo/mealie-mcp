using System.Net;
using MealieMcp.Mealie;

namespace MealieMcp.Tests;

/// <summary>A MealieClient over a fake server that answers by route; unrouted requests get a 404.</summary>
internal static class TestMealie
{
    public static (MealieClient Client, FakeHttpHandler Handler) Routed(Func<HttpRequestMessage, string?> route)
    {
        var handler = new FakeHttpHandler(req =>
            route(req) is { } body ? (HttpStatusCode.OK, body) : (HttpStatusCode.NotFound, """{"detail":"not found"}"""));
        return (new MealieClient(new HttpClient(handler), new MealieOptions(new Uri("http://mealie.test/"), "t")), handler);
    }

    public static string About(string version) => $$"""{"version":"{{version}}","production":true}""";

    public static string Path(this HttpRequestMessage request) => request.RequestUri!.AbsolutePath;

    public static string Query(this HttpRequestMessage request) => Uri.UnescapeDataString(request.RequestUri!.Query);
}
