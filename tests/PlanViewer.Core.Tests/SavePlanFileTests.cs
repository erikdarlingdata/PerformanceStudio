using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PlanViewer.App.Controls;

namespace PlanViewer.Core.Tests;

/// <summary>The Save .sqlplan button (#1047), with the picker's answer put in by the test.</summary>
public class SavePlanFileTests
{
    [Fact]
    public void ThePlanOnScreenAtTheClickIsTheOneSaved()
    {
        WithViewer((viewer, path) =>
        {
            var clicked = viewer.RawXml!;
            var picker = new TaskCompletionSource<PlanViewerControl.SaveTarget?>();
            viewer.PickSaveTarget = (_, _) => picker.Task;
            Click(viewer);

            viewer.Clear();
            Assert.True(viewer.LoadPlan(Plan("lazy_spool_plan.sqlplan"), "newer"));
            Assert.NotEqual(clicked, viewer.RawXml);
            picker.SetResult(new(path, () => throw new InvalidOperationException("the path is enough")));
            HeadlessUi.WaitUntil(() => File.Exists(path), "the plan is not saved");

            Assert.Equal(clicked, File.ReadAllText(path));
        });
    }

    /// <summary>The write in place, which a full disk cuts off half way, is not used for a local file.</summary>
    [Fact]
    public void AnExistingFileIsNeverLeftHalfWritten()
    {
        WithViewer((viewer, path) =>
        {
            File.WriteAllText(path, "the plan that was there");
            viewer.PickSaveTarget = (_, _) => Task.FromResult<PlanViewerControl.SaveTarget?>(
                new(path, () => Task.FromResult<Stream>(new FullDisk(path))));
            var written = false;
            var write = viewer.WritePlanFile;
            viewer.WritePlanFile = (p, xml) => { write(p, xml); written = true; };
            Click(viewer);
            HeadlessUi.WaitUntil(() => written, "the plan is not saved");

            Assert.Equal(viewer.RawXml, File.ReadAllText(path));
        });
    }

    [Fact]
    public void ALocalFileIsNotWrittenOnTheUiThread()
    {
        WithViewer((viewer, path) =>
        {
            bool? onUiThread = null;
            viewer.WritePlanFile = (_, _) => onUiThread = Dispatcher.UIThread.CheckAccess();
            viewer.PickSaveTarget = (_, _) => Task.FromResult<PlanViewerControl.SaveTarget?>(
                new(path, () => throw new InvalidOperationException("the path is enough")));
            Click(viewer);
            HeadlessUi.WaitUntil(() => onUiThread != null, "the plan is not saved");

            Assert.False(onUiThread);
        });
    }

    [Fact]
    public void AStorageWithNoLocalPathGetsThePlanAsAStream()
    {
        WithViewer((viewer, path) =>
        {
            var closed = new TaskCompletionSource();
            viewer.PickSaveTarget = (_, _) => Task.FromResult<PlanViewerControl.SaveTarget?>(
                new(null, () => Task.FromResult<Stream>(new SlowDisk(path, closed))));
            Click(viewer);
            HeadlessUi.WaitFor(closed.Task);

            Assert.Equal(viewer.RawXml, File.ReadAllText(path));
        });
    }

    /// <summary>Ends each write after the click has returned, and says when the save has closed it.</summary>
    private sealed class SlowDisk(string path, TaskCompletionSource closed) : FileStream(path, FileMode.Create)
    {
        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(20, cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            closed.TrySetResult();
        }
    }

    /// <summary>Empties the file as it opens it, and fails the first write.</summary>
    private sealed class FullDisk(string path) : FileStream(path, FileMode.Create)
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("disk full");
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("disk full");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            throw new IOException("disk full");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("disk full");
    }

    private static void Click(PlanViewerControl viewer)
    {
        viewer.FindControl<Button>("SavePlanButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void WithViewer(Action<PlanViewerControl, string> body) => HeadlessUi.Run(() =>
    {
        var folder = Directory.CreateTempSubdirectory("saveplantest-").FullName;
        var viewer = new PlanViewerControl();
        var window = new Window { Content = viewer };
        window.Show();
        try
        {
            Assert.True(viewer.LoadPlan(Plan("key_lookup_plan.sqlplan"), "plan"));
            body(viewer, Path.Combine(folder, "saved.sqlplan"));
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, recursive: true);
        }
    });

    private static string Plan(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Plans", name))
            .Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
}
