using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

public sealed class PreviewConversionTests : IDisposable
{
    private sealed class PreviewEngine : IEngineClient
    {
        public List<(string Media, string Output, int? AudioTrack, TaskCompletionSource Done)> Calls { get; } = [];

        public async Task MakePreviewAsync(string media, string output, int? audioTrack = null, CancellationToken cancellationToken = default)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
            Calls.Add((media, output, audioTrack, done));
            await File.WriteAllTextAsync(output, "mp4", CancellationToken.None);
            await done.Task;
        }

        public IAsyncEnumerable<EngineEvent> Transcribe(string video, string outDir, TranscribeOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<EngineEvent> Translate(IReadOnlyList<Sentence> sentences, string to, string? from = null, string model = "madlad-3b", CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> RenderAsync(IReadOnlyList<Sentence> sentences, SubtitleFormat format, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<EngineModel>> ModelsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> DeleteModelAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private readonly string _root = Directory.CreateTempSubdirectory("preview-tests-").FullName;
    private readonly PreviewEngine _engine = new();
    private readonly PreviewConversion _conversion;
    private readonly List<string> _ready = [];
    private readonly List<string> _failed = [];

    public PreviewConversionTests()
    {
        _conversion = new PreviewConversion(() => _engine, ImmediateDispatcher.Instance, _root);
        _conversion.Ready += _ready.Add;
        _conversion.Failed += _failed.Add;
    }

    public void Dispose()
    {
        _conversion.Dispose();
        // The conversion deletes its folders in the background: wait instead of racing it for the same files.
        for (var i = 0; i < 400 && Folders > 0; i++) Thread.Sleep(25);
        Directory.Delete(_root, recursive: true);
    }

    private int Folders => Directory.GetDirectories(_root).Length;

    [Fact]
    public async Task TheCopyLivesAsLongAsTheVideoIsOpen()
    {
        _conversion.Reset(@"C:\v\film.rmvb");
        Assert.True(_conversion.CanStart);
        _conversion.Start(null);
        Assert.True(_conversion.IsPreparing);
        Assert.False(_conversion.CanStart);
        var call = Assert.Single(_engine.Calls);
        Assert.Equal((@"C:\v\film.rmvb", null), (call.Media, call.AudioTrack));
        call.Done.SetResult();
        await _conversion.Current;
        Assert.False(_conversion.IsPreparing);
        Assert.Equal([call.Output], _ready);
        Assert.Equal(call.Output, _conversion.PreviewPath);
        // The copy failed to play too: no second try.
        Assert.False(_conversion.CanStart);
        _conversion.Reset(null);
        Assert.Null(_conversion.PreviewPath);
        await Make.Eventually(() => Folders == 0, "the copy is deleted");
    }

    [Fact]
    public async Task CancellingDeletesWhatWasWrittenAndDoesNotStartAgain()
    {
        _conversion.Reset(@"C:\v\film.vob");
        _conversion.Start(null);
        _conversion.Cancel();
        await _conversion.Current;
        Assert.False(_conversion.IsPreparing || _conversion.CanStart);
        await Make.Eventually(() => Folders == 0, "the partial copy is deleted");
        Assert.Empty(_ready);
        Assert.Empty(_failed);
        _conversion.Reset(@"C:\v\other.vob");
        Assert.True(_conversion.CanStart);
    }

    [Fact]
    public async Task ACopyFinishedForAnEarlierVideoIsDropped()
    {
        _conversion.Reset(@"C:\v\a.vob");
        _conversion.Start(null);
        var first = _conversion.Current;
        _conversion.Reset(@"C:\v\b.vob");
        _engine.Calls[0].Done.TrySetResult();
        await first;
        Assert.Empty(_ready);
        Assert.Null(_conversion.PreviewPath);
        await Make.Eventually(() => Folders == 0, "the copy is deleted");
    }

    [Fact]
    public async Task AnotherAudioTrackKeepsTheOldCopyUntilTheNewOneIsReady()
    {
        _conversion.Reset(@"C:\v\a.vob");
        _conversion.Start(null);
        _engine.Calls[0].Done.SetResult();
        await _conversion.Current;
        _conversion.Start(2);
        Assert.Equal((2, 2), (_conversion.AudioTrack, _engine.Calls[1].AudioTrack));
        Assert.True(File.Exists(_ready[0]));
        _engine.Calls[1].Done.SetResult();
        await _conversion.Current;
        Assert.Equal(_engine.Calls[1].Output, _conversion.PreviewPath);
        await Make.Eventually(() => Folders == 1, "the old copy is deleted");
    }

    [Fact]
    public async Task AFailureCarriesTheEnginesMessage()
    {
        _conversion.Reset(@"C:\v\a.vob");
        _conversion.Start(null);
        _engine.Calls[0].Done.SetException(EngineException.Failed("bozuk"));
        await _conversion.Current;
        Assert.Equal(["bozuk"], _failed);
        Assert.False(_conversion.CanStart);
    }

    [Fact]
    public void WithoutAnEngineThePlayersOwnReasonIsShown()
    {
        using var conversion = new PreviewConversion(() => null, ImmediateDispatcher.Instance, _root);
        conversion.Failed += _failed.Add;
        conversion.Reset(@"C:\v\a.vob");
        Assert.False(conversion.CanStart);
        // Asked for by the user (another audio track): they are told why it does not work.
        conversion.Start(2);
        Assert.Single(_failed);
        Assert.False(conversion.IsPreparing);
    }

    [Fact]
    public void OnlyMediaFilesAreConverted()
    {
        _conversion.Reset(@"C:\v\notes.txt");
        Assert.False(_conversion.CanStart);
        _conversion.Reset(null);
        Assert.False(_conversion.CanStart);
    }

    [Fact]
    public async Task AScratchFolderIsDeletedOnceItsFilesAreClosed()
    {
        var folder = ScratchFolder.Create("x", _root);
        var open = File.Create(Path.Combine(folder.FullPath, "a"));
        folder.Dispose();
        await Task.Delay(50);
        open.Dispose();
        await folder.Deletion;
        Assert.False(Directory.Exists(folder.FullPath));
    }
}
