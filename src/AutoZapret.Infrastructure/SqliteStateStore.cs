using System.Text.Json;
using AutoZapret.Core;
using Microsoft.Data.Sqlite;

namespace AutoZapret.Infrastructure;

public sealed class SqliteStateStore(AppPaths paths) : IStateStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared,
        ForeignKeys = true,
        Pooling = false
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken);
            await ExecuteAsync(connection, "PRAGMA synchronous=NORMAL;", cancellationToken);
            await ExecuteAsync(connection, """
                CREATE TABLE IF NOT EXISTS key_value (
                    key TEXT PRIMARY KEY NOT NULL,
                    value_json TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS strategies (
                    id TEXT PRIMARY KEY NOT NULL,
                    value_json TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS services (
                    id TEXT PRIMARY KEY NOT NULL,
                    value_json TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS benchmark_runs (
                    id TEXT PRIMARY KEY NOT NULL,
                    started_at TEXT NOT NULL,
                    value_json TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS engine_packs (
                    id TEXT PRIMARY KEY NOT NULL,
                    value_json TEXT NOT NULL,
                    installed_at TEXT NOT NULL
                );
                PRAGMA user_version=1;
                """, cancellationToken);

            foreach (var profile in BuiltInServiceCatalog.Create())
            {
                var existing = await ReadJsonByIdAsync<ServiceProfile>(connection, "services", profile.Id, cancellationToken);
                if (existing is { IsBuiltIn: false }) continue;

                var migrated = existing is null
                    ? profile
                    : profile with
                    {
                        IsEnabledForBypass = existing.IsEnabledForBypass,
                        IsEnabledForTests = existing.IsEnabledForTests,
                        IsCritical = existing.IsCritical,
                        RequiredSuccessCount = existing.RequiredSuccessCount
                    };
                await UpsertJsonAsync(connection, "services", profile.Id, migrated, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<AppSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        GetKeyValueAsync("settings", new AppSettings(), cancellationToken);

    public Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default) =>
        SaveKeyValueAsync("settings", settings, cancellationToken);

    public Task<RuntimeSnapshot> GetRuntimeSnapshotAsync(CancellationToken cancellationToken = default) =>
        GetKeyValueAsync("runtime_snapshot", new RuntimeSnapshot(), cancellationToken);

    public Task SaveRuntimeSnapshotAsync(RuntimeSnapshot snapshot, CancellationToken cancellationToken = default) =>
        SaveKeyValueAsync("runtime_snapshot", snapshot, cancellationToken);

    public Task<IReadOnlyList<StrategyDefinition>> GetStrategiesAsync(CancellationToken cancellationToken = default) =>
        ReadTableAsync<StrategyDefinition>("strategies", "updated_at", true, cancellationToken);

    public async Task SaveStrategiesAsync(IEnumerable<StrategyDefinition> strategies, CancellationToken cancellationToken = default)
    {
        await WithConnectionAsync(async connection =>
        {
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var strategy in strategies)
                await UpsertJsonAsync(connection, "strategies", strategy.Id, strategy, cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteStrategyAsync(string id, CancellationToken cancellationToken = default) =>
        DeleteAsync("strategies", id, cancellationToken);

    public Task<IReadOnlyList<ServiceProfile>> GetServicesAsync(CancellationToken cancellationToken = default) =>
        ReadTableAsync<ServiceProfile>("services", "updated_at", true, cancellationToken);

    public async Task SaveServicesAsync(IEnumerable<ServiceProfile> services, CancellationToken cancellationToken = default)
    {
        await WithConnectionAsync(async connection =>
        {
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var service in services)
                await UpsertJsonAsync(connection, "services", service.Id, service, cancellationToken, transaction);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task SaveBenchmarkAsync(BenchmarkRun run, CancellationToken cancellationToken = default) =>
        WithConnectionAsync(connection => UpsertJsonAsync(connection, "benchmark_runs", run.Id, run, cancellationToken, timestampColumn: "started_at", timestamp: run.StartedAt), cancellationToken);

    public Task<IReadOnlyList<BenchmarkRun>> GetRecentBenchmarksAsync(int count, CancellationToken cancellationToken = default) =>
        ReadTableAsync<BenchmarkRun>("benchmark_runs", "started_at", true, cancellationToken, Math.Clamp(count, 1, 100));

    public Task SaveEnginePackAsync(EnginePackManifest manifest, CancellationToken cancellationToken = default) =>
        WithConnectionAsync(connection => UpsertJsonAsync(connection, "engine_packs", manifest.Id, manifest, cancellationToken, timestampColumn: "installed_at", timestamp: manifest.InstalledAt), cancellationToken);

    public Task<IReadOnlyList<EnginePackManifest>> GetEnginePacksAsync(CancellationToken cancellationToken = default) =>
        ReadTableAsync<EnginePackManifest>("engine_packs", "installed_at", true, cancellationToken);

    public Task DeleteEnginePackAsync(string id, CancellationToken cancellationToken = default) =>
        DeleteAsync("engine_packs", id, cancellationToken);

    private async Task<T> GetKeyValueAsync<T>(string key, T defaultValue, CancellationToken cancellationToken)
    {
        return await WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT value_json FROM key_value WHERE key=$key;";
            command.Parameters.AddWithValue("$key", key);
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            return result is null ? defaultValue : JsonSerializer.Deserialize<T>(result, _json) ?? defaultValue;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T?> ReadJsonByIdAsync<T>(
        SqliteConnection connection,
        string table,
        string id,
        CancellationToken cancellationToken)
    {
        EnsureIdentifier(table);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT value_json FROM {table} WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return result is null ? default : JsonSerializer.Deserialize<T>(result, _json);
    }

    private Task SaveKeyValueAsync<T>(string key, T value, CancellationToken cancellationToken) =>
        WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO key_value(key,value_json,updated_at) VALUES($key,$json,$now)
                ON CONFLICT(key) DO UPDATE SET value_json=excluded.value_json,updated_at=excluded.updated_at;
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(value, _json));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    private async Task<IReadOnlyList<T>> ReadTableAsync<T>(string table, string orderBy, bool descending, CancellationToken cancellationToken, int? limit = null)
    {
        EnsureIdentifier(table);
        EnsureIdentifier(orderBy);
        return await WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT value_json FROM {table} ORDER BY {orderBy} {(descending ? "DESC" : "ASC")}" + (limit is null ? ";" : " LIMIT $limit;");
            if (limit is not null) command.Parameters.AddWithValue("$limit", limit.Value);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var values = new List<T>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var value = JsonSerializer.Deserialize<T>(reader.GetString(0), _json);
                if (value is not null) values.Add(value);
            }
            return values;
        }, cancellationToken).ConfigureAwait(false);
    }

    private Task DeleteAsync(string table, string id, CancellationToken cancellationToken)
    {
        EnsureIdentifier(table);
        return WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM {table} WHERE id=$id;";
            command.Parameters.AddWithValue("$id", id);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    private async Task UpsertJsonAsync<T>(
        SqliteConnection connection,
        string table,
        string id,
        T value,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        bool ignoreExisting = false,
        string timestampColumn = "updated_at",
        DateTimeOffset? timestamp = null)
    {
        EnsureIdentifier(table);
        EnsureIdentifier(timestampColumn);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ignoreExisting
            ? $"INSERT OR IGNORE INTO {table}(id,value_json,{timestampColumn}) VALUES($id,$json,$now);"
            : $"INSERT INTO {table}(id,value_json,{timestampColumn}) VALUES($id,$json,$now) ON CONFLICT(id) DO UPDATE SET value_json=excluded.value_json,{timestampColumn}=excluded.{timestampColumn};";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(value, _json));
        command.Parameters.AddWithValue("$now", (timestamp ?? DateTimeOffset.UtcNow).ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WithConnectionAsync(Func<SqliteConnection, Task> action, CancellationToken cancellationToken)
    {
        await WithConnectionAsync(async connection =>
        {
            await action(connection).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> WithConnectionAsync<T>(Func<SqliteConnection, Task<T>> action, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return await action(connection).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureIdentifier(string value)
    {
        if (value.Length == 0 || value.Any(static c => !char.IsLetterOrDigit(c) && c != '_'))
            throw new ArgumentException("Invalid SQLite identifier.", nameof(value));
    }
}
