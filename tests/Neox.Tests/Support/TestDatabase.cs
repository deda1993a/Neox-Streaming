using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;
using Npgsql;

namespace Neox.Tests.Support;

/// <summary>
/// Marks a test that needs PostgreSQL. It is skipped unless NEOX_TEST_DB holds the connection string of a server,
/// without a database, for a user who may create databases: Host=localhost;Username=neox;Password=...
/// </summary>
public sealed class DatabaseFactAttribute : FactAttribute
{
    public DatabaseFactAttribute()
    {
        if (TestDatabase.Server is null)
            Skip = "Needs PostgreSQL. Set NEOX_TEST_DB to run it.";
    }
}

/// <summary>An empty database made for one test class, and dropped after it.</summary>
public sealed class TestDatabase : IAsyncLifetime
{
    public static string? Server => Environment.GetEnvironmentVariable("NEOX_TEST_DB") is { Length: > 0 } server ? server : null;

    public string Name { get; } = $"neox_test_{Guid.NewGuid():N}";
    public string ConnectionString { get; private set; } = "";
    public IDbContextFactory<NeoxDb> Factory { get; private set; } = null!;

    /// <summary>As a fixture of a test class: the database with the tables of Neox in it.</summary>
    public Task InitializeAsync() => CreateAsync(tables: true);

    /// <summary>Makes the database. Without tables it is what the server finds at its very first start.</summary>
    public async Task CreateAsync(bool tables)
    {
        if (Server is null)
            return;
        await RunAsync($"CREATE DATABASE \"{Name}\"");
        ConnectionString = new NpgsqlConnectionStringBuilder(Server) { Database = Name }.ConnectionString;
        Factory = new ContextFactory(new DbContextOptionsBuilder<NeoxDb>().UseNpgsql(ConnectionString).Options);
        if (tables)
        {
            await using var db = Factory.CreateDbContext();
            await db.Database.MigrateAsync();
        }
    }

    public async Task DisposeAsync()
    {
        if (Server is null || ConnectionString.Length == 0)
            return;
        await using (var own = new NpgsqlConnection(ConnectionString))
            NpgsqlConnection.ClearPool(own);
        await RunAsync($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)");
    }

    /// <summary>Changes the database in one go.</summary>
    public async Task ChangeAsync(Action<NeoxDb> change)
    {
        await using var db = Factory.CreateDbContext();
        change(db);
        await db.SaveChangesAsync();
    }

    public async Task<T> ReadAsync<T>(Func<NeoxDb, Task<T>> read)
    {
        await using var db = Factory.CreateDbContext();
        return await read(db);
    }

    private static async Task RunAsync(string sql)
    {
        // Databases are made and dropped from the maintenance database that every PostgreSQL server has.
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Server) { Database = "postgres", Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ContextFactory(DbContextOptions<NeoxDb> options) : IDbContextFactory<NeoxDb>
    {
        public NeoxDb CreateDbContext() => new(options);
    }
}
