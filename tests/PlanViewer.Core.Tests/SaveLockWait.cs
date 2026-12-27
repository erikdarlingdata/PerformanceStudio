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

    /// <summary>Runs <paramref name="save"/> with a folder where the lock file goes.</summary>
    public static void WhereNoneCanBeHad(string lockPath, Action save)
    {
        File.Delete(lockPath);
        var folder = Directory.CreateDirectory(lockPath);
        try
        {
            save();
        }
        finally
        {
            folder.Delete();
        }
    }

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

        // Set by the save's own thread: a save elsewhere in the test run is not this one.
        var refused = false;
        SettingsFileStore.LockRefused = () =>
        {
            if (Thread.CurrentThread == thread)
                Volatile.Write(ref refused, true);
        };

        try
        {
            using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var theirs = read();
                thread.Start();
                SpinWait.SpinUntil(() => Volatile.Read(ref refused) || !thread.IsAlive, TimeSpan.FromMinutes(1));
                Assert.True(Volatile.Read(ref refused), "the save must find the lock held and wait");
                write(theirs);
            }

            thread.Join();
        }
        finally
        {
            SettingsFileStore.LockRefused = null;
        }

        Assert.Null(failure);
    }
}
