using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using TeslaCamPlayer.BlazorHosted.Server.Providers;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>Environment variables belong to the whole process: nothing else may run next to these tests.</summary>
[CollectionDefinition(nameof(EnvironmentCollection), DisableParallelization = true)]
public sealed class EnvironmentCollection;

/// <summary>Settings from environment, file and WebUI, with the real provider and its own settings file.</summary>
[Collection(nameof(EnvironmentCollection))]
public sealed class SettingsProviderTests : IDisposable
{
    private const string Mask = "••••••••";
    private const string TokenKey = "TeslaRefreshToken";

    private readonly TempDirectory _directory = new();
    private readonly Dictionary<string, string> _oldEnvironment = new();
    private readonly string _file;

    public SettingsProviderTests()
    {
        _file = Path.Combine(_directory.FullPath, "config", "teslacamplayer.settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        Directory.CreateDirectory(InDirectory("media"));
        SetEnvironment("ClipsRootPath", InDirectory("media"));
        SetEnvironment("CACHE_DATABASE_PATH", InDirectory("config/clips.db"));
        SetEnvironment("EXPORT_ROOT_PATH", InDirectory("exports"));
        foreach (var name in new[] { "DECRYPTED_CACHE_PATH", "TESLA_REFRESH_TOKEN", "TESLA_ACCESS_TOKEN", "ENABLE_DELETE", "SPEED_UNIT" })
            SetEnvironment(name, null);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _oldEnvironment)
            Environment.SetEnvironmentVariable(name, value);
        _directory.Dispose();
    }

    [Fact]
    public void DecryptedCache_LiesNextToTheDatabase_WhenOnlyThatIsConfigured()
        => Assert.Equal(InDirectory("config/decrypted"), Provider().Settings.DecryptedCachePath);

    [Theory]
    [InlineData("media", "media/decrypted")] // the clips folder: would replace and delete the recordings
    [InlineData("", "decrypted")] // a folder that contains it
    [InlineData("config", "config/decrypted")] // the database and the settings
    [InlineData("exports", "exports/decrypted")]
    [InlineData("media/decrypted", "media/decrypted")]
    [InlineData("cache", "cache")]
    public void DecryptedCache_NeverSharesItsFolder(string configured, string used)
    {
        SetEnvironment("DECRYPTED_CACHE_PATH", InDirectory(configured));
        Assert.Equal(InDirectory(used), Provider().Settings.DecryptedCachePath);

        SetEnvironment("DECRYPTED_CACHE_PATH", null);
        var provider = Provider();
        Assert.True(Save(provider, "DecryptedCachePath", InDirectory(configured)).Success);
        Assert.Equal(InDirectory(used), provider.Settings.DecryptedCachePath);
        Assert.Equal(InDirectory(used), Provider().Settings.DecryptedCachePath);
    }

    [Fact]
    public void DecryptedCache_AvoidsAClipsFolderWithTheNameOfItsSubfolder()
    {
        SetEnvironment("ClipsRootPath", InDirectory("decrypted"));
        SetEnvironment("DECRYPTED_CACHE_PATH", InDirectory(""));
        Assert.Equal(InDirectory("decrypted/decrypted"), Provider().Settings.DecryptedCachePath);
    }

    [Fact]
    public void DecryptedCache_ThatCannotBeCreated_IsRefused()
    {
        _directory.Write("file", [1]);

        var answer = Save(Provider(), "DecryptedCachePath", InDirectory("file/cache"));

        Assert.False(answer.Success);
        Assert.Contains("DecryptedCachePath", answer.Errors.Keys);
    }

    [Fact]
    public void ANewTokenInTheEnvironment_ReplacesTheOneThatWasStoredForTheOld()
    {
        SetEnvironment("TESLA_REFRESH_TOKEN", "old");
        Provider().SetPersistedValue(TokenKey, "old-1");
        Assert.Equal("old-1", Provider().Settings.TeslaRefreshToken);

        SetEnvironment("TESLA_REFRESH_TOKEN", "new");
        var provider = Provider();
        Assert.Equal("new", provider.Settings.TeslaRefreshToken);
        Assert.Equal("environment", TokenItem(provider).Source);

        provider.SetPersistedValue(TokenKey, "new-1");
        Assert.Equal("new-1", Provider().Settings.TeslaRefreshToken);
    }

    [Fact]
    public void ANewTokenInTheEnvironment_CostsNothingUntilItWorks()
    {
        SetEnvironment("TESLA_REFRESH_TOKEN", "old");
        Provider().SetPersistedValue(TokenKey, "old-1");

        SetEnvironment("TESLA_REFRESH_TOKEN", "typing mistake");
        Provider().CheckThatItCanBeSaved(); // before Tesla is asked, which refuses this one
        Assert.True(Save(Provider(), "SpeedUnit", "mph").Success);

        SetEnvironment("TESLA_REFRESH_TOKEN", "old");
        Assert.Equal(("old-1", "mph"), (Provider().Settings.TeslaRefreshToken, Provider().Settings.SpeedUnit));
    }

    [Fact]
    public async Task ABadTokenInTheEnvironment_DoesNotEndAWorkingSession()
    {
        var tesla = new FakeTesla();
        var used = tesla.NewLogin();
        SetEnvironment("TESLA_REFRESH_TOKEN", used);
        await new TeslaAuthService(Provider(), tesla).GetAccessTokenAsync();
        Assert.True(Save(Provider(), TokenKey, tesla.NewLogin()).Success);

        foreach (var bad in new[] { "typing mistake", used }) // the second one from a backup of docker-compose.yaml
        {
            SetEnvironment("TESLA_REFRESH_TOKEN", bad);
            var auth = new TeslaAuthService(Provider(), tesla);
            tesla.Answer = token => token == bad ? null : throw new HttpRequestException("Connection refused");
            Assert.Contains("Connection refused", (await auth.ProbeAsync()).LastError);
            tesla.Answer = null;
            Assert.True((await auth.ProbeAsync()).Connected);

            tesla.Requests.Clear();
            Assert.True((await new TeslaAuthService(Provider(), tesla).ProbeAsync()).Connected);
            Assert.StartsWith("login2-", Assert.Single(tesla.Requests)); // the bad one is not sent again
        }
    }

    [Fact]
    public async Task WhenBothTokensAreRefused_TheUserHasToReconnect()
    {
        SetEnvironment("TESLA_REFRESH_TOKEN", "old");
        Provider().SetPersistedValue(TokenKey, "old-1");
        SetEnvironment("TESLA_REFRESH_TOKEN", "new");
        var tesla = new FakeTesla();
        var provider = Provider();
        var auth = new TeslaAuthService(provider, tesla);

        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAsync<TeslaRefreshFailedException>(() => auth.GetAccessTokenAsync());

        Assert.Equal(["new", "old-1", "new", "old-1"], tesla.Requests);
        Assert.True(Save(provider, TokenKey, tesla.NewLogin()).Success);
        Assert.True((await auth.ProbeAsync()).Connected);
    }

    [Theory]
    [InlineData("env", "env")] // unchanged
    [InlineData("env", null)] // removed after the token was pasted
    [InlineData(null, "env")] // the README: values saved in the WebUI win
    public void ATokenPastedInTheWebUi_WinsOverTheEnvironment(string whenPasted, string later)
    {
        SetEnvironment("TESLA_REFRESH_TOKEN", whenPasted);
        Assert.True(Save(Provider(), TokenKey, "pasted").Success);

        SetEnvironment("TESLA_REFRESH_TOKEN", later);
        Assert.Equal("pasted", Provider().Settings.TeslaRefreshToken);
        Provider().SetPersistedValue(TokenKey, "pasted-1");
        SetEnvironment("TESLA_REFRESH_TOKEN", whenPasted);
        Assert.Equal("pasted-1", Provider().Settings.TeslaRefreshToken);
    }

    [Fact]
    public void ASettingsFileOfAnOlderVersion_KeepsItsToken()
    {
        SetEnvironment("TESLA_REFRESH_TOKEN", "env");
        File.WriteAllText(_file, """{"IsConfigured":true,"Values":{"TeslaRefreshToken":"env-1","SpeedUnit":"mph"}}""");

        var provider = Provider();
        Assert.Equal(("env-1", "mph"), (provider.Settings.TeslaRefreshToken, provider.Settings.SpeedUnit));

        // That token is dead, so nothing is stored any more until the user has logged in again
        SetEnvironment("TESLA_REFRESH_TOKEN", "new");
        Assert.Equal("new", Provider().Settings.TeslaRefreshToken);
    }

    [Theory]
    [InlineData(Mask, "stored")]
    [InlineData("•••", "stored")]
    [InlineData(Mask + "fresh", "fresh")] // pasted into the field without selecting the dots first
    [InlineData("fresh" + Mask, "fresh")]
    [InlineData("••••fresh••••", "fresh")]
    [InlineData("", null)]
    public void TheDotsOfAStoredToken_NeverBecomePartOfIt(string sent, string stored)
    {
        var provider = Provider();
        Save(provider, TokenKey, "stored");

        Assert.True(Save(provider, TokenKey, sent).Success);

        Assert.Equal(stored, provider.Settings.TeslaRefreshToken);
        Assert.Equal(stored, Provider().Settings.TeslaRefreshToken);
    }

    [Fact]
    public void AFileThatCannotBeWritten_StaysAsItIs_AndTheUserIsTold()
    {
        var provider = Provider();
        provider.SetPersistedValue(TokenKey, "token");
        provider.CheckThatItCanBeSaved();
        var before = File.ReadAllText(_file);
        Directory.CreateDirectory(_file + ".tmp"); // stands for a full disk: nothing new can be written

        Assert.ThrowsAny<Exception>(() => provider.SetPersistedValue(TokenKey, "token-1"));
        Assert.ThrowsAny<Exception>(provider.CheckThatItCanBeSaved);
        var answer = Save(provider, "SpeedUnit", "mph");

        Assert.False(answer.Success);
        Assert.Contains(_file, answer.Message);
        Assert.Equal(before, File.ReadAllText(_file));
        Assert.Equal(("token", "kmh"), (provider.Settings.TeslaRefreshToken, provider.Settings.SpeedUnit));

        Directory.Delete(_file + ".tmp");
        Assert.True(Save(provider, "SpeedUnit", "mph").Success);
        Assert.Equal(("token", "mph"), (Provider().Settings.TeslaRefreshToken, Provider().Settings.SpeedUnit));
    }

    [Fact]
    public void ADamagedFile_IsKept_WhenItIsReplaced()
    {
        const string damaged = """{"IsConfigured":true,"Values":{"TeslaRefreshToken":"token",}""";
        File.WriteAllText(_file, damaged);
        var provider = Provider();
        provider.CheckThatItCanBeSaved();
        Assert.Equal(damaged, File.ReadAllText(_file));

        Assert.True(Save(provider, "SpeedUnit", "mph").Success);
        Assert.True(Save(provider, "SpeedUnit", "kmh").Success);

        Assert.Equal(damaged, File.ReadAllText(_file + ".unreadable"));
        Assert.Equal("kmh", Provider().Settings.SpeedUnit);
    }

    [Fact]
    public void TheSettingsFile_CanBeReadByItsOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
            return;

        File.WriteAllText(_file, "{}"); // readable for everybody, as older versions made it
        Provider().SetPersistedValue(TokenKey, "token");

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_file));
        Assert.Equal([_file], Directory.GetFiles(Path.GetDirectoryName(_file)!));
    }

    [Fact]
    public void APathThatDiffersInCaseOnly_IsAnotherPath()
    {
        var provider = Provider();

        Assert.True(Save(provider, "ExportRootPath", InDirectory("EXPORTS")).Success);

        Assert.Equal(InDirectory("EXPORTS"), provider.Settings.ExportRootPath);
        Assert.Equal(InDirectory("EXPORTS"), Provider().Settings.ExportRootPath);
    }

    [Theory]
    [InlineData("\"true\"", true)] // - ENABLE_DELETE="true" in docker-compose.yaml passes the quotes on
    [InlineData("'true'", true)]
    [InlineData(" true ", true)]
    [InlineData("\"\"", false)]
    [InlineData("\"", false)]
    [InlineData(null, false)] // deleting is off until somebody switches it on
    public void QuotesAroundAnEnvironmentValue_AreNotPartOfIt(string value, bool enabled)
    {
        SetEnvironment("ENABLE_DELETE", value);
        Assert.Equal(enabled, Provider().Settings.EnableDelete);
    }

    [Fact]
    public void AnUnusableEnvironmentValue_IsLoggedOnce_WithoutTheValue()
    {
        var output = new LogLines();
        var oldLogger = Log.Logger;
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(output).CreateLogger();
        try
        {
            SetEnvironment("SPEED_UNIT", "knots");
            var provider = Provider();
            provider.GetAppSettings();
        }
        finally
        {
            Log.Logger = oldLogger;
        }

        var line = Assert.Single(output, line => line.Contains("SPEED_UNIT")); // other tests log at the same time
        Assert.DoesNotContain("knots", line);
    }

    private sealed class LogLines : List<string>, ILogEventSink
    {
        public void Emit(LogEvent logEvent) => Add(logEvent.RenderMessage());
    }

    private static AppSettingItem TokenItem(SettingsProvider provider)
        => provider.GetAppSettings().Settings.Single(item => item.Key == TokenKey);

    private string InDirectory(string name) => Path.Combine(_directory.FullPath, name).TrimEnd('/');

    private SettingsProvider Provider() => new(_file);

    private void SetEnvironment(string name, string value)
    {
        _oldEnvironment.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    private static SaveAppSettingsResponse Save(SettingsProvider provider, string key, string value)
        => provider.SaveAppSettings(new SaveAppSettingsRequest { Values = new() { [key] = value } });
}
