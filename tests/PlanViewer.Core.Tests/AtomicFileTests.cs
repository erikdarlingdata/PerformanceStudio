using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// AtomicFile stages its write through a sibling <c>.tmp</c> and renames it into place so a
/// crash mid-write can't truncate the target file. That guarantee had a gap: the <c>.tmp</c> was
/// written with File.WriteAllText and renamed without ever being flushed to disk, so the bytes
/// could still be sitting in the OS write-behind cache when the rename landed — a power loss
/// right after a "successful" save could still leave the renamed file empty. These pin that the
/// fix (a FileStream, explicit encoding-preamble handling, and Flush(flushToDisk: true) before
/// the rename) writes the exact same bytes File.WriteAllText always did, for a null encoding, an
/// explicit BOM-emitting one, and a legacy single-byte code page.
/// </summary>
public class AtomicFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("atomicfiletest-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>The staging files a save left in this test's folder.</summary>
    private string[] Staged() => Directory.GetFiles(_folder, "performancestudio-save-*");

    private const string Contents = "SELECT 1; -- café";

    [Fact]
    public void NullEncodingMatchesFileWriteAllTextsDefaultUtf8NoBom()
    {
        var path = TempPath();
        var expectedPath = TempPath();
        try
        {
            AtomicFile.WriteAllText(path, Contents);
            File.WriteAllText(expectedPath, Contents);

            Assert.Equal(File.ReadAllBytes(expectedPath), File.ReadAllBytes(path));
            Assert.NotEqual(0xEF, File.ReadAllBytes(path)[0]); // no BOM
            Assert.Empty(Staged());
        }
        finally
        {
            File.Delete(path);
            File.Delete(expectedPath);
        }
    }

    [Fact]
    public void ExplicitBomEncodingMatchesFileWriteAllTextsPreamble()
    {
        var path = TempPath();
        var expectedPath = TempPath();
        try
        {
            AtomicFile.WriteAllText(path, Contents, Encoding.UTF8); // the BOM-emitting singleton
            File.WriteAllText(expectedPath, Contents, Encoding.UTF8);

            var bytes = File.ReadAllBytes(path);
            Assert.Equal(File.ReadAllBytes(expectedPath), bytes);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
            Assert.Empty(Staged());
        }
        finally
        {
            File.Delete(path);
            File.Delete(expectedPath);
        }
    }

    /// <summary>
    /// Latin-1 (ISO-8859-1 / code page 28591) rather than a Windows ANSI code page: it is a
    /// legacy single-byte encoding with no preamble, built into the runtime since .NET 5, and —
    /// unlike code page 1252 — needs no System.Text.Encoding.CodePages provider, so it behaves
    /// identically on the Ubuntu CI runner and here.
    /// </summary>
    [Fact]
    public void LegacyCodePageMatchesFileWriteAllTexts()
    {
        var path = TempPath();
        var expectedPath = TempPath();
        try
        {
            AtomicFile.WriteAllText(path, Contents, Encoding.Latin1);
            File.WriteAllText(expectedPath, Contents, Encoding.Latin1);

            Assert.Equal(File.ReadAllBytes(expectedPath), File.ReadAllBytes(path));
            Assert.Empty(Staged());
        }
        finally
        {
            File.Delete(path);
            File.Delete(expectedPath);
        }
    }

    /// <summary>
    /// Whatever File.WriteAllText does with text that has no UTF-8 form (a lone surrogate), the
    /// atomic version must do too. Its default encoding refuses such text rather than quietly
    /// writing U+FFFD, and a save-in-place that succeeded where it used to fail would change a
    /// character in the user's file without telling them.
    /// </summary>
    [Fact]
    public void UnencodableTextIsHandledExactlyAsFileWriteAllTextHandlesIt()
    {
        const string broken = "SELECT '\uD800';";
        var path = TempPath();
        var expectedPath = TempPath();
        try
        {
            var expected = Record.Exception(() => File.WriteAllText(expectedPath, broken));
            var actual = Record.Exception(() => AtomicFile.WriteAllText(path, broken));

            Assert.Equal(expected?.GetType(), actual?.GetType());
            if (expected == null)
                Assert.Equal(File.ReadAllBytes(expectedPath), File.ReadAllBytes(path));
            else
                Assert.False(File.Exists(path), "a refused write must not create the target");
        }
        finally
        {
            File.Delete(path);
            File.Delete(expectedPath);
        }
    }

    /// <summary>The returned hash is of the file as written, byte order mark and all.</summary>
    [Fact]
    public void TheReturnedHashIsTheHashOfTheBytesOnDisk()
    {
        var path = TempPath();
        try
        {
            foreach (var encoding in new[] { null, Encoding.UTF8, Encoding.Unicode, Encoding.Latin1 })
            {
                var hash = AtomicFile.WriteAllText(path, Contents, encoding);

                Assert.Equal(SHA256.HashData(File.ReadAllBytes(path)), hash);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void OverwritingAnExistingFileStillRoundTrips()
    {
        var path = TempPath();
        try
        {
            AtomicFile.WriteAllText(path, "first");
            AtomicFile.WriteAllText(path, Contents);

            Assert.Equal(Contents, File.ReadAllText(path));
            Assert.Empty(Staged());
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A move that fails must not leave the staged copy of the text beside the user's file. A
    /// directory at the target path makes the move fail on every platform.
    /// </summary>
    [Fact]
    public void AFailedMoveRemovesTheTempItCreatedAndRethrows()
    {
        var path = TempPath();
        Directory.CreateDirectory(path);
        try
        {
            // IOException or UnauthorizedAccessException, depending on the platform.
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(path, Contents));
            Assert.Empty(Staged());
            Assert.True(Directory.Exists(path), "the target must be untouched");
        }
        finally
        {
            Directory.Delete(path);
        }
    }

    /// <summary>
    /// A read-only target (a source-control file that is not checked out) is refused: by the move
    /// on Windows, and on Unix by the write access asked for first, because rename(2) alone would
    /// replace the file (#813). The original bytes stay and no .tmp is left in the folder.
    /// </summary>
    [Fact]
    public void AReadOnlyTargetKeepsItsBytesAndLeavesNoTemp()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.UserName == "root", "root can write any file");

        var path = TempPath();
        File.WriteAllText(path, "original");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(path, Contents));
            Assert.Empty(Staged());
            Assert.Equal("original", File.ReadAllText(path));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
    }

    /// <summary>
    /// On Windows a rename needs delete rights, which the owner of the folder has, and not write
    /// rights on the file. A file the user may only read is refused all the same.
    /// </summary>
    [Fact]
    public void AFileTheUserMayOnlyReadIsNotReplaced()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows permissions");
            return;
        }

        var path = TempPath();
        File.WriteAllText(path, "original");
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        var readOnly = new System.Security.AccessControl.FileSecurity();
        readOnly.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        readOnly.AddAccessRule(new(user.User!, System.Security.AccessControl.FileSystemRights.Read,
            System.Security.AccessControl.AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(readOnly);

        Assert.Throws<UnauthorizedAccessException>(() => AtomicFile.WriteAllText(path, Contents));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Empty(Staged());
    }

    /// <summary>A file of the user's own named as the old staging file was stays as it is (#1047).</summary>
    [Fact]
    public void AUsersOwnTmpFileBesideTheTargetIsKept()
    {
        var path = TempPath();
        var own = path + ".tmp";
        File.WriteAllText(own, "my backup");

        AtomicFile.WriteAllText(path, Contents);
        Assert.Equal(Contents, File.ReadAllText(path));
        Assert.Equal("my backup", File.ReadAllText(own));

        // Also when the save fails.
        var folder = TempPath();
        Directory.CreateDirectory(folder);
        File.WriteAllText(folder + ".tmp", "my backup");
        Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(folder, Contents));
        Assert.Equal("my backup", File.ReadAllText(folder + ".tmp"));
        Assert.Empty(Staged());
    }

    private string Make(string name, int daysOld)
    {
        var file = Path.Combine(_folder, name);
        File.WriteAllText(file, "x");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-daysOld));
        return file;
    }

    /// <summary>What a crash left in the app's own folders goes a day later, and nothing else does.</summary>
    [Fact]
    public void OnlyOldStagingFilesAreDeletedAsStranded()
    {
        var stranded = Make($"performancestudio-save-{Guid.NewGuid():N}.tmp", 2);
        var recent = Make($"performancestudio-save-{Guid.NewGuid():N}.tmp", 0);
        var other = Make("performancestudio-save-mine.tmp", 2);
        var settings = Make("appsettings.json", 2);

        var ofAnEarlierRelease = Make("appsettings.json.tmp", 2);
        var ofTheUser = Make("query.sql.tmp", 2);

        AtomicFile.DeleteStranded(settings);

        Assert.False(File.Exists(stranded));
        Assert.False(File.Exists(ofAnEarlierRelease));
        Assert.All(new[] { recent, other, settings, ofTheUser }, file => Assert.True(File.Exists(file)));

        var inUse = Make("appsettings.json.tmp", 0);
        AtomicFile.DeleteStranded(settings);
        Assert.True(File.Exists(inUse));
    }

    /// <summary>One file that cannot be deleted does not keep the others.</summary>
    [Fact]
    public void AStuckStagingFileDoesNotStopTheSweep()
    {
        var stuck = Make($"performancestudio-save-{new string('0', 32)}.tmp", 2);
        var stranded = Make($"performancestudio-save-{new string('1', 32)}.tmp", 2);
        using (new FileStream(stuck, FileMode.Open, FileAccess.Read, FileShare.Read))
            AtomicFile.DeleteStranded(Path.Combine(_folder, "appsettings.json"));

        Assert.False(File.Exists(stranded));
    }

    /// <summary>The staging file of a linked settings file is beside the file it links to.</summary>
    [Fact]
    public void TheSweepLooksBesideTheFileALinkPointsAt()
    {
        InTempFolder(root =>
        {
            var stranded = Make($"performancestudio-save-{Guid.NewGuid():N}.tmp", 2);
            var link = Path.Combine(root, "appsettings.json");
            CreateLink(link, Make("dotfile.json", 2));

            AtomicFile.DeleteStranded(link);

            Assert.False(File.Exists(stranded));
        });
    }

    /// <summary>Text the encoding refuses fails before any temp file is created.</summary>
    [Fact]
    public void TextTheEncodingRefusesCreatesNoTemp()
    {
        var path = TempPath();
        var strict = Encoding.GetEncoding(
            "us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        try
        {
            Assert.Throws<EncoderFallbackException>(() => AtomicFile.WriteAllText(path, Contents, strict));
            Assert.Empty(Staged());
            Assert.False(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// #813: renaming the temp over a link replaced the link and left the real file unchanged.
    /// The write lands on the file the link points at, and the link stays.
    /// </summary>
    [Fact]
    public void WritingThroughALinkChangesTheFileItPointsAtAndKeepsTheLink()
    {
        InTempFolder(root =>
        {
            var real = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "real")).FullName, "query.sql");
            File.WriteAllText(real, "original");
            var link = Path.Combine(root, "link.sql");
            var target = Path.Combine("real", "query.sql");
            CreateLink(link, target);

            AtomicFile.WriteAllText(link, Contents);

            Assert.Equal(target, new FileInfo(link).LinkTarget);
            Assert.Equal(Contents, File.ReadAllText(real));
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
        });
    }

    [Fact]
    public void WritingThroughADanglingLinkCreatesTheTargetOrFails()
    {
        InTempFolder(root =>
        {
            var missing = Path.Combine(root, "not-yet.sql");
            var link = Path.Combine(root, "link.sql");
            CreateLink(link, missing);

            AtomicFile.WriteAllText(link, Contents);

            Assert.NotNull(new FileInfo(link).LinkTarget);
            Assert.Equal(Contents, File.ReadAllText(missing));

            // With no folder for the target there is nowhere to write, and the caller has to hear it.
            var lost = Path.Combine(root, "lost.sql");
            CreateLink(lost, Path.Combine(root, "no-such-folder", "file.sql"));

            Assert.ThrowsAny<IOException>(() => AtomicFile.WriteAllText(lost, Contents));
            Assert.NotNull(new FileInfo(lost).LinkTarget);
        });
    }

    /// <summary>
    /// A relative target counts from the link's real folder. Reached through a linked folder, the
    /// path as written would put <c>..</c> somewhere else and write the wrong file.
    /// </summary>
    [Fact]
    public void ARelativeLinkInsideALinkedFolderResolvesFromTheRealFolder()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows resolves the final path of an existing file itself.");

        InTempFolder(root =>
        {
            var inner = Directory.CreateDirectory(Path.Combine(root, "real", "inner")).FullName;
            var real = Path.Combine(root, "real", "query.sql");
            var decoy = Path.Combine(root, "query.sql");
            File.WriteAllText(real, "original");
            File.WriteAllText(decoy, "not this one");
            CreateLink(Path.Combine(inner, "link.sql"), Path.Combine("..", "query.sql"));
            Directory.CreateSymbolicLink(Path.Combine(root, "shortcut"), inner);

            AtomicFile.WriteAllText(Path.Combine(root, "shortcut", "link.sql"), Contents);

            Assert.Equal(Contents, File.ReadAllText(real));
            Assert.Equal("not this one", File.ReadAllText(decoy));
        });
    }

    /// <summary>
    /// The same for a second link, reached through a linked folder that the first one names (#1047).
    /// </summary>
    [Fact]
    public void EveryLinkOfAChainResolvesFromItsOwnRealFolder()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows resolves the final path of an existing file itself.");

        InTempFolder(root =>
        {
            var inner = Directory.CreateDirectory(Path.Combine(root, "real", "inner")).FullName;
            var real = Path.Combine(root, "real", "query.sql");
            var decoy = Path.Combine(root, "query.sql");
            File.WriteAllText(real, "original");
            File.WriteAllText(decoy, "not this one");
            CreateLink(Path.Combine(inner, "second.sql"), Path.Combine("..", "query.sql"));
            Directory.CreateSymbolicLink(Path.Combine(root, "shortcut"), inner);
            var first = Path.Combine(root, "first.sql");
            CreateLink(first, Path.Combine("shortcut", "second.sql"));

            AtomicFile.WriteAllText(first, Contents);

            Assert.Equal(Contents, File.ReadAllText(real));
            Assert.Equal("not this one", File.ReadAllText(decoy));
        });
    }

    [Fact]
    public void ALinkThatLoopsIsRefused()
    {
        InTempFolder(root =>
        {
            var one = Path.Combine(root, "one.sql");
            var two = Path.Combine(root, "two.sql");
            CreateLink(one, two);
            CreateLink(two, one);

            Assert.ThrowsAny<IOException>(() => AtomicFile.WriteAllText(one, Contents));
            Assert.Equal(2, Directory.GetFileSystemEntries(root).Length);
        });
    }

    [Fact]
    public void TheFileKeepsItsUnixPermissionBits()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows files have no Unix mode bits.");

        InTempFolder(root =>
        {
            var path = Path.Combine(root, "private.sql");
            File.WriteAllText(path, "original");
            var bits = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupExecute;
#pragma warning disable CA1416 // skipped above on Windows
            File.SetUnixFileMode(path, bits);

            AtomicFile.WriteAllText(path, Contents);

            Assert.Equal(bits, File.GetUnixFileMode(path));
#pragma warning restore CA1416
        });
    }

    private static void InTempFolder(Action<string> body)
    {
        var root = Directory.CreateTempSubdirectory("atomicfiletest-").FullName;
        try
        {
            body(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void CreateLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This user cannot create symbolic links.");
        }
    }

    private string TempPath() =>
        Path.Combine(_folder, $"{Path.GetRandomFileName()}.atomicfiletest");
}
