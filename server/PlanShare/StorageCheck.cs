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
    /// The production limit: 1,800 MiB of pages in use. Two sums set it, using the limits in
    /// <see cref="ShareLimits"/>.
    /// (a) It must hold everything the daily budgets let in, with 10 percent to spare. Short shares (up
    /// to 7 days) from 8 UTC days can be alive at once: 36 MiB x 8 = 288 MiB. Long shares (up to 365
    /// days) from 366 days: 3 MiB x 366 = 1,098 MiB. Page views are kept 90 days, 2,000 a day, at most
    /// 1,300 bytes a row with multi-byte text: 180,000 x 1,300 = 223 MiB. Together 1,609 MiB; with 10
    /// percent to spare (x 1.1), 1,770 MiB, under the limit.
    /// (b) The 40 GB disk (38 GB, 28 GiB set aside here) also holds a nightly job's 14 compressed dumps
    /// of the database and up to 3 uncompressed copies made at deploy time. Random printable text
    /// compresses only to about 82 percent. So the disk holds the store x (1 + 14 x 0.82 + 3) = 15.48
    /// times its size: at 1,800 MiB that is 27,864 MiB, 27.2 GiB, which fits in 28 GiB. 1,852 MiB is the
    /// most that fits.
    /// The old limit of 10 GiB could not be reached before the disk was full.
    /// </summary>
    public const long DefaultMaxBytes = 1800L * 1024 * 1024;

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
