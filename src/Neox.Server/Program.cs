using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Neox.Server.Services;
using Neox.Server.Storage;
using Neox.Server.Streaming;
using Neox.Server.Tv;
using Neox.Shared;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // A published server has its pages and settings beside the program. It uses that folder
    // wherever it is started from: a shortcut, a scheduled task or a service start it elsewhere.
    ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null,
});
var dataFolder = Path.GetFullPath(builder.Configuration["DataFolder"] ?? "data", builder.Environment.ContentRootPath);
Directory.CreateDirectory(dataFolder);

var services = builder.Services;
services.AddDbContextFactory<NeoxDb>(options => options.UseNpgsql(builder.Configuration.GetConnectionString("Neox")));
services.AddDataProtection().SetApplicationName("Neox").PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataFolder, "keys")));
services.AddMemoryCache();
services.AddSingleton(TimeProvider.System);

services.AddSingleton<SettingsStore>();
services.AddSingleton<ITokenStore, DatabaseTokenStore>();
services.AddHttpClient(nameof(OneDriveClient), http => http.Timeout = TimeSpan.FromMinutes(10))
    .ConfigurePrimaryHttpMessageHandler(OneDriveClient.CreateHandler)
    .RemoveAllLoggers(); // Download addresses are signed and must not end up in a log.
services.AddSingleton(sp => new OneDriveAuth(DriveHttp(sp), DriveOptions(sp), sp.GetRequiredService<ITokenStore>(), OneDriveAuth.ReadScope));
services.AddSingleton(sp => new OneDriveClient(DriveHttp(sp), DriveOptions(sp), sp.GetRequiredService<OneDriveAuth>()));
services.AddSingleton<OneDriveConnector>();

services.AddSingleton<ActivityGate>();
services.AddSingleton<IChunkSource, ChunkSource>();
services.AddSingleton<DownloadLogWriter>();
services.AddSingleton<IDownloadLogger>(sp => sp.GetRequiredService<DownloadLogWriter>());
services.AddHostedService(sp => sp.GetRequiredService<DownloadLogWriter>());
services.AddSingleton(sp => new ChunkStore(
    sp.GetRequiredService<IChunkSource>(), sp.GetRequiredService<ActivityGate>(), sp.GetRequiredService<IDownloadLogger>(),
    sp.GetRequiredService<SettingsStore>().Get<CacheSettings>, sp.GetRequiredService<TimeProvider>(), Path.Combine(dataFolder, "chunks")));
services.AddSingleton<ReadAhead>();
services.AddHostedService<Housekeeper>();

services.AddSingleton<TvSchedule>();
services.AddSingleton(sp =>
{
    var settings = sp.GetRequiredService<SettingsStore>();
    return new LiveChannel(sp.GetRequiredService<TvSchedule>(), sp.GetRequiredService<Library>(), sp.GetRequiredService<TimeProvider>(),
        () => settings.Get<ChannelSettings>());
});
services.AddSingleton<StreamPieces>();
services.AddSingleton<Filler>();
services.AddSingleton<Cards>();
services.AddSingleton<StreamUse>();
services.AddSingleton<Library>();
services.AddSingleton<Logins>();
services.AddSingleton<Accounts>();
services.AddSingleton(sp => new Logo(sp.GetRequiredService<SettingsStore>(), dataFolder));

services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(cookie =>
{
    cookie.Cookie.Name = "neox";
    cookie.Cookie.SameSite = SameSiteMode.Strict;
    cookie.LoginPath = "/login";
    cookie.AccessDeniedPath = "/";
    cookie.ExpireTimeSpan = TimeSpan.FromDays(30);
    cookie.SlidingExpiration = true;
    cookie.Events.OnValidatePrincipal = context => context.HttpContext.RequestServices.GetRequiredService<Accounts>().ValidateAsync(context);
    cookie.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        else
            context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
});
services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy(Accounts.AdminRole, policy => policy.RequireRole(Accounts.AdminRole));
services.AddRazorPages(pages => pages.Conventions.AuthorizeFolder("/Admin", Accounts.AdminRole));
services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Ten tries at a password a minute from one address. The key of that limit must differ from the key
    // of everything else, also for a request that comes without an address.
    limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        HttpMethods.IsPost(context.Request.Method) && context.Request.Path.StartsWithSegments("/login")
            ? RateLimitPartition.GetFixedWindowLimiter($"login {context.Connection.RemoteIpAddress}",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) })
            : RateLimitPartition.GetNoLimiter(""));
});

var app = builder.Build();

try
{
    await using var db = await app.Services.GetRequiredService<IDbContextFactory<NeoxDb>>().CreateDbContextAsync();
    await db.Database.MigrateAsync();
}
catch (Exception error) when (DatabaseHelp.Explain(error, app.Configuration, AppContext.BaseDirectory) is { } help)
{
    // The usual trouble of a first start gets a message that says what to change and where, not a stack trace.
    app.Logger.LogCritical("{Help}", help);
    await app.DisposeAsync(); // The log writes its lines from a queue. This empties it before the program ends.
    Environment.ExitCode = 1;
    return;
}
await app.Services.GetRequiredService<Accounts>().CreateFirstAdminAsync(app.Configuration["Admin:Password"], app.Logger);
await app.Services.GetRequiredService<Logins>().LoadAsync();

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/error");
app.Use((context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.XFrameOptions = "SAMEORIGIN";
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; img-src 'self' data:; media-src 'self' blob:; worker-src 'self' blob:; frame-ancestors 'self'";
    return next(context);
});
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.Use((context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
        context.RequestServices.GetRequiredService<ActivityGate>().Touch(context.User.UserId());
    return next(context);
});
app.UseAuthorization();
app.MapRazorPages();
app.MapPlaybackApi();
app.MapStreamApi();
app.Run();

static HttpClient DriveHttp(IServiceProvider sp) => sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(OneDriveClient));

static Func<OneDriveOptions> DriveOptions(IServiceProvider sp) => () =>
{
    var storage = sp.GetRequiredService<SettingsStore>().Get<StorageSettings>();
    var defaults = new OneDriveOptions { ClientId = storage.ClientId, Tenant = storage.Tenant };
    var config = sp.GetRequiredService<IConfiguration>().GetSection("OneDrive"); // For national clouds and tests.
    return defaults with { Authority = config["Authority"] ?? defaults.Authority, GraphUrl = config["GraphUrl"] ?? defaults.GraphUrl };
};

/// <summary>The server's entry point, named so that tests can start the whole server inside themselves.</summary>
public partial class Program;
