using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Neox.Shared;

public sealed record OneDriveOptions
{
    /// <summary>Application (client) id of the app registration in Microsoft Entra.</summary>
    public string ClientId { get; init; } = "";

    /// <summary>"common", "consumers", "organizations" or a tenant id.</summary>
    public string Tenant { get; init; } = "common";
    public string Authority { get; init; } = "https://login.microsoftonline.com";
    public string GraphUrl { get; init; } = "https://graph.microsoft.com/v1.0";
}

/// <summary>Keeps the refresh token between runs.</summary>
public interface ITokenStore
{
    Task<string?> LoadAsync(CancellationToken ct);
    Task SaveAsync(string? refreshToken, CancellationToken ct);
}

public sealed class OneDriveSignInRequiredException(string message) : Exception(message);

public sealed record DeviceCode(
    [property: JsonPropertyName("device_code")] string Code,
    [property: JsonPropertyName("user_code")] string UserCode,
    [property: JsonPropertyName("verification_uri")] string VerificationUri,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("interval")] int Interval);

/// <summary>Signs in to OneDrive with the device code flow and hands out access tokens.</summary>
public sealed class OneDriveAuth(HttpClient http, Func<OneDriveOptions> options, ITokenStore store, string scope)
{
    public const string ReadScope = "Files.Read offline_access";
    public const string WriteScope = "Files.ReadWrite offline_access";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpires;

    public async Task<bool> IsSignedInAsync(CancellationToken ct = default) =>
        !string.IsNullOrEmpty(await store.LoadAsync(ct));

    public async Task<DeviceCode> StartSignInAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options().ClientId))
            throw new InvalidOperationException("Enter the client id of your Microsoft app registration first.");
        using var response = await http.PostAsync(Url("devicecode"), Form(("scope", scope)), ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadFromJsonAsync<TokenResponse>(ct);
            throw new InvalidOperationException(error?.Description ?? "Microsoft refused the sign-in request.");
        }
        return (await response.Content.ReadFromJsonAsync<DeviceCode>(ct))!;
    }

    /// <summary>Waits until the person has entered the code, then stores the refresh token.</summary>
    public async Task CompleteSignInAsync(DeviceCode code, CancellationToken ct = default)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, code.Interval));
        var expires = DateTimeOffset.UtcNow.AddSeconds(code.ExpiresIn);
        while (DateTimeOffset.UtcNow < expires)
        {
            await Task.Delay(interval, ct);
            var token = await RequestTokenAsync(ct,
                ("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), ("device_code", code.Code));
            switch (token.Error)
            {
                case null:
                    await _lock.WaitAsync(ct);
                    try { await AcceptAsync(token, ct); }
                    finally { _lock.Release(); }
                    return;
                case "authorization_pending":
                    break;
                case "slow_down":
                    interval += TimeSpan.FromSeconds(5);
                    break;
                default:
                    throw new InvalidOperationException(token.Description ?? token.Error);
            }
        }
        throw new InvalidOperationException("The code expired before anyone signed in. Start again for a new one.");
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            _accessToken = null;
            await store.SaveAsync(null, ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _accessTokenExpires)
                return _accessToken;
            var refresh = await store.LoadAsync(ct);
            if (string.IsNullOrEmpty(refresh))
                throw new OneDriveSignInRequiredException("OneDrive is not connected.");
            var token = await RequestTokenAsync(ct,
                ("grant_type", "refresh_token"), ("refresh_token", refresh), ("scope", scope));
            if (token.Error is "invalid_grant" or "interaction_required")
                throw new OneDriveSignInRequiredException("The OneDrive sign-in has expired. Connect it again.");
            if (token.Error is not null)
                throw new HttpRequestException($"OneDrive sign-in failed: {token.Description ?? token.Error}");
            await AcceptAsync(token, ct);
            return _accessToken!;
        }
        finally { _lock.Release(); }
    }

    private async Task AcceptAsync(TokenResponse token, CancellationToken ct)
    {
        _accessToken = token.AccessToken ?? throw new HttpRequestException("Microsoft sent no access token.");
        _accessTokenExpires = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn - 120);
        // Microsoft replaces the refresh token on use, so the newest one must be kept.
        if (!string.IsNullOrEmpty(token.RefreshToken))
            await store.SaveAsync(token.RefreshToken, ct);
    }

    private async Task<TokenResponse> RequestTokenAsync(CancellationToken ct, params (string, string)[] fields)
    {
        using var response = await http.PostAsync(Url("token"), Form(fields), ct);
        if ((int)response.StatusCode >= 500)
            response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ct))!;
    }

    private string Url(string action) => $"{options().Authority}/{options().Tenant}/oauth2/v2.0/{action}";

    private FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Append(("client_id", options().ClientId.Trim()))
            .Select(f => KeyValuePair.Create(f.Item1, f.Item2)));

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? Description);
}
