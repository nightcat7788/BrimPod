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
    public IReadOnlyList<Dictionary<string, object?>> Query(string dbPath, string sql)
    {
        var rows = new List<Dictionary<string, object?>>();
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            return rows;

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 2,
        };

        try
        {
            using var con = new SqliteConnection(csb.ToString());
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 3;
            using var reader = cmd.ExecuteReader();
            int fieldCount = reader.FieldCount;
            while (reader.Read())
            {
                var row = new Dictionary<string, object?>(fieldCount, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < fieldCount; i++)
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
        }
        catch { }

        return rows;
    }
}
