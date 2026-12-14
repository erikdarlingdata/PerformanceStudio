using Microsoft.Data.Sqlite;

namespace PlanShare;

/// <summary>
/// Tells whether the plan database has reached its size limit. Size means the pages in use:
/// (page_count - freelist_count) * page_size. The freelist is left out on purpose, because
/// deleting expired plans returns their pages to it and the file itself does not shrink, so
/// the file length would stay above the limit after cleanup had freed the room.
/// </summary>
internal sealed class StorageCheck
{
    /// <summary>
    /// The production limit: 2 GiB of pages in use. The production disk is 40 GB, and a nightly job
    /// keeps 14 compressed dumps of this database on the same disk. Text that cannot be compressed
    /// stays near 75 percent of its size, so a full store costs about 1 + 14 x 0.75 = 11.5 times its
    /// size on disk, and with one copy made at deploy time, 12.5 times. At 2 GiB that is about 25 GiB:
    /// it leaves room for the operating system and the logs. The old limit of 10 GiB could not be
    /// reached before the disk was full.
    /// </summary>
    public const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;

    private readonly string _connectionString;
    private readonly long _maxBytes;

    public StorageCheck(string connectionString, long maxBytes)
    {
        _connectionString = connectionString;
        _maxBytes = maxBytes;
    }

    public long UsedBytes()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var pageCount = Pragma(conn, "page_count");
        var freePages = Pragma(conn, "freelist_count");
        var pageSize = Pragma(conn, "page_size");
        return (pageCount - freePages) * pageSize;
    }

    /// <summary>True at or above the limit.</summary>
    public bool IsFull() => UsedBytes() >= _maxBytes;

    private static long Pragma(SqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA {name};";
        return (long)cmd.ExecuteScalar()!;
    }
}
