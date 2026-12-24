using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SubtitleAdder.Core;
using static SubtitleAdder.Core.Tests.TrackMenuTests;

namespace SubtitleAdder.Core.Tests;

/// <summary>An engine whose track commands are fed by the test; everything else is the usual fake.</summary>
internal sealed class TrackEngine : IEngineClient
{
    public sealed record Read(string Media, int Track, string? OutDir, Channel<EngineEvent> Events)
    {
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Send(params EngineEvent[] events)
        {
            foreach (var e in events) Events.Writer.TryWrite(e);
        }

        public void Snapshot(params Sentence[] lines) => Send(new EngineEvent.Subtitles(Track, false, lines));

        public void Complete(params Sentence[] lines)
        {
            Send(new EngineEvent.Subtitles(Track, true, lines));
            Events.Writer.TryComplete();
        }

        public void Fail(string message) => Events.Writer.TryComplete(EngineException.Failed(message));
    }

    public FakeEngineClient Jobs { get; } = new();
    public Dictionary<string, MediaTracks> Media { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<Read> Reads { get; } = [];
    public List<int?> AudioExtractions { get; } = [];

    /// <summary>What extracting a video's audio says; nothing by default.</summary>
    public Func<string, IAsyncEnumerable<EngineEvent>> Extraction { get; set; } = _ => AsyncEnumerable.Empty<EngineEvent>();

    public Task<MediaTracks> TracksAsync(string media, CancellationToken cancellationToken = default) =>
        Task.FromResult(Media.GetValueOrDefault(media, MediaTracks.Empty));

    public async IAsyncEnumerable<EngineEvent> ExtractSubtitles(
        string media, int track, string? outDir = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var read = new Read(media, track, outDir, Channel.CreateUnbounded<EngineEvent>());
        lock (Reads) Reads.Add(read);
        try
        {
            await foreach (var e in read.Events.Reader.ReadAllAsync(cancellationToken)) yield return e;
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested) read.Cancelled.TrySetResult();
        }
    }

    public IAsyncEnumerable<EngineEvent> ExtractAudio(string video, string outDir, int? audioTrack, CancellationToken cancellationToken = default)
    {
        lock (AudioExtractions) AudioExtractions.Add(audioTrack);
        return Extraction(video);
    }

    public IAsyncEnumerable<EngineEvent> Transcribe(string video, string outDir, TranscribeOptions? options = null, CancellationToken cancellationToken = default) =>
        Jobs.Transcribe(video, outDir, options, cancellationToken);

    public IAsyncEnumerable<EngineEvent> Translate(IReadOnlyList<Sentence> sentences, string to, string? from = null, string model = "madlad-3b", CancellationToken cancellationToken = default) =>
        Jobs.Translate(sentences, to, from, model, cancellationToken);

    public Task<string> RenderAsync(IReadOnlyList<Sentence> sentences, SubtitleFormat format, CancellationToken cancellationToken = default) =>
        Jobs.RenderAsync(sentences, format, cancellationToken);

    public Task<IReadOnlyList<EngineModel>> ModelsAsync(CancellationToken cancellationToken = default) => Jobs.ModelsAsync(cancellationToken);

    public Task<int> DeleteModelAsync(string id, CancellationToken cancellationToken = default) => Jobs.DeleteModelAsync(id, cancellationToken);
}

/// <summary>A view model on a folder of its own whose engine lists and reads the tracks the test wants.</summary>
public abstract class TrackTestBase : IDisposable
{
    private protected readonly string _folder = Directory.CreateTempSubdirectory("track-flow-").FullName;
    private protected readonly LanguageScope _language = new(UILanguage.Tr);
    private protected readonly TrackEngine _engine = new();
    private protected readonly InMemorySettingsStore _settings = new();
    private protected readonly SubtitleViewModel _vm;
    private protected readonly List<LocalizedMessage> _failures = [];

    protected TrackTestBase()
    {
        _settings.SetBool(SubtitleViewModel.OfflineModeDefaultsKey, false);
        _vm = new SubtitleViewModel(new ModelCatalog(_engine), _settings);
        _vm.TrackFailed += _failures.Add;
    }

    public void Dispose()
    {
        // Not Dispose: that also empties the temp folder shared with a running app.
        _vm.OpenVideo(null);
        _language.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private protected static Sentence Line(int id, string text) => new(id, id, id + 0.5, text);

    private protected string Video(string name, params SubtitleTrackInfo[] subtitles) => Video(name, [Audio(1)], subtitles);

    private protected string Video(string name, AudioTrackInfo[] audio, params SubtitleTrackInfo[] subtitles)
    {
        var path = Path.Combine(_folder, name);
        _engine.Media[path] = new MediaTracks(audio, subtitles);
        return path;
    }

    private protected async Task<TrackEngine.Read> NextRead(int count = 1)
    {
        await Make.Eventually(() => { lock (_engine.Reads) return _engine.Reads.Count >= count; }, $"read {count}");
        return _engine.Reads[count - 1];
    }

    private protected async Task HasLines(params string[] texts) =>
        await Make.Eventually(() => _vm.Sentences.Select(s => s.Text).SequenceEqual(texts), $"lines {string.Join(", ", texts)}");

    /// <summary>Opens a video whose Turkish track (stream 3) was read to the end by itself.</summary>
    private protected async Task<string> OpenWithTrack(string name = "a.mkv", params SubtitleTrackInfo[] others)
    {
        var video = Video(name, [Text(3, "tr"), .. others]);
        var reads = _engine.Reads.Count;
        _vm.OpenVideo(video);
        (await NextRead(reads + 1)).Complete(Line(1, "bir"), Line(2, "iki"));
        await _vm.TrackWork;
        await HasLines("bir", "iki");
        return video;
    }

    /// <summary>Chooses a track by hand and returns its read.</summary>
    private protected async Task<TrackEngine.Read> ReadOf(int track)
    {
        var count = _engine.Reads.Count;
        _vm.ChooseTrack(new TrackChoice.Subtitle(track));
        return await NextRead(count + 1);
    }
}

/// <summary>Subtitle and audio tracks inside the opened video, from the menu to the line list.</summary>
public sealed class TrackFlowTests : TrackTestBase
{
    [Fact]
    public async Task AVideosOwnSubtitlesFillTheEmptyListAsTheyAreRead()
    {
        _vm.OpenVideo(Video("a.mkv", Text(2, "en", isDefault: true), Text(3, "tr")));
        var read = await NextRead();
        Assert.Equal(3, read.Track);
        read.Send(new EngineEvent.Stage(EngineStage.ExtractingSubtitles, 0.25));
        read.Snapshot(Line(1, "bir"));
        await HasLines("bir");
        var first = _vm.Sentences[0].Uid;
        Assert.True(_vm.IsTrackFillingLines);
        Assert.Contains("Okunuyor… %25", _vm.StatusText);
        // Translating, saving and exporting wait for the rest; generating is still offered.
        _vm.Selection = first;
        Assert.False(_vm.TranslateCommand.CanExecute(null) || _vm.CanTranslateSelected || _vm.CanExport || _vm.CanSaveSubtitle);
        Assert.Null(await _vm.SaveSubtitleToVideoFolderAsync());
        Assert.True(_vm.GenerateCommand.CanExecute(null));
        read.Snapshot(Line(1, "bir"), Line(2, "iki"));
        await HasLines("bir", "iki");
        Assert.Equal(first, _vm.Sentences[0].Uid);
        Assert.Equal(first, _vm.Selection);
        read.Complete(Line(1, "bir"), Line(2, "iki"), Line(3, "üç"));
        await _vm.TrackWork;
        await HasLines("bir", "iki", "üç");
        Assert.True(_vm.TranslateCommand.CanExecute(null) && _vm.CanExport && _vm.CanSaveSubtitle);
        Assert.False(_vm.CanUndo);
        Assert.Equal(JobStatusKind.Finished, _vm.StatusKind);
        Assert.Equal([false, false, true], _vm.TrackMenu.Subtitles.Select(i => i.Active));
        // Nothing was written next to the video and no queue row appeared.
        Assert.Empty(Directory.GetFiles(_folder));
        Assert.Empty(_vm.Playlist);
        Assert.Empty(_failures);
    }

    [Fact]
    public async Task ASubtitleFileNextToTheVideoWins()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        File.WriteAllText(Path.ChangeExtension(video, ".srt"), "1\n00:00:01,000 --> 00:00:02,000\nDosyadan\n");
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        Assert.Equal(["Dosyadan"], _vm.Sentences.Select(s => s.Text));
        Assert.Empty(_engine.Reads);
        Assert.True(_vm.HasTrackChoices);
    }

    [Fact]
    public async Task ASubtitleFileThatAppearedReplacesUntouchedLinesWhenTheVideoOpensAgain()
    {
        var video = await OpenWithTrack();
        _vm.OpenVideo(Video("b.mkv"));
        File.WriteAllText(Path.ChangeExtension(video, ".srt"), "1\n00:00:01,000 --> 00:00:02,000\nDosyadan\n");
        _vm.OpenVideo(video);
        await HasLines("Dosyadan");
        Assert.Equal([true, false], _vm.TrackMenu.Subtitles.Select(i => i.Active));
    }

    [Fact]
    public async Task EditingLinesThatStillComeInStopsTheReadAndKeepsTheEdit()
    {
        _vm.OpenVideo(Video("a.mkv", Text(3, "tr")));
        var read = await NextRead();
        read.Snapshot(Line(1, "bir"), Line(2, "iki"));
        await HasLines("bir", "iki");
        _vm.SetText("değişti", _vm.Sentences[0].Uid);
        // The lines are the user's now: they can be saved at once.
        Assert.False(_vm.IsTrackFillingLines);
        Assert.True(_vm.CanSaveSubtitle);
        read.Snapshot(Line(1, "bir"), Line(2, "iki"), Line(3, "üç"));
        await read.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(["değişti", "iki"], _vm.Sentences.Select(s => s.Text));
        Assert.Equal([TrackMessages.StoppedByEdit], _failures);
        Assert.False(_vm.TrackMenu.Subtitles[0].Enabled);

        // Choosing the track again adds what was missing, by time, as one undo step.
        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        (await NextRead(2)).Complete(Line(1, "bir"), new Sentence(2, 1.6, 1.9, "geç gelen"), Line(2, "iki"), Line(3, "üç"));
        await _vm.TrackWork;
        await HasLines("değişti", "geç gelen", "iki", "üç");
        Assert.Equal([1, 2, 3, 4], _vm.Sentences.Select(s => s.Id));
        Assert.DoesNotContain("yalnızca bir kısmı yüklendi", _vm.StatusText);
        _vm.Undo();
        Assert.Equal(["değişti", "iki"], _vm.Sentences.Select(s => s.Text));
        // Half a track again, and it says so; the rest can be added again.
        Assert.Contains("yalnızca bir kısmı yüklendi", _vm.StatusText);
        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        (await NextRead(3)).Complete(Line(1, "bir"), Line(2, "iki"), Line(3, "üç"));
        await HasLines("değişti", "iki", "üç");
    }

    [Fact]
    public async Task HalfATrackTheUserEditedStillSaysSoWhenTheVideoOpensAgain()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        _vm.OpenVideo(video);
        var read = await NextRead();
        read.Snapshot(Line(1, "bir"), Line(2, "iki"));
        await HasLines("bir", "iki");
        _vm.SetText("değişti", _vm.Sentences[0].Uid);
        read.Snapshot(Line(1, "bir"), Line(2, "iki"), Line(3, "üç"));
        await read.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _vm.OpenVideo(Video("b.mkv"));
        _vm.OpenVideo(video);
        Assert.Equal(["değişti", "iki"], _vm.Sentences.Select(s => s.Text));
        Assert.Contains("yalnızca bir kısmı yüklendi", _vm.StatusText);
        Assert.Equal("yalnızca bir kısmı yüklendi", _vm.TrackMenu.Subtitles[1].Hint);
    }

    [Fact]
    public async Task ABatchRunThatOvertakesAReadDropsItsUntouchedHalf()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        _vm.OpenVideo(video);
        var read = await NextRead();
        read.Snapshot(Line(1, "bir"));
        await HasLines("bir");
        _vm.AddToPlaylist([video]);
        var run = _vm.RunPlaylistAsync();
        await read.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Make.Eventually(() => _engine.Jobs.TranscribeCalls.Count == 1, "transcription");
        Assert.Empty(_vm.Sentences);
        Assert.Empty(_failures);
        _vm.Cancel();
        _engine.Jobs.Finish();
        await run;
    }

    [Fact]
    public async Task TextBeingTypedWhenABatchRunGetsToTheVideoIsTheUsersWork()
    {
        var video = await OpenWithTrack();
        _vm.BeginEditing(_vm.Sentences[0]);
        _vm.UpdateDraft("yazıyorum", _vm.Sentences[0].Uid);
        _vm.AddToPlaylist([video]);
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
        Assert.Empty(_engine.Jobs.TranscribeCalls);
        Assert.Equal(["yazıyorum", "iki"], _engine.Jobs.TranslateCalls[0].Sentences.Select(s => s.Text));
        // The track's language is the source and the user's target stays.
        Assert.Equal(("tr", "en"), (_engine.Jobs.TranslateCalls[0].From, _engine.Jobs.TranslateCalls[0].To));
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "typing"), Line(2, "two")]));
        await run;
    }

    [Fact]
    public async Task TextBeingTypedWhenAReadEndsIsTheUsersWork()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        File.WriteAllText(Path.ChangeExtension(video, ".srt"), "1\n00:00:01,000 --> 00:00:02,000\nDosyadan\n");
        _vm.OpenVideo(video);
        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        var read = await NextRead();
        _vm.BeginEditing(_vm.Sentences[0]);
        _vm.UpdateDraft("yazıyorum", _vm.Sentences[0].Uid);
        read.Complete(Line(1, "bir"));
        await _vm.TrackWork;
        Assert.Equal(["yazıyorum"], _vm.Sentences.Select(s => s.Text));
        Assert.Equal([TrackMessages.Outdated], _failures);
    }

    [Fact]
    public async Task ATranscriptionReplacedByATrackComesBackWithUndo()
    {
        _vm.OpenVideo(Video("a.mkv", Text(3, "de")));
        _vm.Generate();
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "duyulan")));
        await _vm.CurrentJob;
        _vm.TranslateLines();
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "heard")]));
        await _vm.CurrentJob;
        await Make.Eventually(() => !_vm.IsWorking, "translation");

        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        (await NextRead()).Complete(Line(1, "eins"), Line(2, "zwei"));
        await HasLines("eins", "zwei");
        Assert.False(_vm.HasTranslations);
        Assert.Equal("Altyazı Parçasını Yükle İşlemini Geri Al", _vm.UndoTitle);
        _vm.Undo();
        Assert.Equal(["duyulan"], _vm.Sentences.Select(s => s.Text));
        Assert.Equal("heard", _vm.TranslationFor(_vm.Sentences[0])?.Text);
        Assert.Equal(("tr", "en"), (_vm.DetectedLanguage, _vm.TranslationLanguage));
        Assert.True(_vm.TrackMenu.Subtitles[0].Active);
        _vm.Redo();
        Assert.Equal(["eins", "zwei"], _vm.Sentences.Select(s => s.Text));
        Assert.True(_vm.TrackMenu.Subtitles[1].Active);
    }

    [Fact]
    public async Task ATranscriptionOfWhichOnlyTheTranslationWasSavedComesBackToo()
    {
        var video = Video("a.mkv", Text(3, "de"));
        _vm.OpenVideo(video);
        _vm.GenerateAndTranslate();
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "duyulan")));
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation request");
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "heard")]));
        await Make.Eventually(() => !_vm.IsWorking && _vm.StatusText.Contains("a.srt"), "saved translation");
        Assert.Equal("heard", File.ReadAllText(Path.ChangeExtension(video, ".srt")));

        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        (await NextRead()).Complete(Line(1, "eins"));
        await HasLines("eins");
        Assert.DoesNotContain("a.srt", _vm.StatusText);
        _vm.Undo();
        Assert.Equal(["duyulan"], _vm.Sentences.Select(s => s.Text));
        Assert.Equal("heard", _vm.TranslationFor(_vm.Sentences[0])?.Text);
        Assert.Contains("a.srt", _vm.StatusText);
    }

    [Fact]
    public async Task ABatchRunDoesNotPassHalfATrackTheUserEditedOffAsTheWholeSubtitle()
    {
        var video = Video("a.mkv", Text(3, "de"));
        _vm.OpenVideo(video);
        var read = await ReadOf(3);
        read.Snapshot(Line(1, "eins"), Line(2, "zwei"));
        await HasLines("eins", "zwei");
        // Being typed when the run takes the video over.
        _vm.BeginEditing(_vm.Sentences[0]);
        _vm.UpdateDraft("yazıyorum", _vm.Sentences[0].Uid);
        _vm.AddToPlaylist([video]);
        await _vm.RunPlaylistAsync();
        await read.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var item = Assert.Single(_vm.Playlist);
        Assert.Equal((PlaylistItemState.Failed, TrackMessages.StoppedByEdit), (item.State, item.StatusMessage));
        Assert.Equal(["yazıyorum", "zwei"], _vm.Sentences.Select(s => s.Text));
        Assert.Empty(_engine.Jobs.TranscribeCalls);
        Assert.Empty(_engine.Jobs.TranslateCalls);
        Assert.Empty(Directory.GetFiles(_folder));
        Assert.Contains("yalnızca bir kısmı yüklendi", _vm.StatusText);
    }

    [Fact]
    public async Task NoTrackTakesTheLinesOfARunningJob()
    {
        _vm.OpenVideo(Video("a.mkv", Text(3, "de")));
        _vm.Generate();
        Assert.False(_vm.TrackMenu.Subtitles[1].Enabled);
        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        Assert.Empty(_engine.Reads);
        _engine.Jobs.Finish(Make.Result(Line(1, "duyulan")));
        await _vm.CurrentJob;
        Assert.True(_vm.TrackMenu.Subtitles[1].Enabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATrackNeverChangesTheTranslationTargetNorWhatIsShown(bool automatic)
    {
        _vm.TranslationTarget = "en";
        _vm.DisplayMode = SubtitleDisplay.Both;
        _vm.OpenVideo(Video("a.mkv", Text(3, "en", isDefault: automatic)));
        if (!automatic) _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        (await NextRead()).Complete(Line(1, "one"));
        await HasLines("one");
        Assert.Equal(("en", SubtitleDisplay.Both), (_vm.TranslationTarget, _vm.DisplayMode));
        Assert.Equal((null, "both"), (_settings.GetString("translationTarget"), _settings.GetString("subtitleDisplayMode")));
        // Changing the spoken language, even to the target, changes neither the target nor what the lines are in.
        foreach (var spoken in new[] { "de", "en", "" })
        {
            _vm.Language = spoken;
            Assert.Equal(("en", "en"), (_vm.TranslationTarget, _vm.TranslationSource));
            Assert.Null(_settings.GetString("translationTarget"));
        }
        // Same language: the user is told, nothing is picked for them.
        _vm.TranslateLines();
        Assert.Equal(JobStatusKind.Failed, _vm.StatusKind);
        Assert.Equal("en", _vm.TranslationTarget);
    }

    [Theory]
    [InlineData("deu", "de")]
    [InlineData("ko", null)]   // not a language the engine takes: it detects it, and is not told the spoken one
    [InlineData(null, "ru")]   // the track does not say: the toolbar's
    public async Task LinesOfATrackAreTranslatedFromTheTracksLanguage(string? tag, string? expected)
    {
        _vm.Language = "ru";
        _vm.OpenVideo(Video("a.mkv", Text(3, tag, isDefault: true)));
        (await NextRead()).Complete(Line(1, "eins"), Line(2, "zwei"));
        await HasLines("eins", "zwei");
        Assert.Equal(expected, _vm.TranslationSource);
        _vm.SetText("Eins", _vm.Sentences[0].Uid);
        _vm.TranslateCommand.Execute(null);
        Assert.Equal((expected, "en"), (_engine.Jobs.TranslateCalls[^1].From, _engine.Jobs.TranslateCalls[^1].To));
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "One"), Line(2, "two")]));
        await _vm.CurrentJob;
        await Make.Eventually(() => !_vm.IsWorking, "translation");
        _vm.SetSelectedLines([_vm.Sentences[1].Uid]);
        _vm.TranslateSelectedCommand.Execute(null);
        Assert.Equal(expected, _engine.Jobs.TranslateCalls[^1].From);
        _vm.Cancel();
        // A transcription is in the spoken language again.
        _vm.Generate();
        Assert.Equal("ru", _vm.TranslationSource);
        _vm.Cancel();
    }

    [Fact]
    public async Task TextBeingTypedIsNotOverwrittenByTheNextSnapshot()
    {
        _vm.OpenVideo(Video("a.mkv", Text(3, "tr")));
        var read = await NextRead();
        read.Snapshot(Line(1, "bir"));
        await HasLines("bir");
        _vm.BeginEditing(_vm.Sentences[0]);
        read.Snapshot(Line(1, "bir"), Line(2, "iki"));   // only focused: goes on
        await HasLines("bir", "iki");
        _vm.UpdateDraft("yazıyorum", _vm.Sentences[0].Uid);
        read.Snapshot(Line(1, "bir"), Line(2, "iki"), Line(3, "üç"));
        await read.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _vm.FinishEditing();
        Assert.Equal(["yazıyorum", "iki"], _vm.Sentences.Select(s => s.Text));
    }

    [Fact]
    public async Task AChosenTrackReplacesTheUsersLinesOnlyWhenTheyDidNotChangeMeanwhile()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        File.WriteAllText(Path.ChangeExtension(video, ".srt"), "1\n00:00:01,000 --> 00:00:02,000\nDosyadan\n");
        _vm.OpenVideo(video);
        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        var read = await NextRead();
        read.Snapshot(Line(1, "bir"));
        read.Send(new EngineEvent.Stage(EngineStage.ExtractingSubtitles, 0.5));
        await Make.Eventually(() => _vm.TrackMenu.Subtitles[1].Hint == "Okunuyor… %50", "progress in the menu");
        Assert.Equal(["Dosyadan"], _vm.Sentences.Select(s => s.Text));   // untouched until the track is complete
        Assert.True(_vm.CanExport);
        _vm.SetText("düzeltildi", _vm.Sentences[0].Uid);
        read.Complete(Line(1, "bir"));
        await _vm.TrackWork;
        Assert.Equal(["düzeltildi"], _vm.Sentences.Select(s => s.Text));
        Assert.Equal([TrackMessages.Outdated], _failures);

        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        (await NextRead(2)).Complete(Line(1, "bir"));
        await _vm.TrackWork;
        await HasLines("bir");
        Assert.True(_vm.TrackMenu.Subtitles[1].Active);
        _vm.Undo();
        Assert.Equal(["düzeltildi"], _vm.Sentences.Select(s => s.Text));
    }

    [Fact]
    public async Task OffClearsUntouchedLinesAndIsRememberedForTheVideo()
    {
        var video = await OpenWithTrack();
        _vm.ChooseTrack(new TrackChoice.SubtitleOff());
        Assert.Empty(_vm.Sentences);
        Assert.Equal(JobStatusKind.Idle, _vm.StatusKind);
        _vm.OpenVideo(Video("b.mkv"));
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        Assert.Single(_engine.Reads);
        Assert.True(_vm.TrackMenu.Subtitles[0].Active);
        // Choosing a track ends it.
        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        (await NextRead(2)).Complete(Line(1, "bir"));
        await HasLines("bir");
    }

    [Fact]
    public async Task AnotherVideoStopsTheReadAndHalfATrackIsNotKept()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        _vm.OpenVideo(video);
        var read = await NextRead();
        read.Snapshot(Line(1, "bir"));
        await HasLines("bir");
        _vm.OpenVideo(Video("b.mkv"));
        await read.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        read.Complete(Line(1, "bir"), Line(2, "iki"));
        Assert.Empty(_vm.Sentences);
        Assert.False(_vm.HasTrackChoices);
        _vm.OpenVideo(video);
        (await NextRead(2)).Complete(Line(1, "bir"), Line(2, "iki"));
        await HasLines("bir", "iki");
    }

    [Fact]
    public async Task GeneratingReplacesTheTracksLinesAndStopsTheRead()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        _vm.OpenVideo(video);
        var read = await NextRead();
        read.Snapshot(Line(1, "bir"));
        await HasLines("bir");
        _vm.Generate();
        await read.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _engine.Jobs.Finish(Make.Result(Line(1, "duyulan")));
        await _vm.CurrentJob;
        Assert.Equal(["duyulan"], _vm.Sentences.Select(s => s.Text));
        Assert.Empty(_failures);
        Assert.True(_vm.TrackMenu.Subtitles[0].Active);
    }

    [Fact]
    public async Task AFailureIsReportedOnlyForATrackTheUserChose()
    {
        _vm.OpenVideo(Video("a.mkv", Text(3, "tr"), Text(4, "en")));
        var read = await NextRead();
        read.Snapshot(Line(1, "bir"));
        await HasLines("bir");
        read.Fail("bozuk");
        await HasLines();   // half a track nobody asked for goes again
        Assert.Empty(_failures);

        _vm.ChooseTrack(new TrackChoice.Subtitle(4));
        read = await NextRead(2);
        read.Snapshot(Line(1, "one"));
        await HasLines("one");
        read.Fail("bozuk");
        await Make.Eventually(() => _failures.Count == 1, "failure");
        Assert.Equal(TrackMessages.ReadFailedPartWay("bozuk"), _failures[0]);
        Assert.Equal(["one"], _vm.Sentences.Select(s => s.Text));

        _vm.ChooseTrack(new TrackChoice.Subtitle(3));
        (await NextRead(3)).Complete();
        await Make.Eventually(() => _failures.Count == 2, "empty track");
        Assert.Equal(TrackMessages.NoLines, _failures[1]);
    }

    [Fact]
    public async Task ABatchRunTranscribesAVideoWhoseLinesAreAnUntouchedTrack()
    {
        var video = await OpenWithTrack();
        _vm.AddToPlaylist([video]);
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => _engine.Jobs.TranscribeCalls.Count == 1, "transcription");
        Assert.False(_vm.TrackMenu.Subtitles[1].Enabled);
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "duyulan")));
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
        Assert.Equal(["duyulan"], _engine.Jobs.TranslateCalls[0].Sentences.Select(s => s.Text));
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "heard")]));
        await run;
    }

    [Fact]
    public async Task ABatchRunKeepsLinesTheUserChanged()
    {
        var video = await OpenWithTrack();
        _vm.SetText("benim", _vm.Sentences[0].Uid);
        _vm.AddToPlaylist([video]);
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
        Assert.Empty(_engine.Jobs.TranscribeCalls);
        Assert.Equal(["benim", "iki"], _engine.Jobs.TranslateCalls[0].Sentences.Select(s => s.Text));
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "mine"), Line(2, "two")]));
        await run;
    }

    [Fact]
    public async Task AVideoWaitingInTheBatchListIsLeftToTheRun()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        _vm.AddToPlaylist([video]);
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        Assert.True(_vm.HasTrackChoices);
        Assert.Empty(_engine.Reads);
    }

    private static EngineEvent.Pictures Pictures(bool complete, params (double Start, double End)[] times) => new(4, complete,
        [.. times.Select(t => new SubtitlePicture
        {
            Start = t.Start, End = t.End, X = 0, Y = 0, Width = 1, Height = 1, File = $"{t.Start}.png", CanvasWidth = 10, CanvasHeight = 10,
        })]);

    [Fact]
    public async Task APictureTrackIsShownOverTheVideoAndNeverReachesTheList()
    {
        await OpenWithTrack("a.mkv", TrackMenuTests.Pictures(4, "en"));
        _vm.ChooseTrack(new TrackChoice.Subtitle(4));
        Assert.Empty(_vm.Sentences);   // like choosing another text track
        var read = await NextRead(2);
        Assert.True(Directory.Exists(read.OutDir));
        read.Send(Pictures(false, (1, 2)));
        await Make.Eventually(() => _vm.PicturesAt(1.5).Count == 1, "first picture");
        Assert.Empty(_vm.PicturesAt(5.5));
        read.Send(Pictures(true, (5, 6)));
        read.Events.Writer.TryComplete();
        await _vm.TrackWork;
        Assert.Single(_vm.PicturesAt(5.5));
        // Choosing it again does nothing.
        _vm.ChooseTrack(new TrackChoice.Subtitle(4));
        Assert.Equal(2, _engine.Reads.Count);
        Assert.Single(_vm.PicturesAt(5.5));
        Assert.Equal([false, false, true], _vm.TrackMenu.Subtitles.Select(i => i.Active));
        Assert.Empty(_vm.Sentences);
        Assert.False(_vm.CanExport);

        _vm.ChooseTrack(new TrackChoice.SubtitleOff());
        Assert.Empty(_vm.PicturesAt(5.5));
        await Make.Eventually(() => !Directory.Exists(read.OutDir), "the pictures are deleted");
    }

    [Fact]
    public async Task APictureTrackLeavesTheUsersLinesAlone()
    {
        await OpenWithTrack("a.mkv", TrackMenuTests.Pictures(4, "en"));
        _vm.SetText("benim", _vm.Sentences[0].Uid);
        _vm.ChooseTrack(new TrackChoice.Subtitle(4));
        (await NextRead(2)).Fail("bozuk");
        await Make.Eventually(() => _failures.Count == 1, "failure");
        Assert.Equal(TrackMessages.PicturesFailed("bozuk"), _failures[0]);
        Assert.Equal(["benim", "iki"], _vm.Sentences.Select(s => s.Text));
        Assert.False(_vm.TrackMenu.Subtitles[2].Active);
    }

    [Fact]
    public async Task APictureTrackTurnedOnByItselfGivesWayToLines()
    {
        var video = Video("a.mkv", TrackMenuTests.Pictures(4, "tr"));
        _vm.OpenVideo(video);
        var read = await NextRead();
        read.Send(Pictures(false, (1, 2)));
        await Make.Eventually(() => _vm.PicturesAt(1.5).Count == 1, "first picture");
        var file = Path.Combine(_folder, "other.srt");
        File.WriteAllText(file, "1\n00:00:01,000 --> 00:00:02,000\nDosyadan\n");
        Assert.True(_vm.TryLoadSubtitleFile(file));
        Assert.Empty(_vm.PicturesAt(1.5));
        await Make.Eventually(() => !Directory.Exists(read.OutDir), "the pictures are deleted");
        Assert.Empty(_failures);
    }

    [Fact]
    public async Task TheChosenAudioTrackIsTranscribed()
    {
        var video = Video("a.mkv", [Audio(1, "en", isDefault: true), Audio(2, "tr")]);
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        Assert.Equal((1, null), (_vm.ActiveAudioTrack, _vm.AudioChoice));
        _vm.ChooseTrack(new TrackChoice.Audio(2));
        Assert.Equal((2, new AudioChoice(1, 2, 2)), (_vm.ActiveAudioTrack, _vm.AudioChoice));
        Assert.Equal([false, true], _vm.TrackMenu.Audio.Select(i => i.Active));
        // The choice belongs to the video.
        _vm.OpenVideo(Video("b.mkv"));
        Assert.Null(_vm.AudioChoice);
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        _vm.Generate();
        Assert.Equal(2, _engine.Jobs.TranscribeCalls[^1].Options.AudioTrack);
        _engine.Jobs.Finish(Make.Result(Line(1, "bir")));
        await _vm.CurrentJob;
        // Also the marked default one: the engine's own pick can be another.
        _vm.ChooseTrack(new TrackChoice.Audio(1));
        _vm.Generate();
        Assert.Equal(1, _engine.Jobs.TranscribeCalls[^1].Options.AudioTrack);
        _vm.Cancel();
    }

    [Fact]
    public async Task WithoutAChoiceTheAudioThatPlaysIsTranscribedWhenThereAreSeveral()
    {
        var video = Video("a.mkv", [Audio(1), Audio(2)]);
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        Assert.Null(_vm.EngineAudioTrack(video));   // the player has not said yet
        _vm.SetPlayingAudio(1, 2);
        Assert.Equal((2, 2), (_vm.ActiveAudioTrack, _vm.EngineAudioTrack(video)));
        _vm.ChooseTrack(new TrackChoice.Audio(1));
        Assert.Equal(1, _vm.EngineAudioTrack(video));
        // The player could not switch: what really plays counts again.
        _vm.AudioTrackRejected(null, "codec");
        Assert.Equal((2, 2), (_vm.ActiveAudioTrack, _vm.EngineAudioTrack(video)));
        Assert.False(_vm.TrackMenu.Audio[0].Active);
        Assert.Equal([TrackMessages.AudioFailed("codec")], _failures);
        // The player's list does not match the file's: unknown.
        _vm.SetPlayingAudio(0, 1);
        Assert.Null(_vm.EngineAudioTrack(video));

        var single = Video("b.mkv");
        _vm.OpenVideo(single);
        await _vm.TrackWork;
        _vm.SetPlayingAudio(0, 1);
        Assert.Null(_vm.EngineAudioTrack(single));
    }

    [Fact]
    public async Task ABatchRunTranscribesTheAudioItExtracted()
    {
        var video = Video("a.mkv", [Audio(1), Audio(2)]);
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        _vm.AddToPlaylist([video, Video("b.mkv")]);
        _vm.SetPlayingAudio(1, 2);
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => _engine.Jobs.TranscribeCalls.Count == 1, "transcription");
        Assert.Equal(2, _engine.AudioExtractions[0]);
        Assert.Equal(2, _engine.Jobs.TranscribeCalls[0].Options.AudioTrack);
        // Another track plays now; only a choice of the user's would change what was extracted.
        _vm.SetPlayingAudio(0, 2);
        Assert.Equal(2, _vm.EngineAudioTrack(video));
        _vm.Cancel();
        _engine.Jobs.Finish();
        await run;
        Assert.Equal(1, _vm.EngineAudioTrack(video));
    }

    [Fact]
    public async Task ABatchRunExtractsTheChosenAudioTrack()
    {
        var video = Video("a.mkv", [Audio(1, isDefault: true), Audio(2)]);
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        _vm.ChooseTrack(new TrackChoice.Audio(2));
        _vm.AddToPlaylist([video]);
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => _engine.Jobs.TranscribeCalls.Count == 1, "transcription");
        Assert.Equal([2], _engine.AudioExtractions);
        Assert.Equal(2, _engine.Jobs.TranscribeCalls[0].Options.AudioTrack);
        _vm.Cancel();
        _engine.Jobs.Finish();
        await run;
    }
}
