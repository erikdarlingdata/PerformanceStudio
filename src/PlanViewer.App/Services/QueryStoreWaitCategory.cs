using System;

namespace PlanViewer.App.Services;

/// <summary>
/// The Query Store category of a wait type, so that a wait in a plan has the name and the colour its category has on
/// the Query Store charts. The mapping is the table in Microsoft's page for sys.query_store_wait_stats.
/// </summary>
internal static class QueryStoreWaitCategory
{
    /// <summary>The <c>wait_category_desc</c> of <paramref name="waitType"/>. A type the table does not list is Unknown.</summary>
    public static string Of(string waitType)
    {
        var type = waitType.ToUpperInvariant();
        bool Starts(string prefix) => type.StartsWith(prefix, StringComparison.Ordinal);

        /* The names Microsoft lists in full come first: several of them also match a wildcard of another category. */
        return type switch
        {
            "SOS_SCHEDULER_YIELD" => "CPU",
            "THREADPOOL" => "Worker Thread",
            "RESOURCE_SEMAPHORE_QUERY_COMPILE" => "Compilation",
            "TRANSACTION_MUTEX" => "Transaction",
            "LAZYWRITER_SLEEP" or "SQLTRACE_BUFFER_FLUSH" or "SQLTRACE_INCREMENTAL_FLUSH_SLEEP"
                or "SQLTRACE_WAIT_ENTRIES" or "FT_IFTS_SCHEDULER_IDLE_WAIT" or "XE_DISPATCHER_WAIT"
                or "REQUEST_FOR_DEADLOCK_SEARCH" or "LOGMGR_QUEUE" or "ONDEMAND_TASK_QUEUE"
                or "CHECKPOINT_QUEUE" or "XE_TIMER_EVENT" => "Idle",
            "LOGMGR" or "LOGBUFFER" or "LOGMGR_RESERVE_APPEND" or "LOGMGR_FLUSH" or "LOGMGR_PMM_LOG"
                or "CHKPT" or "WRITELOG" => "Tran Log IO",
            "ASYNC_NETWORK_IO" or "NET_WAITFOR_PACKET" or "PROXY_NETWORK_IO"
                or "EXTERNAL_SCRIPT_NETWORK_IOF" => "Network IO",
            "CXCONSUMER" or "CXPACKET" or "CXSYNC_CONSUMER" or "CXSYNC_PORT" or "EXCHANGE" => "Parallelism",
            "RESOURCE_SEMAPHORE" or "CMEMTHREAD" or "CMEMPARTITIONED" or "EE_PMOLOCK" or "MEMORY_ALLOCATION_EXT"
                or "RESERVED_MEMORY_ALLOCATION_EXT" or "MEMORY_GRANT_UPDATE" => "Memory",
            "WAITFOR" or "WAIT_FOR_RESULTS" or "BROKER_RECEIVE_WAITFOR" => "User Wait",
            "TRACEWRITE" or "SQLTRACE_LOCK" or "SQLTRACE_FILE_BUFFER" or "SQLTRACE_FILE_WRITE_IO_COMPLETION"
                or "SQLTRACE_FILE_READ_IO_COMPLETION" or "SQLTRACE_PENDING_BUFFER_WRITERS" or "SQLTRACE_SHUTDOWN"
                or "QUERY_TRACEOUT" or "TRACE_EVTNOTIFF" => "Tracing",
            "FT_RESTART_CRAWL" or "FULLTEXT GATHERER" or "MSSEARCH" or "FT_METADATA_MUTEX" or "FT_IFTSHC_MUTEX"
                or "FT_IFTSISM_MUTEX" or "FT_IFTS_RWLOCK" or "FT_COMPROWSET_RWLOCK" or "FT_MASTER_MERGE"
                or "FT_PROPERTYLIST_CACHE" or "FT_MASTER_MERGE_COORDINATOR"
                or "PWAIT_RESOURCE_SEMAPHORE_FT_PARALLEL_QUERY_SYNC" => "Full Text Search",
            "ASYNC_IO_COMPLETION" or "IO_COMPLETION" or "BACKUPIO" or "WRITE_COMPLETION" or "IO_QUEUE_LIMIT"
                or "IO_RETRY" => "Other Disk IO",
            "REPLICA_WRITES" or "FCB_REPLICA_WRITE" or "FCB_REPLICA_READ" or "PWAIT_HADRSIM" => "Replication",
            "LOG_RATE_GOVERNOR" or "POOL_LOG_RATE_GOVERNOR" or "HADR_THROTTLE_LOG_RATE_GOVERNOR"
                or "INSTANCE_LOG_RATE_GOVERNOR" => "Log Rate Governor",

            _ when Starts("LCK_M_") => "Lock",
            _ when Starts("LATCH_") => "Latch",
            _ when Starts("PAGELATCH_") => "Buffer Latch",
            _ when Starts("PAGEIOLATCH_") => "Buffer IO",
            _ when Starts("CLR") || Starts("SQLCLR") => "SQL CLR",
            _ when Starts("DBMIRROR") => "Mirroring",
            _ when Starts("XACT") || Starts("DTC") || Starts("TRAN_MARKLATCH_") || Starts("MSQL_XACT_") => "Transaction",
            _ when Starts("SLEEP_") => "Idle",
            _ when Starts("PREEMPTIVE_") => "Preemptive",
            _ when Starts("BROKER_") => "Service Broker",
            _ when Starts("HT") || Starts("BMP") || Starts("BP") => "Parallelism",
            _ when Starts("SE_REPL_") || Starts("REPL_") || Starts("HADR_") || Starts("PWAIT_HADR_") => "Replication",
            _ when Starts("RBIO_RG_") => "Log Rate Governor",
            _ => "Unknown"
        };
    }

    /// <summary>
    /// The theme token a category is drawn in. Idle and User Wait have none, as Query Store's charts leave those
    /// two out.
    /// </summary>
    public static string BrushKey(string category) =>
        category is "Idle" or "User Wait" ? "WaitCategory.Others" : $"WaitCategory.{category}";
}
