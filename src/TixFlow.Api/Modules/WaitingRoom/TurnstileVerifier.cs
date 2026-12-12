using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TixFlow.Api.Modules.WaitingRoom;

public interface ITurnstileVerifier
{
    Task<bool> VerifyAsync(string token, string ip, CancellationToken ct);
}

public sealed class TurnstileVerifier(IHttpClientFactory clients, IOptions<TurnstileOptions> options,
    IConfiguration configuration) : ITurnstileVerifier
{
    public async Task<bool> VerifyAsync(string token, string ip, CancellationToken ct)
    {
        if (token.Length is < 1 or > 2048) return false;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            "https://challenges.cloudflare.com/turnstile/v0/siteverify")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["secret"] = options.Value.Secret,
                ["response"] = token,
                ["remoteip"] = ip
            })
        };
        using HttpResponseMessage response = await clients.CreateClient("Turnstile")
            .SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using JsonDocument body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct),
            cancellationToken: ct);
        JsonElement root = body.RootElement;
        string? expectedHost = Uri.TryCreate(configuration["Frontend:Origin"], UriKind.Absolute, out Uri? origin)
            ? origin.Host : null;
        return root.TryGetProperty("success", out JsonElement success) && success.GetBoolean()
            && root.TryGetProperty("action", out JsonElement action)
            && action.GetString() == "waiting_room"
            && expectedHost is not null
            && root.TryGetProperty("hostname", out JsonElement hostname)
            && string.Equals(hostname.GetString(), expectedHost, StringComparison.OrdinalIgnoreCase);
    }
}
