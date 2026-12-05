using Microsoft.Data.Sqlite;

namespace newrouter.data;

/// <summary>
/// Manages SQLite connections and idempotent schema initialization for the router.
/// </summary>
public sealed class RouterDb
{
    private readonly string _connectionString;

    public string DbPath { get; }

    public RouterDb(IConfiguration configuration)
        : this(ResolveDbPath(configuration))
    {
    }

    public RouterDb(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            throw new ArgumentException("Database path must not be empty.", nameof(dbPath));
        }

        DbPath = dbPath;

        if (!string.Equals(dbPath, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = true
        }.ToString();

        Initialize();
    }

    public SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        ExecuteNonQuery(conn, "PRAGMA busy_timeout = 5000;");
        return conn;
    }

    private void Initialize()
    {
        using var conn = OpenConnection();
        ExecuteNonQuery(conn, """
            PRAGMA journal_mode = WAL;

            CREATE TABLE IF NOT EXISTS nodes (
                node_id              TEXT PRIMARY KEY,
                host_url             TEXT NOT NULL,
                capabilities_json    TEXT NOT NULL,
                workspace_modes_json TEXT NOT NULL,
                agent_card_json      TEXT NOT NULL,
                status               INTEGER NOT NULL,
                last_seen_ms         INTEGER NOT NULL,
                embedding            BLOB NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_nodes_status_last_seen
                ON nodes (status, last_seen_ms);

            CREATE TABLE IF NOT EXISTS task_routes (
                task_id        TEXT PRIMARY KEY,
                node_id        TEXT NOT NULL,
                context_id     TEXT NULL,
                caller_node_id TEXT NULL,
                created_at_ms  INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_task_routes_node_id
                ON task_routes (node_id);

            CREATE INDEX IF NOT EXISTS idx_task_routes_context_id
                ON task_routes (context_id);
            """);

        // Added later (R4): the jti of the one heartbeat token that is currently valid per node.
        AddColumnIfMissing(conn, "nodes", "token_jti", "TEXT NULL");
    }

    private static void AddColumnIfMissing(SqliteConnection conn, string table, string column, string definition)
    {
        using var check = conn.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $column;";
        check.Parameters.AddWithValue("$column", column);
        if (Convert.ToInt64(check.ExecuteScalar()) == 0)
        {
            ExecuteNonQuery(conn, $"ALTER TABLE {table} ADD COLUMN {column} {definition};");
        }
    }

    private static string ResolveDbPath(IConfiguration configuration)
    {
        var configured = configuration["Database:Path"];
        return string.IsNullOrWhiteSpace(configured) ? "data/router.db" : configured;
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
