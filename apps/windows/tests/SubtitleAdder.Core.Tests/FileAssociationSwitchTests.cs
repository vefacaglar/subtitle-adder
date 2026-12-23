using System.Text.Json.Nodes;
using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

/// <summary>Uses a fake registration: the tests never touch the file associations of the machine they run on.</summary>
public sealed class FileAssociationSwitchTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "SubtitleAdderAssociations_" + Guid.NewGuid().ToString("N"));

    public FileAssociationSwitchTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
    }

    private sealed class FakeAssociations : IFileAssociations
    {
        public bool Registered { get; set; }
        public Exception? Failure { get; set; }
        public List<string> Calls { get; } = [];

        /// <summary>Runs inside every registry write.</summary>
        public Action OnWrite { get; set; } = () => { };

        public bool IsRegistered() => Registered;
        public void Register() => Write("register", true);
        public void Unregister() => Write("unregister", false);

        private void Write(string call, bool registered)
        {
            Calls.Add(call);
            OnWrite();
            if (Failure is not null) throw Failure;
            Registered = registered;
        }
    }

    private static bool? StoredOptOut(string path) =>
        File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))?[FileAssociationSwitch.DisabledKey]?.GetValue<bool>() : null;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheChoiceIsOnDiskBeforeTheRegistryIsWritten(bool register)
    {
        var path = Path.Combine(_folder, "settings.json");
        // The debounced save never fires during the test: only an explicit write can put the choice on disk.
        using var settings = new JsonFileSettingsStore(path, saveDelay: TimeSpan.FromHours(1));
        var fake = new FakeAssociations { Registered = !register };
        bool? duringWrite = null;
        fake.OnWrite = () => duringWrite = StoredOptOut(path);

        var result = await new FileAssociationSwitch(fake, settings).ApplyAsync(register);

        Assert.Equal(!register, duringWrite);
        Assert.Equal(new FileAssociationResult(register, null), result);
        Assert.Equal(!register, settings.GetBool(FileAssociationSwitch.DisabledKey));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedChangePutsTheStoredChoiceBack(bool? before)
    {
        var path = Path.Combine(_folder, "settings.json");
        using var settings = new JsonFileSettingsStore(path, saveDelay: TimeSpan.FromHours(1));
        if (before is { } value) settings.SetBool(FileAssociationSwitch.DisabledKey, value);
        var fake = new FakeAssociations { Registered = true, Failure = new UnauthorizedAccessException("denied") };

        var result = await new FileAssociationSwitch(fake, settings).ApplyAsync(register: false);

        Assert.True(result.IsRegistered);
        Assert.Equal("denied", result.Error?.Message);
        Assert.Equal(before, settings.GetBool(FileAssociationSwitch.DisabledKey));
        Assert.Equal(before, StoredOptOut(path));
    }

    [Fact]
    public async Task TheCallerIsNotBlockedWhileTheRegistryIsWritten()
    {
        using var release = new ManualResetEventSlim();
        var fake = new FakeAssociations { OnWrite = release.Wait };
        var change = new FileAssociationSwitch(fake, new InMemorySettingsStore()).ApplyAsync(register: true);
        Assert.False(change.IsCompleted);   // the call returned although the write is still held
        release.Set();
        Assert.True((await change).IsRegistered);
    }

    [Fact]
    public async Task TheLaunchRegistrationNeverUndoesTheUsersChoice()
    {
        // The user opted out in this process.
        var fake = new FakeAssociations { Registered = true };
        var settings = new InMemorySettingsStore();
        var associations = new FileAssociationSwitch(fake, settings);
        await associations.ApplyAsync(register: false);
        Assert.False(await associations.RegisterOnLaunchAsync());
        Assert.Equal(["unregister"], fake.Calls);

        // Another instance opted out after this one read its settings.
        var other = new FakeAssociations();
        settings.SetBool(FileAssociationSwitch.DisabledKey, true);
        Assert.False(await new FileAssociationSwitch(other, settings).RegisterOnLaunchAsync());
        Assert.Empty(other.Calls);

        // A click while the launch registration still writes runs after it.
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var slow = new FakeAssociations();
        slow.OnWrite = () =>
        {
            writing.Set();
            release.Wait();
        };
        var gated = new FileAssociationSwitch(slow, new InMemorySettingsStore());
        var launch = gated.RegisterOnLaunchAsync();
        writing.Wait();
        var click = gated.ApplyAsync(register: false);
        release.Set();
        Assert.True(await launch);
        Assert.False((await click).IsRegistered);
        Assert.Equal(["register", "unregister"], slow.Calls);
    }

    [Fact]
    public async Task OnlyIfNeededKeepsAnExistingRegistration()
    {
        var fake = new FakeAssociations { Registered = true };
        var settings = new InMemorySettingsStore();
        var associations = new FileAssociationSwitch(fake, settings);
        Assert.True((await associations.ApplyAsync(register: true, onlyIfNeeded: true)).IsRegistered);
        Assert.Empty(fake.Calls);
        fake.Registered = false;
        Assert.True((await associations.ApplyAsync(register: true, onlyIfNeeded: true)).IsRegistered);
        Assert.Equal(["register"], fake.Calls);
        Assert.False(settings.GetBool(FileAssociationSwitch.DisabledKey));
    }

    [Theory]
    [InlineData(@"C:\Apps\SubtitleAdder.exe", null, null, true)]
    [InlineData(@"C:\Apps\subtitleadder.EXE", false, " ", true)]
    [InlineData(@"C:\Apps\SubtitleAdder.exe", true, null, false)]
    [InlineData(@"C:\dotnet\dotnet.exe", null, null, false)]
    [InlineData(null, null, null, false)]
    [InlineData(@"C:\Apps\SubtitleAdder.exe", null, @"C:\Temp\data", false)]   // a test run on another data folder
    public void OnlyTheInstalledAppRegistersAtLaunch(string? exe, bool? disabled, string? dataFolder, bool expected) =>
        Assert.Equal(expected, FileAssociationSwitch.ShouldRegisterOnLaunch(exe, disabled, dataFolder));
}
