using System.IO;
using Island.Core.Monitoring;
using Microsoft.Data.Sqlite;

namespace Island.App.Services;

/// <summary>
/// 跨平台只读 SQLite 查询实现（供 OpenCode / MiniMax Code / ZCode / Codex 本地数据库统计）。
/// 严格 Mode=ReadOnly + Pooling=False，绝不修改或锁住工具正在写入的数据库与 WAL 文件。
/// </summary>
public sealed class SqliteReadOnlyRunner : IReadOnlySqliteRunner
{
    private const int MaxResultRows = 50_000;

    public IReadOnlyList<Dictionary<string, object?>> Query(string dbPath, string sql)
    {
        var rows = new List<Dictionary<string, object?>>();
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            return rows;

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Default,
            Pooling = false,
            DefaultTimeout = 2,
        };

        for (int attempt = 0; attempt < 2; attempt++)
        {
            rows.Clear();
            try
            {
                using var con = new SqliteConnection(csb.ToString());
                con.Open();
                using (var pragma = con.CreateCommand())
                {
                    pragma.CommandText = "PRAGMA query_only = ON; PRAGMA busy_timeout = 1500;";
                    pragma.ExecuteNonQuery();
                }
                using var cmd = con.CreateCommand();
                cmd.CommandText = sql;
                cmd.CommandTimeout = 3;
                using var reader = cmd.ExecuteReader();
                int fieldCount = reader.FieldCount;
                while (reader.Read() && rows.Count < MaxResultRows)
                {
                    var row = new Dictionary<string, object?>(fieldCount, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < fieldCount; i++)
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    rows.Add(row);
                }
                return rows;
            }
            catch (SqliteException ex) when (attempt == 0 && ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY / SQLITE_LOCKED
            {
                System.Threading.Thread.Sleep(80);
            }
            catch
            {
                break;
            }
        }

        return rows;
    }
}
