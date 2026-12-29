using System.Text;
using System.Text.Json;
using Meshstead.Apps;
using Meshstead.Artifacts;

namespace Meshstead.Core.Tests.Apps;

public sealed class AppSqliteTests : IDisposable
{
    private readonly string _root;
    private readonly AppSqliteService _service;

    public AppSqliteTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "meshstead-sqlite-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _service = new AppSqliteService(new ArtifactSettings { Root = _root });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static JsonElement[] Params(params object?[] values) =>
        [.. values.Select(v => JsonSerializer.SerializeToElement(v))];

    [Fact]
    public async Task query_before_write_returns_empty_without_creating_file()
    {
        var appId = Guid.NewGuid();
        var result = await _service.QueryAsync(appId, "SELECT 1 AS x");

        result.Columns.ShouldBeEmpty();
        result.Rows.ShouldBeEmpty();
        result.RowCount.ShouldBe(0);
        result.Truncated.ShouldBeFalse();
        File.Exists(_service.GetDatabasePath(appId)).ShouldBeFalse();
        Directory.Exists(Path.GetDirectoryName(_service.GetDatabasePath(appId))).ShouldBeFalse();
    }

    [Fact]
    public async Task exec_and_query_support_ddl_params_transactions_and_read_only_pragmas()
    {
        var appId = Guid.NewGuid();

        await _service.ExecAsync(appId, """
            CREATE TABLE plants (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, height REAL, active INTEGER);
            INSERT INTO plants (name, height, active) VALUES (?, ?, ?);
            """, Params("Tomato", 12.5, true), allowSchemaChanges: true);

        var insertRes = await _service.ExecAsync(
            appId,
            "INSERT INTO plants (name, height, active) VALUES (?, ?, ?)",
            Params("Basil", 6.25, false));

        insertRes.RowsAffected.ShouldBe(1);
        insertRes.LastInsertRowId.ShouldBe(2);

        var queryRes = await _service.QueryAsync(
            appId,
            "SELECT id, name, height, active FROM plants WHERE name = ?",
            Params("Tomato"));

        queryRes.Columns.ShouldBe(["id", "name", "height", "active"]);
        queryRes.RowCount.ShouldBe(1);
        queryRes.Truncated.ShouldBeFalse();
        queryRes.Rows[0]["name"].ShouldBe("Tomato");
        queryRes.Rows[0]["height"].ShouldBe(12.5);
        queryRes.Rows[0]["active"].ShouldBe(1L);

        // Read-only schema pragma allowed.
        var info = await _service.QueryAsync(appId, "PRAGMA table_info(plants)");
        info.RowCount.ShouldBe(4);

        // Permissions on Unix are 0700 dir / 0600 file.
        if (!OperatingSystem.IsWindows())
        {
            var dbPath = _service.GetDatabasePath(appId);
            var fileMode = File.GetUnixFileMode(dbPath);
            var dirMode = File.GetUnixFileMode(Path.GetDirectoryName(dbPath)!);
            fileMode.ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            dirMode.ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task sandbox_blocks_attach_mutating_pragma_load_extension_writes_in_query_and_multi_statement_query()
    {
        var appId = Guid.NewGuid();
        var otherDb = Path.Combine(_root, "other.db");
        await _service.ExecAsync(appId, "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)", allowSchemaChanges: true);

        // ATTACH / DETACH blocked on both exec and query.
        await Should.ThrowAsync<AppSqlException>(() => _service.ExecAsync(appId, $"ATTACH DATABASE '{otherDb}' AS other", allowSchemaChanges: true));
        await Should.ThrowAsync<AppSqlException>(() => _service.QueryAsync(appId, $"ATTACH DATABASE '{otherDb}' AS other"));

        // Mutating PRAGMAs blocked.
        await Should.ThrowAsync<AppSqlException>(() => _service.ExecAsync(appId, "PRAGMA writable_schema = ON", allowSchemaChanges: true));
        await Should.ThrowAsync<AppSqlException>(() => _service.ExecAsync(appId, "PRAGMA max_page_count = 999999", allowSchemaChanges: true));
        await Should.ThrowAsync<AppSqlException>(() => _service.ExecAsync(appId, "PRAGMA journal_mode = WAL", allowSchemaChanges: true));

        // load_extension blocked.
        await Should.ThrowAsync<AppSqlException>(() => _service.QueryAsync(appId, "SELECT load_extension('evil')"));
        await Should.ThrowAsync<AppSqlException>(() => _service.ExecAsync(appId, "SELECT load_extension('evil')", allowSchemaChanges: true));

        // Virtual tables blocked.
        await Should.ThrowAsync<AppSqlException>(() => _service.ExecAsync(appId, "CREATE VIRTUAL TABLE v USING fts5(x)", allowSchemaChanges: true));

        // Writes blocked on query.
        await Should.ThrowAsync<AppSqlException>(() => _service.QueryAsync(appId, "INSERT INTO notes (body) VALUES ('hack')"));
        await Should.ThrowAsync<AppSqlException>(() => _service.QueryAsync(appId, "DROP TABLE notes"));

        // Multi-statement rejected in query mode (but trailing semicolon or semicolon inside literal allowed).
        await Should.ThrowAsync<AppSqlException>(() => _service.QueryAsync(appId, "SELECT 1; SELECT 2"));
        var semiInLiteral = await _service.QueryAsync(appId, "SELECT 'a;b' AS s;");
        semiInLiteral.Rows[0]["s"].ShouldBe("a;b");
    }

    [Fact]
    public async Task query_enforces_row_cap_value_length_limit_and_byte_cap()
    {
        var appId = Guid.NewGuid();
        await _service.ExecAsync(appId, """
            CREATE TABLE nums (n INTEGER);
            WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM cnt WHERE x < 1200)
            INSERT INTO nums SELECT x FROM cnt;
            """, allowSchemaChanges: true);

        var cappedRows = await _service.QueryAsync(appId, "SELECT n FROM nums");
        cappedRows.RowCount.ShouldBe(AppSqliteService.MaxRows);
        cappedRows.Truncated.ShouldBeTrue();

        // Allocation cap (SQLITE_LIMIT_LENGTH = 4 MiB) blocks huge zeroblob OOM.
        await Should.ThrowAsync<AppSqlException>(() =>
            _service.QueryAsync(appId, "SELECT hex(zeroblob(50000000))"));

        // SQL length and params count validation.
        var longSql = "SELECT " + new string('1', AppSqliteService.MaxSqlLength + 10);
        await Should.ThrowAsync<AppSqlException>(() => _service.QueryAsync(appId, longSql));

        var tooManyParams = Enumerable.Range(0, AppSqliteService.MaxParams + 1)
            .Select(i => JsonSerializer.SerializeToElement(i))
            .ToList();
        await Should.ThrowAsync<AppSqlException>(() => _service.QueryAsync(appId, "SELECT 1", tooManyParams));
    }

    [Fact]
    public async Task delete_database_removes_directory_and_pooling_false_allows_immediate_cleanup()
    {
        var appId = Guid.NewGuid();
        await _service.ExecAsync(appId, "CREATE TABLE t (id INTEGER PRIMARY KEY)", allowSchemaChanges: true);
        var path = _service.GetDatabasePath(appId);
        File.Exists(path).ShouldBeTrue();

        await _service.DeleteDatabaseAsync(appId);
        File.Exists(path).ShouldBeFalse();
        Directory.Exists(Path.GetDirectoryName(path)).ShouldBeFalse();

        // Idempotent when already deleted.
        await _service.DeleteDatabaseAsync(appId);
    }

    [Fact]
    public async Task exec_rolls_back_on_error_and_delete_preserves_utf8_content()
    {
        var appId = Guid.NewGuid();
        await _service.ExecAsync(appId, "CREATE TABLE items (id INTEGER PRIMARY KEY, label TEXT UNIQUE NOT NULL)", allowSchemaChanges: true);
        await _service.ExecAsync(appId, "INSERT INTO items (label) VALUES (?)", Params("café"));

        await Should.ThrowAsync<AppSqlException>(() => _service.ExecAsync(appId, """
            INSERT INTO items (label) VALUES ('should-rollback');
            INSERT INTO items (label) VALUES ('café');
            """));

        var rows = await _service.QueryAsync(appId, "SELECT label FROM items");
        rows.RowCount.ShouldBe(1);
        rows.Rows[0]["label"].ShouldBe("café");
    }

    [Fact]
    public async Task query_byte_cap_truncates_large_payload()
    {
        var appId = Guid.NewGuid();
        var bigText = Encoding.UTF8.GetString(Enumerable.Repeat((byte)'a', 200_000).ToArray());
        await _service.ExecAsync(appId, "CREATE TABLE blobs (id INTEGER PRIMARY KEY, body TEXT)", allowSchemaChanges: true);
        for (var i = 0; i < 8; i++)
            await _service.ExecAsync(appId, "INSERT INTO blobs (body) VALUES (?)", Params(bigText));

        var res = await _service.QueryAsync(appId, "SELECT id, body FROM blobs");
        res.Truncated.ShouldBeTrue();
        res.RowCount.ShouldBeLessThan(8);
        res.RowCount.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task numbered_placeholders_work_and_unbound_parameters_fail_as_validation()
    {
        var appId = Guid.NewGuid();
        await _service.ExecAsync(appId, "CREATE TABLE beds (id INTEGER PRIMARY KEY, name TEXT, zone TEXT)", allowSchemaChanges: true);
        await _service.ExecAsync(appId, "INSERT INTO beds (name, zone) VALUES (?1, ?2)", Params("North", "Sun"));

        var found = await _service.QueryAsync(
            appId,
            "SELECT name FROM beds WHERE name = ?1 OR zone = ?1",
            Params("North"));
        found.RowCount.ShouldBe(1);
        found.Rows[0]["name"].ShouldBe("North");

        var missingPos = await Should.ThrowAsync<AppSqlException>(() =>
            _service.QueryAsync(appId, "SELECT ?"));
        missingPos.IsValidation.ShouldBeTrue();

        var missingNum = await Should.ThrowAsync<AppSqlException>(() =>
            _service.QueryAsync(appId, "SELECT ?2", Params("only-one")));
        missingNum.IsValidation.ShouldBeTrue();

        var unboundNamed = await Should.ThrowAsync<AppSqlException>(() =>
            _service.QueryAsync(appId, "SELECT :missing"));
        unboundNamed.IsValidation.ShouldBeTrue();
    }

    [Fact]
    public async Task custom_database_limit_is_enforced_with_formatted_error()
    {
        var limited = new AppSqliteService(
            new ArtifactSettings { Root = _root },
            new AppStorageSettings { MaxDatabaseBytes = 1 * 1024 * 1024 });
        var appId = Guid.NewGuid();
        await limited.ExecAsync(appId, "CREATE TABLE big (id INTEGER PRIMARY KEY, body TEXT)", allowSchemaChanges: true);
        var chunk = new string('x', 200_000);

        var ex = await Should.ThrowAsync<AppSqlException>(async () =>
        {
            for (var i = 0; i < 10; i++)
                await limited.ExecAsync(appId, "INSERT INTO big (body) VALUES (?)", Params(chunk));
        });
        ex.Message.ShouldContain("1 MiB");
    }

    [Fact]
    public void app_storage_settings_formats_bytes_and_validates_bounds()
    {
        AppStorageSettings.FormatBytes(512).ShouldBe("512 B");
        AppStorageSettings.FormatBytes(64 * 1024).ShouldBe("64 KiB");
        AppStorageSettings.FormatBytes(256L * 1024 * 1024).ShouldBe("256 MiB");
        AppStorageSettings.FormatBytes(2L * 1024 * 1024 * 1024).ShouldBe("2 GiB");

        Should.NotThrow(() => new AppStorageSettings().Validate());
        Should.Throw<InvalidOperationException>(() => new AppStorageSettings { MaxDatabaseBytes = 512 }.Validate())
            .Message.ShouldContain(nameof(AppStorageSettings.MaxDatabaseBytes));
        Should.Throw<InvalidOperationException>(() => new AppStorageSettings { MaxFileBytes = 1024 }.Validate())
            .Message.ShouldContain(nameof(AppStorageSettings.MaxFileBytes));
        Should.Throw<InvalidOperationException>(() => new AppStorageSettings { MaxFilesPerApp = 0 }.Validate())
            .Message.ShouldContain(nameof(AppStorageSettings.MaxFilesPerApp));
        Should.Throw<InvalidOperationException>(() =>
            new AppStorageSettings { MaxFileBytes = 10 * 1024 * 1024, MaxTotalFileBytesPerApp = 5 * 1024 * 1024 }.Validate())
            .Message.ShouldContain(nameof(AppStorageSettings.MaxTotalFileBytesPerApp));
    }

    [Fact]
    public async Task exec_without_schema_permission_blocks_uninitialized_db_and_ddl_while_allowing_dml_and_autoincrement()
    {
        var appId = Guid.NewGuid();
        var dbPath = _service.GetDatabasePath(appId);

        // Uninitialized DB refuses non-manager exec with IsForbidden without creating file or directory.
        var uninit = await Should.ThrowAsync<AppSqlException>(() =>
            _service.ExecAsync(appId, "CREATE TABLE t (id INTEGER PRIMARY KEY)", allowSchemaChanges: false));
        uninit.IsForbidden.ShouldBeTrue();
        File.Exists(dbPath).ShouldBeFalse();
        Directory.Exists(Path.GetDirectoryName(dbPath)).ShouldBeFalse();

        // Manager initializes schema (with AUTOINCREMENT + an index so DROP INDEX can be tested too).
        await _service.ExecAsync(appId, """
            CREATE TABLE items (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL);
            CREATE INDEX idx_items_name ON items (name);
            """, allowSchemaChanges: true);

        // Non-manager DML (INSERT with AUTOINCREMENT -> sqlite_sequence update, UPDATE, DELETE) succeeds.
        var ins = await _service.ExecAsync(
            appId,
            "INSERT INTO items (name) VALUES (?)",
            Params("Sprout"),
            allowSchemaChanges: false);
        ins.RowsAffected.ShouldBe(1);
        ins.LastInsertRowId.ShouldBe(1);

        var upd = await _service.ExecAsync(
            appId,
            "UPDATE items SET name = ? WHERE id = ?",
            Params("Tomato", 1),
            allowSchemaChanges: false);
        upd.RowsAffected.ShouldBe(1);

        var del = await _service.ExecAsync(
            appId,
            "DELETE FROM items WHERE id = ?",
            Params(1),
            allowSchemaChanges: false);
        del.RowsAffected.ShouldBe(1);

        // All schema DDL statements are denied with IsForbidden == true.
        var blockedDdl = new[]
        {
            "CREATE TABLE extra (id INTEGER PRIMARY KEY)",
            "CREATE TABLE IF NOT EXISTS items (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
            "ALTER TABLE items ADD COLUMN note TEXT",
            "DROP TABLE items",
            "CREATE TRIGGER tr_items AFTER INSERT ON items BEGIN SELECT 1; END",
            "CREATE VIEW v_items AS SELECT * FROM items",
            "CREATE INDEX idx_items_id ON items (id)",
            "DROP INDEX idx_items_name",
            "REINDEX",
            "ANALYZE",
        };

        foreach (var sql in blockedDdl)
        {
            var ex = await Should.ThrowAsync<AppSqlException>(() =>
                _service.ExecAsync(appId, sql, allowSchemaChanges: false));
            ex.IsForbidden.ShouldBeTrue($"Expected IsForbidden for: {sql}");
        }

        // Non-schema sandbox blocks remain IsForbidden == false (400).
        var sandboxEx = await Should.ThrowAsync<AppSqlException>(() =>
            _service.ExecAsync(appId, "PRAGMA journal_mode = WAL", allowSchemaChanges: false));
        sandboxEx.IsForbidden.ShouldBeFalse();
    }
}
