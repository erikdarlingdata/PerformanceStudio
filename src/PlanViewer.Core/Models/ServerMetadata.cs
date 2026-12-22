using System.Collections.Generic;

namespace PlanViewer.Core.Models;

public class ServerMetadata
{
    /// <summary>What every screen and report prints for a value that was tried and not read.</summary>
    public const string NotReadNote = "could not be read";

    /// <summary>What they print for the database when the server has no row for it.</summary>
    public const string NotAvailableNote = "not available";

    // Instance
    public string? ServerName { get; set; }
    public string? ProductVersion { get; set; }
    public string? ProductLevel { get; set; }
    public string? Edition { get; set; }
    /// <summary>An Azure or Fabric service, Managed Instance included.</summary>
    public bool IsAzure { get; set; }
    /// <summary>
    /// <c>SERVERPROPERTY('EngineEdition')</c>, the server's own answer to what it is. Null when it
    /// was not read.
    /// </summary>
    public int? EngineEdition { get; set; }

    // Hardware. 0 means unknown: reading it needs VIEW SERVER STATE.
    public int CpuCount { get; set; }
    public long PhysicalMemoryMB { get; set; }
    /// <summary>The hardware read was tried and failed, so the two values above are not known.</summary>
    public bool HardwareUnavailable { get; set; }

    // Instance settings
    /// <summary>The settings read was tried and failed, so the three values below are not known.</summary>
    public bool SettingsUnavailable { get; set; }
    public int MaxDop { get; set; }
    public int CostThresholdForParallelism { get; set; }
    public long MaxServerMemoryMB { get; set; }

    // Database-level (refreshed on DB context switch)
    public DatabaseMetadata? Database { get; set; }

    /// <summary>
    /// A copy of the server facts that can take its own <see cref="Database"/>. A plan tab keeps
    /// one of these so a later database switch on the session's toolbar, which replaces
    /// <see cref="Database"/> on the session's own instance, does not change the facts the tab
    /// shows. The <see cref="DatabaseMetadata"/> object is shared, not copied: nothing edits one
    /// after it is fetched; a refresh replaces it.
    /// </summary>
    public ServerMetadata Clone() => (ServerMetadata)MemberwiseClone();

    /// <summary>The first part of <see cref="ProductVersion"/>, or 0 when it is not known.</summary>
    public int MajorVersion =>
        int.TryParse(ProductVersion?.Split('.')[0], out var major) ? major : 0;

    /// <summary>
    /// Whether sys.database_scoped_configurations is available (SQL 2016+ or Azure SQL).
    /// </summary>
    public bool SupportsScopedConfigs => HasAzureSqlViews || MajorVersion >= 13;

    /// <summary>
    /// Whether sys.query_store_wait_stats is available (SQL 2017+ or Azure SQL).
    /// </summary>
    public bool SupportsQueryStoreWaitStats => HasAzureSqlViews || MajorVersion >= 14;

    /* Azure SQL reports version 12 and has both views. Synapse (6, and 11 with the Fabric
       warehouse) does not, so there the version still decides. */
    private bool HasAzureSqlViews => IsAzure && EngineEdition is not (6 or 11);
}

public class DatabaseMetadata
{
    /// <summary>The server returned no row for the database, so nothing below it is known.</summary>
    public bool Unavailable { get; set; }
    public string Name { get; set; } = "";
    public int CompatibilityLevel { get; set; }
    public string CollationName { get; set; } = "";

    // Isolation — notable if on
    public int SnapshotIsolationState { get; set; }
    public bool IsReadCommittedSnapshotOn { get; set; }

    // Stats — notable if off
    public bool IsAutoCreateStatsOn { get; set; }
    public bool IsAutoUpdateStatsOn { get; set; }

    // Stats async — notable if on
    public bool IsAutoUpdateStatsAsyncOn { get; set; }

    // Parameterization — notable if on
    public bool IsParameterizationForced { get; set; }

    // Database-scoped configs (2016+/Azure). Empty means all defaults, unless the read failed.
    public List<ScopedConfigItem> NonDefaultScopedConfigs { get; set; } = new();
    public bool ScopedConfigsUnavailable { get; set; }
}

public class ScopedConfigItem
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string? ValueForSecondary { get; set; }
}
