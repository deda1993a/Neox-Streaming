using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Neox.Shared;

public sealed record OneDriveOptions
{
    /// <summary>Application (client) id of the app registration in Microsoft Entra.</summary>
    public string ClientId { get; init; } = "";

    /// <summary>
    /// Whose accounts sign in: "common" for any, "consumers" for personal ones, "organizations" for work or school
    /// ones, or the Directory (tenant) ID of one organization. An app that is registered for
    /// "My organization only" needs the last one: Microsoft refuses it at the other three.
    /// </summary>
    public string Tenant { get; init; } = "common";
    public string Authority { get; init; } = "https://login.microsoftonline.com";
    public string GraphUrl { get; init; } = "https://graph.microsoft.com/v1.0";

    /// <summary>
    /// What a person entered for <see cref="Tenant"/>, as it goes into Microsoft's address. Null when it can be
    /// none of the three words, no Directory (tenant) ID and no domain name of an organization.
    /// </summary>
    public static string? ReadTenant(string? entered)
    {
        var tenant = (entered ?? "").Trim().ToLowerInvariant();
        return tenant.Length is > 0 and < 254 && tenant.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') ? tenant : null;
    }

    /// <summary>The tenant is the Directory (tenant) ID or the domain of one organization, not one of the three words.</summary>
    public static bool IsOneOrganization(string tenant) => tenant is not ("common" or "consumers" or "organizations");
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
        if (OneDriveOptions.ReadTenant(options().Tenant) is null)
            throw new InvalidOperationException("Enter the Directory (tenant) ID of your Microsoft app registration first. It is on the overview page of the registration.");
        using var response = await http.PostAsync(Url("devicecode"), Form(("scope", scope)), ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadFromJsonAsync<TokenResponse>(ct);
            throw new InvalidOperationException(WithAdvice(error?.Description ?? "Microsoft refused the sign-in request."));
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
                    throw new InvalidOperationException(WithAdvice(token.Description ?? token.Error));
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

    /// <summary>
    /// Puts what to change in front of the answers that Microsoft gives when the app registration and the
    /// settings here don't fit. Microsoft's own words say what it missed, not where to set it.
    /// </summary>
    public static string WithAdvice(string microsoftSays)
    {
        bool Is(string number) => microsoftSays.StartsWith(number, StringComparison.Ordinal);
        var advice = microsoftSays switch
        {
            _ when Is("AADSTS50059") || Is("AADSTS50194") =>
                "The app registration is for one organization only. Choose the account type \"My organization only\" and enter the Directory (tenant) ID " +
                "from the overview page of the registration, or change the registration's supported account types to \"Any Entra ID Tenant\".",
            _ when Is("AADSTS7000218") =>
                "Set \"Allow public client flows\" to Yes in the app registration, under Authentication, and connect again.",
            _ when Is("AADSTS700016") =>
                "Microsoft does not know this client id for accounts of that type. Check the client id, and that the account type here fits " +
                "the supported account types of the app registration.",
            _ => null,
        };
        return advice is null ? microsoftSays : $"{advice} Microsoft's answer: {microsoftSays}";
    }

    private string Url(string action) => $"{options().Authority}/{options().Tenant.Trim()}/oauth2/v2.0/{action}";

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
