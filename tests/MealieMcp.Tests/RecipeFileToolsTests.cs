using System.Text;
using System.Text.Json.Nodes;
using MealieMcp.Mealie;
using MealieMcp.Tools;
using ModelContextProtocol;

namespace MealieMcp.Tests;

public sealed class RecipeFileToolsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mealie-mcp-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string File(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    private static (MealieClient Client, FakeHttpHandler Handler) Server(
        string version = "v3.32.0", bool aiEnabled = true, bool images = true) =>
        TestMealie.Routed(req => req.Path() switch
        {
            "/api/app/about" => TestMealie.About(version),
            "/api/groups/ai-providers/settings" =>
                $$"""{"aiEnabled":{{(aiEnabled ? "true" : "false")}},"imageProviderEnabled":{{(images ? "true" : "false")}}}""",
            "/api/recipes/create/ai" => "\"grandmas-lasagna\"",
            "/api/recipes/grandmas-lasagna" => """
                {"id":"r9","slug":"grandmas-lasagna","name":"Grandma's Lasagna",
                 "recipeIngredient":[{"display":"1 lb ground beef"},{"display":"12 lasagna noodles"}],
                 "recipeInstructions":[{"text":"Layer and bake."}]}
                """,
            "/api/recipes/chili/exports/pdf" => "%PDF-1.7 a printable chili",
            "/api/recipes/not-a-pdf/exports/pdf" => "{}",
            _ => null,
        });

    [Fact]
    public async Task ImportRecipeFromFile_SendsDocumentsAndPhotos_AsOneMultipartImport()
    {
        var (client, handler) = Server();
        var pdf = File("lasagna.pdf", "%PDF-1.4 recipe");
        var photo = File("card back.jpg", "jpeg bytes");

        var json = JsonNode.Parse(await RecipeFileTools.ImportRecipeFromFile(client, [pdf, photo], translateTo: "English"))!;

        var body = handler.Requests.Single(r => r.PathAndQuery == "/api/recipes/create/ai").Body!;
        Assert.Contains("name=documents; filename=lasagna.pdf", body);
        Assert.Contains("name=images; filename=\"card back.jpg\"", body);
        Assert.Contains("Content-Type: application/pdf", body);
        Assert.Contains("name=translateLanguage", body);
        Assert.Contains("%PDF-1.4 recipe", body);
        Assert.True(json["imported"]!.GetValue<bool>());
        Assert.Equal("grandmas-lasagna", json["slug"]!.GetValue<string>());
        Assert.Equal(2, json["ingredientCount"]!.GetValue<int>());
        Assert.Equal(1, json["stepCount"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("lasagna.pdf", "lasagna.pdf")]
    [InlineData("Grandma’s Crêpes – card.pdf", "Grandma_s Crepes _ card.pdf")]
    [InlineData("すし.txt", "upload.txt")]
    public void AsciiFileName_KeepsTheExtension_AndDropsWhatMealieCantDecode(string name, string expected) =>
        Assert.Equal(expected, MealieClient.AsciiFileName(name));

    [Fact]
    public async Task ImportRecipeFromFile_SendsAnAsciiFileName_ButReportsTheRealOne()
    {
        var (client, handler) = Server();
        var pdf = File("Crêpes.pdf", "%PDF-1.4 recipe");

        var json = JsonNode.Parse(await RecipeFileTools.ImportRecipeFromFile(client, [pdf]))!;

        var body = handler.Requests.Single(r => r.PathAndQuery == "/api/recipes/create/ai").Body!;
        Assert.Contains("filename=Crepes.pdf", body);
        Assert.Equal(["Crêpes.pdf"], json["files"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task ImportRecipeFromFile_WithoutAnAiProvider_SaysWhatToSetUp()
    {
        var (client, handler) = Server(aiEnabled: false);

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            RecipeFileTools.ImportRecipeFromFile(client, [File("soup.txt", "Soup: water, salt")]));

        Assert.Contains("no AI provider", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery == "/api/recipes/create/ai");
    }

    [Fact]
    public async Task ImportRecipeFromFile_Photos_NeedAnImageProvider()
    {
        var (client, _) = Server(images: false);

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            RecipeFileTools.ImportRecipeFromFile(client, [File("card.png", "png bytes")]));

        Assert.Contains("image provider", ex.Message);
    }

    [Fact]
    public async Task ImportRecipeFromFile_Documents_OnAnOlderMealie_SayWhichVersionTheyNeed()
    {
        var (client, _) = Server(version: "v3.28.0");

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            RecipeFileTools.ImportRecipeFromFile(client, [File("lasagna.pdf", "%PDF-1.4")]));

        Assert.Contains("v3.32.0", ex.Message);
    }

    [Fact]
    public void ReadImportFiles_RejectsWhatMealieCantImport()
    {
        var notes = File("notes.exe", "MZ");

        Assert.Contains("isn't a file Mealie can import", Assert.Throws<MealieApiException>(() => RecipeFileTools.ReadImportFiles([notes])).Message);
        Assert.Contains("no file", Assert.Throws<MealieApiException>(() => RecipeFileTools.ReadImportFiles([Path.Combine(_dir, "missing.pdf")])).Message);
        Assert.Contains("full path", Assert.Throws<MealieApiException>(() => RecipeFileTools.ReadImportFiles(["recipe.pdf"])).Message);
        Assert.Contains("at least one", Assert.Throws<MealieApiException>(() => RecipeFileTools.ReadImportFiles([" "])).Message);
    }

    [Fact]
    public async Task ExportRecipePdf_SavesNextToAnExistingFile_WithoutOverwritingIt()
    {
        var (client, _) = Server();
        File("chili.pdf", "keep me");

        var json = JsonNode.Parse(await RecipeFileTools.ExportRecipePdf(client, "chili", folder: _dir))!;

        var path = json["path"]!.GetValue<string>();
        Assert.Equal(Path.Combine(_dir, "chili (2).pdf"), path);
        Assert.Equal("%PDF-1.7 a printable chili", System.IO.File.ReadAllText(path, Encoding.UTF8));
        Assert.Equal("keep me", System.IO.File.ReadAllText(Path.Combine(_dir, "chili.pdf")));
    }

    [Fact]
    public async Task ExportRecipePdf_RefusesAnythingButAPdf()
    {
        var (client, _) = Server();

        var ex = await Assert.ThrowsAsync<McpException>(() => RecipeFileTools.ExportRecipePdf(client, "not-a-pdf", folder: _dir));

        Assert.Contains("didn't return a PDF", ex.Message);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task ExportRecipePdf_NeedsAnExistingFolder()
    {
        var (client, handler) = Server();

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            RecipeFileTools.ExportRecipePdf(client, "chili", folder: Path.Combine(_dir, "nope")));

        Assert.Contains("isn't an existing folder", ex.Message);
        Assert.Empty(handler.Requests);
    }

    private const string TwoCookbooks = """
        {"page":1,"per_page":-1,"total":2,"total_pages":1,"items":[
          {"id":"cb2","name":"Empty Book","slug":"empty-book","description":""},
          {"id":"cb1","name":"Weeknight Dinners","slug":"weeknight-dinners","description":"Quick ones"}]}
        """;

    private static (MealieClient Client, FakeHttpHandler Handler) CookbookServer(
        string cookbooks = TwoCookbooks, string version = "v3.32.0") =>
        TestMealie.Routed(req => req.Path() switch
        {
            "/api/app/about" => TestMealie.About(version),
            "/api/households/cookbooks" => cookbooks,
            "/api/recipes" when req.Query().Contains("cookbook=cb1") =>
                """{"page":1,"per_page":1,"total":12,"total_pages":12,"items":[{"id":"r1","slug":"chili","name":"Chili"}]}""",
            "/api/recipes" when req.Query().Contains("cookbook=cb2") =>
                """{"page":1,"per_page":1,"total":0,"total_pages":0,"items":[]}""",
            "/api/households/cookbooks/cb1/pdf" => "%PDF-1.7 a printable cookbook",
            _ => null,
        });

    [Fact]
    public async Task ExportCookbookPdf_FindsTheCookbookByName_AndSavesItUnderItsSlug()
    {
        var (client, handler) = CookbookServer();

        var json = JsonNode.Parse(await RecipeFileTools.ExportCookbookPdf(client, " weeknight DINNERS ", folder: _dir))!;

        var path = json["path"]!.GetValue<string>();
        Assert.Equal(Path.Combine(_dir, "weeknight-dinners.pdf"), path);
        Assert.Equal("%PDF-1.7 a printable cookbook", System.IO.File.ReadAllText(path, Encoding.UTF8));
        Assert.Equal("Weeknight Dinners", json["cookbook"]!.GetValue<string>());
        Assert.Equal(12, json["recipeCount"]!.GetValue<int>());
        Assert.Contains(handler.Requests, r => r.PathAndQuery == "/api/households/cookbooks/cb1/pdf?include_images=true");
    }

    [Fact]
    public async Task ExportCookbookPdf_FindsTheCookbookBySlug_AndCanLeaveThePhotosOut()
    {
        var (client, handler) = CookbookServer();

        await RecipeFileTools.ExportCookbookPdf(client, "weeknight-dinners", folder: _dir, includeImages: false);

        Assert.Contains(handler.Requests, r => r.PathAndQuery == "/api/households/cookbooks/cb1/pdf?include_images=false");
    }

    [Fact]
    public async Task ExportCookbookPdf_NamesTheCookbooks_WhenNoneMatches()
    {
        var (client, handler) = CookbookServer();

        var ex = await Assert.ThrowsAsync<McpException>(() => RecipeFileTools.ExportCookbookPdf(client, "Desserts", folder: _dir));

        Assert.Contains("no cookbook named 'Desserts'", ex.Message);
        Assert.Contains("Empty Book, Weeknight Dinners", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.Contains("/pdf"));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task ExportCookbookPdf_SaysWhenMealieHasNoCookbooks()
    {
        var (client, _) = CookbookServer("""{"page":1,"per_page":-1,"total":0,"total_pages":0,"items":[]}""");

        var ex = await Assert.ThrowsAsync<McpException>(() => RecipeFileTools.ExportCookbookPdf(client, "Dinners", folder: _dir));

        Assert.Contains("no cookbooks yet", ex.Message);
    }

    [Fact]
    public async Task ExportCookbookPdf_RefusesACookbookWithNoRecipes()
    {
        var (client, handler) = CookbookServer();

        var ex = await Assert.ThrowsAsync<McpException>(() => RecipeFileTools.ExportCookbookPdf(client, "Empty Book", folder: _dir));

        Assert.Contains("holds no recipes", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.Contains("/pdf"));
    }

    [Fact]
    public async Task ExportCookbookPdf_NeedsMealie3_31()
    {
        var (client, handler) = CookbookServer(version: "v3.30.0");

        var ex = await Assert.ThrowsAsync<McpException>(() =>
            RecipeFileTools.ExportCookbookPdf(client, "Weeknight Dinners", folder: _dir));

        Assert.Contains("v3.31.0", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/api/households/cookbooks"));
    }
}
