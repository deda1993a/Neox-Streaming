using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Neox.Tests.Support;

/// <summary>What the stand-in saw of one request.</summary>
public sealed record SeenRequest(string Method, string Path, bool HadToken);

/// <summary>
/// Stands in for Microsoft's sign-in service and for OneDrive, as far as Neox talks to them. It keeps to what
/// Microsoft's documentation says of the real services: device codes, refresh tokens that are replaced on use,
/// download and upload addresses that refuse the access token, parts of 320 KiB, paged folder lists.
/// </summary>
public sealed class FakeMicrosoft : IAsyncDisposable
{
    public const string ClientId = "11111111-2222-3333-4444-555555555555";
    private const int PartUnit = 320 * 1024;

    private readonly WebApplication _app;
    private readonly Lock _lock = new();
    private readonly HashSet<string> _accessTokens = [];
    private readonly HashSet<string> _refreshTokens = [];
    private readonly Dictionary<string, string> _tickets = [];
    private readonly Dictionary<string, Upload> _uploads = [];
    private readonly List<Fault> _faults = [];
    private string? _deviceCode;
    private bool _approved, _declined;
    private int _number;

    private sealed class Upload(string path, long size)
    {
        public string Path { get; } = path;
        public long Size { get; } = size;
        public MemoryStream Received { get; } = new();
    }

    private sealed class Fault(Func<SeenRequest, bool> matches, int status, int? retryAfter, bool afterwards)
    {
        public Func<SeenRequest, bool> Matches { get; } = matches;
        public int Status { get; } = status;
        public int? RetryAfter { get; } = retryAfter;
        public bool Afterwards { get; } = afterwards;
        public int Left { get; set; }
    }

    private FakeMicrosoft(WebApplication app) => _app = app;

    public string Url { get; private set; } = "";
    public string Authority => Url;
    public string GraphUrl => $"{Url}/v1.0";

    /// <summary>The files of the drive by path, such as "Neox/My Show/v/1.m4s".</summary>
    public ConcurrentDictionary<string, byte[]> Files { get; } = new();

    /// <summary>Folders that exist without a file in them.</summary>
    public ConcurrentDictionary<string, bool> EmptyFolders { get; } = new();

    public ConcurrentQueue<SeenRequest> Requests { get; } = new();

    /// <summary>Runs as each request comes in, before the stand-in looks at it.</summary>
    public Action<SeenRequest>? BeforeRequest { get; set; }
    public int PageSize { get; set; } = 200;
    public int TokenLifetime { get; set; } = 3600;

    /// <summary>
    /// The Directory (tenant) ID of an app that is registered for "My organization only". Once set, a sign-in is
    /// only taken at the address of that organization. At the addresses for any organization it gets the answer
    /// that Microsoft gives such an app.
    /// </summary>
    public string? OnlyDirectory { get; set; }
    public string? LastScope { get; private set; }

    /// <summary>Requests that fetched a file's bytes from a download address.</summary>
    public int Downloads => Requests.Count(r => r.Method == "GET" && r.Path.StartsWith("/download/"));

    /// <summary>The path of every file whose bytes went out, in order. A file that went out twice is in it twice.</summary>
    public ConcurrentQueue<string> Sent { get; } = new();

    /// <summary>Requests to the drive itself, as opposed to the sign-in service.</summary>
    public int DriveRequests => Requests.Count(r => !r.Path.Contains("/oauth2/"));

    public int Count(string method, string pathPart) => Requests.Count(r => r.Method == method && r.Path.Contains(pathPart));

    public static async Task<FakeMicrosoft> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var fake = new FakeMicrosoft(app);
        app.Run(fake.HandleAsync);
        await app.StartAsync();
        fake.Url = app.Urls.First();
        return fake;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>The person enters the code on Microsoft's page and agrees.</summary>
    public void Approve() { lock (_lock) _approved = true; }

    /// <summary>The person says no on Microsoft's page.</summary>
    public void Decline() { lock (_lock) _declined = true; }

    /// <summary>A refresh token as a sign-in in the past left it behind.</summary>
    public string IssueRefreshToken()
    {
        lock (_lock)
        {
            var token = $"refresh-{++_number}";
            _refreshTokens.Add(token);
            return token;
        }
    }

    /// <summary>Access tokens handed out so far stop working, as they do after an hour.</summary>
    public void ExpireAccessTokens() { lock (_lock) _accessTokens.Clear(); }

    /// <summary>The sign-in is withdrawn, as after a password change or 90 days without use.</summary>
    public void RevokeRefreshTokens() { lock (_lock) _refreshTokens.Clear(); }

    /// <summary>The next requests that match are answered with an error. The drive doesn't see them.</summary>
    public void FailNext(Func<SeenRequest, bool> matches, int status, int times = 1, int? retryAfter = null)
    {
        lock (_lock) _faults.Add(new Fault(matches, status, retryAfter, afterwards: false) { Left = times });
    }

    /// <summary>The next requests that match are carried out, but the answer never arrives: the connection breaks.</summary>
    public void LoseAnswer(Func<SeenRequest, bool> matches, int times = 1)
    {
        lock (_lock) _faults.Add(new Fault(matches, 0, null, afterwards: true) { Left = times });
    }

    /// <summary>The upload sessions are forgotten, as OneDrive does with ones that sat too long.</summary>
    public void ForgetUploads() { lock (_lock) _uploads.Clear(); }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var path = request.Path.Value ?? "";
        var seen = new SeenRequest(request.Method, path, request.Headers.ContainsKey("Authorization"));
        Requests.Enqueue(seen);
        BeforeRequest?.Invoke(seen);

        Fault? fault;
        lock (_lock)
        {
            fault = _faults.FirstOrDefault(f => f.Left > 0 && f.Matches(seen));
            if (fault is not null)
                fault.Left--;
        }
        if (fault is { Afterwards: false })
        {
            if (fault.RetryAfter is { } seconds)
                context.Response.Headers.RetryAfter = seconds.ToString();
            await ErrorAsync(context, fault.Status, "serviceNotAvailable", "The service is busy.");
            return;
        }
        if (fault is not null)
        {
            // Read and carry out the request, then cut the line before the answer leaves.
            context.Response.Body = new MemoryStream();
            await RouteAsync(context, path);
            context.Abort();
            return;
        }
        await RouteAsync(context, path);
    }

    private Task RouteAsync(HttpContext context, string path)
    {
        if (path.EndsWith("/oauth2/v2.0/devicecode"))
            return DeviceCodeAsync(context);
        if (path.EndsWith("/oauth2/v2.0/token"))
            return TokenAsync(context);
        if (path.StartsWith("/download/"))
            return DownloadAsync(context, path["/download/".Length..]);
        if (path.StartsWith("/upload/"))
            return UploadPartAsync(context, path["/upload/".Length..]);
        if (path.StartsWith("/v1.0/me/drive/root"))
            return DriveAsync(context, path["/v1.0/me/drive/root".Length..]);
        return ErrorAsync(context, 404, "notFound", "No such address.");
    }

    private async Task DeviceCodeAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync();
        if (form["client_id"] != ClientId)
        {
            await SignInErrorAsync(context, "unauthorized_client", $"AADSTS700016: Application with identifier '{form["client_id"]}' was not found in the directory.");
            return;
        }
        var tenant = context.Request.Path.Value!.Trim('/').Split('/')[0];
        if (OnlyDirectory is { } directory && tenant != directory)
        {
            await SignInErrorAsync(context, "invalid_request", tenant is "common" or "consumers" or "organizations"
                ? "AADSTS50059: No tenant-identifying information found in either the request or implied by any provided credentials. " +
                  "Trace ID: 00000000-0000-0000-0000-000000000000 Correlation ID: 00000000-0000-0000-0000-000000000000 Timestamp: 2026-12-27 00:00:00Z"
                : $"AADSTS90002: Tenant '{tenant}' not found. Check to make sure you have the correct tenant ID and are signing into the correct cloud.");
            return;
        }
        lock (_lock)
        {
            LastScope = form["scope"];
            _deviceCode = $"device-{++_number}";
            _approved = _declined = false;
        }
        await context.Response.WriteAsJsonAsync(new
        {
            device_code = _deviceCode,
            user_code = "ABCD2345",
            verification_uri = "https://microsoft.com/devicelogin",
            expires_in = 900,
            interval = 1,
            message = "To sign in, use a web browser to open the page https://microsoft.com/devicelogin and enter the code ABCD2345 to authenticate.",
        });
    }

    private async Task TokenAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync();
        if (form["client_id"] != ClientId)
        {
            await SignInErrorAsync(context, "unauthorized_client", "AADSTS700016: The application was not found in the directory.");
            return;
        }
        string access, refresh;
        lock (_lock)
        {
            string? error = null, description = null;
            if (form["grant_type"] == "urn:ietf:params:oauth:grant-type:device_code")
            {
                if (form["device_code"] != _deviceCode)
                    (error, description) = ("bad_verification_code", "AADSTS50126: The device code is not known.");
                else if (_declined)
                    (error, description) = ("authorization_declined", "AADSTS70018: The user declined the sign-in.");
                else if (!_approved)
                    (error, description) = ("authorization_pending", "AADSTS70016: The user has not signed in yet.");
                else
                    _deviceCode = null;
            }
            else if (form["grant_type"] == "refresh_token")
            {
                LastScope = form["scope"];
                // Microsoft hands out a new refresh token with every use. Here the old one stops at once,
                // so a client that doesn't keep the new one is found out.
                if (!_refreshTokens.Remove(form["refresh_token"].ToString()))
                    (error, description) = ("invalid_grant", "AADSTS70000: The refresh token has expired or was revoked.");
            }
            else
                (error, description) = ("unsupported_grant_type", "AADSTS70003: The grant type is not supported.");

            if (error is not null)
            {
                context.Response.StatusCode = 400;
                context.Items["error"] = new { error, error_description = description };
                access = refresh = "";
            }
            else
            {
                access = $"access-{++_number}";
                refresh = $"refresh-{++_number}";
                _accessTokens.Add(access);
                _refreshTokens.Add(refresh);
            }
        }
        if (context.Items["error"] is { } body)
            await context.Response.WriteAsJsonAsync(body);
        else
            await context.Response.WriteAsJsonAsync(new { token_type = "Bearer", scope = LastScope, expires_in = TokenLifetime, access_token = access, refresh_token = refresh });
    }

    private async Task DriveAsync(HttpContext context, string rest)
    {
        var header = context.Request.Headers.Authorization.ToString();
        bool allowed;
        lock (_lock)
            allowed = header.StartsWith("Bearer ") && _accessTokens.Contains(header["Bearer ".Length..]);
        if (!allowed)
        {
            await ErrorAsync(context, 401, "InvalidAuthenticationToken", "Access token has expired or is not yet valid.");
            return;
        }

        // The root itself is "/children". Anything below it is ":/folder/file:/action".
        string item, action;
        if (rest.StartsWith(":/") && rest.LastIndexOf(":/") is var split and > 0)
            (item, action) = (rest[2..split], rest[(split + 2)..]);
        else
            (item, action) = ("", rest.TrimStart('/'));

        switch (context.Request.Method, action)
        {
            case ("GET", "children"):
                await ListAsync(context, item);
                break;
            case ("GET", "content"):
                if (!Files.ContainsKey(item))
                {
                    await ErrorAsync(context, 404, "itemNotFound", "The resource could not be found.");
                    break;
                }
                string ticket;
                lock (_lock)
                    _tickets[ticket = $"ticket-{++_number}"] = item;
                context.Response.StatusCode = 302;
                context.Response.Headers.Location = $"{Url}/download/{ticket}";
                break;
            case ("PUT", "content"):
                using (var body = new MemoryStream())
                {
                    await context.Request.Body.CopyToAsync(body);
                    Files[item] = body.ToArray();
                }
                context.Response.StatusCode = 201;
                await context.Response.WriteAsJsonAsync(new { name = Path.GetFileName(item), size = Files[item].Length });
                break;
            case ("POST", "createUploadSession"):
                var options = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body);
                if (Files.ContainsKey(item) && options.GetProperty("item").GetProperty("@microsoft.graph.conflictBehavior").GetString() != "replace")
                {
                    await ErrorAsync(context, 409, "nameAlreadyExists", "An item with the same name already exists.");
                    break;
                }
                string id;
                lock (_lock)
                    _uploads[id = $"session-{++_number}"] = new Upload(item, -1);
                await context.Response.WriteAsJsonAsync(new { uploadUrl = $"{Url}/upload/{id}", expirationDateTime = DateTime.UtcNow.AddDays(1), nextExpectedRanges = new[] { "0-" } });
                break;
            default:
                await ErrorAsync(context, 400, "invalidRequest", "The stand-in doesn't know this request.");
                break;
        }
    }

    private async Task ListAsync(HttpContext context, string folder)
    {
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var below = Files.Keys.Concat(EmptyFolders.Keys.Select(f => f + "/")).Where(p => p.StartsWith(prefix)).Select(p => p[prefix.Length..]).ToList();
        if (below.Count == 0 && folder.Length > 0 && !EmptyFolders.ContainsKey(folder))
        {
            await ErrorAsync(context, 404, "itemNotFound", "The resource could not be found.");
            return;
        }
        var entries = new List<object>();
        foreach (var name in below.Where(p => p.Length > 0).Select(p => p.Split('/')[0]).Distinct().Order(StringComparer.Ordinal))
        {
            if (Files.TryGetValue(prefix + name, out var content))
                entries.Add(new { name, size = (long)content.Length, file = new { mimeType = "application/octet-stream" } });
            else
                entries.Add(new { name, size = Files.Where(f => f.Key.StartsWith(prefix + name + "/")).Sum(f => (long)f.Value.Length), folder = new { childCount = 1 } });
        }
        var skip = int.TryParse(context.Request.Query["$skiptoken"], out var from) ? from : 0;
        var page = new Dictionary<string, object> { ["value"] = entries.Skip(skip).Take(PageSize) };
        if (skip + PageSize < entries.Count)
        {
            var escaped = string.Join('/', folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
            var root = escaped.Length == 0 ? "root/children" : $"root:/{escaped}:/children";
            page["@odata.nextLink"] = $"{GraphUrl}/me/drive/{root}?$skiptoken={skip + PageSize}";
        }
        await context.Response.WriteAsJsonAsync(page);
    }

    private async Task DownloadAsync(HttpContext context, string ticket)
    {
        string? path;
        lock (_lock)
            _tickets.TryGetValue(ticket, out path);
        if (context.Request.Headers.ContainsKey("Authorization"))
        {
            // As the real content host does when it gets the Graph token along with a pre-signed address.
            context.Response.StatusCode = 401;
            return;
        }
        if (path is null || !Files.TryGetValue(path, out var content))
        {
            context.Response.StatusCode = 404;
            return;
        }
        Sent.Enqueue(path);
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = content.Length;
        await context.Response.Body.WriteAsync(content);
    }

    private async Task UploadPartAsync(HttpContext context, string id)
    {
        if (context.Request.Headers.ContainsKey("Authorization"))
        {
            context.Response.StatusCode = 401;
            return;
        }
        Upload? upload;
        lock (_lock)
            _uploads.TryGetValue(id, out upload);
        if (upload is null)
        {
            await ErrorAsync(context, 404, "itemNotFound", "The upload session was not found.");
            return;
        }
        if (context.Request.Method == "GET")
        {
            await context.Response.WriteAsJsonAsync(new { expirationDateTime = DateTime.UtcNow.AddDays(1), nextExpectedRanges = new[] { $"{upload.Received.Length}-" } });
            return;
        }

        // "bytes 0-327679/1000000"
        var range = context.Request.Headers.ContentRange.ToString();
        var numbers = range.Replace("bytes ", "").Split('-', '/').Select(long.Parse).ToArray();
        var (first, last, total) = (numbers[0], numbers[1], numbers[2]);
        using var part = new MemoryStream();
        await context.Request.Body.CopyToAsync(part);
        if (part.Length != last - first + 1)
        {
            await ErrorAsync(context, 400, "invalidRequest", "The part is not as long as its range says.");
            return;
        }
        if (first != upload.Received.Length)
        {
            await ErrorAsync(context, 416, "invalidRange", "The uploaded fragment overlaps with data that has already been received.");
            return;
        }
        if (last + 1 < total && part.Length % PartUnit != 0)
        {
            await ErrorAsync(context, 400, "invalidRequest", "The fragment size is not a multiple of 320 KiB.");
            return;
        }
        part.Position = 0;
        part.CopyTo(upload.Received);
        if (upload.Received.Length < total)
        {
            context.Response.StatusCode = 202;
            await context.Response.WriteAsJsonAsync(new { expirationDateTime = DateTime.UtcNow.AddDays(1), nextExpectedRanges = new[] { $"{upload.Received.Length}-" } });
            return;
        }
        Files[upload.Path] = upload.Received.ToArray();
        lock (_lock)
            _uploads.Remove(id);
        context.Response.StatusCode = 201;
        await context.Response.WriteAsJsonAsync(new { name = Path.GetFileName(upload.Path), size = total });
    }

    private static Task SignInErrorAsync(HttpContext context, string error, string description)
    {
        context.Response.StatusCode = 400;
        return context.Response.WriteAsJsonAsync(new { error, error_description = description });
    }

    private static Task ErrorAsync(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = new { code, message } });
    }
}
