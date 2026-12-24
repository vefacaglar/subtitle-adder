using System.Runtime.CompilerServices;
using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

/// <summary>
/// Points every default data path, and the temp folder the app works in and cleans up, at a folder of this run before the
/// first test touches a store: neither the user's data nor the files of an app that is running are ever in reach.
/// </summary>
internal static class TestDataFolder
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), $"subtitle-adder-test-data-{Guid.NewGuid():N}");

    [ModuleInitializer]
    internal static void Use()
    {
        var realTemp = Path.GetTempPath();
        var temp = Directory.CreateDirectory(Path.Combine(Folder, "tmp")).FullName;
        Environment.SetEnvironmentVariable(AppDataFolder.OverrideVariable, Folder);
        Environment.SetEnvironmentVariable("TMP", temp);
        Environment.SetEnvironmentVariable("TEMP", temp);
        // The shared stores keep their database open until the process ends, so each run removes what earlier runs left.
        foreach (var old in Directory.GetDirectories(realTemp, "subtitle-adder-test-data-*"))
        {
            if (old == Folder || DateTime.UtcNow - Directory.GetCreationTimeUtc(old) < TimeSpan.FromMinutes(10)) continue;
            try { Directory.Delete(old, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        // Nor does an app or an engine the user runs change what the cleanup of the test's own temp folder does.
        SubtitleViewModel.IsOtherRunning = _ => false;
    }
}

public class AppDataFolderTests
{
    [Fact]
    public void TestsNeverUseTheRealDataFolder()
    {
        var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleAdder");
        Assert.NotEqual(real, AppDataFolder.Root);
        foreach (var path in new[]
        {
            LocalProfileManager.DefaultPath, MediaLibraryIndex.DefaultPath, JsonFileSettingsStore.DefaultPath,
            TranslationProviderManager.DefaultFilePath, EncryptedVideoCacheStore.DefaultDirectory,
        })
        {
            Assert.StartsWith(AppDataFolder.Root + Path.DirectorySeparatorChar, path);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void WithoutAnOverrideTheLocalAppDataFolderIsUsed(string? overridden)
    {
        var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleAdder");
        Assert.Equal(real, AppDataFolder.Resolve(overridden));
        Assert.Null(AppDataFolder.ScopeOf(overridden));
    }

    [Fact]
    public void InstancesOnAnotherDataFolderDoNotTalkToTheUsersApp()
    {
        using var broker = new StateSyncBroker();
        Assert.Equal(AppDataFolder.InstanceScope, broker.ChannelScope);
        Assert.NotEqual($"{Environment.UserDomainName}\\{Environment.UserName}", broker.ChannelScope);

        var folder = Path.Combine(Path.GetTempPath(), "one");
        Assert.Equal(AppDataFolder.ScopeOf(folder), AppDataFolder.ScopeOf(folder.ToUpperInvariant() + Path.DirectorySeparatorChar));
        Assert.NotEqual(AppDataFolder.ScopeOf(folder), AppDataFolder.ScopeOf(folder + "2"));
    }
}
