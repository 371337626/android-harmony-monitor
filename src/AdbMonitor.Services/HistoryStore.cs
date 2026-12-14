using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Channels;
using System.Threading.Tasks;
using AdbMonitor.Core;
using AdbMonitor.Core.Models;
using Microsoft.Data.Sqlite;

namespace AdbMonitor.Services;

/// <summary>
/// SQLite 历史记录存储（对应 services/history_service.py HistoryStore）。
/// Worker 不直接写 SQLite；采集循环 → Channel → HistoryWriter → SQLite。
/// </summary>
public sealed class HistoryStore
{
    private const string Schema =
        """
        CREATE TABLE IF NOT EXISTS device_history (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            serial TEXT NOT NULL,
            timestamp INTEGER NOT NULL,
            cpu_usage REAL,
            memory_usage REAL,
            cpu_temperature REAL,
            gpu_temperature REAL,
            battery_percent REAL,
            screen_on INTEGER
        );
        CREATE INDEX IF NOT EXISTS idx_device_history_serial_time
            ON device_history(serial, timestamp);
        """;

    private readonly string _dbPath;
    private readonly object _lock = new();
    public int MaxPoints { get; set; }

    public HistoryStore(string? dbPath = null)
    {
        // 延迟读取配置，保证测试可替换路径
        _dbPath = dbPath ?? AppConfig.HistoryDbPath;
        MaxPoints = AppConfig.MaxHistoryPoints;
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = Schema;
            cmd.ExecuteNonQuery();
        }
    }

    private SqliteConnection Connect()
    {
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var pragma1 = conn.CreateCommand();
        pragma1.CommandText = "PRAGMA journal_mode=WAL;";
        pragma1.ExecuteNonQuery();
        using var pragma2 = conn.CreateCommand();
        pragma2.CommandText = "PRAGMA synchronous=NORMAL;";
        pragma2.ExecuteNonQuery();
        return conn;
    }

    // ---------- 写入（单条） ----------

    public long Insert(HistoryPoint point)
    {
        lock (_lock)
        {
            using var conn = Connect();
            long rowId;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    """
                    INSERT INTO device_history
                        (serial, timestamp, cpu_usage, memory_usage,
                         cpu_temperature, gpu_temperature, battery_percent, screen_on)
                    VALUES ($serial, $timestamp, $cpu, $mem, $cput, $gput, $bat, $screen)
                    """;
                cmd.Parameters.AddWithValue("$serial", point.Serial);
                cmd.Parameters.AddWithValue("$timestamp", (long)point.Timestamp);
                cmd.Parameters.AddWithValue("$cpu", (object?)point.CpuUsage ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$mem", (object?)point.MemoryUsage ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$cput", (object?)point.CpuTemperature ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$gput", (object?)point.GpuTemperature ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$bat", (object?)point.BatteryPercent ?? DBNull.Value);
                // True=1 / False=0 / null=NULL（禁止用 0 伪装未知）
                cmd.Parameters.AddWithValue("$screen",
                    point.ScreenOn == null ? DBNull.Value : (object)(point.ScreenOn.Value ? 1 : 0));
                cmd.ExecuteNonQuery();
                using var lastIdCmd = conn.CreateCommand();
                lastIdCmd.CommandText = "SELECT last_insert_rowid();";
                rowId = Convert.ToInt64(lastIdCmd.ExecuteScalar());
            }
            // 超上限的设备删最旧（FIFO 保留最新）
            TrimSerialLocked(conn, point.Serial, MaxPoints);
            return rowId;
        }
    }

    // ---------- 读取 ----------

    public List<HistoryPoint> ListPoints(string serial, double? sinceTs = null)
    {
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                SELECT id, serial, timestamp, cpu_usage, memory_usage,
                       cpu_temperature, gpu_temperature, battery_percent, screen_on
                FROM device_history WHERE serial = $serial
                """;
            if (sinceTs != null) cmd.CommandText += " AND timestamp >= $since";
            cmd.CommandText += " ORDER BY timestamp DESC, id DESC";
            cmd.Parameters.AddWithValue("$serial", serial);
            if (sinceTs != null) cmd.Parameters.AddWithValue("$since", (long)sinceTs.Value);
            return ReadPoints(cmd);
        }
    }

    public List<HistoryRow> ListPointsTyped(string serial, double? sinceTs = null)
    {
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                SELECT id, serial, timestamp, cpu_usage, memory_usage,
                       cpu_temperature, gpu_temperature, battery_percent, screen_on
                FROM device_history WHERE serial = $serial
                """;
            if (sinceTs != null) cmd.CommandText += " AND timestamp >= $since";
            cmd.CommandText += " ORDER BY timestamp DESC, id DESC";
            cmd.Parameters.AddWithValue("$serial", serial);
            if (sinceTs != null) cmd.Parameters.AddWithValue("$since", (long)sinceTs.Value);
            var rows = new List<HistoryRow>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new HistoryRow(
                    reader.GetInt64(0),
                    reader.GetDouble(2),
                    !reader.IsDBNull(3) ? reader.GetDouble(3) : null,
                    !reader.IsDBNull(4) ? reader.GetDouble(4) : null,
                    !reader.IsDBNull(5) ? reader.GetDouble(5) : null,
                    !reader.IsDBNull(6) ? reader.GetDouble(6) : null,
                    !reader.IsDBNull(7) ? reader.GetDouble(7) : null,
                    !reader.IsDBNull(8) ? reader.GetBoolean(8) : null));
            }
            return rows;
        }
    }

    private static List<HistoryPoint> ReadPoints(SqliteCommand cmd)
    {
        var outList = new List<HistoryPoint>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            outList.Add(new HistoryPoint(
                reader.GetDouble(2),
                reader.GetString(1),
                !reader.IsDBNull(3) ? reader.GetDouble(3) : null,
                !reader.IsDBNull(4) ? reader.GetDouble(4) : null,
                !reader.IsDBNull(5) ? reader.GetDouble(5) : null,
                !reader.IsDBNull(6) ? reader.GetDouble(6) : null,
                !reader.IsDBNull(7) ? reader.GetDouble(7) : null,
                !reader.IsDBNull(8) ? reader.GetBoolean(8) : null));
        }
        return outList;
    }

    public int CountSerial(string serial)
    {
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM device_history WHERE serial = $serial";
            cmd.Parameters.AddWithValue("$serial", serial);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    public int CountTotal()
    {
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM device_history";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    public List<string> SerialsWithHistory()
    {
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT serial FROM device_history ORDER BY serial";
            var list = new List<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(reader.GetString(0));
            return list;
        }
    }

    // ---------- 上限裁剪 ----------

    private static void TrimSerialLocked(SqliteConnection conn, string serial, int limit)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            DELETE FROM device_history
            WHERE serial = $serial AND id IN (
                SELECT id FROM device_history WHERE serial = $serial
                ORDER BY timestamp DESC, id DESC
                LIMIT -1 OFFSET $limit
            )
            """;
        cmd.Parameters.AddWithValue("$serial", serial);
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.ExecuteNonQuery();
    }

    public int TrimSerial(string serial, int limit)
    {
        lock (_lock)
        {
            using var conn = Connect();
            var before = CountSerialLocked(conn, serial);
            TrimSerialLocked(conn, serial, limit);
            var after = CountSerialLocked(conn, serial);
            return before - after;
        }
    }

    public int TrimAllToMax(int limit)
    {
        var total = 0;
        lock (_lock)
        {
            foreach (var serial in SerialsWithHistory())
                total += TrimSerial(serial, limit);
        }
        return total;
    }

    private static int CountSerialLocked(SqliteConnection conn, string serial)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM device_history WHERE serial = $serial";
        cmd.Parameters.AddWithValue("$serial", serial);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // ---------- 删除 ----------

    public int DeleteOne(long rowId)
    {
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM device_history WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", rowId);
            return cmd.ExecuteNonQuery();
        }
    }

    public int DeleteSerial(string serial)
    {
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM device_history WHERE serial = $serial";
            cmd.Parameters.AddWithValue("$serial", serial);
            return cmd.ExecuteNonQuery();
        }
    }

    public int DeleteAll()
    {
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM device_history";
            return cmd.ExecuteNonQuery();
        }
    }

    public void Vacuum()
    {
        lock (_lock)
        {
            using var conn = Connect();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "VACUUM";
            cmd.ExecuteNonQuery();
        }
    }

    // ---------- 空间统计 ----------

    public long FileSizeBytes()
    {
        long total = 0;
        foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { total += new FileInfo(p).Length; } catch (FileNotFoundException) { }
        }
        return total;
    }

    public double FileSizeMb() => Math.Round(FileSizeBytes() / 1024.0 / 1024.0, 2);
}

/// <summary>带 id 的历史行（给表格行 delete 按钮用）。</summary>
public sealed record HistoryRow(
    long Id, double Timestamp, double? CpuUsage, double? MemoryUsage, double? CpuTemperature,
    double? GpuTemperature, double? BatteryPercent, bool? ScreenOn);

/// <summary>
/// 后台单线程消费 HistoryChannel，写入 SQLite（对应 HistoryWriter）。
/// 全局唯一，多条 queue 消费到同一个 store；关闭时 drain 或丢弃按需选择。
/// </summary>
public sealed class HistoryWriter : IAsyncDisposable
{
    private readonly HistoryStore _store;
    private readonly Channel<HistoryPoint> _channel;
    private readonly Task _task;
    private readonly CancellationTokenSource _cts = new();

    public HistoryWriter(HistoryStore store)
    {
        _store = store;
        _channel = Channel.CreateBounded<HistoryPoint>(new BoundedChannelOptions(4096)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        _task = Task.Run(RunAsync);
    }

    public void Submit(HistoryPoint point)
    {
        // 队列满则丢弃最旧点（不阻塞采集线程，丢数据好过阻塞）
        _channel.Writer.TryWrite(point);
    }

    private async Task RunAsync()
    {
        var reader = _channel.Reader;
        try
        {
            while (await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var point))
                {
                    try { _store.Insert(point); }
                    catch (Exception)
                    {
                        // 写 SQLite 失败（磁盘满等）不影响采集线程；丢这条继续
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // drain=false 停止路径
        }
    }

    /// <summary>优雅停止；drain=true 时先消费完队列剩余点再退出。</summary>
    public async Task StopAsync(bool drain)
    {
        if (drain)
        {
            _channel.Writer.TryComplete();
            try { await _task.ConfigureAwait(false); } catch { }
        }
        else
        {
            _cts.Cancel();
            _channel.Writer.TryComplete();
            try { await _task.ConfigureAwait(false); } catch { }
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync(drain: true));
}
