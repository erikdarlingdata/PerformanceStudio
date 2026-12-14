using System.IO;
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
public class AtomicFileTests
{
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
            Assert.False(File.Exists(path + ".tmp"), "the staging file must not linger");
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
            Assert.False(File.Exists(path + ".tmp"));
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
            Assert.False(File.Exists(path + ".tmp"));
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
            File.Delete(path + ".tmp");
            File.Delete(expectedPath);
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
            Assert.False(File.Exists(path + ".tmp"));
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
            Assert.ThrowsAny<IOException>(() => AtomicFile.WriteAllText(path, Contents));
            Assert.False(File.Exists(path + ".tmp"), "the staged .tmp must be removed after a failed move");
            Assert.True(Directory.Exists(path), "the target must be untouched");
        }
        catch (UnauthorizedAccessException)
        {
            // Some platforms report a move onto a directory as access denied; the point
            // under test is the cleanup below.
            Assert.False(File.Exists(path + ".tmp"), "the staged .tmp must be removed after a failed move");
        }
        finally
        {
            Directory.Delete(path);
            File.Delete(path + ".tmp");
        }
    }

    /// <summary>
    /// A read-only target (a source-control file that is not checked out) fails the move on
    /// Windows. The original bytes stay and no .tmp is left in the folder.
    /// </summary>
    [Fact]
    public void AReadOnlyTargetKeepsItsBytesAndLeavesNoTemp()
    {
        if (!OperatingSystem.IsWindows())
            return; // rename(2) replaces a read-only file on Unix, so there is no failure to test

        var path = TempPath();
        File.WriteAllText(path, "original");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(path, Contents));
            Assert.False(File.Exists(path + ".tmp"), "the staged .tmp must be removed after a failed move");
            Assert.Equal("original", File.ReadAllText(path));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
    }

    /// <summary>
    /// The cleanup removes only a temp this call created. A writer that holds the .tmp open
    /// makes this call's open fail, and that writer's file is not this call's to delete.
    /// </summary>
    [Fact]
    public void ATempHeldByAnotherWriterIsNotDeleted()
    {
        var path = TempPath();
        var tmp = path + ".tmp";
        try
        {
            using (var other = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                other.WriteByte(1);
                other.Flush();

                Assert.ThrowsAny<IOException>(() => AtomicFile.WriteAllText(path, Contents));
                Assert.True(File.Exists(tmp), "a temp this call did not create must be left alone");
            }
        }
        finally
        {
            File.Delete(tmp);
            File.Delete(path);
        }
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
            Assert.False(File.Exists(path + ".tmp"));
            Assert.False(File.Exists(path));
        }
        finally
        {
            File.Delete(path + ".tmp");
            File.Delete(path);
        }
    }

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.atomicfiletest");
}
