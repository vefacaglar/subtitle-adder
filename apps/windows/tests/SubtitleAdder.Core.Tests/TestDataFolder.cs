using System.Runtime.CompilerServices;
using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

/// <summary>Points every default data path at a temporary folder before the first test touches a store.</summary>
internal static class TestDataFolder
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), $"subtitle-adder-test-data-{Guid.NewGuid():N}");

    [ModuleInitializer]
    internal static void Use()
    {
        Directory.CreateDirectory(Folder);
        Environment.SetEnvironmentVariable(AppDataFolder.OverrideVariable, Folder);
        // The shared stores keep their database open until the process ends, so each run removes what earlier runs left.
        foreach (var old in Directory.GetDirectories(Path.GetTempPath(), "subtitle-adder-test-data-*"))
        {
            if (old == Folder || DateTime.UtcNow - Directory.GetCreationTimeUtc(old) < TimeSpan.FromMinutes(10)) continue;
            try { Directory.Delete(old, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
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
