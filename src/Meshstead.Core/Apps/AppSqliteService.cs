using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshstead.Artifacts;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Meshstead.Apps;

/// <summary>Result of a read-only SQL query against an app's isolated SQLite database.</summary>
public sealed record AppSqlQueryResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    int RowCount,
    bool Truncated)
{
    public static readonly AppSqlQueryResult Empty = new([], [], 0, false);
}

/// <summary>Result of a transactional write/DDL SQL execution against an app's isolated SQLite database.</summary>
public sealed record AppSqlExecResult(int RowsAffected, long LastInsertRowId);

/// <summary>Thrown when an app is deleted before a gated SQLite write initializes its directory.</summary>
public sealed class AppDeletedException(Guid appId) : Exception($"App {appId} no longer exists.");

/// <summary>Safe, user-presentable error from <see cref="AppSqliteService"/>.</summary>
public sealed class AppSqlException(
    string message,
    bool isTimeout = false,
    bool isValidation = false,
    bool isForbidden = false,
    Exception? inner = null)
    : Exception(message, inner)
{
    public bool IsTimeout { get; } = isTimeout;
    public bool IsValidation { get; } = isValidation;
    public bool IsForbidden { get; } = isForbidden;
}

/// <summary>
/// Per-app isolated SQLite engine stored at <c>&lt;ArtifactsRoot&gt;/app-dbs/&lt;appId:N&gt;/data.db</c>.
/// Enforces <c>Pooling=False</c>, owner-only Unix permissions (0700/0600), per-app serialization,
/// <c>sqlite3_limit</c> allocation caps, <c>sqlite3_set_authorizer</c> sandboxing, and a 2s progress-handler timeout.
/// </summary>
public sealed class AppSqliteService
{
    public const int MaxSqlLength = 16_384;
    public const int MaxParams = 64;
    public const int MaxRows = 1_000;
    public const int MaxResultBytes = 1 * 1024 * 1024;
    public const int MaxValueLengthBytes = 4 * 1024 * 1024;
    public const int MaxCompoundSelect = 16;
    public const int ProgressHandlerInstructions = 10_000;
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);

    private readonly AppStorageSettings _storage;

    public int MaxPageCount => _storage.MaxDatabasePages;

    private const UnixFileMode OwnerOnlyFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly FrozenSet<string> AllowedReadOnlyPragmas = new[]
    {
        "table_info",
        "table_xinfo",
        "index_list",
        "index_info",
        "foreign_key_list",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> DeniedFunctions = new[]
    {
        "load_extension",
        "fts3_tokenizer",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SchemaCatalogTables = new[]
    {
        "sqlite_schema",
        "sqlite_master",
        "sqlite_temp_schema",
        "sqlite_temp_master",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<int> DmlActionCodes = new[]
    {
        raw.SQLITE_INSERT,
        raw.SQLITE_UPDATE,
        raw.SQLITE_DELETE,
        raw.SQLITE_TRANSACTION,
        raw.SQLITE_SAVEPOINT,
    }.ToFrozenSet();

    private static readonly FrozenSet<int> SchemaActionCodes = new[]
    {
        raw.SQLITE_CREATE_INDEX,
        raw.SQLITE_CREATE_TABLE,
        raw.SQLITE_CREATE_TEMP_INDEX,
        raw.SQLITE_CREATE_TEMP_TABLE,
        raw.SQLITE_CREATE_TEMP_TRIGGER,
        raw.SQLITE_CREATE_TEMP_VIEW,
        raw.SQLITE_CREATE_TRIGGER,
        raw.SQLITE_CREATE_VIEW,
        raw.SQLITE_DROP_INDEX,
        raw.SQLITE_DROP_TABLE,
        raw.SQLITE_DROP_TEMP_INDEX,
        raw.SQLITE_DROP_TEMP_TABLE,
        raw.SQLITE_DROP_TEMP_TRIGGER,
        raw.SQLITE_DROP_TEMP_VIEW,
        raw.SQLITE_DROP_TRIGGER,
        raw.SQLITE_DROP_VIEW,
        raw.SQLITE_ALTER_TABLE,
        raw.SQLITE_REINDEX,
        raw.SQLITE_ANALYZE,
    }.ToFrozenSet();

    private readonly string _baseDir;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    public AppSqliteService(ArtifactSettings artifactSettings, AppStorageSettings? appStorage = null)
    {
        _storage = appStorage ?? new AppStorageSettings();
        var root = artifactSettings.Root is { Length: > 0 } configured
            ? Path.GetFullPath(configured)
            : throw new InvalidOperationException($"{ArtifactSettings.Section}:{nameof(ArtifactSettings.Root)} is not set.");
        _baseDir = Path.Combine(root, "app-dbs");
    }

    public string GetDatabasePath(Guid appId) => Path.Combine(AppDir(appId), "data.db");

    public async Task<AppSqlQueryResult> QueryAsync(
        Guid appId,
        string sql,
        IReadOnlyList<JsonElement>? parameters = null,
        CancellationToken ct = default)
    {
        ValidateSqlAndParams(sql, parameters);
        if (!IsSingleStatement(sql))
            throw new AppSqlException("Only a single SQL statement is allowed in query mode.", isValidation: true);

        var gate = GateFor(appId);
        await gate.WaitAsync(ct);
        try
        {
            var path = GetDatabasePath(appId);
            if (!File.Exists(path))
                return AppSqlQueryResult.Empty;

            var connString = BuildConnectionString(path, SqliteOpenMode.ReadOnly);
            using var conn = new SqliteConnection(connString);
            conn.Open();
            conn.EnableExtensions(false);
            ApplyLimits(conn.Handle!);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(QueryTimeout);
            var stopwatch = Stopwatch.StartNew();

            delegate_authorizer authorizer = CreateAuthorizer(readOnly: true, allowSchemaChanges: false);
            delegate_progress progress = _ =>
                timeoutCts.IsCancellationRequested || stopwatch.Elapsed >= QueryTimeout ? 1 : 0;

            var handle = conn.Handle!;
            raw.sqlite3_set_authorizer(handle, authorizer, null);
            raw.sqlite3_progress_handler(handle, ProgressHandlerInstructions, progress, null);
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = RewritePositionalParameters(sql, parameters);
                cmd.CommandTimeout = 2;
                BindParameters(cmd, parameters);

                using var reader = cmd.ExecuteReader();
                var fieldCount = reader.FieldCount;
                if (fieldCount == 0)
                    return AppSqlQueryResult.Empty;

                var columns = new string[fieldCount];
                for (var i = 0; i < fieldCount; i++)
                    columns[i] = reader.GetName(i);

                var rows = new List<IReadOnlyDictionary<string, object?>>();
                var totalBytes = 2; // JSON array brackets
                var truncated = false;

                while (reader.Read())
                {
                    if (timeoutCts.IsCancellationRequested || stopwatch.Elapsed >= QueryTimeout)
                        throw new AppSqlException("SQL query timed out after 2 seconds.", isTimeout: true);

                    if (rows.Count >= MaxRows)
                    {
                        truncated = true;
                        break;
                    }

                    var row = new Dictionary<string, object?>(fieldCount, StringComparer.Ordinal);
                    for (var i = 0; i < fieldCount; i++)
                    {
                        var val = ReadColumnValue(reader, i);
                        row[columns[i]] = val;
                    }

                    var rowBytes = JsonSerializer.SerializeToUtf8Bytes(row).Length + (rows.Count > 0 ? 1 : 0);
                    if (totalBytes + rowBytes > MaxResultBytes)
                    {
                        truncated = true;
                        break;
                    }

                    totalBytes += rowBytes;
                    rows.Add(row);
                }

                return new AppSqlQueryResult(columns, rows, rows.Count, truncated);
            }
            catch (SqliteException ex)
            {
                throw MapSqliteException(ex, timeoutCts.IsCancellationRequested || stopwatch.Elapsed >= QueryTimeout);
            }
            catch (InvalidOperationException ex)
            {
                throw new AppSqlException($"SQL parameter error: {ex.Message}", isValidation: true, inner: ex);
            }
            finally
            {
                raw.sqlite3_set_authorizer(handle, (delegate_authorizer?)null, null);
                raw.sqlite3_progress_handler(handle, 0, null, null);
                GC.KeepAlive(authorizer);
                GC.KeepAlive(progress);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AppSqlExecResult> ExecAsync(
        Guid appId,
        string sql,
        IReadOnlyList<JsonElement>? parameters = null,
        CancellationToken ct = default,
        Func<CancellationToken, Task<bool>>? verifyExists = null,
        bool allowSchemaChanges = false)
    {
        ValidateSqlAndParams(sql, parameters);

        var gate = GateFor(appId);
        await gate.WaitAsync(ct);
        try
        {
            if (verifyExists is not null && !await verifyExists(ct))
                throw new AppDeletedException(appId);

            var path = GetDatabasePath(appId);
            if (!allowSchemaChanges && !File.Exists(path))
                throw new AppSqlException("App database has not been initialized by a manager yet.", isForbidden: true);

            var appDir = AppDir(appId);
            EnsureOwnerOnlyDirectory(_baseDir);
            EnsureOwnerOnlyDirectory(appDir);

            var createdNew = !File.Exists(path);

            var connString = BuildConnectionString(path, SqliteOpenMode.ReadWriteCreate);
            using var conn = new SqliteConnection(connString);
            conn.Open();
            if (createdNew)
                EnsureOwnerOnlyFile(path);

            conn.EnableExtensions(false);
            ApplyLimits(conn.Handle!);
            ApplyWritePragmas(conn);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(QueryTimeout);
            var stopwatch = Stopwatch.StartNew();

            var deniedSchemaChange = false;
            delegate_authorizer authorizer = CreateAuthorizer(
                readOnly: false,
                allowSchemaChanges: allowSchemaChanges,
                onSchemaDenied: () => deniedSchemaChange = true);
            delegate_progress progress = _ =>
                timeoutCts.IsCancellationRequested || stopwatch.Elapsed >= QueryTimeout ? 1 : 0;

            var handle = conn.Handle!;
            raw.sqlite3_set_authorizer(handle, authorizer, null);
            raw.sqlite3_progress_handler(handle, ProgressHandlerInstructions, progress, null);
            try
            {
                // Execute startup transaction before authorizer blocks SQLITE_TRANSACTION in query mode only.
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = RewritePositionalParameters(sql, parameters);
                cmd.CommandTimeout = 2;
                BindParameters(cmd, parameters);

                var affected = cmd.ExecuteNonQuery();
                var lastId = raw.sqlite3_last_insert_rowid(handle);
                tx.Commit();

                return new AppSqlExecResult(affected < 0 ? 0 : affected, lastId);
            }
            catch (SqliteException ex)
            {
                throw MapSqliteException(
                    ex,
                    timeoutCts.IsCancellationRequested || stopwatch.Elapsed >= QueryTimeout,
                    deniedSchemaChange);
            }
            catch (InvalidOperationException ex)
            {
                throw new AppSqlException($"SQL parameter error: {ex.Message}", isValidation: true, inner: ex);
            }
            finally
            {
                raw.sqlite3_set_authorizer(handle, (delegate_authorizer?)null, null);
                raw.sqlite3_progress_handler(handle, 0, null, null);
                GC.KeepAlive(authorizer);
                GC.KeepAlive(progress);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteDatabaseAsync(Guid appId, CancellationToken ct = default)
    {
        var gate = GateFor(appId);
        await gate.WaitAsync(ct);
        try
        {
            var appDir = AppDir(appId);
            if (Directory.Exists(appDir))
            {
                try
                {
                    Directory.Delete(appDir, recursive: true);
                }
                catch (DirectoryNotFoundException)
                {
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim GateFor(Guid appId) => _gates.GetOrAdd(appId, static _ => new SemaphoreSlim(1, 1));

    private string AppDir(Guid appId) => Path.Combine(_baseDir, appId.ToString("N"));

    private static string BuildConnectionString(string path, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 2,
        }.ToString();

    private static void ApplyLimits(sqlite3 handle)
    {
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_LENGTH, MaxValueLengthBytes);
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_SQL_LENGTH, MaxSqlLength);
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_VARIABLE_NUMBER, MaxParams);
        raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_COMPOUND_SELECT, MaxCompoundSelect);
    }

    private void ApplyWritePragmas(SqliteConnection conn)
    {
        using var pragma = conn.CreateCommand();
        pragma.CommandText = $"""
            PRAGMA journal_mode=DELETE;
            PRAGMA foreign_keys=ON;
            PRAGMA busy_timeout=2000;
            PRAGMA max_page_count={MaxPageCount};
            """;
        pragma.ExecuteNonQuery();
    }

    private static delegate_authorizer CreateAuthorizer(bool readOnly, bool allowSchemaChanges, Action? onSchemaDenied = null) =>
        (_, actionCode, arg1, arg2, _, _) =>
        {
            switch (actionCode)
            {
                case raw.SQLITE_ATTACH:
                case raw.SQLITE_DETACH:
                case raw.SQLITE_CREATE_VTABLE:
                case raw.SQLITE_DROP_VTABLE:
                    return raw.SQLITE_DENY;

                case raw.SQLITE_PRAGMA:
                    var pragmaName = arg1.utf8_to_string();
                    return pragmaName is not null && AllowedReadOnlyPragmas.Contains(pragmaName)
                        ? raw.SQLITE_OK
                        : raw.SQLITE_DENY;

                case raw.SQLITE_FUNCTION:
                    var fnName = arg2.utf8_to_string();
                    return fnName is not null && DeniedFunctions.Contains(fnName)
                        ? raw.SQLITE_DENY
                        : raw.SQLITE_OK;

                default:
                    if (readOnly && (DmlActionCodes.Contains(actionCode) || SchemaActionCodes.Contains(actionCode)))
                        return raw.SQLITE_DENY;

                    if (!readOnly && !allowSchemaChanges)
                    {
                        if (SchemaActionCodes.Contains(actionCode))
                        {
                            onSchemaDenied?.Invoke();
                            return raw.SQLITE_DENY;
                        }

                        if (actionCode is raw.SQLITE_INSERT or raw.SQLITE_UPDATE or raw.SQLITE_DELETE)
                        {
                            var tableName = arg1.utf8_to_string();
                            if (tableName is not null && SchemaCatalogTables.Contains(tableName))
                            {
                                onSchemaDenied?.Invoke();
                                return raw.SQLITE_DENY;
                            }
                        }
                    }

                    return raw.SQLITE_OK;
            }
        };

    private static void ValidateSqlAndParams(string? sql, IReadOnlyList<JsonElement>? parameters)
    {
        if (string.IsNullOrWhiteSpace(sql))
            throw new AppSqlException("SQL statement is required.", isValidation: true);

        if (sql.Length > MaxSqlLength)
            throw new AppSqlException($"SQL statement exceeds the {MaxSqlLength:N0} character limit.", isValidation: true);

        if (parameters is { Count: > MaxParams })
            throw new AppSqlException($"SQL statement accepts at most {MaxParams} parameters.", isValidation: true);
    }

    private static string RewritePositionalParameters(string sql, IReadOnlyList<JsonElement>? parameters)
    {
        if (!sql.Contains('?'))
            return sql;

        var paramCount = parameters?.Count ?? 0;
        var sb = new StringBuilder(sql.Length + paramCount * 10);
        var paramIndex = 0;

        for (var i = 0; i < sql.Length; i++)
        {
            var ch = sql[i];

            // Line comment --
            if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                var start = i;
                i += 2;
                while (i < sql.Length && sql[i] != '\n')
                    i++;
                if (i < sql.Length) sb.Append(sql, start, i - start + 1);
                else sb.Append(sql, start, sql.Length - start);
                continue;
            }

            // Block comment /* ... */
            if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var start = i;
                i += 2;
                while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                    i++;
                if (i + 1 < sql.Length)
                {
                    i++;
                    sb.Append(sql, start, i - start + 1);
                }
                else
                {
                    sb.Append(sql, start, sql.Length - start);
                    i = sql.Length - 1;
                }
                continue;
            }

            // Single/double/backtick quoted literal or identifier (with doubled-quote escape)
            if (ch is '\'' or '"' or '`')
            {
                var quote = ch;
                var start = i;
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == quote)
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == quote)
                        {
                            i += 2;
                            continue;
                        }
                        break;
                    }
                    i++;
                }
                var end = Math.Min(i, sql.Length - 1);
                sb.Append(sql, start, end - start + 1);
                continue;
            }

            // Bracketed identifier [...]
            if (ch == '[')
            {
                var start = i;
                i++;
                while (i < sql.Length && sql[i] != ']')
                    i++;
                var end = Math.Min(i, sql.Length - 1);
                sb.Append(sql, start, end - start + 1);
                continue;
            }

            if (ch == '?')
            {
                if (i + 1 < sql.Length && char.IsAsciiDigit(sql[i + 1]))
                {
                    var numStart = i + 1;
                    var numEnd = numStart;
                    while (numEnd < sql.Length && char.IsAsciiDigit(sql[numEnd]))
                        numEnd++;
                    i = numEnd - 1;
                    if (!int.TryParse(sql.AsSpan(numStart, numEnd - numStart), NumberStyles.None, CultureInfo.InvariantCulture, out var num)
                        || num < 1
                        || num > paramCount)
                    {
                        throw new AppSqlException(
                            $"SQL placeholder ?{sql.AsSpan(numStart, numEnd - numStart)} has no matching parameter (received {paramCount}).",
                            isValidation: true);
                    }
                    sb.Append("$__mesh_p").Append(num - 1);
                    continue;
                }

                if (paramIndex >= paramCount)
                {
                    throw new AppSqlException(
                        $"SQL placeholder ? at position {paramIndex + 1} has no matching parameter (received {paramCount}).",
                        isValidation: true);
                }

                sb.Append("$__mesh_p").Append(paramIndex++);
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static void BindParameters(SqliteCommand cmd, IReadOnlyList<JsonElement>? parameters)
    {
        if (parameters is not { Count: > 0 })
            return;

        for (var i = 0; i < parameters.Count; i++)
        {
            var el = parameters[i];
            object value = el.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => DBNull.Value,
                JsonValueKind.True => 1L,
                JsonValueKind.False => 0L,
                JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
                JsonValueKind.String => el.GetString() ?? "",
                JsonValueKind.Object or JsonValueKind.Array => el.GetRawText(),
                _ => el.GetRawText(),
            };

            cmd.Parameters.Add(new SqliteParameter($"$__mesh_p{i}", value));
        }
    }

    private static object? ReadColumnValue(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;

        return reader.GetFieldType(ordinal) switch
        {
            var t when t == typeof(long) => reader.GetInt64(ordinal),
            var t when t == typeof(double) => reader.GetDouble(ordinal),
            var t when t == typeof(string) => reader.GetString(ordinal),
            var t when t == typeof(byte[]) => Convert.ToBase64String((byte[])reader.GetValue(ordinal)),
            _ => reader.GetValue(ordinal),
        };
    }

    private AppSqlException MapSqliteException(SqliteException ex, bool timedOut, bool deniedSchemaChange = false)
    {
        if (timedOut || ex.SqliteErrorCode == raw.SQLITE_INTERRUPT)
            return new AppSqlException("SQL operation timed out after 2 seconds.", isTimeout: true, inner: ex);

        if (ex.SqliteErrorCode == raw.SQLITE_FULL)
            return new AppSqlException($"App database has reached its {AppStorageSettings.FormatBytes(_storage.MaxDatabaseBytes)} storage limit.", inner: ex);

        if (ex.SqliteErrorCode == raw.SQLITE_TOOBIG)
            return new AppSqlException("SQL value or statement exceeds size limits.", inner: ex);

        if (ex.SqliteErrorCode == raw.SQLITE_AUTH)
        {
            return deniedSchemaChange
                ? new AppSqlException("Schema changes require app manager permission.", isForbidden: true, inner: ex)
                : new AppSqlException("SQL statement was blocked by the app database sandbox.", inner: ex);
        }

        return new AppSqlException($"SQL error: {ex.Message}", inner: ex);
    }

    /// <summary>
    /// Ensures <paramref name="sql"/> contains at most one statement (ignoring comments, quoted strings,
    /// quoted identifiers, and a single trailing semicolon).
    /// </summary>
    internal static bool IsSingleStatement(string sql)
    {
        var seenSemicolon = false;
        for (var i = 0; i < sql.Length; i++)
        {
            var ch = sql[i];

            if (char.IsWhiteSpace(ch))
                continue;

            // Line comment --
            if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                i += 2;
                while (i < sql.Length && sql[i] != '\n')
                    i++;
                continue;
            }

            // Block comment /* ... */
            if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                    i++;
                i++;
                continue;
            }

            if (seenSemicolon)
                return false;

            if (ch == ';')
            {
                seenSemicolon = true;
                continue;
            }

            // Single/double/backtick quoted literal or identifier (with doubled-quote escape)
            if (ch is '\'' or '"' or '`')
            {
                var quote = ch;
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == quote)
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == quote)
                        {
                            i += 2;
                            continue;
                        }
                        break;
                    }
                    i++;
                }
                continue;
            }

            // Bracketed identifier [...]
            if (ch == '[')
            {
                i++;
                while (i < sql.Length && sql[i] != ']')
                    i++;
                continue;
            }
        }

        return true;
    }

    private static void EnsureOwnerOnlyDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        var existed = Directory.Exists(path);
        Directory.CreateDirectory(path, OwnerOnlyFolder);
        if (!existed)
            File.SetUnixFileMode(path, OwnerOnlyFolder);
    }

    private static void EnsureOwnerOnlyFile(string path)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(path))
            File.SetUnixFileMode(path, OwnerOnlyFile);
    }
}
