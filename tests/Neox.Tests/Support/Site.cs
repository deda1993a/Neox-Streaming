using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Neox.Tests.Support;

/// <summary>
/// The whole server, started inside the test: its own empty database, its own data folder,
/// and the stand-in in place of Microsoft. Nothing in it is replaced except the clock, and that only on request.
/// </summary>
public class Site : IAsyncLifetime
{
    public const string AdminPassword = "first-admin-pass";

    private WebApplicationFactory<Program>? _app;

    public TestDatabase Database { get; } = new();
    public FakeMicrosoft Microsoft { get; private set; } = null!;
    public string DataFolder { get; } = Path.Combine(Path.GetTempPath(), $"neox-test-{Guid.NewGuid():N}");

    /// <summary>Set before the first use to run the server on a clock that the test moves.</summary>
    protected virtual TimeProvider? Clock => null;

    /// <summary>The password of the first user. With null the server makes one up and writes it into its log, as it does without the setting.</summary>
    protected virtual string? FirstPassword => AdminPassword;

    /// <summary>Set to read what the server writes into its log.</summary>
    protected virtual ILoggerProvider? Log => null;

    public WebApplicationFactory<Program> App => _app ?? throw new InvalidOperationException("The site needs PostgreSQL. Set NEOX_TEST_DB.");

    public T Service<T>() where T : notnull => App.Services.GetRequiredService<T>();

    public async Task InitializeAsync()
    {
        if (TestDatabase.Server is null)
            return;
        // The server makes the tables itself, as on its first start.
        await Database.CreateAsync(tables: false);
        Microsoft = await FakeMicrosoft.StartAsync();
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Neox", Database.ConnectionString);
            builder.UseSetting("DataFolder", DataFolder);
            if (FirstPassword is { } password)
                builder.UseSetting("Admin:Password", password);
            builder.UseSetting("OneDrive:Authority", Microsoft.Authority);
            builder.UseSetting("OneDrive:GraphUrl", Microsoft.GraphUrl);
            builder.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Warning);
                if (Log is { } log)
                    logging.AddProvider(log);
            });
            if (Clock is { } clock)
                builder.ConfigureServices(services => services.AddSingleton(clock));
        });
        _ = _app.Server;
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        if (Microsoft is not null)
            await Microsoft.DisposeAsync();
        await Database.DisposeAsync();
        if (Directory.Exists(DataFolder))
            Directory.Delete(DataFolder, recursive: true);
    }

    /// <summary>A browser of its own, with its own cookies. It doesn't follow redirects, so tests see them.</summary>
    public Browser NewBrowser() => new(App.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));

    /// <summary>A player outside the browser: no cookies at all.</summary>
    public HttpClient NewPlayer() => App.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

    /// <summary>Waits until something is the case, for the things that the server does in the background.</summary>
    public static async Task UntilAsync(Func<Task<bool>> done, string what, double seconds = 15)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!await done())
        {
            if (DateTime.UtcNow > end)
                Assert.Fail($"Waited {seconds} seconds for this in vain: {what}");
            await Task.Delay(50);
        }
    }
}

/// <summary>Uses the site as a person's browser does: it keeps cookies and sends the hidden field of every form.</summary>
public sealed partial class Browser(HttpClient http)
{
    public HttpClient Http => http;

    public async Task<HttpResponseMessage> LogInAsync(string name, string password) =>
        await PostAsync("/login", "/login", ("name", name), ("password", password));

    /// <summary>Presses "Log out", which every page has at the top.</summary>
    public async Task<HttpResponseMessage> LogOutAsync() => await PostAsync("/settings", "/logout");

    /// <summary>Opens a page, and sends a form of it with these fields.</summary>
    public async Task<HttpResponseMessage> PostAsync(string page, string action, params (string Name, string Value)[] fields)
    {
        var html = await http.GetStringAsync(page);
        var token = TokenField().Match(html);
        Assert.True(token.Success, $"The page {page} has no form to send.");
        var form = fields.Append(("__RequestVerificationToken", token.Groups[1].Value))
            .Select(f => KeyValuePair.Create(f.Item1, f.Item2));
        return await http.PostAsync(action, new FormUrlEncodedContent(form));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex TokenField();
}
