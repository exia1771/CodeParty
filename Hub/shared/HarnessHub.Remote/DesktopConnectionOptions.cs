namespace HarnessHub.Remote;

public sealed record DesktopConnectionOptions
{
    public string ServerUrl { get; init; } = "http://127.0.0.1:5617";
    public string AccessToken { get; init; } = string.Empty;
    public Guid? ClientId { get; init; }
    public DesktopProxyOptions Proxy { get; init; } = new();
    public string? Language { get; init; }
    public Func<string?>? LanguageProvider { get; init; }
}
