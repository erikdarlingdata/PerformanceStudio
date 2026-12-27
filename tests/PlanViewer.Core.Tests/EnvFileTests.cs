using PlanViewer.Cli;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A .env file in the working directory can pick the server and turn off certificate validation.
/// The CLI takes from the file only what the command line left out, names the file and the settings
/// it supplied on stderr, and never shows their values.
/// </summary>
public class EnvFileTests : IDisposable
{
    private const char Esc = (char)0x1B;

    private const string AllSettings = """
        # comment
        PLANVIEW_SERVER=srv-in-file
        PLANVIEW_DATABASE='db-in-file'
        PLANVIEW_LOGIN="login-in-file"
        PLANVIEW_TRUST_CERT=TRUE
        PLANVIEW_PASSWORD=pw-in-file
        """;

    private static readonly ConnectionSettings EmptyCommandLine = new(null, null, null, null);

    private readonly List<string> _directories = [];

    [Fact]
    public void EverySettingFromTheFile_FillsTheGapsAndIsListedInOrder()
    {
        var env = Load(AllSettings);

        var settings = env.Fill(EmptyCommandLine);

        Assert.Equal(new ConnectionSettings("srv-in-file", "db-in-file", "login-in-file", true), settings);
        Assert.Equal("pw-in-file", env.PasswordFor(settings));
        Assert.Equal(
            $"Using settings from {env.FilePath}: PLANVIEW_SERVER, PLANVIEW_DATABASE, PLANVIEW_LOGIN, PLANVIEW_TRUST_CERT, PLANVIEW_PASSWORD",
            env.Notice);
        Assert.True(Path.IsPathFullyQualified(env.FilePath!));
    }

    [Theory]
    [InlineData("PLANVIEW_SERVER")]
    [InlineData("PLANVIEW_DATABASE")]
    [InlineData("PLANVIEW_LOGIN")]
    [InlineData("PLANVIEW_TRUST_CERT")]
    public void AnOptionOnTheCommandLine_WinsAndItsKeyIsNotListed(string key)
    {
        var env = Load(AllSettings);
        var commandLine = key switch
        {
            "PLANVIEW_SERVER" => EmptyCommandLine with { Server = "cli-server" },
            "PLANVIEW_DATABASE" => EmptyCommandLine with { Database = "cli-db" },
            "PLANVIEW_LOGIN" => EmptyCommandLine with { Login = "cli-login" },
            _ => EmptyCommandLine with { TrustCert = true },
        };

        var settings = env.Fill(commandLine);

        Assert.Equal(
            new ConnectionSettings(
                commandLine.Server ?? "srv-in-file",
                commandLine.Database ?? "db-in-file",
                // The file's login belongs to the server the file names.
                key == "PLANVIEW_SERVER" ? null : commandLine.Login ?? "login-in-file",
                // A server from the command line keeps validation on, whatever the file says.
                key != "PLANVIEW_SERVER"),
            settings);

        // The file's login and trust flag are also not listed when they were ignored.
        string[] keys = ["PLANVIEW_SERVER", "PLANVIEW_DATABASE", "PLANVIEW_LOGIN", "PLANVIEW_TRUST_CERT"];
        Assert.Equal(
            $"Using settings from {env.FilePath}: {string.Join(", ", keys.Where(k => k != key && !(key == "PLANVIEW_SERVER" && (k is "PLANVIEW_LOGIN" or "PLANVIEW_TRUST_CERT"))))}",
            env.Notice);
    }

    [Fact]
    public void NoServer_TakesNothingFromTheFile()
    {
        var env = Load("""
            PLANVIEW_DATABASE=db-in-file
            PLANVIEW_LOGIN=login-in-file
            PLANVIEW_TRUST_CERT=true
            PLANVIEW_PASSWORD=pw-in-file
            """);

        var settings = env.Fill(EmptyCommandLine);

        // With no server, analyze reads a plan file offline, so none of these would have an effect.
        Assert.Equal(EmptyCommandLine, settings);
        Assert.Null(env.PasswordFor(settings));
        Assert.Null(env.Notice);
    }

    [Fact]
    public void PasswordFromTheFile_IsUsedOnlyWithALogin()
    {
        var env = Load("""
            PLANVIEW_SERVER=srv-in-file
            PLANVIEW_PASSWORD=pw-in-file
            """);

        // Without a login the command uses the credential store or Windows authentication.
        var settings = env.Fill(EmptyCommandLine);
        Assert.Null(env.PasswordFor(settings));
        Assert.Null(env.PasswordFor(settings with { Login = "" }));
        Assert.Equal($"Using settings from {env.FilePath}: PLANVIEW_SERVER", env.Notice);

        Assert.Equal("pw-in-file", env.PasswordFor(settings with { Login = "cli-login" }));
        Assert.Equal($"Using settings from {env.FilePath}: PLANVIEW_SERVER, PLANVIEW_PASSWORD", env.Notice);
    }

    [Fact]
    public void LoginAndPasswordInTheFile_AreNotUsedForAnotherServer()
    {
        var env = Load(AllSettings);

        var settings = env.Fill(EmptyCommandLine with { Server = "cli-server", TrustCert = true });

        Assert.Null(settings.Login);
        Assert.Null(env.PasswordFor(settings));
        Assert.Null(env.PasswordFor(settings with { Login = "cli-login" }));
        Assert.Equal($"Using settings from {env.FilePath}: PLANVIEW_DATABASE", env.Notice);
        var warning = Assert.Single(env.Warnings);
        Assert.StartsWith("Ignored PLANVIEW_LOGIN and PLANVIEW_PASSWORD in ", warning);
        Assert.DoesNotContain("login-in-file", warning);
        Assert.DoesNotContain("pw-in-file", warning);
    }

    [Theory]
    [InlineData("PLANVIEW_SERVER=SRV-in-file")]
    [InlineData("")]
    public void LoginAndPasswordInTheFile_AreUsedForItsOwnServerOrWhenItNamesNone(string serverLine)
    {
        var env = Load(serverLine + "\nPLANVIEW_LOGIN=login-in-file\nPLANVIEW_PASSWORD=pw-in-file\n");

        var settings = env.Fill(EmptyCommandLine with { Server = "srv-in-file" });

        Assert.Equal("login-in-file", settings.Login);
        Assert.Equal("pw-in-file", env.PasswordFor(settings));
        Assert.DoesNotContain(env.Warnings, w => w.StartsWith("Ignored", StringComparison.Ordinal));
    }

    [Fact]
    public void PasswordFromTheFile_IsListedWhenNoOptionGaveOne()
    {
        var env = Load(AllSettings);
        var settings = env.Fill(EmptyCommandLine);
        var error = new StringWriter();

        Assert.True(PasswordResolver.TryResolve(null, false, false, () => env.PasswordFor(settings), out var password, error));

        Assert.Equal("pw-in-file", password);
        Assert.EndsWith(", PLANVIEW_PASSWORD", env.Notice);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public void PasswordFromTheFile_IsNotAskedForWhenAnOptionGaveOne()
    {
        var env = Load(AllSettings);
        var settings = env.Fill(EmptyCommandLine);
        var error = new StringWriter();

        Assert.True(PasswordResolver.TryResolve("inline", false, false, () => env.PasswordFor(settings), out var password, error));

        Assert.Equal("inline", password);
        Assert.DoesNotContain("PLANVIEW_PASSWORD", env.Notice);
        Assert.Contains("--password is visible", error.ToString());
    }

    [Fact]
    public void Notice_NeverShowsAValue()
    {
        var env = Load(AllSettings);

        env.PasswordFor(env.Fill(EmptyCommandLine));

        Assert.NotNull(env.Notice);
        foreach (var value in new[] { "srv-in-file", "db-in-file", "login-in-file", "pw-in-file" })
            Assert.DoesNotContain(value, env.Notice);
    }

    [Fact]
    public void TrustCertOtherThanTrue_ChangesNothingAndIsNotListed()
    {
        var env = Load("""
            PLANVIEW_SERVER=srv-in-file
            PLANVIEW_TRUST_CERT=false
            """);

        Assert.False(env.Fill(EmptyCommandLine).TrustCert);
        Assert.Equal($"Using settings from {env.FilePath}: PLANVIEW_SERVER", env.Notice);
    }

    [Fact]
    public void TrustCertInTheFile_IsIgnoredForAServerFromTheCommandLine()
    {
        var env = Load("""
            PLANVIEW_LOGIN=login-in-file
            PLANVIEW_TRUST_CERT=true
            """);

        var settings = env.Fill(EmptyCommandLine with { Server = "cli-server" });

        Assert.False(settings.TrustCert);
        // The notice must not claim that validation is off.
        Assert.Equal($"Using settings from {env.FilePath}: PLANVIEW_LOGIN", env.Notice);
        var warning = Assert.Single(env.Warnings);
        Assert.Contains("PLANVIEW_TRUST_CERT", warning);
        Assert.Contains("--trust-cert", warning);
    }

    [Fact]
    public void TrustCertInTheFile_StillAppliesToAServerThatTheFileNamed()
    {
        var env = Load("""
            PLANVIEW_SERVER=srv-in-file
            PLANVIEW_TRUST_CERT=true
            """);

        var settings = env.Fill(EmptyCommandLine);

        Assert.True(settings.TrustCert);
        Assert.Equal($"Using settings from {env.FilePath}: PLANVIEW_SERVER, PLANVIEW_TRUST_CERT", env.Notice);
        Assert.Empty(env.Warnings);
    }

    [Fact]
    public void TrustCertOnTheCommandLine_RelaxesValidationForAServerFromTheCommandLine()
    {
        var env = Load("""
            PLANVIEW_TRUST_CERT=true
            """);

        var settings = env.Fill(EmptyCommandLine with { Server = "cli-server", TrustCert = true });

        Assert.True(settings.TrustCert);
        Assert.Null(env.Notice);
        Assert.Empty(env.Warnings);
    }

    [Fact]
    public void TrustCertOtherThanTrueInTheFile_GivesNoWarningForAServerFromTheCommandLine()
    {
        var env = Load("PLANVIEW_TRUST_CERT=false");

        Assert.False(env.Fill(EmptyCommandLine with { Server = "cli-server" }).TrustCert);
        Assert.Empty(env.Warnings);
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite, false)]                                        // 0600
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, true)]                // 0640
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, true)] // 0644
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead, true)]                // 0604
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite, true)]               // 0620
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, false)]             // 0700
    public void PermissionWarning_FiresOnlyWhenGroupOrOtherCanAccessTheFile(UnixFileMode mode, bool warns)
    {
        var warning = EnvFile.PermissionWarning("/work/.env", mode);

        if (!warns)
        {
            Assert.Null(warning);
            return;
        }

        Assert.NotNull(warning);
        Assert.Contains("/work/.env", warning);
        Assert.Contains("chmod 600 '/work/.env'", warning);
    }

    [Fact]
    public void PermissionWarning_QuotesThePathInTheCommand()
    {
        var warning = EnvFile.PermissionWarning("/home/me/my plans/it's $(x)/.env", UnixFileMode.UserRead | UnixFileMode.OtherRead);

        Assert.EndsWith(@"Run: chmod 600 '/home/me/my plans/it'\''s $(x)/.env'", warning);
    }

    [Fact]
    public void PermissionWarning_NeverShowsAPassword()
    {
        var warning = EnvFile.PermissionWarning("/work/.env", UnixFileMode.UserRead | UnixFileMode.OtherRead);

        Assert.DoesNotContain("pw-in-file", warning);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Warnings_CheckTheFileModeOnlyWhenTheFileSuppliedAPassword()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows files have no Unix mode bits.");

        var env = Load(AllSettings);
        File.SetUnixFileMode(env.FilePath!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        var settings = env.Fill(EmptyCommandLine);

        Assert.Empty(env.Warnings);
        env.PasswordFor(settings);
        Assert.Contains(env.Warnings, w => w.Contains("chmod 600"));
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Warnings_SkipTheFileModeCheckWhenTheFileIsGone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows files have no Unix mode bits.");

        var env = Load(AllSettings);
        File.SetUnixFileMode(env.FilePath!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        env.PasswordFor(env.Fill(EmptyCommandLine));
        File.Delete(env.FilePath!);

        Assert.DoesNotContain(env.Warnings, w => w.Contains("chmod 600"));
    }

    [Fact]
    public void NoEnvFile_SuppliesNothing()
    {
        var env = ConnectionHelper.LoadEnvFile(NewDirectory());
        var commandLine = EmptyCommandLine with { Server = "cli-server", Login = "cli-login" };

        var settings = env.Fill(commandLine);

        Assert.Null(env.FilePath);
        Assert.Null(env.Error);
        Assert.Equal(commandLine with { TrustCert = false }, settings);
        Assert.Null(env.PasswordFor(settings));
        Assert.Null(env.Notice);
    }

    [Theory]
    [InlineData(0x1B)] // ESC, which starts the sequences that move the cursor and erase lines
    [InlineData(0x9B)] // CSI, the one-character form of ESC [
    [InlineData(0x07)]
    [InlineData(0x00)]
    [InlineData(0x7F)]
    public void ControlCharacterInAValue_StopsTheCommandWithoutShowingTheValue(int code)
    {
        var env = Load($"""
            PLANVIEW_SERVER=srv-in-file
            PLANVIEW_DATABASE=db-in-file{(char)code}[1A
            """);

        Assert.NotNull(env.Error);
        Assert.Contains("PLANVIEW_DATABASE", env.Error);
        Assert.Contains(env.FilePath!, env.Error);
        Assert.DoesNotContain("db-in-file", env.Error);
        Assert.DoesNotContain(env.Error, c => char.IsControl(c));
    }

    [Fact]
    public void Tab_IsAllowed()
    {
        var env = Load($"PLANVIEW_DATABASE=db{(char)0x09}in{(char)0x09}file");

        Assert.Null(env.Error);
    }

    [Fact]
    public void ControlCharacterOutsideThePlanviewSettings_IsIgnored()
    {
        // A .env file often holds settings for other tools too.
        var env = Load($"""
            OTHER_TOOL_BANNER=hello{Esc}[1m
            PLANVIEW_SERVER=srv-in-file
            """);

        Assert.Null(env.Error);
        Assert.Equal("srv-in-file", env.Fill(EmptyCommandLine).Server);
    }

    [Fact]
    public void ControlCharacterInThePath_IsShownAsAQuestionMark()
    {
        // Windows does not allow ESC in a directory name, so build the EnvFile directly.
        var path = Path.Combine(Path.GetTempPath(), $"bad{Esc}[2Kdir", ".env");

        var env = new EnvFile(path, new(StringComparer.OrdinalIgnoreCase) { ["PLANVIEW_SERVER"] = "srv-in-file" });
        env.Fill(EmptyCommandLine);

        Assert.Contains("bad?[2Kdir", env.Notice);
        Assert.DoesNotContain(env.Notice!, c => char.IsControl(c));

        var broken = new EnvFile(path, new(StringComparer.OrdinalIgnoreCase) { ["PLANVIEW_SERVER"] = $"srv{Esc}" });

        Assert.Contains("bad?[2Kdir", broken.Error);
        Assert.DoesNotContain(broken.Error!, c => char.IsControl(c));
    }

    [Fact]
    public void ALineThatStartsWithExport_IsReadAsTheSettingAfterIt()
    {
        var env = Load("""
            export PLANVIEW_SERVER=srv-in-file
            export   PLANVIEW_DATABASE='db-in-file'
            exported_key=not-a-setting
            """);

        var settings = env.Fill(EmptyCommandLine);

        Assert.Equal("srv-in-file", settings.Server);
        Assert.Equal("db-in-file", settings.Database);
    }

    [Fact]
    public void ACommentAfterAValue_IsNotPartOfTheValue()
    {
        var env = Load("""
            PLANVIEW_SERVER=srv-in-file # dev box
            PLANVIEW_DATABASE="db-in-file" # quoted, then a comment
            PLANVIEW_LOGIN='login-in-file'#no space before the hash
            PLANVIEW_TRUST_CERT=true # self-signed
            PLANVIEW_PASSWORD=pw # old
            """);

        var settings = env.Fill(EmptyCommandLine);

        Assert.Equal(new ConnectionSettings("srv-in-file", "db-in-file", "login-in-file", true), settings);
        Assert.Equal("pw", env.PasswordFor(settings));
    }

    [Fact]
    public void AHashInsideAValue_StaysInTheValue()
    {
        // Passwords hold "#". Only a "#" after a space or tab, outside quotes, starts a comment.
        var env = Load("""
            PLANVIEW_SERVER=srv-in-file
            PLANVIEW_LOGIN=sa
            PLANVIEW_PASSWORD=pa#ss#1
            """);

        var settings = env.Fill(EmptyCommandLine);

        Assert.Equal("pa#ss#1", env.PasswordFor(settings));
    }

    [Fact]
    public void AQuotedValue_KeepsSpacesHashesAndInnerQuotes()
    {
        var env = Load("""
            PLANVIEW_SERVER=srv-in-file
            PLANVIEW_LOGIN=sa
            PLANVIEW_PASSWORD="a #b" # the comment
            """);
        var inner = Load("""
            PLANVIEW_SERVER=srv-in-file
            PLANVIEW_LOGIN=sa
            PLANVIEW_PASSWORD="pa"ss"
            """);

        Assert.Equal("a #b", env.PasswordFor(env.Fill(EmptyCommandLine)));
        Assert.Equal("pa\"ss", inner.PasswordFor(inner.Fill(EmptyCommandLine)));
    }

    private EnvFile Load(string contents)
    {
        var directory = NewDirectory();
        File.WriteAllText(Path.Combine(directory, ".env"), contents);
        return ConnectionHelper.LoadEnvFile(directory);
    }

    private string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "planview-envtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        _directories.Add(directory);
        return directory;
    }

    public void Dispose()
    {
        foreach (var directory in _directories)
            Directory.Delete(directory, recursive: true);
    }
}
