using System.Diagnostics;
using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

/// <summary>
/// The explorer's search also finds files in all folders below the current one. They are listed live and never written
/// to the media index, and without a logged-in profile nothing from the rest of the index shows up.
/// </summary>
public sealed class ExplorerSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SubtitleAdderExplorerSearch_" + Guid.NewGuid().ToString("N"));
    private readonly string _indexPath;

    public ExplorerSearchTests()
    {
        Touch("lib/Movies/Alpha.mp4");
        Touch("lib/Movies/notes.txt");
        Touch("lib/Movies/Series/Ep1.mp4");
        Touch("lib/Movies/Series/Season 2/Ep7.mkv");
        Touch("lib/Other/Gamma.mp4");
        _indexPath = Dir("media-index.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string Dir(string relative) => Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private string Touch(string relative)
    {
        var path = Dir(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    private static string[] Names(FileExplorerViewModel vm) => [.. vm.Files.Select(f => f.FileName)];

    /// <summary>Runs <paramref name="body"/> on a UI thread and checks that every notification was raised there.</summary>
    private static async Task OnUiThread(FileExplorerViewModelFactory create, Func<FileExplorerViewModel, Task> body)
    {
        using var ui = new UiThread();
        var elsewhere = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        await ui.Run(async () =>
        {
            var vm = create(new SynchronizationContextDispatcher());
            vm.PropertyChanged += (_, e) =>
            {
                if (Environment.CurrentManagedThreadId != ui.ThreadId) elsewhere.Enqueue(e.PropertyName);
            };
            await body(vm);
        });
        Assert.Empty(elsewhere);
    }

    private delegate FileExplorerViewModel FileExplorerViewModelFactory(IUiDispatcher ui);

    [Fact]
    public async Task SearchFindsFilesInAllFoldersBelow_WithoutIndexingThem()
    {
        var index = new MediaLibraryIndex(_indexPath);
        await OnUiThread(ui => new FileExplorerViewModel(index, new InMemorySettingsStore(), ui), async vm =>
        {
            await vm.NavigateToAsync(Dir("lib/Movies"), crawlSubfolders: false);
            var stamp = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(_indexPath, stamp);
            var stored = File.ReadAllText(_indexPath);

            vm.SearchQuery = "ep";
            Assert.True(vm.IsScanning);
            var listing = vm.SubtreeListing;
            await listing;
            Assert.False(vm.IsScanning);
            Assert.Equal(["Ep1.mp4", "Ep7.mkv"], Names(vm));   // the nearest folder first
            Assert.Equal(Dir("lib/Movies/Series/Season 2/Ep7.mkv"), vm.Files[1].FullPath);

            // A folder's name finds the files in it, and typing on filters what is already listed.
            vm.SearchQuery = "season";
            Assert.Equal(["Ep7.mkv"], Names(vm));
            // A folder next to the current one is not below it.
            vm.SearchQuery = "gamma";
            Assert.Empty(vm.Files);
            Assert.Same(listing, vm.SubtreeListing);

            Assert.False(index.IsDirectoryIndexed(Dir("lib/Movies/Series")));
            Assert.Equal(1, index.TotalIndexedFiles);
            Assert.Equal(stored, File.ReadAllText(_indexPath));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(_indexPath));

            // A subtitle written next to a result shows its badge, still without the index.
            vm.SearchQuery = "ep7";
            Assert.Null(vm.Files[0].SidecarBadge);
            Touch("lib/Movies/Series/Season 2/Ep7.srt");
            await vm.SyncToVideoPathAsync(Dir("lib/Movies/Series/Season 2/Ep7.mkv"));
            Assert.Equal("SRT", Assert.Single(vm.Files).SidecarBadge);
            Assert.False(index.IsDirectoryIndexed(Dir("lib/Movies/Series/Season 2")));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(_indexPath));

            // Refresh lists again; the current folder's own files come first.
            Touch("lib/Movies/Epilogue.mp4");
            vm.SearchQuery = "ep";
            await vm.RefreshAsync();
            await vm.SubtreeListing;
            Assert.Equal(["Epilogue.mp4", "Ep1.mp4", "Ep7.mkv"], Names(vm));

            // Ending the search shows the folder again; one level up, it reaches every folder below.
            vm.SearchQuery = "";
            Assert.Equal(["Alpha.mp4", "Epilogue.mp4"], Names(vm));
            vm.SearchQuery = "gamma";
            await vm.GoUpAsync();
            await vm.SubtreeListing;
            Assert.Equal(["Gamma.mp4"], Names(vm));
        });
    }

    [Fact]
    public async Task WithoutAProfileNothingFromTheRestOfTheIndexIsFound()
    {
        var index = new MediaLibraryIndex(_indexPath);
        await index.ScanDirectoryAsync(Dir("lib/Other"));
        await OnUiThread(ui => new FileExplorerViewModel(index, new InMemorySettingsStore(), ui), async vm =>
        {
            await vm.NavigateToAsync(Dir("lib/Movies"), crawlSubfolders: false);
            vm.SearchQuery = "gamma";
            await vm.SubtreeListing;
            Assert.Empty(vm.Files);

            vm.IsLoggedIn = true;
            Assert.Equal(["Gamma.mp4"], Names(vm));
            vm.IsLoggedIn = false;
            Assert.Empty(vm.Files);

            // A session change forgets the search and what it listed.
            vm.SearchQuery = "ep";
            await vm.SubtreeListing;
            Assert.NotEmpty(vm.Files);
            await vm.ResetForSessionChangeAsync();
            Assert.Equal("", vm.SearchQuery);
            Assert.DoesNotContain(vm.Files, f => f.FileName.StartsWith("Ep", StringComparison.Ordinal));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearingTheTextOrLeavingTheFolderCancelsTheListing(bool clearText)
    {
        var index = new MediaLibraryIndex(_indexPath);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Lists the current folder and Series, then stays inside "Season 2" until it is cancelled.
        async Task<DirectorySnapshot> List(string path, CancellationToken token)
        {
            if (path.EndsWith("Season 2", StringComparison.Ordinal))
            {
                reached.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return await index.ScanDirectoryTransientAsync(path, token);
        }
        FileExplorerViewModel Create(IUiDispatcher ui) => new(index, new InMemorySettingsStore(), ui)
        {
            SubtreeWalker = new MediaSubtreeWalker(List, batchInterval: TimeSpan.Zero),
        };
        await OnUiThread(Create, async vm =>
        {
            await vm.NavigateToAsync(Dir("lib/Movies"), crawlSubfolders: false);
            vm.SearchQuery = "ep";
            var listing = vm.SubtreeListing;
            await reached.Task;
            Assert.Equal(["Ep1.mp4"], Names(vm));   // live: shown while the rest is still being listed
            Assert.True(vm.IsScanning);

            if (clearText) vm.SearchQuery = "";
            else await vm.NavigateToAsync(Dir("lib/Other"), crawlSubfolders: false);
            await listing;
            await vm.SubtreeListing;
            Assert.False(vm.IsScanning);
            Assert.Equal(clearText ? ["Alpha.mp4"] : [], Names(vm));
        });
    }

    // ---- The walker -------------------------------------------------------------------------------------------------

    private static IndexedMediaFile Media(string folder, string name) =>
        new(Path.Combine(folder, name), name, folder, 1, default, false, null, default);

    private static async Task<(List<string> Listed, List<SubtreeMediaFile> Found)> Walk(
        string root, Func<string, (string[] Subfolders, string[] Files)> tree, Func<string, string?>? linkTarget = null)
    {
        var listed = new List<string>();
        var found = new List<SubtreeMediaFile>();
        var walker = new MediaSubtreeWalker((path, _) =>
        {
            listed.Add(path);
            var (subfolders, files) = tree(path);
            return Task.FromResult(new DirectorySnapshot(
                path, [.. subfolders.Select(s => Path.Combine(path, s))], [.. files.Select(f => Media(path, f))], default));
        }, linkTarget ?? (_ => null));
        await walker.WalkAsync(root, batch =>
        {
            found.AddRange(batch);
            return Task.CompletedTask;
        }, CancellationToken.None);
        return (listed, found);
    }

    private static readonly string FakeRoot = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "walk-root");

    [Fact]
    public async Task WalkStopsAtTheDepthLimit()
    {
        // An endless chain: every folder holds one folder and one file.
        var (listed, found) = await Walk(FakeRoot, _ => (["d"], ["f.mp4"]));
        Assert.Equal(16, MediaSubtreeWalker.MaxDepth);
        Assert.Equal(17, listed.Count);   // the root and 16 levels below it
        Assert.Equal(16, found.Count);    // the root's own file is the current listing
        Assert.Equal(Path.Combine("d", "f.mp4"), found[0].RelativePath);
    }

    [Fact]
    public async Task WalkStopsAtTheFolderLimit_NearestFoldersFirst()
    {
        var names = Enumerable.Range(0, 100).Select(i => $"d{i}").ToArray();
        var (listed, _) = await Walk(FakeRoot, _ => (names, []));
        Assert.Equal(5000, MediaSubtreeWalker.MaxFolders);
        Assert.Equal(5000, listed.Count);
        Assert.Equal(names.Select(n => Path.Combine(FakeRoot, n)), listed.Skip(1).Take(100));
    }

    [Fact]
    public async Task WalkStopsAtTheFileLimit()
    {
        var files = Enumerable.Range(0, MediaSubtreeWalker.MaxFiles / 2 + 1).Select(i => $"{i}.mp4").ToArray();
        var (listed, found) = await Walk(FakeRoot, path => path == FakeRoot ? (["a", "b", "c"], []) : ([], files));
        Assert.Equal(MediaSubtreeWalker.MaxFiles, found.Count);
        Assert.Equal(3, listed.Count);
    }

    [Fact]
    public async Task LinksBackIntoTheTreeAreListedOnce()
    {
        // up -> the root, twin -> a sibling, outside -> a folder elsewhere whose own link comes back here.
        var elsewhere = Path.Combine(Path.GetPathRoot(FakeRoot)!, "elsewhere");
        string? Target(string path) => Path.GetFileName(path) switch
        {
            "up" or "back" => FakeRoot,
            "twin" => Path.Combine(FakeRoot, "a"),
            "outside" => elsewhere,
            _ => null,
        };
        var (listed, found) = await Walk(FakeRoot, path => Path.GetFileName(path) switch
        {
            "a" => ([], ["a.mp4"]),
            "outside" => (["back"], ["o.mp4"]),
            _ => (["a", "outside", "twin", "up"], []),
        }, Target);
        Assert.Equal([FakeRoot, Path.Combine(FakeRoot, "a"), Path.Combine(FakeRoot, "outside")], listed);
        Assert.Equal(["a.mp4", "o.mp4"], found.Select(f => f.File.FileName));
    }

    [Fact]
    public async Task ARealJunctionLoopEnds()
    {
        if (!OperatingSystem.IsWindows()) return;
        var movies = Dir("lib/Movies");
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", Path.Combine(movies, "Series", "Loop"), movies])
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        })!)
        {
            await mklink.WaitForExitAsync();
            Assert.Equal(0, mklink.ExitCode);
        }

        var index = new MediaLibraryIndex(_indexPath);
        var found = new List<SubtreeMediaFile>();
        await new MediaSubtreeWalker(index.ScanDirectoryTransientAsync).WalkAsync(movies, batch =>
        {
            found.AddRange(batch);
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.Equal([Path.Combine("Series", "Ep1.mp4"), Path.Combine("Series", "Season 2", "Ep7.mkv")], found.Select(f => f.RelativePath));
    }
}
