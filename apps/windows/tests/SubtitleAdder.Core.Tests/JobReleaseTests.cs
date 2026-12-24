using SubtitleAdder.Core;
using static SubtitleAdder.Core.Tests.TrackMenuTests;

namespace SubtitleAdder.Core.Tests;

/// <summary>However a job, a queued job or a batch item ends, its video is free afterwards and whatever waited goes on.</summary>
public sealed class JobReleaseTests : TrackTestBase
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static string Srt(string video) => Path.ChangeExtension(video, ".srt");

    private List<FakeEngineClient.TranscribeCall> Transcribed => _engine.Jobs.TranscribeCalls;

    private async Task Open(string video)
    {
        _vm.OpenVideo(video);
        await _vm.TrackWork.WaitAsync(Patience);
    }

    private PlaylistItem Row(string video) => Assert.Single(_vm.Playlist, i => i.VideoPath == video);

    /// <summary>Nothing works on the opened video or waits for it: it can be transcribed, and a track can be read into it.</summary>
    private void IsFree()
    {
        Assert.False(_vm.IsWorking);
        Assert.True(_vm.GenerateCommand.CanExecute(null));
        Assert.All(_vm.TrackMenu.Subtitles.Skip(1), track => Assert.True(track.Enabled));
    }

    /// <summary>Offline mode is switched on, and the model with this id is not on disk (any more).</summary>
    private void GoOfflineWithout(string model)
    {
        _engine.Jobs.CatalogModels =
        [
            Make.Model("large-v3", downloaded: model != "large-v3"),
            Make.Model("speaker-diarization", downloaded: true, kind: "diarization"),
            Make.Model("madlad-3b", downloaded: model != "madlad-3b", kind: "translation"),
        ];
        _vm.OfflineMode = true;
    }

    // MARK: - A translation that can't start

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ATranslationThatCannotStartAfterItsTranscriptionEndsTheJob(bool fromTheQueue, bool inTheBackground)
    {
        var video = Video("a.mkv", Text(3, "de"));
        var next = Video("next.mkv");
        if (fromTheQueue)
        {
            await Open(Video("first.mkv"));
            _vm.Generate();
        }
        await Open(video);
        _vm.GenerateAndTranslate();
        if (fromTheQueue)
        {
            _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "ilk")));
            await Make.Eventually(() => Transcribed.Count == 2, "the job from the queue");
        }
        var job = _vm.CurrentJob;
        await Open(next);
        _vm.Generate();
        if (!inTheBackground) await Open(video);

        GoOfflineWithout("madlad-3b");
        var before = Transcribed.Count;
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "bir")));
        await job.WaitAsync(Patience);
        await Make.Eventually(() => Transcribed.Count == before + 1, "the next video in the queue");
        Assert.Equal(next, Transcribed[^1].Video);
        Assert.Empty(_engine.Jobs.TranslateCalls);

        if (inTheBackground)
        {
            // The failure is that video's, not the one's on screen.
            Assert.Equal(JobStatusKind.Working, _vm.StatusKind);
            Assert.False(_vm.CanGoOnlineAndRetry);
            await Open(video);
        }
        Assert.Equal(JobStatusKind.Failed, _vm.StatusKind);
        Assert.Contains("Çevrimdışı mod", _vm.StatusText);
        Assert.Equal(PlaylistItemState.Failed, Row(video).State);
        Assert.Equal(["bir"], _vm.Sentences.Select(s => s.Text));
        IsFree();

        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "sonra")));
        await Make.Eventually(() => _vm.CanStartPlaylist, "the end of the queue");
        // Online again, a batch run translates the lines that are there instead of repeating the old failure.
        _vm.OfflineMode = false;
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "one")]));
        await run.WaitAsync(Patience);
        Assert.Equal(PlaylistItemState.Completed, Row(video).State);
        Assert.Equal("one", File.ReadAllText(Srt(video)));
    }

    [Fact]
    public async Task ABatchItemThatCannotStartFailsAloneAndTheRunEnds()
    {
        string[] videos = [Video("one.mkv"), Video("two.mkv")];
        // Two items at a time change the list here, which only a real UI thread keeps in order.
        using var ui = new UiThread();
        await ui.Run(async () =>
        {
            using var vm = new SubtitleViewModel(new ModelCatalog(_engine), _settings, new SynchronizationContextDispatcher());
            vm.OpenVideo(Video("shown.mkv"));
            vm.AddToPlaylist(videos);
            var run = vm.RunPlaylistAsync();
            await Make.Eventually(() => Transcribed.Count == 1, "transcription");
            GoOfflineWithout("large-v3");
            vm.OfflineMode = true;
            _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "bir")));
            await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
            _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "one")]));
            await run.WaitAsync(Patience);
            Assert.Equal([PlaylistItemState.Completed, PlaylistItemState.Failed], vm.Playlist.Select(i => i.State));
            Assert.Contains("Çevrimdışı mod", vm.Playlist[1].StatusText);
            Assert.NotEqual(JobStatusKind.Failed, vm.StatusKind);   // the video on screen has nothing to do with it
            Assert.False(vm.IsWorking);
        });
    }

    [Fact]
    public async Task ARunThatIsStoppedLeavesNoRowBusy()
    {
        string[] videos = [Video("one.mkv"), Video("two.mkv")];
        var extracted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The second video's audio is extracted ahead, and is through at the moment the run is stopped.
        async IAsyncEnumerable<EngineEvent> Extract()
        {
            yield return new EngineEvent.Stage(EngineStage.ExtractingAudio, 0.5);
            await extracted.Task;
        }
        _engine.Extraction = video => video == videos[1] ? Extract() : AsyncEnumerable.Empty<EngineEvent>();
        using var ui = new UiThread();
        await ui.Run(async () =>
        {
            using var vm = new SubtitleViewModel(new ModelCatalog(_engine), _settings, new SynchronizationContextDispatcher());
            vm.AddToPlaylist(videos);
            var run = vm.RunPlaylistAsync();
            await Make.Eventually(() => Transcribed.Count == 1 && vm.Playlist[1].State == PlaylistItemState.Working, "both rows");
            vm.Cancel();
            extracted.SetResult();
            await run.WaitAsync(Patience);
            Assert.All(vm.Playlist, item => Assert.Equal(PlaylistItemState.Pending, item.State));
            Assert.True(vm.CanStartPlaylist);
        });
    }

    // MARK: - The queue

    [Fact]
    public async Task ASubtitleFileLoadedOverARunningJobLetsTheNextVideoGoOn()
    {
        var video = Video("a.mkv", Text(3, "de"));
        var next = Video("next.mkv");
        await Open(video);
        _vm.Generate();
        await Open(next);
        _vm.Generate();
        await Open(video);
        var file = Path.Combine(_folder, "other.srt");
        File.WriteAllText(file, "1\n00:00:01,000 --> 00:00:02,000\nDosyadan\n");
        _engine.Jobs.Reset();
        Assert.True(_vm.TryLoadSubtitleFile(file));
        await Make.Eventually(() => Transcribed.Count == 2, "the next video");
        Assert.Equal(next, Transcribed[1].Video);
        Assert.Equal(["Dosyadan"], _vm.Sentences.Select(s => s.Text));
        Assert.Equal(PlaylistItemState.Completed, Row(video).State);
        IsFree();
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "sonra")));
        await Make.Eventually(() => Row(next).State == PlaylistItemState.Completed && _vm.CanUndo is false, "the end of the queue");
        Assert.Equal(["Dosyadan"], _vm.Sentences.Select(s => s.Text));
    }

    [Fact]
    public async Task ASubtitleFileLoadedForAVideoThatWaitsTakesItOutOfTheQueue()
    {
        var first = Video("first.mkv");
        var video = Video("a.mkv", Text(3, "de"));
        await Open(first);
        _vm.Generate();
        await Open(video);
        _vm.Generate();
        var file = Path.Combine(_folder, "other.srt");
        File.WriteAllText(file, "1\n00:00:01,000 --> 00:00:02,000\nDosyadan\n");
        Assert.True(_vm.TryLoadSubtitleFile(file));
        IsFree();
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "ilk")));
        await Make.Eventually(() => Row(first).State == PlaylistItemState.Completed, "the running job");
        // Its turn never comes: it would wipe the file's lines and transcribe the video.
        Assert.Single(Transcribed);
        Assert.Equal(["Dosyadan"], _vm.Sentences.Select(s => s.Text));
    }

    [Fact]
    public async Task ABatchRunTakesOverAVideoThatWaitedInTheQueue()
    {
        var first = Video("first.mkv", Text(3, "de"));
        var video = Video("a.mkv", Text(3, "de"));
        await Open(first);
        _vm.Generate();
        await Open(video);
        _vm.Generate();
        _engine.Jobs.Reset();
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => Transcribed.Count == 2, "transcription");
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "bir")));
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "one")]));
        await run.WaitAsync(Patience);
        Assert.Equal(PlaylistItemState.Completed, Row(video).State);
        IsFree();
        // The next job that ends does not start the old one.
        await Open(Video("other.mkv"));
        _vm.Generate();
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "başka")));
        await _vm.CurrentJob.WaitAsync(Patience);
        Assert.Equal(3, Transcribed.Count);
        // The job the run displaced does not leave its video busy either.
        await Open(first);
        IsFree();
    }

    [Fact]
    public async Task AQueuedTranslationWhoseLinesAreGoneLetsGoOfTheVideo()
    {
        var video = Video("a.mkv", Text(3, "de"));
        await Open(video);
        (await ReadOf(3)).Complete(Line(1, "eins"));
        await HasLines("eins");
        var first = Video("first.mkv");
        await Open(first);
        _vm.Generate();
        await Open(video);
        _vm.TranslateLines();
        _vm.Selection = _vm.Sentences[0].Uid;
        _vm.DeleteSelected();
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "ilk")));
        await Make.Eventually(() => Row(first).State == PlaylistItemState.Completed && !_vm.IsWorking, "the queue");
        Assert.DoesNotContain(_vm.Playlist, i => i.VideoPath == video);
        IsFree();
    }

    [Fact]
    public async Task StoppingLeavesNoVideoBusyInTheList()
    {
        var video = Video("a.mkv", Text(3, "de"));
        var next = Video("next.mkv", Text(3, "de"));
        await Open(video);
        _vm.Generate();
        await Open(next);
        _vm.Generate();
        await Open(video);
        var jobs = _vm.CurrentJob;
        _vm.Cancel();
        await jobs.WaitAsync(Patience);
        Assert.Empty(_vm.Playlist);
        IsFree();
        await Open(next);
        IsFree();
    }

    [Fact]
    public async Task AJobFromTheQueueThatIsStoppedIsOver()
    {
        await Open(Video("first.mkv"));
        _vm.Generate();
        await Open(Video("a.mkv", Text(3, "de")));
        _vm.Generate();
        var job = _vm.CurrentJob;
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "ilk")));
        await Make.Eventually(() => Transcribed.Count == 2, "the job from the queue");
        _vm.Cancel();
        await job.WaitAsync(Patience);
        IsFree();
    }
}
