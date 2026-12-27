using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PlanViewer.Ssms
{
    /// <summary>
    /// The names of the temp files that hand a plan from the SSMS extension to the app. This
    /// one file is compiled into both, so the extension's sweep and the app's delete know the
    /// same names. It has to compile as C# 7.3 for the extension.
    /// </summary>
    internal static class HandoffFileName
    {
        /// <summary>For Directory.GetFiles. It finds more than <see cref="IsMatch"/> accepts.</summary>
        internal const string SearchPattern = "ssms_plan_*.sqlplan";

        private static readonly Regex Written = new Regex(
            @"\Assms_plan_[0-9a-f]{32}\.sqlplan\z", RegexOptions.CultureInvariant);

        /*
         *   The 8 characters (a-z, 0-5) of Path.GetRandomFileName that earlier releases wrote. Words
         *   such as "baseline" and "version2" have that shape too, so a digit with a letter
         *   somewhere after it is asked for. About one random name in four has none and is kept.
         *   The date and time that the first releases wrote.
         */
        private static readonly Regex WrittenEarlier = new Regex(
            @"\Assms_plan_(?:(?=[a-z]*[0-5]+[a-z])[a-z0-5]{8}|[0-9]{8}_[0-9]{6})\.sqlplan\z",
            RegexOptions.CultureInvariant);

        /// <summary>A new name that another process cannot guess.</summary>
        internal static string Create()
        {
            var random = new byte[16];
            using (var generator = RandomNumberGenerator.Create())
            {
                generator.GetBytes(random);
            }

            return "ssms_plan_" + new Guid(random).ToString("N") + ".sqlplan";
        }

        /// <summary>True for a name that <see cref="Create"/> makes.</summary>
        internal static bool IsMatch(string path)
        {
            return Written.IsMatch(Path.GetFileName(path));
        }

        /// <summary>
        /// True for a file that a version of the extension has just handed over. A user can type the
        /// names of earlier releases ("q1report"), so those count only within an hour of the write.
        /// </summary>
        internal static bool IsHandoff(string path, DateTime lastWriteUtc, DateTime utcNow)
        {
            return IsMatch(path)
                || (WrittenEarlier.IsMatch(Path.GetFileName(path))
                    && (utcNow - lastWriteUtc).Duration() < TimeSpan.FromHours(1));
        }
    }
}
