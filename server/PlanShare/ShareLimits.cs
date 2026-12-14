namespace PlanShare;

/// <summary>
/// The default limits on what the store takes in. <see cref="StorageCheck.DefaultMaxBytes"/> explains how
/// they relate to the size limit. Kept apart from Program.cs so that a test can check the sums.
/// </summary>
internal static class ShareLimits
{
    private const long MiB = 1024 * 1024;

    /// <summary>
    /// A share is charged to the budgets as at least this many bytes, whatever its body length: a stored
    /// row costs about 150 bytes before the body, so very many tiny shares would fill the store while
    /// charging almost nothing.
    /// </summary>
    public const long MinShareCharge = 4096;

    /// <summary>
    /// Longest a share can live: the web page's longest choice (1 year). A longer request is shortened
    /// to this.
    /// </summary>
    public const int MaxTtlDays = 365;

    // Plan data stored per UTC day, whatever expiry a share asks for. A client's allowance is a small part
    // of the global one, so that one client cannot use up everyone's sharing for the day: one client may
    // take at most a third of the global budget. The client budget is above the 10 MiB body limit, so one
    // full-size share is always accepted for a client with a fresh budget. These budgets do not by
    // themselves keep the store under StorageCheck.DefaultMaxBytes: the size limit does that.
    public const long ClientDailyBytes = 12 * MiB;
    public const long GlobalDailyBytes = 36 * MiB;

    // Page views stored per UTC day. Real traffic is about 2,800 views over the whole history of the
    // site. A client at the per-minute limit would otherwise use the whole global allowance in hours.
    public const long ClientDailyEvents = 200;
    public const long GlobalDailyEvents = 2000;

    /// <summary>Days page views are kept (the hourly cleanup deletes older rows).</summary>
    public const int EventRetentionDays = 90;

    /// <summary>
    /// Most a page-view row can take: a 128-character path of 3-byte characters (384 bytes), a
    /// 253-character referrer host of 3-byte characters (759), the 16-character visitor hash, the
    /// 28-character timestamp, the row header (about 13), and the entry in the timestamp index (about
    /// 40), which is 1,240; rounded up.
    /// </summary>
    public const long MaxEventRowBytes = 1300;
}
