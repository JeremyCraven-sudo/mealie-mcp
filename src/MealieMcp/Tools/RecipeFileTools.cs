using System.ComponentModel;
using MealieMcp.Mealie;
using ModelContextProtocol.Server;
using static MealieMcp.Tools.ToolHelpers;

namespace MealieMcp.Tools;

/// <summary>Tools that move recipes between Mealie and files on this computer.</summary>
[McpServerToolType]
public static class RecipeFileTools
{
    /// <summary>What Mealie's AI import reads, by extension: content type, and whether it goes in as an image.</summary>
    internal static readonly Dictionary<string, (string ContentType, bool IsImage)> ImportTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = ("application/pdf", false),
        [".docx"] = ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", false),
        [".odt"] = ("application/vnd.oasis.opendocument.text", false),
        [".rtf"] = ("application/rtf", false),
        [".txt"] = ("text/plain", false),
        [".md"] = ("text/markdown", false),
        [".html"] = ("text/html", false),
        [".htm"] = ("text/html", false),
        [".jpg"] = ("image/jpeg", true),
        [".jpeg"] = ("image/jpeg", true),
        [".png"] = ("image/png", true),
        [".webp"] = ("image/webp", true),
    };

    internal const long MaxImportBytes = 20 * 1024 * 1024;
    private const int MaxImportFiles = 10;

    [McpServerTool(Name = "import_recipe_from_file", Title = "Import recipe from a file", Destructive = false, OpenWorld = true)]
    [Description("Imports a recipe from files on this computer with Mealie's AI import: a PDF, Word (.docx), OpenDocument " +
                 "(.odt), RTF, text, Markdown or HTML file (Mealie v3.32+), or photos of a recipe (.jpg, .png, .webp). " +
                 "Several files make one recipe, e.g. both sides of a recipe card. Mealie sends the content to the AI " +
                 "provider set up in it, and the import can take a minute or two. Returns the new recipe's slug.")]
    public static Task<string> ImportRecipeFromFile(
        MealieClient mealie,
        [Description("Full paths of the files, e.g. [\"C:\\\\Users\\\\me\\\\Downloads\\\\lasagna.pdf\"].")] string[] paths,
        [Description("Language to translate the recipe into, e.g. \"English\". Leave out to keep the original language.")]
        string? translateTo = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var files = ReadImportFiles(paths);
        if (files.Any(f => !f.IsImage))
        {
            await mealie.RequireVersionAsync(3, 32, "Importing a recipe from a PDF, Word or text file", ct);
        }

        var ai = await mealie.GetAiStatusAsync(ct);
        if (ai is { Text: false })
        {
            throw new MealieApiException(
                "Mealie has no AI provider set up, which importing from a file needs. Add one in Mealie's settings " +
                "(AI providers, with an API key from a service such as OpenAI), then try again.");
        }

        if (ai is { Images: false } && files.Any(f => f.IsImage))
        {
            throw new MealieApiException(
                "Mealie's AI setup has no image provider, which importing from photos needs. Pick one in Mealie's AI " +
                "provider settings, or import a PDF or text file instead.");
        }

        var slug = await mealie.ImportRecipeWithAiAsync(files, translateTo?.Trim(), ct);
        var recipe = await mealie.GetRecipeAsync(slug, ct);
        return ToJson(new
        {
            imported = true,
            slug,
            recipe.Name,
            ingredientCount = recipe.RecipeIngredient?.Count(i => !RecipeTools.IsPlaceholder(i.Display ?? i.Note)) ?? 0,
            stepCount = recipe.RecipeInstructions?.Count(s => !RecipeTools.IsPlaceholder(s.Text)) ?? 0,
            files = files.Select(f => f.FileName),
        });
    });

    [McpServerTool(Name = "export_recipe_pdf", Title = "Save recipe as PDF", Destructive = false, OpenWorld = false)]
    [Description("Saves a printable PDF of a recipe, made by Mealie (v3.32+), to a folder on this computer (the Downloads " +
                 "folder unless another is given). Never overwrites a file. Returns the saved file's path.")]
    public static Task<string> ExportRecipePdf(
        MealieClient mealie,
        [Description("Recipe slug from search_recipes.")] string slug,
        [Description("Folder to save in. Defaults to the user's Downloads folder.")] string? folder = null,
        [Description("Include the recipe's photo.")] bool includeImages = true,
        CancellationToken ct = default) => Run(async () =>
    {
        var directory = SaveFolder(folder);
        await mealie.RequireVersionAsync(3, 32, "Exporting a recipe as PDF", ct);
        var pdf = RequirePdf(await mealie.GetRecipePdfAsync(slug, includeImages, ct));
        var path = await SaveNewFileAsync(directory, SafeFileName(slug), ".pdf", pdf, ct);
        return ToJson(new { saved = true, path, sizeKb = (pdf.Length + 1023) / 1024 });
    });

    [McpServerTool(Name = "export_cookbook_pdf", Title = "Save cookbook as PDF", Destructive = false, OpenWorld = false)]
    [Description("Saves a printable PDF of a Mealie cookbook (v3.31+) to a folder on this computer (the Downloads folder " +
                 "unless another is given): a cover, a table of contents, then every recipe in the cookbook, sorted by " +
                 "name. A cookbook holds the recipes that match the categories, tags or other filters chosen for it in " +
                 "Mealie. Never overwrites a file. A big cookbook can take a few minutes. Returns the saved file's path.")]
    public static Task<string> ExportCookbookPdf(
        MealieClient mealie,
        [Description("The cookbook's name or slug, e.g. \"Weeknight Dinners\".")] string cookbook,
        [Description("Folder to save in. Defaults to the user's Downloads folder.")] string? folder = null,
        [Description("Include each recipe's photo. Leave the photos out for a smaller file.")] bool includeImages = true,
        CancellationToken ct = default) => Run(async () =>
    {
        var directory = SaveFolder(folder);
        await mealie.RequireVersionAsync(3, 31, "Exporting a cookbook as PDF", ct);
        var cookbooks = await mealie.GetCookbooksAsync(ct);
        var wanted = (cookbook ?? "").Trim();
        var match = cookbooks.FirstOrDefault(c => string.Equals(c.Name.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                    ?? cookbooks.FirstOrDefault(c => string.Equals(c.Slug, wanted, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new MealieApiException(cookbooks.Count == 0
                ? "Mealie has no cookbooks yet. Make one in Mealie first, choosing the categories, tags or other filters " +
                  "for the recipes it should hold."
                : $"Mealie has no cookbook named '{wanted}'. Its cookbooks: {string.Join(", ", cookbooks.Select(c => c.Name))}.");
        }

        var recipeCount = await mealie.CountCookbookRecipesAsync(match.Id, ct);
        if (recipeCount == 0)
        {
            throw new MealieApiException(
                $"The cookbook '{match.Name}' holds no recipes, so there's nothing to print. Change its filters in Mealie.");
        }

        var pdf = RequirePdf(await mealie.GetCookbookPdfAsync(match.Id, includeImages, ct));
        var path = await SaveNewFileAsync(directory, SafeFileName(match.Slug ?? match.Name), ".pdf", pdf, ct);
        return ToJson(new { saved = true, path, cookbook = match.Name, recipeCount, sizeKb = (pdf.Length + 1023) / 1024 });
    });

    /// <summary>The folder to save in: the one given, or the user's Downloads folder. It must already exist.</summary>
    private static string SaveFolder(string? folder)
    {
        var directory = string.IsNullOrWhiteSpace(folder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            : Environment.ExpandEnvironmentVariables(folder.Trim());
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
        {
            throw new MealieApiException($"'{directory}' isn't an existing folder. Give a full path.");
        }

        return directory;
    }

    private static byte[] RequirePdf(byte[] bytes) =>
        bytes.Length >= 5 && bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8)
            ? bytes
            : throw new MealieApiException("Mealie didn't return a PDF.");

    internal static List<UploadFile> ReadImportFiles(string[]? paths)
    {
        var cleaned = (paths ?? []).Select(p => Environment.ExpandEnvironmentVariables(p.Trim().Trim('"')))
            .Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (cleaned.Count == 0)
        {
            throw new MealieApiException("Give the full path of at least one file.");
        }

        if (cleaned.Count > MaxImportFiles)
        {
            throw new MealieApiException($"At most {MaxImportFiles} files make one recipe.");
        }

        var files = new List<UploadFile>();
        foreach (var path in cleaned)
        {
            if (!Path.IsPathFullyQualified(path))
            {
                throw new MealieApiException($"'{path}' isn't a full path, e.g. C:\\Users\\me\\Downloads\\recipe.pdf.");
            }

            var extension = Path.GetExtension(path);
            if (!ImportTypes.TryGetValue(extension, out var type))
            {
                throw new MealieApiException(
                    $"'{Path.GetFileName(path)}' isn't a file Mealie can import. Supported: {string.Join(", ", ImportTypes.Keys)}.");
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new MealieApiException($"There's no file at '{path}'.");
            }

            if (info.Length > MaxImportBytes)
            {
                throw new MealieApiException($"'{info.Name}' is {info.Length / (1024 * 1024)} MB; the limit is {MaxImportBytes / (1024 * 1024)} MB.");
            }

            files.Add(new UploadFile(info.Name, File.ReadAllBytes(path), type.ContentType, type.IsImage));
        }

        return files;
    }

    /// <summary>Writes to "name.ext", or "name (2).ext" and so on if that exists, never replacing a file.</summary>
    internal static async Task<string> SaveNewFileAsync(string directory, string name, string extension, byte[] bytes, CancellationToken ct)
    {
        for (var n = 1; n < 1000; n++)
        {
            var path = Path.Combine(directory, n == 1 ? name + extension : $"{name} ({n}){extension}");
            try
            {
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                await stream.WriteAsync(bytes, ct);
                return path;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Taken; try the next number.
            }
        }

        throw new MealieApiException($"Couldn't find a free file name for {name}{extension} in {directory}.");
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Trim().Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim('.', ' ');
        return safe.Length == 0 ? "recipe" : safe;
    }
}
