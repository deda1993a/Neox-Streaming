using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Neox.Server.Data;
using Neox.Tests.Support;
using Npgsql;

namespace Neox.Tests;

/// <summary>What the server says when it can't open its database at its start.</summary>
public sealed class DatabaseHelpTests : IDisposable
{
    private const string AsItComes = "Host=localhost;Database=neox;Username=neox";
    private const string NoPassword = "No password has been provided but the backend requires one (in SASL/SCRAM-SHA-256)";
    private static readonly string Script = OperatingSystem.IsWindows() ? "start-server.bat" : "start-server.sh";

    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"neox-help-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>The setting in the settings file beside the program, which is where the server has it as it comes.</summary>
    private IConfiguration InFile(string setting)
    {
        var file = Path.Combine(_folder, "appsettings.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { ConnectionStrings = new { Neox = setting } }));
        return new ConfigurationBuilder().AddJsonFile(file).Build();
    }

    private static IConfiguration OnCommandLine(string setting) => new ConfigurationBuilder().AddCommandLine([$"--{DatabaseHelp.Key}={setting}"]).Build();

    private static PostgresException Refusal(string state, string message) => new(message, "FATAL", "FATAL", state);

    [Fact]
    public void A_settings_file_without_a_password_is_named_with_what_to_add()
    {
        var help = DatabaseHelp.Explain(new NpgsqlException(NoPassword), InFile(AsItComes), _folder);

        Assert.NotNull(help);
        Assert.StartsWith("The server could not open its database, so it stops.", help);
        Assert.Contains($"What went wrong: {NoPassword}", help);
        Assert.Contains("The setting has no password. Add ;Password=... to it, with the password of the PostgreSQL user \"neox\".", help);
        Assert.Contains("The setting in use: Host=localhost; Port=5432; Database=neox; Username=neox; no password.", help);
        Assert.Contains($"The setting comes from the file {Path.Combine(_folder, "appsettings.json")}: the line \"Neox\" under \"ConnectionStrings\".", help);
        Assert.Contains("The environment variable ConnectionStrings__Neox takes the place of that line when it is set.", help);
        Assert.DoesNotContain(Script, help);
    }

    [Fact]
    public void In_a_package_the_start_script_is_the_place_for_the_password()
    {
        File.WriteAllText(Path.Combine(_folder, Script), "");

        var alone = DatabaseHelp.Explain(new NpgsqlException(NoPassword), InFile(AsItComes), _folder);
        Assert.Contains($"{Script} in the folder of the program sets the environment variable ConnectionStrings__Neox", alone);
        Assert.Contains("put the password there and start the server with that file.", alone);

        // The start script was used, and the password in it is not the one of the database user.
        const string name = "NEOXHELPTEST_ConnectionStrings__Neox";
        Environment.SetEnvironmentVariable(name, AsItComes + ";Password=choose-a-password");
        try
        {
            var variables = new ConfigurationBuilder().AddEnvironmentVariables("NEOXHELPTEST_").Build();
            var started = DatabaseHelp.Explain(Refusal("28P01", "password authentication failed for user \"neox\""), variables, _folder);
            Assert.Contains("PostgreSQL did not let the user \"neox\" in. Check Username and Password in the setting", started);
            Assert.Contains("Username=neox; a password.", started);
            Assert.Contains($"The setting comes from the environment variable ConnectionStrings__Neox. {Script} sets it: change the line there.", started);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void A_user_without_a_database_of_its_own_gets_the_command_that_makes_one()
    {
        foreach (var message in new[] { "permission denied to create database", "permission denied for schema public" })
        {
            // The server's own database commands wrap what PostgreSQL answered.
            var error = new InvalidOperationException("The tables could not be made.", new PostgresException(message, "ERROR", "ERROR", "42501"));
            var help = DatabaseHelp.Explain(error, OnCommandLine(AsItComes + ";Password=some-password"), _folder);

            Assert.Contains($"What went wrong: {message}", help);
            Assert.Contains("create database neox owner neox;", help);
            Assert.Contains("alter database neox owner to neox;", help);
            Assert.Contains("The setting comes from the command line: --ConnectionStrings:Neox=...", help);
        }
    }

    [Fact]
    public async Task A_port_where_nothing_listens_is_told_as_a_PostgreSQL_that_was_not_reached()
    {
        const string setting = "Host=127.0.0.1;Port=1;Database=neox;Username=neox;Password=some-password;Timeout=10";
        await using var connection = new NpgsqlConnection(setting);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => connection.OpenAsync());

        var help = DatabaseHelp.Explain(error, OnCommandLine(setting), _folder);

        Assert.Contains("The server did not reach PostgreSQL at 127.0.0.1, port 1. Check that it is installed and running", help);
        Assert.IsType<SocketException>(error.InnerException);
        Assert.Contains(error.InnerException.Message, help);
    }

    [DatabaseFact]
    public async Task What_PostgreSQL_really_answers_to_a_missing_and_to_a_wrong_password_is_understood()
    {
        var server = new NpgsqlConnectionStringBuilder(TestDatabase.Server) { Database = "postgres", Pooling = false };
        // An empty file of passwords, so that none of this computer's own gets used.
        var passwords = Path.Combine(_folder, "passwords");
        File.WriteAllText(passwords, "");
        foreach (var (password, advice) in new[] { (null, "The setting has no password."), ("not-the-password", $"PostgreSQL did not let the user \"{server.Username}\" in.") })
        {
            var setting = new NpgsqlConnectionStringBuilder(server.ConnectionString) { Password = password, Passfile = passwords }.ConnectionString;
            await using var connection = new NpgsqlConnection(setting);
            Exception error;
            try
            {
                await connection.OpenAsync();
                return; // This PostgreSQL lets local users in without a password, so it has nothing to answer.
            }
            catch (NpgsqlException refused)
            {
                error = refused;
            }

            Assert.Contains(advice, DatabaseHelp.Explain(error, OnCommandLine(setting), _folder));
        }
    }

    [Fact]
    public void The_password_of_the_setting_is_never_part_of_the_text()
    {
        const string password = "Very-Secret-1";
        (string Setting, Exception Error)[] cases =
        [
            ($"{AsItComes};Password={password}", Refusal("28P01", "password authentication failed for user \"neox\"")),
            ($"{AsItComes};Password={password}", new NpgsqlException("Failed to connect to 127.0.0.1:5432", new SocketException())),
            ($"{AsItComes};Pasword={password}", new InvalidOperationException("Not reached.")),
            ($"{AsItComes};Password=\"{password}", new InvalidOperationException("Not reached.")),
            ($"{password}", new InvalidOperationException("Not reached.")),
        ];
        foreach (var (setting, error) in cases)
        {
            var help = DatabaseHelp.Explain(error, OnCommandLine(setting), _folder);

            Assert.NotNull(help);
            Assert.DoesNotContain(password, help);
        }
    }

    [Fact]
    public void A_setting_that_is_empty_or_cannot_be_read_is_told_with_an_example()
    {
        var anyError = new InvalidOperationException("Not reached.");

        var empty = DatabaseHelp.Explain(anyError, InFile(""), _folder);
        Assert.StartsWith("The setting for the server's database is empty, so the server stops.", empty);
        Assert.Contains("It has to look like this: Host=localhost;Database=neox;Username=neox;Password=...", empty);
        Assert.Contains(Path.Combine(_folder, "appsettings.json"), empty);

        var missing = DatabaseHelp.Explain(anyError, new ConfigurationBuilder().Build(), _folder);
        Assert.Contains("Set it as the environment variable ConnectionStrings__Neox or as the line \"Neox\" under \"ConnectionStrings\" in appsettings.json.", missing);

        var misspelt = DatabaseHelp.Explain(anyError, InFile("Host=localhost;Databse=neox"), _folder);
        Assert.StartsWith("The server can't read the setting for its database, so it stops.", misspelt);
        Assert.Contains("databse", misspelt);
    }

    [Fact]
    public void Errors_that_are_not_about_getting_into_the_database_are_left_as_they_are()
    {
        var settings = InFile(AsItComes + ";Password=some-password");

        Assert.Null(DatabaseHelp.Explain(new InvalidOperationException("Something else."), settings, _folder));
        Assert.Null(DatabaseHelp.Explain(new PostgresException("relation \"Users\" already exists", "ERROR", "ERROR", "42P07"), settings, _folder));
    }
}
