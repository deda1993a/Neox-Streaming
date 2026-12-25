using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Neox.Shared;

public sealed record DriveEntry(string Name, long Size, bool IsFolder);

/// <summary>The few Microsoft Graph file calls that Neox needs. Paths are relative to the drive's root.</summary>
public sealed class OneDriveClient(HttpClient http, Func<OneDriveOptions> options, OneDriveAuth auth)
{
    private const int MaxAttempts = 5;

    /// <summary>Files up to this size go up in one request, which is all that OneDrive takes that way. Larger ones go up in parts.</summary>
    public long SimpleUploadLimit { get; init; } = 250L * 1000 * 1000;

    /// <summary>Size of the parts of a large upload. OneDrive wants a multiple of 320 KiB, and less than 60 MiB.</summary>
    public int UploadPartSize { get; init; } = 10 * 1024 * 1024;

    /// <summary>The wait before the second try of a request that failed. It doubles with every further try.</summary>
    public TimeSpan RetryPause { get; init; } = TimeSpan.FromSeconds(0.5);

    /// <summary>Handler for the client. Redirects are followed by hand, without the access token.</summary>
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    };

    /// <summary>Lists a folder. Returns null when it doesn't exist.</summary>
    public async Task<List<DriveEntry>?> ListAsync(string folder, CancellationToken ct = default)
    {
        var entries = new List<DriveEntry>();
        var url = ItemUrl(folder, "children") + "?$top=200&$select=name,size,folder";
        while (url is not null)
        {
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            await EnsureSuccessAsync(response, ct);
            var page = (await response.Content.ReadFromJsonAsync<Page>(ct))!;
            entries.AddRange(page.Value.Select(i => new DriveEntry(i.Name, i.Size, i.Folder is not null)));
            url = page.NextLink;
        }
        return entries;
    }

    /// <summary>Opens a file for reading. The caller disposes the response.</summary>
    public async Task<HttpResponseMessage> DownloadAsync(string path, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, ItemUrl(path, "content")), ct);
            var location = response.Headers.Location;
            if (location is null && response.IsSuccessStatusCode)
                return response; // OneDrive sent the file itself in place of an address.
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new FileNotFoundException($"OneDrive has no file {path}.", path);
                if (location is null)
                {
                    await EnsureSuccessAsync(response, ct);
                    throw new HttpRequestException("OneDrive sent no download address.");
                }
            }

            // The address is pre-signed. OneDrive answers 401 if the access token is sent along.
            HttpResponseMessage? file = null;
            try
            {
                file = await http.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, ct);
                if (file.IsSuccessStatusCode)
                    return file;
                if (attempt == MaxAttempts || file.StatusCode is HttpStatusCode.NotFound)
                {
                    using (file)
                        await EnsureSuccessAsync(file, ct);
                }
            }
            catch (HttpRequestException) when (attempt < MaxAttempts && file is null) { }
            var delay = RetryDelay(file, attempt);
            file?.Dispose();
            await Task.Delay(delay, ct);
        }
    }

    /// <summary>Uploads a file, replacing any file with that path. Missing folders are created.</summary>
    public async Task UploadAsync(string localFile, string path, CancellationToken ct = default)
    {
        var size = new FileInfo(localFile).Length;
        if (size > SimpleUploadLimit)
        {
            await UploadLargeAsync(localFile, size, path, ct);
            return;
        }
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Put, ItemUrl(path, "content"))
        {
            Content = new StreamContent(File.OpenRead(localFile))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") },
            },
        }, ct);
        await EnsureSuccessAsync(response, ct);
    }

    private async Task UploadLargeAsync(string localFile, long size, string path, CancellationToken ct)
    {
        for (var attempt = 1; !await UploadInPartsAsync(localFile, size, path, ct); attempt++)
        {
            if (attempt == MaxAttempts)
                throw new HttpRequestException($"OneDrive lost the upload of {path} {MaxAttempts} times.");
        }
    }

    /// <summary>Sends a file part by part. False when OneDrive forgot the upload on the way, so that it has to start over.</summary>
    private async Task<bool> UploadInPartsAsync(string localFile, long size, string path, CancellationToken ct)
    {
        string uploadUrl;
        using (var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, ItemUrl(path, "createUploadSession"))
        {
            Content = JsonContent.Create(new { item = new Dictionary<string, string> { ["@microsoft.graph.conflictBehavior"] = "replace" } }),
        }, ct))
        {
            await EnsureSuccessAsync(response, ct);
            uploadUrl = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("uploadUrl").GetString()!;
        }

        await using var file = File.OpenRead(localFile);
        var buffer = new byte[UploadPartSize];
        for (long offset = 0; offset < size;)
        {
            file.Position = offset;
            var count = await file.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
            var from = offset;
            // The address is pre-signed. OneDrive answers 401 if the access token is sent along.
            using var response = await RetryAsync(() =>
            {
                var content = new ByteArrayContent(buffer, 0, count);
                content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + count - 1, size);
                return http.SendAsync(new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = content }, ct);
            }, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    return false;
                case HttpStatusCode.RequestedRangeNotSatisfiable:
                    // OneDrive has this part already: its answer to an earlier try was lost on the way.
                    if (await NextExpectedAsync(uploadUrl, ct) is not { } next || next <= offset)
                        return false;
                    offset = next;
                    break;
                default:
                    await EnsureSuccessAsync(response, ct);
                    offset += count;
                    break;
            }
        }
        return true;
    }

    /// <summary>Asks where a large upload has to carry on. Null when OneDrive no longer knows the upload.</summary>
    private async Task<long?> NextExpectedAsync(string uploadUrl, CancellationToken ct)
    {
        using var response = await RetryAsync(() => http.GetAsync(uploadUrl, ct), ct);
        if (!response.IsSuccessStatusCode)
            return null;
        var status = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (!status.TryGetProperty("nextExpectedRanges", out var ranges) || ranges.GetArrayLength() == 0)
            return null;
        // A range reads "26-" or "26-100".
        return long.TryParse(ranges[0].GetString()?.Split('-')[0], out var start) ? start : null;
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, CancellationToken ct)
    {
        var refresh = false;
        return await RetryAsync(async () =>
        {
            var token = await auth.GetAccessTokenAsync(refresh, ct);
            var response = await SendWithTokenAsync(token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && !refresh)
            {
                response.Dispose();
                refresh = true;
                token = await auth.GetAccessTokenAsync(true, ct);
                response = await SendWithTokenAsync(token);
            }
            return response;
        }, ct);

        async Task<HttpResponseMessage> SendWithTokenAsync(string token)
        {
            using var request = create();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
    }

    private async Task<HttpResponseMessage> RetryAsync(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                response = await send();
                if ((response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500) || attempt == MaxAttempts)
                    return response;
            }
            catch (HttpRequestException) when (attempt < MaxAttempts) { }
            var delay = RetryDelay(response, attempt);
            response?.Dispose();
            await Task.Delay(delay, ct);
        }
    }

    private TimeSpan RetryDelay(HttpResponseMessage? response, int attempt) =>
        response?.Headers.RetryAfter?.Delta ?? RetryPause * Math.Pow(2, attempt - 1);

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;
        var body = await response.Content.ReadAsStringAsync(ct);
        string? message = null;
        try { message = JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString(); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        throw new HttpRequestException($"OneDrive answered {(int)response.StatusCode}: {message ?? response.ReasonPhrase}", null, response.StatusCode);
    }

    private string ItemUrl(string path, string action)
    {
        var escaped = string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var root = $"{options().GraphUrl}/me/drive/root";
        return escaped.Length == 0 ? $"{root}/{action}" : $"{root}:/{escaped}:/{action}";
    }

    private sealed record Page(
        [property: JsonPropertyName("value")] List<Item> Value,
        [property: JsonPropertyName("@odata.nextLink")] string? NextLink);

    private sealed record Item(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("folder")] JsonElement? Folder);
}
