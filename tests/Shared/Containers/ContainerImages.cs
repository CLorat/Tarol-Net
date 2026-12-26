namespace Tarol.Testing.Containers;

/// <summary>The images of the integration tests, by their name in eng/images/Dockerfile, which Dependabot raises.</summary>
internal static class ContainerImages
{
    private static readonly Dictionary<string, string> Images = Read();

    public static string Postgres => Images["postgres"];
    public static string RabbitMq => Images["rabbitmq"];
    public static string Nats => Images["nats"];
    public static string Zitadel => Images["zitadel"];
    public static string MockOAuth2Server => Images["mock-oauth2-server"];
    public static string OpenSearch => Images["opensearch"];
    public static string Typesense => Images["typesense"];

    private static Dictionary<string, string> Read()
    {
        using var stream = typeof(ContainerImages).Assembly.GetManifestResourceStream("Tarol.Testing.Containers.Dockerfile")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n')
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(words => words is ["FROM", _, "AS", _])
            .ToDictionary(words => words[3], words => words[1], StringComparer.Ordinal);
    }
}
