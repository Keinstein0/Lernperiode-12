using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using newrouter.data;

namespace newrouter.Tests;

internal sealed class TestDbHelper : IDisposable
{
    public string DbPath { get; }
    public RouterDb Db { get; }

    public TestDbHelper()
    {
        DbPath = Path.Combine(Path.GetTempPath(), $"newrouter-test-{Guid.NewGuid():N}.db");
        Db = new RouterDb(DbPath);
    }

    public IConfiguration CreateConfiguration(int heartbeatTimeoutSeconds = 90) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = DbPath,
                ["Registry:HeartbeatTimeoutSeconds"] = heartbeatTimeoutSeconds.ToString()
            })
            .Build();

    public void Dispose()
    {
        var connString = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Pooling = true
        }.ToString();

        using (var conn = new SqliteConnection(connString))
        {
            SqliteConnection.ClearPool(conn);
        }

        TryDelete(DbPath);
        TryDelete(DbPath + "-wal");
        TryDelete(DbPath + "-shm");
        TryDelete(DbPath + ".signing.pem");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock errors
        }
    }
}
