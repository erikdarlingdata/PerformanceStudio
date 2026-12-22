using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Packaging;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PlanViewer.Ssms.Installer
{
    class Program
    {
        // The VSIXInstaller of each supported SSMS version, newest first. SSMS 21 installs under Release\. The
        // SSMS 21 path without Release\ is the one earlier versions of this installer checked; it stays in case
        // an install uses it.
        static readonly (string Label, string VsixInstallerPath)[] SsmsVersions =
        {
            ("SSMS 22", @"C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\VSIXInstaller.exe"),
            ("SSMS 21", @"C:\Program Files\Microsoft SQL Server Management Studio 21\Release\Common7\IDE\VSIXInstaller.exe"),
            ("SSMS 21", @"C:\Program Files\Microsoft SQL Server Management Studio 21\Common7\IDE\VSIXInstaller.exe"),
        };

        // The SSMS versions found, newest first, each with the first of its VSIXInstaller paths that exists.
        internal static (string Label, string VsixInstallerPath)[] FindSsms(Func<string, bool> exists) =>
            SsmsVersions
                .Where(v => exists(v.VsixInstallerPath))
                .GroupBy(v => v.Label)
                .Select(g => g.First())
                .ToArray();

        // The lines to print when no supported SSMS is found: where the installer looked, and what to do instead.
        internal static string[] NotFoundMessage() =>
            new[] { "ERROR: No supported SSMS installation found.", "Supported: SSMS 21, SSMS 22", "The installer looked for these files:" }
                .Concat(SsmsVersions.Select(v => "  " + v.VsixInstallerPath))
                .Concat(new[]
                {
                    "If SSMS is installed in another folder, this installer cannot find it.",
                    "Double-click PlanViewer.Ssms.vsix to install the extension without this installer."
                })
                .ToArray();

        // Relationship types and content type of the OPC package signature.
        const string SignatureRelationshipPrefix = "http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/";
        const string OriginRelationship = SignatureRelationshipPrefix + "origin";
        const string CertificateRelationship = SignatureRelationshipPrefix + "certificate";
        const string CertificateContentType = "application/vnd.openxmlformats-package.digital-signature-certificate";

        // The one ZIP entry that OPC does not treat as a part.
        const string ContentTypesEntry = "[Content_Types].xml";

        // The source of the relationships of the package itself.
        static readonly Uri PackageRoot = new Uri("/", UriKind.Relative);

        static int Main(string[] args)
        {
            if (args.Length > 0 && string.Equals(args[0], "--verify-only", StringComparison.OrdinalIgnoreCase))
                return VerifyOnly(args.Length > 1 ? args[1] : null);

            Console.WriteLine("===========================================");
            Console.WriteLine(" Performance Studio — SSMS Extension");
            Console.WriteLine("===========================================");
            Console.WriteLine();

            var vsixPath = FindVsix(args, AppDomain.CurrentDomain.BaseDirectory);
            if (vsixPath == null)
            {
                foreach (var line in VsixNotFoundMessage(args))
                    Console.WriteLine(line);
                WaitForKey();
                return 1;
            }

            Console.WriteLine($"VSIX: {vsixPath}");
            Console.WriteLine();

            var installed = FindSsms(File.Exists);
            if (installed.Length == 0)
            {
                foreach (var line in NotFoundMessage())
                    Console.WriteLine(line);
                WaitForKey();
                return 1;
            }

            string tempDir = null;
            bool anyFailed = false;
            // The handle on the file that gets installed. It stays open until VSIXInstaller exits, so the
            // file cannot be replaced or deleted, and its folder cannot be renamed, in the meantime.
            FileStream heldVsix = null;
            try
            {
                var installerCert = GetSigner(Assembly.GetExecutingAssembly().Location);
                if (installerCert == null)
                {
                    Console.WriteLine("This installer is not signed, so the VSIX signature is not checked.");
                    Console.WriteLine();
                }
                else
                {
                    // A signed installer installs only a VSIX signed with the same certificate.
                    // The check runs on a private copy, and that copy is the file that gets installed.
                    string error;
                    try
                    {
                        tempDir = Path.Combine(Path.GetTempPath(), "PlanViewerSsms-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(tempDir);
                        var copy = Path.Combine(tempDir, Path.GetFileName(vsixPath));
                        File.Copy(vsixPath, copy);
                        vsixPath = copy;
                        // Hold the copy before the check, so the bytes that are checked are the bytes that get installed.
                        heldVsix = HoldFile(copy);
                        error = CheckVsix(copy, installerCert);
                    }
                    catch (Exception ex)
                    {
                        error = $"the installer failed to copy the file for the check ({ex.Message})";
                    }

                    if (error != null)
                    {
                        Console.WriteLine($"ERROR: {Path.GetFileName(vsixPath)} failed the signature check: {error}.");
                        Console.WriteLine("Nothing was installed.");
                        Console.WriteLine("Download InstallSsmsExtension.exe and PlanViewer.Ssms.vsix again from the same release, and keep them in one folder.");
                        Console.WriteLine("You can also double-click PlanViewer.Ssms.vsix to install it.");
                        WaitForKey();
                        return 1;
                    }

                    Console.WriteLine("The VSIX is signed with the same certificate as this installer.");
                    Console.WriteLine();
                }

                if (heldVsix == null)
                {
                    try
                    {
                        heldVsix = HoldFile(vsixPath);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"ERROR: Could not open {Path.GetFileName(vsixPath)} for reading ({ex.Message}).");
                        Console.WriteLine("Nothing was installed.");
                        WaitForKey();
                        return 1;
                    }
                }

                // One VSIXInstaller run installs into every SSMS version that the VSIX supports, so only the
                // newest SSMS's VSIXInstaller runs, and Windows asks for permission once.
                var labels = string.Join(" and ", installed.Select(v => v.Label));
                Console.WriteLine($"Found {labels} — installing...");
                Console.WriteLine("  Windows will ask for permission once, to run Microsoft's VSIX installer.");

                // Only Microsoft's VSIXInstaller runs elevated. This installer does not.
                var psi = new ProcessStartInfo
                {
                    FileName = installed[0].VsixInstallerPath,
                    Arguments = $"/admin \"{vsixPath}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                };

                try
                {
                    var proc = Process.Start(psi);
                    proc.WaitForExit();

                    var outcome = DescribeExitCode(proc.ExitCode, labels);
                    Console.WriteLine("  " + outcome.Line);
                    if (!outcome.Installed)
                        anyFailed = true;
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
                {
                    Console.WriteLine("  Cancelled at the Windows prompt. Nothing was installed.");
                    anyFailed = true;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  FAILED: {ex.Message}");
                    anyFailed = true;
                }
                Console.WriteLine();
            }
            finally
            {
                // Release the file before the folder is deleted.
                heldVsix?.Dispose();
                DeleteFolder(tempDir);
            }

            if (anyFailed)
            {
                Console.WriteLine("One or more installations failed.");
                WaitForKey();
                return 1;
            }

            Console.WriteLine("Done. Restart SSMS to activate the extension.");
            WaitForKey();
            return 0;
        }

        // What an exit code of VSIXInstaller means: whether the extension is installed, and the line to print.
        // Each code is the ErrorCode of one of VSIXInstaller's exceptions.
        internal static (bool Installed, string Line) DescribeExitCode(int exitCode, string labels)
        {
            if (exitCode == 0)
                return (true, $"OK — installed into {labels}. Restart SSMS to activate.");
            // AlreadyInstalledException: VSIXInstaller had nothing to do.
            if (exitCode == 1001)
                return (true, "OK — the extension is already installed. Nothing was changed.");

            string reason;
            switch (exitCode)
            {
                case 1021: // UnsupportedProduct
                case 2003: // NoApplicableSKUs
                    reason = " The extension does not support the installed version of SSMS.";
                    break;
                case 1023: // FilesInUse
                case 2004: // BlockingProcesses
                    reason = " Close SSMS and run this installer again.";
                    break;
                case 2005: // UserCancelled
                    reason = " The installation was cancelled.";
                    break;
                default:
                    reason = "";
                    break;
            }
            return (false, $"FAILED (exit code {exitCode}).{reason}");
        }

        // Exit codes of --verify-only. The release workflow reads them: any non-zero code means the signed
        // pair is not used.
        internal const int VerifyBadInput = 1;
        internal const int VerifyInstallerNotSigned = 2;

        // Checks the VSIX against this installer's certificate without installing anything.
        // Returns 0 only when the installer is signed and the VSIX passes the check.
        internal static int VerifyOnly(string vsixPath)
        {
            if (vsixPath == null || !File.Exists(vsixPath))
            {
                Console.WriteLine("ERROR: --verify-only needs the path of a .vsix file.");
                return VerifyBadInput;
            }

            var installerCert = GetSigner(Assembly.GetExecutingAssembly().Location);
            if (installerCert == null)
            {
                Console.WriteLine("ERROR: This installer is not signed, so the VSIX signature cannot be checked.");
                return VerifyInstallerNotSigned;
            }

            var error = CheckVsix(vsixPath, installerCert);
            if (error != null)
            {
                Console.WriteLine($"ERROR: {Path.GetFileName(vsixPath)} failed the signature check: {error}.");
                return 1;
            }

            Console.WriteLine("The VSIX is signed with the same certificate as this installer.");
            return 0;
        }

        // The Authenticode certificate of the installer, or null when the installer is not signed.
        // This reads the certificate only. It does not validate the signature.
        internal static X509Certificate GetSigner(string exePath)
        {
            try { return X509Certificate.CreateFromSignedFile(exePath); }
            catch (CryptographicException) { return null; }
        }

        // Returns null when the VSIX passes, or a short reason when it does not. The VSIX passes when it has
        // exactly one valid signature, made with installerCert, and the signature covers every entry in the ZIP file.
        internal static string CheckVsix(string vsixPath, X509Certificate installerCert)
        {
            try
            {
                // One read of the file feeds both views of it: the OPC package and the raw ZIP entries.
                var file = File.ReadAllBytes(vsixPath);
                using (var package = Package.Open(new MemoryStream(file), FileMode.Open, FileAccess.Read))
                {
                    var manager = new PackageDigitalSignatureManager(package);
                    if (manager.Signatures.Count == 0)
                        return "the file is not signed";
                    if (manager.Signatures.Count > 1)
                        return "the file has more than one signature";

                    // Compare the certificate first, so that a file from another signer is rejected before the
                    // signature is verified. The whole certificate must match, not only its thumbprint.
                    // The verification below uses this same Signer. A signature that holds no certificate has
                    // nothing to compare, and VerifySignatures reports it as CertificateRequired.
                    var signature = manager.Signatures[0];
                    var certificate = installerCert.GetRawCertData();
                    if (signature.Signer == null)
                        return $"the signature is not valid ({VerifyResult.CertificateRequired})";
                    if (!signature.Signer.GetRawCertData().SequenceEqual(certificate))
                        return "the file is signed with a different certificate than this installer";

                    var result = manager.VerifySignatures(false);
                    if (result != VerifyResult.Success)
                        return $"the signature is not valid ({result})";

                    var uncovered = FindUncovered(file, package, manager, signature, certificate);
                    if (uncovered.Count > 0)
                        return "the signature does not cover " + string.Join(", ", uncovered.Take(3)) + (uncovered.Count > 3 ? $" and {uncovered.Count - 3} more" : "");

                    return null;
                }
            }
            catch (Exception ex)
            {
                return $"the installer failed to read the file ({ex.Message})";
            }
        }

        // Lists what the signature does not cover. The list starts from the raw ZIP entries, not from the parts that
        // OPC finds. Names are compared exactly, so names that differ only in case are different names. Every entry
        // must be one of these:
        //   - a part that the signature signs;
        //   - [Content_Types].xml;
        //   - a relationship part that the signature covers, or that belongs to the origin part or the signature part;
        //   - the origin part, when it is signed or empty;
        //   - the signature part;
        //   - a certificate part that holds exactly the certificate of the installer.
        // A relationship part is covered when it is signed whole, or when the signature selects every relationship
        // in it. The origin relationship of the package is the one exception: some signers add it after signing, so
        // it needs no cover. The relationships of the origin part and the signature part may point only to entries
        // in this list. An entry is never classified by parsing what is in it. The only reads are the checks that the
        // origin part is empty and that a certificate part is the certificate of the installer.
        static List<string> FindUncovered(byte[] file, Package package, PackageDigitalSignatureManager manager, PackageDigitalSignature signature, byte[] certificate)
        {
            var signedNames = new HashSet<string>(signature.SignedParts.Select(EntryName), StringComparer.Ordinal);
            var originName = EntryName(manager.SignatureOrigin);
            var signatureName = EntryName(signature.SignaturePart.Uri);

            // A certificate part is the target of a certificate relationship from the signature part and has the certificate content type.
            var certificateNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rel in signature.SignaturePart.GetRelationshipsByType(CertificateRelationship))
            {
                if (rel.TargetMode != TargetMode.Internal)
                    continue;
                var target = PackUriHelper.ResolvePartUri(signature.SignaturePart.Uri, rel.TargetUri);
                if (package.PartExists(target) && string.Equals(package.GetPart(target).ContentType, CertificateContentType, StringComparison.OrdinalIgnoreCase))
                    certificateNames.Add(EntryName(target));
            }

            // Relationship parts. Signers differ in how they cover them: some sign the whole part, some select
            // single relationships.
            var allowed = new HashSet<string>(signedNames, StringComparer.Ordinal) { ContentTypesEntry, signatureName };
            var selected = new HashSet<string>(signature.SignedRelationshipSelectors.SelectMany(s => s.Select(package)).Select(RelationshipKey));
            var sources = new List<(Uri Uri, IEnumerable<PackageRelationship> Relationships)> { (PackageRoot, package.GetRelationships()) };
            foreach (var part in package.GetParts().Where(p => !PackUriHelper.IsRelationshipPartUri(p.Uri)))
                sources.Add((part.Uri, part.GetRelationships()));

            var relationshipFindings = new List<string>();
            var explained = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                var sourceName = EntryName(source.Uri);
                var relationshipsName = EntryName(PackUriHelper.GetRelationshipPartUri(source.Uri));
                if (sourceName == originName || sourceName == signatureName)
                {
                    // These two relationship parts are unsigned. Where their relationships point is checked below.
                    allowed.Add(relationshipsName);
                    continue;
                }

                if (signedNames.Contains(relationshipsName))
                    continue;

                var covered = true;
                foreach (var rel in source.Relationships)
                {
                    var isOrigin = sourceName.Length == 0 && rel.RelationshipType == OriginRelationship && rel.TargetMode == TargetMode.Internal
                        && EntryName(PackUriHelper.ResolvePartUri(source.Uri, rel.TargetUri)) == originName;
                    if (isOrigin || selected.Contains(RelationshipKey(rel)))
                        continue;
                    relationshipFindings.Add($"relationship {rel.Id} of {rel.SourceUri}");
                    covered = false;
                }

                if (covered)
                    allowed.Add(relationshipsName);
                else
                    explained.Add(relationshipsName);
            }

            var uncovered = new List<string>();
            var accepted = new HashSet<string>(StringComparer.Ordinal);
            using (var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read))
            {
                // Names that differ only in case are one file when the VSIX is unpacked on Windows.
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                {
                    var name = entry.FullName;
                    if (!seen.Add(name))
                        uncovered.Add(Display(name) + " (a second entry with the same name)");
                    else if (allowed.Contains(name)
                        || (name == originName && HasContent(entry, new byte[0]))
                        || (certificateNames.Contains(name) && HasContent(entry, certificate)))
                        accepted.Add(name);
                    else if (!explained.Contains(name))
                        uncovered.Add(Display(name));
                }
            }

            uncovered.Sort(StringComparer.Ordinal);
            uncovered.AddRange(relationshipFindings);

            foreach (var partUri in new[] { manager.SignatureOrigin, signature.SignaturePart.Uri })
            {
                if (!package.PartExists(partUri))
                    continue;
                foreach (var rel in package.GetPart(partUri).GetRelationships())
                {
                    if (rel.TargetMode != TargetMode.Internal || !accepted.Contains(EntryName(PackUriHelper.ResolvePartUri(rel.SourceUri, rel.TargetUri))))
                        uncovered.Add($"relationship {rel.Id} of {rel.SourceUri}");
                }
            }

            return uncovered;
        }

        // The name of the ZIP entry that holds a part: the part name without its leading slash.
        // The package itself has the name "".
        static string EntryName(Uri partUri)
        {
            var name = partUri.OriginalString;
            if (!name.StartsWith("/", StringComparison.Ordinal))
                throw new InvalidDataException($"the part name {name} is not valid");
            return name.Substring(1);
        }

        static string RelationshipKey(PackageRelationship rel) => rel.SourceUri + " " + rel.Id;

        // True when the entry holds exactly these bytes. It reads no more than one byte past the expected length.
        static bool HasContent(ZipArchiveEntry entry, byte[] expected)
        {
            using (var stream = entry.Open())
            {
                var actual = new byte[expected.Length + 1];
                var length = 0;
                int read;
                while (length < actual.Length && (read = stream.Read(actual, length, actual.Length - length)) > 0)
                    length += read;
                return length == expected.Length && actual.Take(length).SequenceEqual(expected);
            }
        }

        // An entry name as it appears in a message, like a part name. Control characters and long names are cut down.
        static string Display(string entryName)
        {
            var shown = new string(entryName.Select(c => char.IsControl(c) ? '?' : c).ToArray());
            return "/" + (shown.Length > 80 ? shown.Substring(0, 80) + "..." : shown);
        }

        // Windows error code for a declined UAC prompt.
        const int ErrorCancelled = 1223;

        // Opens the file for reading and refuses every other writer, deleter and renamer while the handle is open.
        // The caller keeps the handle open until VSIXInstaller has finished with the file. Other readers, such as
        // VSIXInstaller itself, can still open it.
        internal static FileStream HoldFile(string path) =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        static void DeleteFolder(string path)
        {
            if (path == null)
                return;
            try { Directory.Delete(path, true); } catch { }
        }

        // The VSIX to install, or null when there is none. A path argument is the only file asked for: when it
        // does not exist, no other file is installed in its place.
        internal static string FindVsix(string[] args, string exeDir)
        {
            // 1. Explicit argument
            if (args.Length > 0)
                return File.Exists(args[0]) ? Path.GetFullPath(args[0]) : null;

            // 2. Same directory as this exe
            var candidate = Path.Combine(exeDir, "PlanViewer.Ssms.vsix");
            if (File.Exists(candidate))
                return candidate;

#if DEBUG
            // 3. Dev builds only: look in common build output locations relative
            //    to exe. A release build uses only the argument or the exe's folder.
            foreach (var sub in new[] { ".", @"..\bin\Release", @"..\bin\Debug" })
            {
                candidate = Path.GetFullPath(Path.Combine(exeDir, sub, "PlanViewer.Ssms.vsix"));
                if (File.Exists(candidate))
                    return candidate;
            }
#endif

            return null;
        }

        // The lines to print when FindVsix returns null.
        internal static string[] VsixNotFoundMessage(string[] args) =>
            args.Length > 0
                ? new[]
                {
                    $"ERROR: Could not find the file: {args[0]}",
                    "Nothing was installed. If the path has spaces, put it in quotes."
                }
                : new[]
                {
                    "ERROR: Could not find PlanViewer.Ssms.vsix.",
                    "Place it in the same folder as this installer, or pass the path as an argument."
                };

        static void WaitForKey()
        {
            Console.WriteLine();
            Console.WriteLine("Press any key to exit...");
            try { Console.ReadKey(true); } catch { }
        }
    }
}
