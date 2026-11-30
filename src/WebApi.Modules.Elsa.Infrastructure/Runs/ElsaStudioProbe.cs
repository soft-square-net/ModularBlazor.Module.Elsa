using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

/// <summary>Whether this deployment serves Elsa Studio, where the run viewer lives.</summary>
internal interface IElsaStudio
{
    Task<bool> IsServedAsync(CancellationToken ct);
}

/// <summary>
/// Asks the gateway for Studio's own settings file (<c>/studio/elsa/appsettings.json</c>, public like the rest of the
/// static app): Studio is optional, and nothing else tells this module whether a deployment routes it. Anything but that
/// file, no answer included, means it is not served. The answer is kept for a minute.
/// </summary>
internal sealed class GatewayElsaStudio(IConfiguration settings, TimeProvider clock, HttpMessageHandler? handler = null)
    : IElsaStudio, IDisposable
{
    public const string Path = "/studio/elsa/appsettings.json";
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(1);

    private readonly HttpClient _client = new(handler ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    }) { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 64 * 1024 };

    private volatile Answer? _answer;

    private sealed record Answer(bool Served, DateTimeOffset Until);

    public async Task<bool> IsServedAsync(CancellationToken ct)
    {
        if (_answer is { } kept && clock.GetUtcNow() < kept.Until) return kept.Served;
        var served = await AskAsync(ct);
        _answer = new Answer(served, clock.GetUtcNow() + Kept);
        return served;
    }

    private async Task<bool> AskAsync(CancellationToken ct)
    {
        var gateway = (settings["Elsa:PlatformApiBaseUrl"] ?? "http://localhost:5080").TrimEnd('/');
        try
        {
            using var response = await _client.GetAsync(gateway + Path, ct);
            if (!response.IsSuccessStatusCode) return false;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                   json.RootElement.TryGetProperty("Backend", out _);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or UriFormatException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    public void Dispose() => _client.Dispose();
}
