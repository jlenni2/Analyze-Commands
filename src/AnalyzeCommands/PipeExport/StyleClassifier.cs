namespace AnalyzeCommands.PipeExport;

/// <summary>
/// Sorts a part into Storm, Sanitary or Water from its STYLE NAME.
/// Edit the keyword lists below to match your company's style naming.
/// </summary>
public static class StyleClassifier
{
    public const string Storm = "Storm";
    public const string Sanitary = "Sanitary";
    public const string Water = "Water";
    public const string Unclassified = "Unclassified";

    // EDU: Rules are checked top to bottom and the first match wins, so order matters:
    // "Storm Sewer" must hit Storm before "sewer" can match Sanitary, and "Wastewater"
    // must hit Sanitary before "water" can match Water.
    private static readonly Rule[] Rules =
    {
        // Words: matched anywhere in the style name, any letter case.
        // Codes: matched only as a whole word ("SD" matches "SD-Pipe", not "SDR-35").
        new(Storm,    Words: ["storm", "drainage", "drain", "culvert"],
                      Codes: ["SD", "STM", "STRM", "CULV"]),
        new(Sanitary, Words: ["sanitary", "sewer", "wastewater", "waste water", "force main"],
                      Codes: ["SS", "SAN", "SSWR", "WW", "FM"]),
        new(Water,    Words: ["water", "potable", "domestic", "hydrant", "fire line"],
                      Codes: ["WL", "WTR", "WM", "FH", "FL", "PW"]),
    };

    // EDU: A "record" with a positional parameter list is a compact immutable data
    // class: the compiler writes the constructor and properties for you.
    private sealed record Rule(string Category, string[] Words, string[] Codes);

    public static string Classify(string? styleName)
    {
        if (string.IsNullOrWhiteSpace(styleName)) return Unclassified;

        // Split "SD-12in_RCP Pipe" into whole words: SD, 12in, RCP, Pipe.
        var tokens = styleName
            .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.ToUpperInvariant())
            .ToHashSet();

        // Full words are checked first for every category, then short codes, because a
        // word like "sanitary" is stronger evidence than a two-letter code.
        foreach (var rule in Rules)
            if (rule.Words.Any(w => styleName.Contains(w, StringComparison.OrdinalIgnoreCase))) return rule.Category;
        foreach (var rule in Rules)
            if (rule.Codes.Any(tokens.Contains)) return rule.Category;
        return Unclassified;
    }

    private static readonly char[] Separators = " -_./\\()[],;:".ToCharArray();

    /// <summary>Order categories appear in on the Summary sheet.</summary>
    public static readonly string[] DisplayOrder = [Storm, Sanitary, Water, Unclassified];
}
