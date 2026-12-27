using System.Net.Sockets;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Npgsql;

namespace Neox.Server.Data;

/// <summary>
/// Says in plain words why the server could not open its database when it started, and where the setting for it is.
/// This is the usual trouble of a first start: the settings file that comes with the server has no password in it.
/// </summary>
public static class DatabaseHelp
{
    public const string Key = "ConnectionStrings:Neox";
    public const string Variable = "ConnectionStrings__Neox";
    private const string Example = "Host=localhost;Database=neox;Username=neox;Password=...";

    /// <summary>
    /// The text for the log, or null when the error is not about reaching the database with this setting.
    /// The password of the setting is never part of it.
    /// </summary>
    /// <param name="programFolder">Where the program is. A ready-to-run package has its start script there.</param>
    public static string? Explain(Exception error, IConfiguration configuration, string programFolder)
    {
        var setting = configuration[Key];
        if (string.IsNullOrWhiteSpace(setting))
            return Lines("The setting for the server's database is empty, so the server stops.", $"It has to look like this: {Example}", Source(configuration, programFolder));

        NpgsqlConnectionStringBuilder parts;
        try
        {
            parts = new NpgsqlConnectionStringBuilder(setting);
        }
        catch (ArgumentException unreadable)
        {
            return Lines("The server can't read the setting for its database, so it stops.", $"What is wrong with it: {unreadable.Message}",
                $"It has to look like this: {Example}", Source(configuration, programFolder));
        }

        if (Cause(error) is not { } cause)
            return null;
        var user = parts.Username ?? "";
        var noPassword = string.IsNullOrEmpty(parts.Password);
        var advice = cause switch
        {
            PostgresException { SqlState: "3D000" or "42501" } =>
                $"The PostgreSQL user \"{user}\" needs a database of its own. PostgreSQL's administrator makes it with: create database {parts.Database} owner {user};" +
                $"  or, where the database exists already: alter database {parts.Database} owner to {user};",
            PostgresException =>
                $"PostgreSQL did not let the user \"{user}\" in. Check Username and Password in the setting: they are those of a PostgreSQL user, not of a Neox user.",
            { InnerException: SocketException } =>
                $"The server did not reach PostgreSQL at {parts.Host}, port {parts.Port}. Check that it is installed and running, and Host and Port in the setting.",
            _ when noPassword && cause.Message.Contains("password", StringComparison.OrdinalIgnoreCase) =>
                $"The setting has no password. Add ;Password=... to it, with the password of the PostgreSQL user \"{user}\".",
            _ => null,
        };
        var reason = (cause as PostgresException)?.MessageText ?? cause.Message;
        if (cause.InnerException is { } inner && !reason.Contains(inner.Message, StringComparison.Ordinal))
            reason += $" ({inner.Message})";
        return Lines(
            "The server could not open its database, so it stops.",
            $"What went wrong: {reason}",
            advice,
            $"The setting in use: Host={parts.Host}; Port={parts.Port}; Database={parts.Database}; Username={user}; {(noPassword ? "no password" : "a password")}.",
            Source(configuration, programFolder));
    }

    /// <summary>
    /// The error that tells why the server did not get into its database: PostgreSQL did not answer, did not let
    /// the user in, or the user may not make the database and its tables. Anything else is not for this help.
    /// </summary>
    private static Exception? Cause(Exception error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: var state })
                return state.StartsWith("28", StringComparison.Ordinal) || state is "3D000" or "42501" ? e : null;
            if (e is NpgsqlException)
                return e;
        }
        return null;
    }

    /// <summary>Where the setting in use comes from, and where it is best changed.</summary>
    private static string Source(IConfiguration configuration, string programFolder)
    {
        var script = OperatingSystem.IsWindows() ? "start-server.bat" : "start-server.sh";
        var hasScript = File.Exists(Path.Combine(programFolder, script));
        switch ((configuration as IConfigurationRoot)?.Providers.LastOrDefault(provider => provider.TryGet(Key, out _)))
        {
            case EnvironmentVariablesConfigurationProvider:
                return $"The setting comes from the environment variable {Variable}." + (hasScript ? $" {script} sets it: change the line there." : "");
            case CommandLineConfigurationProvider:
                return $"The setting comes from the command line: --{Key}=...";
            case FileConfigurationProvider { Source: var file }:
                var path = file.FileProvider?.GetFileInfo(file.Path ?? "").PhysicalPath ?? file.Path;
                return $"The setting comes from the file {path}: the line \"Neox\" under \"ConnectionStrings\". " + (hasScript
                    ? $"{script} in the folder of the program sets the environment variable {Variable}, which takes the place of that line: put the password there and start the server with that file."
                    : $"The environment variable {Variable} takes the place of that line when it is set.");
            default:
                return $"Set it as the environment variable {Variable}" + (hasScript ? $", which {script} does," : "") + " or as the line \"Neox\" under \"ConnectionStrings\" in appsettings.json.";
        }
    }

    private static string Lines(params string?[] lines) => string.Join(Environment.NewLine, lines.Where(line => line is not null));
}
