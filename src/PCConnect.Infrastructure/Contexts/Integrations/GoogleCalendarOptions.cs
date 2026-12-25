namespace PCConnect.Infrastructure.Contexts.Integrations;

public sealed class GoogleCalendarOptions
{
    public string ClientId { get; set; } = string.Empty;

    public string ClientSecret { get; set; } = string.Empty;

    public string RedirectUri { get; set; } = string.Empty;

    public string WebAccountUrl { get; set; } = string.Empty;

    public int SyncHorizonDays { get; set; } = 30;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}
