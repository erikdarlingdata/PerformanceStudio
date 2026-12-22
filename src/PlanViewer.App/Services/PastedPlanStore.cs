using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace PlanViewer.App.Services;

/// <summary>
/// Keeps pasted plans across a restart (#925): one file per open pasted plan tab under
/// <see cref="AppSettingsService.PastedPlanDirectory"/>, and a <c>plan:&lt;guid&gt;</c> entry on
/// the <c>open_tabs</c> list. A pasted plan is in no file, and closing the app does not ask about
/// it, so it is kept until its tab is closed.
///
/// <para>A plan is written once, when it is pasted. It can be tens of MB, so the write and the
/// delete run off the UI thread, one after the other in the order asked. <see cref="Flush"/> waits
/// for them before the process ends. The size cap is the one the app already has for any plan,
/// <see cref="PlanViewer.Core.Services.PlanXml.MaxCharacters"/>: a longer one does not open.</para>
///
/// <para>The folder is not the scratch folder on purpose. A release before #925 skips the
/// <c>plan:</c> entry and never looks here, so its sweep of the scratch folder cannot delete a
/// kept plan.</para>
/// </summary>
internal static class PastedPlanStore
{
    internal const string EntryPrefix = "plan:";

    private const string Extension = ".sqlplan";

    /// <summary>
    /// The last write or delete asked for. Each one starts when the one before it ends. Only the
    /// UI thread asks, so the field has no lock.
    /// </summary>
    private static Task _pending = Task.CompletedTask;

    /// <summary>The <c>open_tabs</c> entry for a kept plan.</summary>
    internal static string EntryFor(Guid id) => EntryPrefix + id.ToString("N");

    /// <summary>Whether an <c>open_tabs</c> entry names a kept plan.</summary>
    internal static bool TryParseEntry(string? entry, out Guid id)
    {
        id = default;
        return entry != null
            && entry.StartsWith(EntryPrefix, StringComparison.Ordinal)
            && Guid.TryParse(entry.AsSpan(EntryPrefix.Length), out id);
    }

    /// <summary>Where a kept plan lives on disk.</summary>
    internal static string PathFor(Guid id) =>
        Path.Combine(AppSettingsService.PastedPlanDirectory, id.ToString("N") + Extension);

    /// <summary>Writes a pasted plan in the background.</summary>
    internal static void Write(Guid id, string xml)
    {
        // Read on the caller's thread: the test host can move the folder under a queued write.
        var directory = AppSettingsService.PastedPlanDirectory;
        var path = PathFor(id);
        Queue(() =>
        {
            ScratchBufferStore.EnsurePrivateDirectory(directory);
            AtomicFile.WriteAllText(path, xml);
        });
    }

    /// <summary>Deletes a kept plan, after any write of it that is still running.</summary>
    internal static void Delete(Guid id)
    {
        var path = PathFor(id);
        Queue(() => File.Delete(path));
    }

    /// <summary>Waits until every write and delete asked for is done.</summary>
    internal static void Flush() => _pending.Wait();

    /// <summary>The kept plans on disk, for a start that does not know the saved tab list (#813).</summary>
    internal static List<Guid> List() => ScratchBufferStore.ListIds(AppSettingsService.PastedPlanDirectory, Extension);

    /// <summary>Deletes the plans that no tab has referred to for the whole grace period.</summary>
    internal static void SweepAllExcept(IReadOnlyCollection<Guid> referenced) =>
        ScratchBufferStore.Sweep(AppSettingsService.PastedPlanDirectory, Extension, referenced);

    private static void Queue(Action work) =>
        _pending = _pending.ContinueWith(
            _ =>
            {
                try
                {
                    work();
                }
                catch
                {
                    // Best-effort, as for the scratch buffers: keeping a plan must never end the app.
                }
            },
            TaskScheduler.Default);
}
