namespace Tarol.RichText.Tests;

/// <summary>Short ways to write a text in a test.</summary>
internal static class Write
{
    public static readonly TextTarget Asset = new("asset", "0197a000-0000-7000-8000-000000000001");
    public static readonly TextTarget Gone = new("asset", "0197a000-0000-7000-8000-000000000009");
    public static readonly TextTarget Picture = new(TextTarget.Image, "0197a000-0000-7000-8000-0000000000aa");

    public static readonly IReadOnlySet<TextTarget> Known = new HashSet<TextTarget> { Asset, Picture };

    public static readonly TextRules Full = new()
    {
        Headings = [1, 2],
        Lists = true,
        Tables = true,
        Images = true,
        Bold = true,
        Italic = true,
        WebLinks = true,
        Targets = ["asset"],
        ParagraphStyles = ["note"],
        TextStyles = ["term"],
        Blocks = ["demo.check", "demo.assets"],
        Inlines = ["demo.formula"],
    };

    public static FormattedText Text(params string[] parts) => FormattedText.Parse($$"""{"v":1,"parts":[{{string.Join(',', parts)}}]}""");

    public static string P(string id, string text, string more = "") => $$"""{"id":"{{id}}","kind":"paragraph"{{more}},"runs":[{"text":"{{text}}"}]}""";

    public static string Empty(string id) => $$"""{"id":"{{id}}","kind":"paragraph","runs":[]}""";

    public static string Image(string id, string file) => $$"""{"id":"{{id}}","kind":"image","image":"{{file}}"}""";

    /// <summary>A table; its cells are lines as JSON, or plain words.</summary>
    public static string Table(string id, string columns, params string[] rows)
        => $$"""{"id":"{{id}}","kind":"table","columns":[{{string.Join(',', columns.Split(' ').Select(static c => $$"""{"id":"{{c}}"}"""))}}],"rows":[{{string.Join(',', rows)}}]}""";

    public static string Row(string id, params string[] cells)
        => $$"""{"id":"{{id}}","cells":[{{string.Join(',', cells.Select(static c => $$"""{"lines":[{{(c.StartsWith('{') ? c : Line(c))}}]}"""))}}]}""";

    public static string Line(string text, string more = "", string kind = "paragraph") => $$"""{"kind":"{{kind}}"{{more}},"runs":[{"text":"{{text}}"}]}""";

    public static string[] Said(this IReadOnlyList<TextError> errors) => [.. errors.Select(static e => $"{e.Path} {e.Code} {e.Detail}".TrimEnd())];
}
