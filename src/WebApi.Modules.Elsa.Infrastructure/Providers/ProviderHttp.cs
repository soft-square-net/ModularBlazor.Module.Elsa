using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>What a provider, or the catalog, answered.</summary>
internal sealed record ProviderAnswer(HttpStatusCode Status, string Body, string? ETag = null)
{
    public bool IsSuccess => (int)Status is >= 200 and < 300;

    /// <summary>The problem details' <c>code</c>, when the answer has one.</summary>
    public string? Code => Member("code");

    /// <summary>The status, and the problem's code when it has one: <c>403 workflow-record</c>, or just <c>403</c>.</summary>
    public string Described => Code is { Length: > 0 } code ? $"{(int)Status} {code}" : $"{(int)Status}";

    /// <summary>What to put after a sentence about the answer: a colon and the reason, or a full stop without one.</summary>
    public string Because => Reason() is { } reason && !string.IsNullOrWhiteSpace(reason) ? $": {reason}" : ".";

    public string Reason()
    {
        var text = Member("detail") ?? Member("title") ?? Body;
        return text.Length > 500 ? text[..500] : text;
    }

    private string? Member(string name)
    {
        try
        {
            using var document = JsonDocument.Parse(Body);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// The only calls made for providers: a token for one named client, then one request with it. The caller names the
/// client; there is no default one, so nothing here can fall back to another identity. Redirects are not followed: a
/// route that answers with another address gets nothing there.
/// </summary>
internal sealed class ProviderHttp(IHttpClientFactory clients, ProviderSettings settings, TimeProvider clock) : IDisposable
{
    public const string ClientName = "workflow-providers";
    private const int MaxAnswerBytes = 8 * 1024 * 1024;

    private readonly ConcurrentDictionary<(string Id, string Secret), (string Token, DateTimeOffset Until)> _tokens = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <param name="path">Starts with <c>/api/</c>.</param>
    /// <param name="tenantId">The tenant the call is for; null only for the catalog, which is the same for all.</param>
    /// <exception cref="PlatformUnavailableException">No token, or no answer.</exception>
    public async Task<ProviderAnswer> SendAsync(ServiceClient identity, string? tenantId, HttpMethod method, string path,
        object? body, string? ifNoneMatch, CancellationToken ct)
    {
        var address = new Uri(settings.ApiBaseUrl + path);
        // What was built is what was asked for: no dot segment or escape moved it.
        if (!address.AbsolutePath.EndsWith(path, StringComparison.Ordinal))
            throw new InvalidOperationException($"'{path}' is not a route.");
        try
        {
            var client = clients.CreateClient(ClientName);
            var token = await TokenAsync(client, identity, ct);
            using var request = new HttpRequestMessage(method, address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (tenantId is not null) request.Headers.Add("X-Tenant", tenantId);
            if (ifNoneMatch is not null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: PlatformApi.Json);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized) _tokens.TryRemove((identity.Id, identity.Secret), out _);
            await response.Content.LoadIntoBufferAsync(MaxAnswerBytes, ct);
            return new ProviderAnswer(response.StatusCode, await response.Content.ReadAsStringAsync(ct),
                response.Headers.ETag?.ToString());
        }
        catch (HttpRequestException exception)
        {
            throw new PlatformUnavailableException($"{method} {path} failed.", exception);
        }
        catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
        {
            throw new PlatformUnavailableException($"{method} {path} timed out.", exception);
        }
    }

    private async Task<string> TokenAsync(HttpClient http, ServiceClient identity, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var key = (identity.Id, identity.Secret);
            if (_tokens.TryGetValue(key, out var held) && held.Until > clock.GetUtcNow().AddMinutes(1)) return held.Token;
            var authority = settings.IdentityAuthority
                ?? throw new InvalidOperationException("Elsa:IdentityAuthority is required.");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{authority}/connect/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = identity.Id,
                    ["client_secret"] = identity.Secret,
                    ["scope"] = "api"
                })
            };
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new PlatformUnavailableException(
                    $"The identity service answered {(int)response.StatusCode} to the token request of '{identity.Id}'.");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var token = document.RootElement.GetProperty("access_token").GetString()
                ?? throw new PlatformUnavailableException("Identity returned an empty access token.");
            var seconds = document.RootElement.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var value)
                ? value
                : 300;
            _tokens[key] = (token, clock.GetUtcNow().AddSeconds(seconds));
            return token;
        }
        finally { _lock.Release(); }
    }

    public void Dispose() => _lock.Dispose();
}
