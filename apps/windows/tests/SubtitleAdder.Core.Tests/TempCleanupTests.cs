using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

/// <summary>What the app leaves in its temp folder when it ends, and what it lets another instance keep.</summary>
public sealed class TempCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SubtitleAdder");
    private readonly Func<string, bool> _processes = SubtitleViewModel.IsOtherRunning;

    /// <summary>The processes that run besides this one, by name; an app of the user's may really be running.</summary>
    private readonly HashSet<string> _running = [];

    public TempCleanupTests()
    {
        Directory.CreateDirectory(_root);
        SubtitleViewModel.IsOtherRunning = _running.Contains;
    }

    public void Dispose() => SubtitleViewModel.IsOtherRunning = _processes;

    private string Young(string folder, string name = "young")
    {
        var path = Path.Combine(folder, $"{Guid.NewGuid():N}-{name}");
        File.WriteAllText(path, "x");
        return path;
    }

    private string Old(string folder)
    {
        var path = Young(folder, "old");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-3));
        return path;
    }

    private static SubtitleViewModel ViewModel() => new(new ModelCatalog(null), new InMemorySettingsStore());

    [Fact]
    public void OnExitTheEnginesJustKilledDoNotPassForAnotherInstance()
    {
        var asked = 0;
        // Still listed for a moment after they were killed.
        SubtitleViewModel.IsOtherRunning = name => name == "subtitle-engine" && ++asked <= 3;
        var wav = Young(_root, "a.wav");
        ViewModel().Dispose();
        Assert.False(File.Exists(wav));
        Assert.Equal(5, asked);   // three times there, once gone, and once more by the cleanup
    }

    [Fact]
    public void OnExitTheAppsOwnFoldersAreGoneBeforeTheProcessEnds()
    {
        var folder = ScratchFolder.Create("pictures");
        Directory.CreateDirectory(Path.Combine(folder.FullPath, "pictures-1"));
        Young(Path.Combine(folder.FullPath, "pictures-1"), "1.png");
        var disposed = ScratchFolder.Create("preview");
        var stillOpen = File.Create(Path.Combine(disposed.FullPath, "preview.mp4"));
        disposed.Dispose();
        SubtitleViewModel.IsOtherRunning = _ =>
        {
            stillOpen.Dispose();   // the player lets go of its file a moment later
            return true;           // another instance runs: nothing recent would go by the cleanup's rules
        };
        ViewModel().Dispose();
        Assert.False(Directory.Exists(folder.FullPath));
        Assert.False(Directory.Exists(disposed.FullPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCleanupLeavesTheFoldersOfARunningAppAlone(bool anotherInstance)
    {
        if (anotherInstance) _running.Add("SubtitleAdder");
        // The mark is held by a handle, whichever process has it: a folder of this one stands for one of another.
        var used = ScratchFolder.Create("pictures");
        var picture = Old(used.FullPath);
        // What an app that crashed has left: Windows closed and deleted its mark.
        var left = Directory.CreateDirectory(Path.Combine(_root, $"pictures-{Guid.NewGuid():N}")).FullName;
        var leftPicture = Old(left);
        var oldWav = Old(_root);
        var youngWav = Young(_root);

        SubtitleViewModel.CleanupTempDirectory();
        Assert.True(File.Exists(picture));
        Assert.False(File.Exists(leftPicture) || File.Exists(oldWav));
        Assert.Equal(anotherInstance, File.Exists(youngWav));

        used.Dispose();
        await used.Deletion;
        Assert.False(Directory.Exists(used.FullPath));
    }
}
