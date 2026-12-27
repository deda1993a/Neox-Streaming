using System.Net;
using Neox.Chunker.Core;
using Neox.Shared;
using Neox.Tests.Support;

namespace Neox.Tests;

/// <summary>A token store that only lives as long as the test.</summary>
public sealed class MemoryTokenStore : ITokenStore
{
    public string? Token { get; set; }
    public int Saves { get; private set; }

    public Task<string?> LoadAsync(CancellationToken ct) => Task.FromResult(Token);

    public Task SaveAsync(string? refreshToken, CancellationToken ct)
    {
        Token = refreshToken;
        Saves++;
        return Task.CompletedTask;
    }
}

/// <summary>Sets up the OneDrive code against the stand-in for Microsoft.</summary>
public abstract class OneDriveTestBase : IAsyncLifetime
{
    protected FakeMicrosoft Microsoft { get; private set; } = null!;
    protected MemoryTokenStore Store { get; } = new();
    protected HttpClient Http { get; } = new(OneDriveClient.CreateHandler());
    protected string ClientId { get; set; } = FakeMicrosoft.ClientId;
    protected string Tenant { get; set; } = "common";

    protected OneDriveOptions Options => new() { ClientId = ClientId, Tenant = Tenant, Authority = Microsoft.Authority, GraphUrl = Microsoft.GraphUrl };

    protected OneDriveAuth Auth(string scope = OneDriveAuth.ReadScope) => new(Http, () => Options, Store, scope);

    /// <summary>A client that is signed in, with short waits and small parts so that tests stay quick.</summary>
    protected OneDriveClient SignedInClient(string scope = OneDriveAuth.WriteScope)
    {
        Store.Token = Microsoft.IssueRefreshToken();
        return new OneDriveClient(Http, () => Options, Auth(scope))
        {
            RetryPause = TimeSpan.FromMilliseconds(20),
            SimpleUploadLimit = 100_000,
            UploadPartSize = 320 * 1024,
        };
    }

    protected static byte[] Bytes(int count, int seed = 1)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public async Task InitializeAsync() => Microsoft = await FakeMicrosoft.StartAsync();

    public virtual async Task DisposeAsync()
    {
        Http.Dispose();
        await Microsoft.DisposeAsync();
    }
}

public class OneDriveSignInTests : OneDriveTestBase
{
    [Fact]
    public async Task Sign_in_waits_for_the_person_and_then_keeps_the_refresh_token()
    {
        var auth = Auth();
        Assert.False(await auth.IsSignedInAsync());

        var code = await auth.StartSignInAsync();
        Assert.Equal("ABCD2345", code.UserCode);
        Assert.Equal("https://microsoft.com/devicelogin", code.VerificationUri);
        Assert.Equal("Files.Read offline_access", Microsoft.LastScope);

        var waiting = auth.CompleteSignInAsync(code);
        await Task.Delay(1500);
        Assert.False(waiting.IsCompleted); // Microsoft still answers that nobody has entered the code.
        Assert.Null(Store.Token);

        Microsoft.Approve();
        await waiting;
        Assert.StartsWith("refresh-", Store.Token);
        Assert.True(await auth.IsSignedInAsync());

        // The access token from the sign-in is used: no further request to Microsoft.
        var asked = Microsoft.Count("POST", "/token");
        Assert.StartsWith("access-", await auth.GetAccessTokenAsync(false, default));
        Assert.Equal(asked, Microsoft.Count("POST", "/token"));
    }

    [Fact]
    public async Task Sign_in_reports_that_the_person_said_no()
    {
        var auth = Auth();
        var code = await auth.StartSignInAsync();
        Microsoft.Decline();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => auth.CompleteSignInAsync(code));
        Assert.Contains("declined", error.Message);
        Assert.Null(Store.Token);
    }

    [Fact]
    public async Task Sign_in_needs_a_client_id_and_passes_on_what_Microsoft_says_about_a_wrong_one()
    {
        ClientId = " ";
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => Auth().StartSignInAsync());
        Assert.Contains("client id", missing.Message);
        Assert.Empty(Microsoft.Requests);

        ClientId = "not-registered";
        var wrong = await Assert.ThrowsAsync<InvalidOperationException>(() => Auth().StartSignInAsync());
        Assert.Contains("AADSTS700016", wrong.Message);
    }

    [Fact]
    public async Task An_app_for_one_organization_signs_in_at_the_address_of_that_organization()
    {
        const string directory = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
        Microsoft.OnlyDirectory = directory;

        // At the address for any organization Microsoft refuses such an app. Its words don't say what to change.
        Tenant = "organizations";
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Auth().StartSignInAsync());
        Assert.StartsWith("The app registration is for one organization only. Choose the account type \"My organization only\" and enter the Directory (tenant) ID", refused.Message);
        Assert.Contains("Microsoft's answer: AADSTS50059: No tenant-identifying information found", refused.Message);

        Tenant = directory;
        var auth = Auth();
        var code = await auth.StartSignInAsync();
        Microsoft.Approve();
        await auth.CompleteSignInAsync(code);

        Assert.NotNull(Store.Token);
        Assert.Equal(1, Microsoft.Count("POST", $"/{directory}/oauth2/v2.0/devicecode"));
        Assert.True(Microsoft.Count("POST", $"/{directory}/oauth2/v2.0/token") >= 1);
        // The later requests for a fresh access token go to the same address.
        Microsoft.ExpireAccessTokens();
        await Auth().GetAccessTokenAsync(forceRefresh: true, default);
        Assert.Equal(0, Microsoft.Count("POST", "/common/oauth2/v2.0/token"));
    }

    [Fact]
    public async Task The_one_organization_setting_needs_an_ID_before_anything_is_asked_of_Microsoft()
    {
        foreach (var entered in new[] { "", "  ", "https://login.microsoftonline.com/common", "an id with spaces" })
        {
            Tenant = entered;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Auth().StartSignInAsync());
            Assert.StartsWith("Enter the Directory (tenant) ID of your Microsoft app registration first.", error.Message);
        }
        Assert.Empty(Microsoft.Requests);
    }

    [Theory]
    [InlineData("common", "common")]
    [InlineData(" Organizations ", "organizations")]
    [InlineData("0A1B2C3D-4E5F-4A6B-8C7D-9E0F1A2B3C4D", "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d")]
    [InlineData("contoso.onmicrosoft.com", "contoso.onmicrosoft.com")]
    [InlineData("", null)]
    [InlineData("two words", null)]
    [InlineData("contoso.com/evil", null)]
    [InlineData("id?x=1", null)]
    public void What_is_entered_for_the_accounts_becomes_a_part_of_Microsofts_address_or_nothing(string entered, string? expected) =>
        Assert.Equal(expected, OneDriveOptions.ReadTenant(entered));

    [Fact]
    public void Advice_comes_before_the_answers_that_a_new_app_registration_usually_gets()
    {
        Assert.StartsWith("Set \"Allow public client flows\" to Yes in the app registration",
            OneDriveAuth.WithAdvice("AADSTS7000218: The request body must contain the following parameter: 'client_assertion' or 'client_secret'."));
        Assert.StartsWith("The app registration is for one organization only.",
            OneDriveAuth.WithAdvice("AADSTS50194: Application 'x'(neox) is not configured as a multi-tenant application."));
        Assert.StartsWith("Microsoft does not know this client id",
            OneDriveAuth.WithAdvice("AADSTS700016: Application with identifier 'x' was not found in the directory 'y'."));

        // Anything else stays as Microsoft said it.
        const string declined = "AADSTS70018: The user declined the sign-in.";
        Assert.Equal(declined, OneDriveAuth.WithAdvice(declined));
    }

    [Fact]
    public async Task Without_a_sign_in_nothing_is_asked_of_Microsoft()
    {
        await Assert.ThrowsAsync<OneDriveSignInRequiredException>(() => Auth().GetAccessTokenAsync(false, default));
        Assert.Empty(Microsoft.Requests);
    }

    [Fact]
    public async Task The_access_token_is_reused_and_every_new_refresh_token_is_kept()
    {
        var first = Store.Token = Microsoft.IssueRefreshToken();
        var auth = Auth(OneDriveAuth.WriteScope);

        var token = await auth.GetAccessTokenAsync(false, default);
        Assert.Equal("Files.ReadWrite offline_access", Microsoft.LastScope);
        Assert.NotEqual(first, Store.Token); // Microsoft replaced the refresh token, and the new one was kept.
        Assert.Equal(token, await auth.GetAccessTokenAsync(false, default));
        Assert.Equal(1, Microsoft.Count("POST", "/token"));

        // A forced refresh works with the replaced token. The stand-in refuses the old one.
        var second = await auth.GetAccessTokenAsync(true, default);
        Assert.NotEqual(token, second);
        Assert.Equal(2, Microsoft.Count("POST", "/token"));
        Assert.Equal(2, Store.Saves); // One for each answer from Microsoft.
    }

    [Fact]
    public async Task An_access_token_near_its_end_is_replaced()
    {
        Microsoft.TokenLifetime = 100; // Less than the two minutes of reserve, so it counts as used up at once.
        Store.Token = Microsoft.IssueRefreshToken();
        var auth = Auth();
        var first = await auth.GetAccessTokenAsync(false, default);
        var second = await auth.GetAccessTokenAsync(false, default);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task A_sign_in_that_Microsoft_withdrew_asks_to_connect_again()
    {
        Store.Token = Microsoft.IssueRefreshToken();
        Microsoft.RevokeRefreshTokens();
        var error = await Assert.ThrowsAsync<OneDriveSignInRequiredException>(() => Auth().GetAccessTokenAsync(false, default));
        Assert.Contains("Connect it again", error.Message);
    }

    [Fact]
    public async Task Signing_out_forgets_the_tokens()
    {
        Store.Token = Microsoft.IssueRefreshToken();
        var auth = Auth();
        await auth.GetAccessTokenAsync(false, default);
        await auth.SignOutAsync();
        Assert.Null(Store.Token);
        Assert.False(await auth.IsSignedInAsync());
        await Assert.ThrowsAsync<OneDriveSignInRequiredException>(() => auth.GetAccessTokenAsync(false, default));
    }

    [Fact]
    public async Task A_failing_sign_in_service_is_an_error_and_not_a_lost_sign_in()
    {
        var token = Store.Token = Microsoft.IssueRefreshToken();
        Microsoft.FailNext(r => r.Path.EndsWith("/token"), 503);
        await Assert.ThrowsAsync<HttpRequestException>(() => Auth().GetAccessTokenAsync(false, default));
        Assert.Equal(token, Store.Token);
    }
}

public class OneDriveClientTests : OneDriveTestBase
{
    [Fact]
    public async Task Lists_a_folder_over_several_pages()
    {
        Microsoft.PageSize = 2;
        Microsoft.Files["Neox/My Show S01E01/manifest.json"] = Bytes(10);
        Microsoft.Files["Neox/My Show S01E02/manifest.json"] = Bytes(20);
        Microsoft.Files["Neox/Film (2020)/manifest.json"] = Bytes(30);
        Microsoft.Files["Neox/notes.txt"] = Bytes(7);
        Microsoft.EmptyFolders["Neox/Empty"] = true;

        var entries = await SignedInClient().ListAsync("Neox");
        Assert.NotNull(entries);
        Assert.Equal(["Empty", "Film (2020)", "My Show S01E01", "My Show S01E02", "notes.txt"], entries.Select(e => e.Name));
        Assert.Equal([true, true, true, true, false], entries.Select(e => e.IsFolder));
        Assert.Equal(7, entries.Single(e => e.Name == "notes.txt").Size);
        Assert.Equal(3, Microsoft.Count("GET", ":/children")); // Five entries, two a page.

        Assert.Equal(["manifest.json"], (await SignedInClient().ListAsync("/Neox/Film (2020)/"))!.Select(e => e.Name));
        Assert.Equal(["Neox"], (await SignedInClient().ListAsync(""))!.Select(e => e.Name));
    }

    [Fact]
    public async Task A_folder_that_is_not_there_lists_as_null()
    {
        Assert.Null(await SignedInClient().ListAsync("Nowhere"));
    }

    [Fact]
    public async Task Downloads_through_the_address_that_OneDrive_hands_out_without_sending_the_token_there()
    {
        var content = Bytes(300_000);
        Microsoft.Files["Neox/Film (2020)/v/0001.m4s"] = content;

        using var response = await SignedInClient().DownloadAsync("Neox/Film (2020)/v/0001.m4s");
        Assert.Equal(content, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(content.Length, response.Content.Headers.ContentLength);

        var download = Assert.Single(Microsoft.Requests, r => r.Path.StartsWith("/download/"));
        Assert.False(download.HadToken); // The stand-in, like OneDrive, would have answered 401.
        Assert.True(Microsoft.Requests.Single(r => r.Path.EndsWith(":/content")).HadToken);
    }

    [Fact]
    public async Task Names_with_spaces_and_signs_reach_OneDrive_intact()
    {
        var name = "Neox/Tom & Jerry #2 (100% új)/á é ő+ű.vtt";
        Microsoft.Files[name] = Bytes(50);
        var client = SignedInClient();
        using var response = await client.DownloadAsync(name);
        Assert.Equal(50, (await response.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(["á é ő+ű.vtt"], (await client.ListAsync("Neox/Tom & Jerry #2 (100% új)"))!.Select(e => e.Name));
    }

    [Fact]
    public async Task A_file_that_is_not_there_is_reported_as_missing()
    {
        var error = await Assert.ThrowsAsync<FileNotFoundException>(() => SignedInClient().DownloadAsync("Neox/none.m4s"));
        Assert.Contains("Neox/none.m4s", error.Message);
    }

    [Fact]
    public async Task An_access_token_that_ran_out_is_replaced_and_the_request_sent_again()
    {
        Microsoft.Files["Neox/a.m4s"] = Bytes(100);
        var client = SignedInClient();
        (await client.DownloadAsync("Neox/a.m4s")).Dispose();

        Microsoft.ExpireAccessTokens();
        using var response = await client.DownloadAsync("Neox/a.m4s");
        Assert.Equal(100, (await response.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(2, Microsoft.Count("POST", "/token"));
        Assert.Equal(3, Microsoft.Count("GET", ":/content")); // One, then one refused and one with the new token.
    }

    [Fact]
    public async Task A_busy_service_is_asked_again_after_the_wait_it_names()
    {
        Microsoft.Files["Neox/a.m4s"] = Bytes(100);
        var client = SignedInClient();
        Microsoft.FailNext(r => r.Path.EndsWith(":/content"), 429, retryAfter: 1);
        Microsoft.FailNext(r => r.Path.StartsWith("/download/"), 503);

        var started = DateTime.UtcNow;
        using var response = await client.DownloadAsync("Neox/a.m4s");
        Assert.Equal(100, (await response.Content.ReadAsByteArrayAsync()).Length);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(0.9), "The client did not wait the second that the service asked for.");
        // After the failed download a fresh address was asked for, because the old one may have run out.
        Assert.Equal(3, Microsoft.Count("GET", ":/content"));
        Assert.Equal(2, Microsoft.Downloads);
    }

    [Fact]
    public async Task A_service_that_stays_down_ends_in_an_error_that_names_the_answer()
    {
        Microsoft.Files["Neox/a.m4s"] = Bytes(100);
        var client = SignedInClient();
        Microsoft.FailNext(r => r.Path.EndsWith(":/children"), 503, times: 100);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.ListAsync("Neox"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Contains("OneDrive answered 503: The service is busy.", error.Message);
        Assert.Equal(5, Microsoft.Count("GET", ":/children"));
    }

    [Fact]
    public async Task A_small_file_goes_up_in_one_request()
    {
        var file = TempFile(Bytes(60_000));
        await SignedInClient().UploadAsync(file, "Neox/Film (2020)/a1/0001.m4s");
        Assert.Equal(File.ReadAllBytes(file), Microsoft.Files["Neox/Film (2020)/a1/0001.m4s"]);
        Assert.Equal(1, Microsoft.Count("PUT", ":/content"));
        Assert.Equal(0, Microsoft.Count("POST", "createUploadSession"));
    }

    [Fact]
    public async Task An_upload_replaces_the_file_that_was_there()
    {
        Microsoft.Files["Neox/manifest.json"] = Bytes(10);
        var small = TempFile(Bytes(500, 2));
        await SignedInClient().UploadAsync(small, "Neox/manifest.json");
        Assert.Equal(File.ReadAllBytes(small), Microsoft.Files["Neox/manifest.json"]);

        var large = TempFile(Bytes(700_000, 3));
        await SignedInClient().UploadAsync(large, "Neox/manifest.json");
        Assert.Equal(File.ReadAllBytes(large), Microsoft.Files["Neox/manifest.json"]);
    }

    [Fact]
    public async Task A_large_file_goes_up_in_parts_of_the_size_that_OneDrive_wants_without_the_token()
    {
        var content = Bytes(1_000_000);
        var file = TempFile(content);
        await SignedInClient().UploadAsync(file, "Neox/Film (2020)/v/0001.m4s");

        Assert.Equal(content, Microsoft.Files["Neox/Film (2020)/v/0001.m4s"]);
        var parts = Microsoft.Requests.Where(r => r.Method == "PUT" && r.Path.StartsWith("/upload/")).ToList();
        Assert.Equal(4, parts.Count); // Three parts of 320 KiB and the rest. The stand-in refuses other sizes.
        Assert.All(parts, part => Assert.False(part.HadToken));
        Assert.Equal(0, Microsoft.Count("PUT", ":/content"));
    }

    [Fact]
    public async Task A_part_that_fails_is_sent_again()
    {
        var content = Bytes(1_000_000);
        var client = SignedInClient();
        var seen = 0;
        Microsoft.FailNext(r => r.Path.StartsWith("/upload/") && ++seen == 2, 503);
        await client.UploadAsync(TempFile(content), "Neox/big.m4s");
        Assert.Equal(content, Microsoft.Files["Neox/big.m4s"]);
        Assert.Equal(5, Microsoft.Count("PUT", "/upload/"));
    }

    [Fact]
    public async Task A_part_whose_answer_got_lost_is_not_sent_twice_into_the_file()
    {
        var content = Bytes(1_000_000);
        var client = SignedInClient();
        var seen = 0;
        Microsoft.LoseAnswer(r => r.Path.StartsWith("/upload/") && ++seen == 2);
        await client.UploadAsync(TempFile(content), "Neox/big.m4s");
        // OneDrive had the part and refused the repeat. The client asked where to go on.
        Assert.Equal(content, Microsoft.Files["Neox/big.m4s"]);
        Assert.Equal(1, Microsoft.Count("GET", "/upload/"));
    }

    [Fact]
    public async Task An_upload_that_OneDrive_forgot_starts_over()
    {
        var content = Bytes(1_000_000);
        var client = SignedInClient();
        var seen = 0;
        Microsoft.BeforeRequest = request =>
        {
            if (request.Path.StartsWith("/upload/") && ++seen == 3)
                Microsoft.ForgetUploads();
        };
        await client.UploadAsync(TempFile(content), "Neox/big.m4s");
        Assert.Equal(content, Microsoft.Files["Neox/big.m4s"]);
        Assert.Equal(2, Microsoft.Count("POST", "createUploadSession"));
    }

    private readonly List<string> _temp = [];

    private string TempFile(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"neox-test-{Guid.NewGuid():N}");
        File.WriteAllBytes(path, content);
        _temp.Add(path);
        return path;
    }

    public override async Task DisposeAsync()
    {
        foreach (var path in _temp)
            File.Delete(path);
        await base.DisposeAsync();
    }
}

public class UploaderTests : OneDriveTestBase
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"neox-test-{Guid.NewGuid():N}", "My Show S01E01-1a2b3c4d");

    private void WriteTitle()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "v"));
        Directory.CreateDirectory(Path.Combine(_folder, "a1"));
        Directory.CreateDirectory(Path.Combine(_folder, "s"));
        File.WriteAllBytes(Path.Combine(_folder, "v", "init.mp4"), Bytes(800, 1));
        File.WriteAllBytes(Path.Combine(_folder, "v", "0001.m4s"), Bytes(90_000, 2));
        File.WriteAllBytes(Path.Combine(_folder, "v", "0002.m4s"), Bytes(400_000, 3)); // Over the limit set here, so it goes up in parts.
        File.WriteAllBytes(Path.Combine(_folder, "a1", "init.mp4"), Bytes(700, 4));
        File.WriteAllBytes(Path.Combine(_folder, "a1", "0001.m4s"), Bytes(9_000, 5));
        File.WriteAllBytes(Path.Combine(_folder, "s", "1.vtt"), Bytes(300, 6));
        File.WriteAllBytes(Path.Combine(_folder, "poster.jpg"), Bytes(5_000, 7));
        File.WriteAllBytes(Path.Combine(_folder, MediaManifest.FileName), Bytes(2_000, 8));
    }

    private static readonly string[] Names =
        ["v/init.mp4", "v/0001.m4s", "v/0002.m4s", "a1/init.mp4", "a1/0001.m4s", "s/1.vtt", "poster.jpg", MediaManifest.FileName];

    [Fact]
    public async Task Sends_every_file_of_a_title_and_the_manifest_last()
    {
        WriteTitle();
        var progress = new List<double>();
        await new Uploader(SignedInClient()).UploadAsync(_folder, "/Neox/", new Collect(progress));

        foreach (var name in Names)
            Assert.Equal(File.ReadAllBytes(Path.Combine(_folder, name)), Microsoft.Files[$"Neox/My Show S01E01-1a2b3c4d/{name}"]);
        Assert.Equal(Names.Length, Microsoft.Files.Count);

        // The server takes a folder as a title once it has a manifest, so that file must arrive after all others.
        var writes = Microsoft.Requests.Where(r => r.Method is "PUT" or "POST" && !r.Path.EndsWith("/token")).ToList();
        Assert.EndsWith("/manifest.json:/content", writes[^1].Path);
        Assert.Single(writes, w => w.Path.Contains("manifest.json"));
        Assert.Equal(1, progress[^1]);
        Assert.All(progress, p => Assert.InRange(p, 0, 1));
    }

    [Fact]
    public async Task A_second_run_only_sends_what_is_missing_or_differs()
    {
        WriteTitle();
        var remote = "Neox/My Show S01E01-1a2b3c4d";
        // A first run was cut off: two files are there, one of them only in part, and there is no manifest.
        Microsoft.Files[$"{remote}/v/init.mp4"] = File.ReadAllBytes(Path.Combine(_folder, "v", "init.mp4"));
        Microsoft.Files[$"{remote}/v/0001.m4s"] = Bytes(1_000, 9);
        Microsoft.Files[$"{remote}/poster.jpg"] = File.ReadAllBytes(Path.Combine(_folder, "poster.jpg"));

        await new Uploader(SignedInClient()).UploadAsync(_folder, "Neox");

        foreach (var name in Names)
            Assert.Equal(File.ReadAllBytes(Path.Combine(_folder, name)), Microsoft.Files[$"{remote}/{name}"]);
        Assert.Equal(0, Microsoft.Count("PUT", "/v/init.mp4:/content"));
        Assert.Equal(0, Microsoft.Count("PUT", "/poster.jpg:/content"));
        Assert.Equal(1, Microsoft.Count("PUT", "/v/0001.m4s:/content"));
    }

    [Fact]
    public async Task A_run_that_fails_leaves_no_manifest_behind()
    {
        WriteTitle();
        Microsoft.FailNext(r => r.Method == "PUT" && r.Path.Contains("/a1/0001.m4s"), 507, times: 100);
        await Assert.ThrowsAsync<HttpRequestException>(() => new Uploader(SignedInClient()).UploadAsync(_folder, "Neox"));
        Assert.DoesNotContain(Microsoft.Files.Keys, k => k.EndsWith(MediaManifest.FileName));
    }

    public override async Task DisposeAsync()
    {
        if (Directory.Exists(Path.GetDirectoryName(_folder)))
            Directory.Delete(Path.GetDirectoryName(_folder)!, recursive: true);
        await base.DisposeAsync();
    }

    private sealed class Collect(List<double> values) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (values)
                values.Add(value);
        }
    }
}
