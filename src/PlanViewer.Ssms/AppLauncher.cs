using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace PlanViewer.Ssms
{
    /// <summary>
    /// Finds and launches Performance Studio with a plan file.
    /// If the app is already running, sends the file via named pipe
    /// so it opens as a new tab instead of a new window.
    /// </summary>
    internal static class AppLauncher
    {
        private const string ExeName = "PlanViewer.App.exe";
        // The app's pipe has this name and the desktop session's id. v1.35.0 and older serve the name alone.
        private const string PipeName = "SQLPerformanceStudio_OpenFile";
        private const string RegistryKey = @"SOFTWARE\DarlingData\SQLPerformanceStudio";
        private const string RegistryValue = "InstallPath";

        /// <summary>
        /// Saves plan XML to a temp .sqlplan file and returns the path.
        /// Uses a cryptographically random name so the filename can't be predicted
        /// or preempted by another local process (e.g. planting a symlink at the
        /// expected path before the write lands). FileMode.CreateNew refuses to
        /// overwrite a pre-existing file, closing the race further.
        /// </summary>
        public static string SavePlanToTemp(string planXml)
        {
            SweepOldTempPlans(Path.GetTempPath());

            var tempPath = Path.Combine(Path.GetTempPath(), HandoffFileName.Create());
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs))
            {
                writer.Write(planXml);
            }
            return tempPath;
        }

        /// <summary>
        /// Deletes plan files this extension left in %TEMP% on earlier runs. Each
        /// one holds the query text and any literal parameter values from the plan,
        /// so they should not accumulate at rest indefinitely. Only a name the extension
        /// writes now counts: a user can type the names that earlier releases wrote, and a plan
        /// the user saved there is not ours to delete.
        ///
        /// Swept on the way in rather than deleted after launch: the file is handed
        /// to another process to open, so removing it immediately would race the
        /// app's read. Anything older than the cutoff has certainly been read.
        /// Best-effort throughout - a file we cannot delete (still open, denied)
        /// must never break opening a plan.
        /// </summary>
        internal static void SweepOldTempPlans(string folder)
        {
            try
            {
                var cutoff = DateTime.UtcNow.AddHours(-1);
                foreach (var path in Directory.GetFiles(folder, HandoffFileName.SearchPattern))
                {
                    try
                    {
                        if (HandoffFileName.IsMatch(path) && File.GetLastWriteTimeUtc(path) < cutoff)
                            File.Delete(path);
                    }
                    catch
                    {
                        // In use or access denied — leave it and move on.
                    }
                }
            }
            catch
            {
                // Temp directory unreadable — cleanup is not worth failing over.
            }
        }

        /// <summary>
        /// Opens the file in Performance Studio. If the app is already running,
        /// sends the file path via named pipe (opens as a new tab). Otherwise
        /// launches a new instance.
        /// Returns true if the file was sent or launched successfully.
        /// </summary>
        public static bool LaunchApp(string filePath)
        {
            // Try sending to an already-running instance first
            if (TrySendToRunningInstance(filePath))
                return true;

            // No running instance — launch a new one
            string appPath = FindApp();
            if (appPath == null)
                return false;

            Process.Start(new ProcessStartInfo
            {
                FileName = appPath,
                Arguments = "\"" + filePath + "\"",
                UseShellExecute = false
            });

            return true;
        }

        /// <summary>
        /// Tries to send a file path to an already-running instance via named pipe.
        /// Returns true if the message was delivered. Only an app in this desktop session gets it.
        /// </summary>
        internal static bool TrySendToRunningInstance(
            string filePath, string pipeName = PipeName, int? desktopSession = null)
        {
            int session;
            using (var process = Process.GetCurrentProcess())
                session = desktopSession ?? process.SessionId;

            // The second wait is short, because an app that runs has answered or is there by now.
            return TrySend(filePath, pipeName + "_" + session, 1000, session)
                || TrySend(filePath, pipeName, 100, session);
        }

        private static bool TrySend(string filePath, string pipeName, int timeoutMilliseconds, int session)
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out))
                {
                    client.Connect(timeoutMilliseconds);

                    // The older name is shared by every session on the machine.
                    if (!GetNamedPipeServerSessionId(client.SafePipeHandle, out var serverSession)
                        || serverSession != (uint)session)
                        return false;

                    // A pipe of this name that another account created first must not get
                    // the path. Returning false launches the app instead.
                    if (!IsOwnedByCurrentUser(client))
                        return false;

                    using (var writer = new StreamWriter(client))
                    {
                        writer.WriteLine(filePath);
                        writer.Flush();
                    }
                }
                return true;
            }
            catch
            {
                // Pipe not available — app isn't running
                return false;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);

        /// <summary>
        /// True when the pipe's owner is this user. The app creates its pipe with .NET's
        /// CurrentUserOnly option, which makes the owner the creating token's owner: the
        /// user, or the Administrators group when the app runs elevated. So the owner is
        /// compared with this token's user and with its owner, and an elevated SSMS still
        /// reaches an app that is not elevated. .NET Framework has no CurrentUserOnly
        /// option on the client, so this is the same check done by hand.
        /// </summary>
        private static bool IsOwnedByCurrentUser(NamedPipeClientStream client)
        {
            var owner = client.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            using (var identity = WindowsIdentity.GetCurrent())
            {
                return owner != null
                    && (owner.Equals(identity.User) || owner.Equals(identity.Owner));
            }
        }

        private static string FindApp()
        {
            // Order matters. PATH is searched last because any writable directory
            // on it is enough to hijack the launch: drop a PlanViewer.App.exe there
            // and SSMS runs it instead of the installed app. The registry value is
            // written by our own installer, and the common locations are the real
            // install paths, so both are trusted ahead of it.

            // 1. Registry (written by the installer)
            string registryPath = GetRegistryPath();
            if (registryPath != null)
                return registryPath;

            // 2. Known install locations
            string commonPath = FindInCommonLocations();
            if (commonPath != null)
                return commonPath;

            // 3. PATH, as a last resort
            string pathResult = FindOnPath();
            if (pathResult != null)
                return pathResult;

            return null;
        }

        private static string GetRegistryPath()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RegistryKey))
                {
                    if (key != null)
                    {
                        var value = key.GetValue(RegistryValue) as string;
                        if (!string.IsNullOrEmpty(value))
                        {
                            var exePath = Path.Combine(value, ExeName);
                            if (File.Exists(exePath))
                                return exePath;
                        }
                    }
                }
            }
            catch
            {
                // Registry access might fail
            }

            return null;
        }

        private static string FindOnPath()
        {
            var pathVar = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathVar))
                return null;

            foreach (var dir in pathVar.Split(';'))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), ExeName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // Invalid path entry
                }
            }

            return null;
        }

        private static string FindInCommonLocations()
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            var candidates = new[]
            {
                // The release Setup.exe (Velopack) installs per user. The folder's root holds
                // Update.exe and a launcher stub; the app itself is in current\, which every
                // update replaces in place, so this path survives updates.
                Path.Combine(localAppData, "PerformanceStudio", "current", ExeName),
                Path.Combine(localAppData, "Programs", "SQLPerformanceStudio", ExeName),
                Path.Combine(localAppData, "Programs", "plan-b", ExeName),
                Path.Combine(programFiles, "DarlingData", "SQLPerformanceStudio", ExeName),
                Path.Combine(programFilesX86, "DarlingData", "SQLPerformanceStudio", ExeName),
                Path.Combine(programFiles, "Performance Studio", ExeName),
                Path.Combine(programFilesX86, "Performance Studio", ExeName),
                // Legacy install paths — kept so existing installs still launch:
                Path.Combine(programFiles, "SQL Performance Studio", ExeName),
                Path.Combine(programFilesX86, "SQL Performance Studio", ExeName),
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        /// <summary>
        /// Shows a file picker so the user can locate the app manually.
        /// Saves the chosen path to the registry for next time.
        /// Returns the exe path, or null if the user cancelled or chose another file.
        /// </summary>
        public static string BrowseForApp()
        {
            using (var dialog = new System.Windows.Forms.OpenFileDialog())
            {
                dialog.Title = "Locate Performance Studio";
                dialog.Filter = "Performance Studio|PlanViewer.App.exe";
                dialog.FileName = ExeName;

                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK
                    && File.Exists(dialog.FileName))
                {
                    return UseChosenFile(dialog.FileName, SaveRegistryPath,
                        message => System.Windows.Forms.MessageBox.Show(
                            message,
                            "Performance Studio",
                            System.Windows.Forms.MessageBoxButtons.OK,
                            System.Windows.Forms.MessageBoxIcon.Warning));
                }
            }

            return null;
        }

        /// <summary>
        /// Takes the file chosen in the picker. Only the folder is saved, and the next lookup
        /// looks for PlanViewer.App.exe in it, so a file of another name is refused. A typed
        /// name gets past the picker's filter.
        /// </summary>
        internal static string UseChosenFile(string path, Action<string> saveDirectory, Action<string> showError)
        {
            if (!string.Equals(Path.GetFileName(path), ExeName, StringComparison.OrdinalIgnoreCase))
            {
                showError("That file is not " + ExeName + ":\n" + path);
                return null;
            }

            // Save the directory to registry so we find it automatically next time
            saveDirectory(Path.GetDirectoryName(path));
            return path;
        }

        private static void SaveRegistryPath(string directory)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RegistryKey))
                {
                    key?.SetValue(RegistryValue, directory);
                }
            }
            catch
            {
                // Best effort — registry write might fail
            }
        }
    }
}
