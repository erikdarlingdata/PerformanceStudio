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
    /// (a) It is the bound on the store. The daily budgets do not keep the store under it: a share can
    /// live up to 365 days whatever its size, so 36 MiB a day (the global budget) could add up to far more
    /// than 1,800 MiB. At the global budget used in full every day, the store reaches the limit in about
    /// 50 days (1,800 / 36). That is accepted. At the limit, new shares are refused (507) until the
    /// cleanup deletes expired plans. No accepted share is removed before the expiry its sender chose.
    /// So a full store costs people the ability to share for a time. It does not cost them shares they
    /// already made. Page views are not stored while the store is full either (the event endpoint
    /// answers 200 and drops them), so the dashboard shows none for that time. Reading shares, the
    /// cleanup and deletes need no room and keep working. This was chosen so that every expiry the web
    /// page offers (1 day to 1 year) works for any plan the
    /// 10 MiB body limit accepts. Page views alone are kept 90 days, 2,000 a day, at most 1,300 bytes a
    /// row with multi-byte text: 180,000 x 1,300 = 223 MiB, well under the limit.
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
