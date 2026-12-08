namespace MealieMcp.Mealie;

/// <summary>
/// Recipe times for display. Since v3.29 Mealie stores times as seconds (<c>totalTimeSeconds</c> and friends) and
/// its upgrade moved every time it could read out of the old text fields, leaving the text empty. Text remains for
/// times it couldn't read, and is all that servers before v3.29 have.
/// </summary>
public static class RecipeTimes
{
    private static readonly (string Unit, int Seconds)[] Units = [("day", 86400), ("hour", 3600), ("minute", 60), ("second", 1)];

    /// <summary>The structured duration if there is one, otherwise the free text, otherwise null.</summary>
    public static string? Display(int? seconds, params string?[] text) =>
        seconds is > 0 ? Format(seconds.Value) : text.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))?.Trim();

    /// <summary>Formats seconds the way Mealie writes time text, e.g. "1 hour 10 minutes".</summary>
    public static string Format(int seconds)
    {
        var parts = new List<string>();
        foreach (var (unit, size) in Units)
        {
            var n = seconds / size;
            seconds %= size;
            if (n > 0)
            {
                parts.Add($"{n} {unit}{(n == 1 ? "" : "s")}");
            }
        }

        return parts.Count == 0 ? "0 minutes" : string.Join(" ", parts);
    }
}
