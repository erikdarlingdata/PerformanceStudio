using System;
using System.IO;
using System.Threading;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>The settings stores' save lock, for the tests that hold it or change how long a save waits.</summary>
internal sealed class SaveLockWait : IDisposable
{
    private readonly TimeSpan _was = SettingsFileStore.LockWait;

    public static SaveLockWait Of(TimeSpan wait)
    {
        var restore = new SaveLockWait();
        SettingsFileStore.LockWait = wait;
        return restore;
    }

    public void Dispose() => SettingsFileStore.LockWait = _was;

    /// <summary>
    /// Plays another copy that saves: it takes the lock and reads, <paramref name="save"/> starts
    /// on a thread and has to wait, then the other copy writes what it read with its change and
    /// lets the lock go.
    /// </summary>
    public static void WhileHeld<T>(string lockPath, Action save, Func<T> read, Action<T> write)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                save();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var theirs = read();
            thread.Start();
            Assert.False(thread.Join(TimeSpan.FromMilliseconds(500)), "the save must wait for the lock");
            write(theirs);
        }

        thread.Join();
        Assert.Null(failure);
    }
}
