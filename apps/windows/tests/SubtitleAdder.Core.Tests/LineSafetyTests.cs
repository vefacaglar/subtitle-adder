using SubtitleAdder.Core;
using static SubtitleAdder.Core.Tests.TrackMenuTests;

namespace SubtitleAdder.Core.Tests;

/// <summary>
/// Whatever is chosen, undone or opened while a job works on the lines: they stay, what the user made can be brought back,
/// and neither an empty list nor a part of the subtitles replaces the file next to the video.
/// </summary>
public sealed class LineSafetyTests : TrackTestBase
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static string Srt(string video) => Path.ChangeExtension(video, ".srt");

    private const string FileLines = "1\n00:00:01,000 --> 00:00:02,000\nDosyadan\n";

    private IEnumerable<string> Texts => _vm.Sentences.Select(s => s.Text);

    /// <summary>Ends the running translation with these lines and waits until it is saved.</summary>
    private async Task FinishTranslation(params string[] texts)
    {
        var job = _vm.CurrentJob;
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [.. texts.Select((t, i) => Line(i + 1, t))]));
        await job.WaitAsync(Patience);
    }

    /// <summary>A transcription ("duyulan", translated to "heard") that is nowhere on disk.</summary>
    private async Task<string> OpenTranscribed(params SubtitleTrackInfo[] tracks)
    {
        _vm.AutoSaveSubtitle = false;
        var video = Video("a.mkv", tracks);
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        _vm.Generate();
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "duyulan")));
        await _vm.CurrentJob.WaitAsync(Patience);
        _vm.TranslateLines();
        await FinishTranslation("heard");
        return video;
    }

    private void IsTheTranscription()
    {
        Assert.Equal(["duyulan"], Texts);
        Assert.Equal("heard", _vm.TranslationFor(_vm.Sentences[0])?.Text);
    }

    private async Task LoadTrack(int track, params string[] texts)
    {
        (await ReadOf(track)).Complete([.. texts.Select((t, i) => Line(i + 1, t))]);
        await _vm.TrackWork.WaitAsync(Patience);
        await HasLines(texts);
    }

    // MARK: - Lines a job works on

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinesBeingTranslatedStayWhenAnotherSubtitleOrNoneIsChosen(bool pictures)
    {
        var video = await OpenWithTrack("a.mkv", TrackMenuTests.Pictures(4, "en"));
        File.WriteAllText(Srt(video), "the user's file");
        _vm.TranslateLines();
        Assert.False(_vm.TrackMenu.Subtitles[0].Enabled);   // "Off" would clear them
        _vm.ChooseTrack(pictures ? new TrackChoice.Subtitle(4) : new TrackChoice.SubtitleOff());
        Assert.Equal(["bir", "iki"], Texts);
        if (pictures)
        {
            // Shown over the video all the same, and "Off" ends that; the lines still stay.
            Assert.True(_vm.TrackMenu.Subtitles[2].Active && _vm.TrackMenu.Subtitles[0].Enabled);
            _vm.ChooseTrack(new TrackChoice.SubtitleOff());
            Assert.False(_vm.TrackMenu.Subtitles[2].Active);
            Assert.Equal(["bir", "iki"], Texts);
        }
        await FinishTranslation("one", "two");
        Assert.Equal("one", _vm.TranslationFor(_vm.Sentences[0])?.Text);
        Assert.Equal("one|two", File.ReadAllText(Srt(video)));
    }

    [Fact]
    public async Task AnOpenMenuHearsThatAJobTookTheLines()
    {
        await OpenWithTrack();
        var off = new List<bool?>();
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SubtitleViewModel.TrackMenu)) off.Add(_vm.TrackMenu.Subtitles.FirstOrDefault()?.Enabled);
        };
        _vm.TranslateLines();
        Assert.Equal(false, off[^1]);
        _vm.Cancel();
        Assert.Equal(true, off[^1]);
        _vm.ChooseTrack(new TrackChoice.SubtitleOff());
        Assert.Empty(_vm.Sentences);
    }

    [Fact]
    public async Task ASubtitleFileDoesNotReplaceTheTrackBeingTranslatedWhenTheVideoOpensAgain()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        File.WriteAllText(Srt(video), FileLines);
        _vm.OpenVideo(video);
        await LoadTrack(3, "bir");
        _vm.TranslateLines();
        _vm.OpenVideo(Video("b.mkv"));
        _vm.OpenVideo(video);
        Assert.Equal(["bir"], Texts);
        Assert.True(_vm.IsWorking);
        await FinishTranslation("one");
        Assert.Equal("one", _vm.TranslationFor(Assert.Single(_vm.Sentences))?.Text);
        Assert.Equal("one", File.ReadAllText(Srt(video)));
    }

    [Fact]
    public async Task TheSameWithTheAppsOwnDispatcher()
    {
        var video = Video("a.mkv", Text(3, "tr", isDefault: true));
        using var ui = new UiThread();
        await ui.Run(async () =>
        {
            using var vm = new SubtitleViewModel(new ModelCatalog(_engine), _settings, new SynchronizationContextDispatcher());
            vm.OpenVideo(video);
            (await NextRead()).Complete(Line(1, "bir"));
            await Make.Eventually(() => vm.Sentences.Count == 1 && !vm.IsReadingTrack, "track");
            vm.TranslateLines();
            File.WriteAllText(Srt(video), FileLines);
            vm.OpenVideo(Video("b.mkv"));
            vm.OpenVideo(video);
            // The search for a subtitle file runs in the background: give it every chance to do harm.
            for (var i = 0; i < 20; i++) await Task.Delay(10);
            Assert.Equal("bir", Assert.Single(vm.Sentences).Text);
            var job = vm.CurrentJob;
            _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "one")]));
            await job.WaitAsync(Patience);
            Assert.Equal("one", File.ReadAllText(Srt(video)));
        });
    }

    [Fact]
    public async Task HalfATrackBeingTranslatedStaysWhenAnotherVideoOpens()
    {
        var video = Video("a.mkv", Text(3, "de"));
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        await ReadHalfOf(3);
        _vm.TranslateLines();
        _vm.OpenVideo(Video("b.mkv"));
        await FinishTranslation("one");
        _vm.OpenVideo(video);
        Assert.Equal("one", _vm.TranslationFor(Assert.Single(_vm.Sentences))?.Text);
    }

    [Fact]
    public async Task HalfATrackIsForgottenOnceTheJobThatKeptItWasCancelled()
    {
        var video = Video("a.mkv", Text(3, "de"));
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        await ReadHalfOf(3);
        _vm.TranslateLines();
        _vm.OpenVideo(Video("b.mkv"));
        _vm.Cancel();
        _vm.OpenVideo(video);
        // As for any video that is left while half of its track is there: it starts empty.
        Assert.Empty(_vm.Sentences);
        Assert.Equal(JobStatusKind.Idle, _vm.StatusKind);
    }

    /// <summary>Chooses a track whose read fails after its first line, which stays because the user asked for it.</summary>
    private async Task ReadHalfOf(int track)
    {
        var read = await ReadOf(track);
        read.Snapshot(Line(1, "eins"));
        await HasLines("eins");
        read.Fail("bozuk");
        await Make.Eventually(() => _failures.Count == 1 && !_vm.IsReadingTrack, "failure");
        Assert.Equal(["eins"], Texts);
    }

    // MARK: - Files

    [Fact]
    public async Task AnEmptyListOrTextNeverReplacesTheFile()
    {
        var video = await OpenWithTrack();
        File.WriteAllText(Srt(video), "the user's file");
        _engine.Jobs.Render = (_, _) => "";
        Assert.Null(await _vm.SaveSubtitleToVideoFolderAsync());
        Assert.Equal("the user's file", File.ReadAllText(Srt(video)));

        _engine.Jobs.Render = (_, _) => "WEBVTT";
        _vm.SetSelectedLines(_vm.Sentences.Select(s => s.Uid));
        _vm.DeleteSelected();
        Assert.Empty(_vm.Sentences);
        Assert.Null(await _vm.SaveSubtitleToVideoFolderAsync());
        Assert.Equal("the user's file", File.ReadAllText(Srt(video)));
        Assert.Single(Directory.GetFiles(_folder));   // and nothing half-written is left next to it
    }

    [Fact]
    public async Task HalfATrackIsNotSavedAsTheWholeSubtitleByATranslation()
    {
        var video = Video("a.mkv", Text(3, "tr"));
        _vm.OpenVideo(video);
        var read = await NextRead();
        read.Snapshot(Line(1, "bir"), Line(2, "iki"));
        await HasLines("bir", "iki");
        _vm.SetText("değişti", _vm.Sentences[0].Uid);
        read.Snapshot(Line(1, "bir"), Line(2, "iki"), Line(3, "üç"));
        await read.Cancelled.Task.WaitAsync(Patience);
        _failures.Clear();

        _vm.TranslateLines();
        await FinishTranslation("one", "two");
        Assert.Empty(Directory.GetFiles(_folder));
        Assert.Equal([TrackMessages.PartNotSaved], _failures);
        Assert.Equal(TrackMessages.PartNotSaved, Assert.Single(_vm.Playlist).StatusMessage);
        Assert.Equal("one", _vm.TranslationFor(_vm.Sentences[0])?.Text);
        // The user can still save it, knowing what it is.
        Assert.Contains("yalnızca bir kısmı yüklendi", _vm.StatusText);
        Assert.Equal(Srt(video), await _vm.SaveSubtitleToVideoFolderAsync());
        Assert.Equal("one|two", File.ReadAllText(Srt(video)));

        // With the rest in place a translation is saved by itself again.
        File.Delete(Srt(video));
        (await ReadOf(3)).Complete(Line(1, "bir"), Line(2, "iki"), Line(3, "üç"));
        await HasLines("değişti", "iki", "üç");
        _vm.TranslateLines();
        await FinishTranslation("one", "two", "three");
        Assert.Equal("one|two|three", File.ReadAllText(Srt(video)));
    }

    /// <summary>Starts a transcription of the opened video and stops it after its first line.</summary>
    private async Task TranscribeOneLineAndStop()
    {
        _vm.Generate();
        _engine.Jobs.Events.Writer.TryWrite(new EngineEvent.Partial("tr", [Line(1, "yarım")]));
        await HasLines("yarım");
        var job = _vm.CurrentJob;
        _vm.Cancel();
        await job.WaitAsync(Patience);
        _engine.Jobs.Reset();
    }

    [Fact]
    public async Task AStoppedTranscriptionIsNotSavedAsTheWholeSubtitleByATranslation()
    {
        var video = Video("a.mkv");
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        await TranscribeOneLineAndStop();
        _vm.TranslateLines();
        await FinishTranslation("half");
        Assert.Empty(Directory.GetFiles(_folder));
        Assert.Equal([TrackMessages.PartNotSaved], _failures);
        Assert.Contains("konuşma tanıma yarıda kaldı", _vm.StatusText);
        // The complete one is saved.
        _engine.Jobs.Reset();
        _vm.GenerateAndTranslate();
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "yarım"), Line(2, "tamam")));
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 2, "translation");
        await FinishTranslation("half", "all");
        await Make.Eventually(() => !_vm.IsWorking && File.Exists(Srt(video)), "saved");
        Assert.Equal("half|all", File.ReadAllText(Srt(video)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchRunDoesNotTakeAStoppedTranscriptionForAllLines(bool edited)
    {
        var video = Video("a.mkv");
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        await TranscribeOneLineAndStop();
        if (edited) _vm.SetText("düzeltildi", _vm.Sentences[0].Uid);
        _vm.ClearPlaylist();
        _vm.AddToPlaylist([video]);
        var run = _vm.RunPlaylistAsync();
        if (edited)
        {
            // The user's work: neither thrown away nor saved as if it were everything.
            await run.WaitAsync(Patience);
            var item = Assert.Single(_vm.Playlist);
            Assert.Equal((PlaylistItemState.Failed, TrackMessages.TranscriptionStopped), (item.State, item.StatusMessage));
            Assert.Equal(["düzeltildi"], Texts);
            Assert.Empty(Directory.GetFiles(_folder));
            return;
        }
        await Make.Eventually(() => _engine.Jobs.TranscribeCalls.Count == 2, "transcribed from the start");
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "yarım"), Line(2, "tamam")));
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "half"), Line(2, "all")]));
        await run.WaitAsync(Patience);
        Assert.Equal("half|all", File.ReadAllText(Srt(video)));
    }

    /// <summary>What background translation made of the part is no reason to give up on the video.</summary>
    [Fact]
    public async Task ABatchRunTranscribesAStoppedTranscriptionAgainThatWasOnlyMachineTranslated()
    {
        var video = Video("a.mkv");
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        await TranscribeOneLineAndStop();
        _vm.TranslateLines();
        await FinishTranslation("half");
        _vm.OpenVideo(Video("b.mkv"));
        _vm.ClearPlaylist();
        _vm.AddToPlaylist([video]);
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => _engine.Jobs.TranscribeCalls.Count == 2, "transcribed from the start");
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "yarım"), Line(2, "tamam")));
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 2, "translation");
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "half"), Line(2, "all")]));
        await run.WaitAsync(Patience);
        Assert.Equal("half|all", File.ReadAllText(Srt(video)));
    }

    [Fact]
    public async Task ABatchRunKeepsTheTranslationsOfAStoppedTranscription()
    {
        var video = Video("a.mkv");
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        await TranscribeOneLineAndStop();
        _vm.TranslateLines();
        await FinishTranslation("half");
        _vm.SetTranslationText("corrected", _vm.Sentences[0].Uid);
        _vm.OpenVideo(Video("b.mkv"));   // in the background nothing could be undone
        _vm.ClearPlaylist();
        _vm.AddToPlaylist([video]);
        await _vm.RunPlaylistAsync().WaitAsync(Patience);
        var item = Assert.Single(_vm.Playlist);
        Assert.Equal((PlaylistItemState.Failed, TrackMessages.TranscriptionStopped), (item.State, item.StatusMessage));
        _vm.OpenVideo(video);
        Assert.Equal("corrected", _vm.TranslationFor(Assert.Single(_vm.Sentences))?.Text);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("old")]
    [InlineData("the old text is longer than the new one")]
    public async Task AFileThatAnotherProgramHoldsOpenIsStillWritten(string old)
    {
        var video = await OpenWithTrack();
        File.WriteAllText(Srt(video), old);
        // A player that lets others write, but not replace or delete, what it has open.
        using (var player = new FileStream(Srt(video), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Assert.Equal(Srt(video), await _vm.SaveSubtitleToVideoFolderAsync());
        }
        Assert.Equal("bir|iki", File.ReadAllText(Srt(video)));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task AFileThatCannotBeWrittenAtAllStaysAsItIs()
    {
        var video = await OpenWithTrack();
        File.WriteAllText(Srt(video), "the user's file");
        using (var player = new FileStream(Srt(video), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // What the window reports as "could not be saved".
            var error = await Record.ExceptionAsync(_vm.SaveSubtitleToVideoFolderAsync);
            Assert.True(error is IOException or UnauthorizedAccessException, $"{error}");
        }
        Assert.Equal("the user's file", File.ReadAllText(Srt(video)));
        Assert.Single(Directory.GetFiles(_folder));
    }

    // MARK: - Undo

    [Fact]
    public async Task UndoDoesNotCallLinesSavedWhoseFileWasWrittenOver()
    {
        await OpenTranscribed(Text(3, "de"));
        _vm.AutoSaveSubtitle = true;
        _engine.Jobs.Reset();
        _vm.TranslateLines();
        await FinishTranslation("heard");
        Assert.Contains("kaydedildi: a.srt", _vm.StatusText);
        await LoadTrack(3, "eins");
        _vm.Undo();
        Assert.Contains("kaydedildi: a.srt", _vm.StatusText);   // it still is
        _vm.Redo();
        _engine.Jobs.Reset();
        _vm.TranslateLines();
        await FinishTranslation("one");
        _vm.Undo();
        IsTheTranscription();
        Assert.DoesNotContain("kaydedildi", _vm.StatusText);
        _vm.Redo();
        Assert.Equal(["eins"], Texts);
        Assert.Contains("kaydedildi: a.srt", _vm.StatusText);
    }

    [Fact]
    public async Task ATrackBeingTranslatedIsNotTakenAwayByUndo()
    {
        var video = await OpenTranscribed(Text(3, "de"));
        _vm.AutoSaveSubtitle = true;
        await LoadTrack(3, "bir");
        Assert.True(_vm.CanUndo);
        _vm.TranslateLines();
        Assert.False(_vm.CanUndo || _vm.UndoCommand.CanExecute(null));
        _vm.Undo();
        Assert.Equal(["bir"], Texts);
        await FinishTranslation("one");
        Assert.Equal("one", File.ReadAllText(Srt(video)));

        // Then it is one step back again, and forward.
        Assert.True(_vm.CanUndo && _vm.UndoCommand.CanExecute(null));
        _vm.Undo();
        IsTheTranscription();
        _engine.Jobs.Reset();
        _vm.TranslateLines();
        Assert.False(_vm.CanRedo || _vm.RedoCommand.CanExecute(null));
        _vm.Redo();
        IsTheTranscription();
        _vm.Cancel();
        _vm.Redo();
        Assert.Equal("one", _vm.TranslationFor(Assert.Single(_vm.Sentences))?.Text);
        Assert.Equal(["bir"], Texts);
    }

    [Fact]
    public async Task AnEditCanBeUndoneWhileTheLinesAreTranslated()
    {
        await OpenTranscribed(Text(3, "de"));
        await LoadTrack(3, "bir", "iki");
        _vm.TranslateLines();
        _vm.SetText("değişti", _vm.Sentences[0].Uid);
        Assert.True(_vm.CanUndo);
        _vm.Undo();
        Assert.Equal(["bir", "iki"], Texts);
        Assert.False(_vm.CanUndo);
        await FinishTranslation("one", "two");
    }

    [Theory]
    [InlineData("off")]
    [InlineData("pictures")]
    [InlineData("track")]
    [InlineData("file")]
    [InlineData("generate")]
    [InlineData("batch")]
    public async Task ATranscriptionReplacedByATrackStillComesBackAfterTheNextStep(string step)
    {
        var video = await OpenTranscribed(Text(3, "de"), Text(5, "fr"), TrackMenuTests.Pictures(4));
        await LoadTrack(3, "bir");
        switch (step)
        {
            case "off":
                _vm.ChooseTrack(new TrackChoice.SubtitleOff());
                Assert.Empty(_vm.Sentences);
                Assert.Equal(JobStatusKind.Idle, _vm.StatusKind);
                break;
            case "pictures":
                await ReadOf(4);
                Assert.Empty(_vm.Sentences);
                break;
            case "track":
                var read = await ReadOf(5);
                read.Snapshot(Line(1, "eins"));
                read.Send(new EngineEvent.Stage(EngineStage.ExtractingSubtitles, 0.5));
                await Make.Eventually(() => _vm.TrackMenu.Subtitles[2].Hint.Length > 0, "progress");
                Assert.Equal(["bir"], Texts);   // nothing is replaced before all of it is there
                read.Complete(Line(1, "eins"), Line(2, "zwei"));
                await HasLines("eins", "zwei");
                break;
            case "file":
                var file = Path.Combine(_folder, "other.srt");
                File.WriteAllText(file, FileLines);
                Assert.True(_vm.TryLoadSubtitleFile(file));
                Assert.Equal(["Dosyadan"], Texts);
                break;
            case "generate":
                _engine.Jobs.Reset();
                _vm.Generate();
                Assert.Empty(_vm.Sentences);
                Assert.False(_vm.CanUndo);
                _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "yeniden")));
                await _vm.CurrentJob.WaitAsync(Patience);
                Assert.Equal(["yeniden"], Texts);
                break;
            case "batch":
                _engine.Jobs.Reset();
                _vm.ClearPlaylist();
                _vm.AddToPlaylist([video]);
                var run = _vm.RunPlaylistAsync();
                await Make.Eventually(() => _engine.Jobs.TranscribeCalls.Count == 2, "transcription");
                Assert.False(_vm.CanUndo);
                _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "yeniden")));
                await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 2, "translation");
                _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "again")]));
                await run.WaitAsync(Patience);
                Assert.Equal(["yeniden"], Texts);
                break;
        }
        _vm.Undo();
        Assert.Equal(["bir"], Texts);
        Assert.True(_vm.TrackMenu.Subtitles[1].Active || step == "pictures");
        _vm.Undo();
        IsTheTranscription();
        _vm.Redo();
        _vm.Redo();
        Assert.DoesNotContain("duyulan", Texts);
    }

    [Fact]
    public async Task UndoDoesNotBringBackTheHalfOfATranscriptionThatWasThereWhenALineWasEdited()
    {
        var video = Video("a.mkv");
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        _vm.GenerateAndTranslate();
        _engine.Jobs.Events.Writer.TryWrite(new EngineEvent.Partial("tr", [Line(1, "bir")]));
        await HasLines("bir");
        _vm.SetText("değişti", _vm.Sentences[0].Uid);
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "bir"), Line(2, "iki")));
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
        _vm.Undo();
        Assert.Equal(["bir", "iki"], Texts);
        await FinishTranslation("one", "two");
        await Make.Eventually(() => !_vm.IsWorking && File.Exists(Srt(video)), "saved");
        Assert.Equal("one|two", File.ReadAllText(Srt(video)));
    }

    // MARK: - Results of a job

    [Fact]
    public async Task ResultsForLinesThatAreGoneAreDropped()
    {
        var video = await OpenWithTrack();
        _vm.SetText("benim", _vm.Sentences[0].Uid);
        _vm.AddToPlaylist([video]);
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
        var file = Path.Combine(_folder, "other.srt");
        File.WriteAllText(file, FileLines);
        Assert.True(_vm.TryLoadSubtitleFile(file));
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "mine"), Line(2, "two")]));
        await run.WaitAsync(Patience);
        Assert.Equal(["Dosyadan"], Texts);
        Assert.Empty(_vm.Translations);
        Assert.Null(_vm.TranslationLanguage);
        Assert.Equal(["Dosyadan"], _vm.ExportSentences(true).Select(s => s.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATranslationCorrectedByHandDuringTheJobIsKept(bool batch)
    {
        var video = await OpenWithTrack();
        _vm.SetText("bir!", _vm.Sentences[0].Uid);   // the user's lines: a batch run takes them as they are
        Task work;
        if (batch)
        {
            _vm.AddToPlaylist([video]);
            work = _vm.RunPlaylistAsync();
            await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1, "translation");
        }
        else
        {
            _vm.TranslateLines();
            work = _vm.CurrentJob;
        }
        _engine.Jobs.Events.Writer.TryWrite(new EngineEvent.Translation("en", [Line(1, "one")]));
        await Make.Eventually(() => _vm.Translations.Count == 1, "first line");
        _vm.SetTranslationText("ONE", _vm.Sentences[0].Uid);
        // Every event repeats the lines so far, however many there are.
        _engine.Jobs.Finish(
            new EngineEvent.Translation("en", [Line(1, "one")]),
            new EngineEvent.Translation("en", [Line(1, "one"), Line(2, "two")]),
            new EngineEvent.Translation("en", [Line(1, "one"), Line(2, "two")]),
            new EngineEvent.Translation("en", [Line(1, "one"), Line(2, "two")]));
        await work.WaitAsync(Patience);
        Assert.Equal(["ONE", "two"], _vm.Sentences.Select(s => _vm.TranslationFor(s)?.Text));
        Assert.Equal("ONE|two", File.ReadAllText(Srt(video)));
    }

    [Fact]
    public async Task ALineTheEngineGivesUpOnKeepsItsTranslationInAnyEventOfTheJob()
    {
        await OpenWithTrack();
        _vm.TranslateLines();
        await FinishTranslation("one", "two");
        _vm.SetTranslationText("TWO", _vm.Sentences[1].Uid);
        _engine.Jobs.Reset();
        _vm.TranslateLines();
        _engine.Jobs.Finish(
            new EngineEvent.Translation("en", [Line(1, "1")]),
            new EngineEvent.Translation("en", [Line(1, "1"), Line(2, "iki") with { NeedsReview = true }]));
        await _vm.CurrentJob.WaitAsync(Patience);
        Assert.Equal([("1", false), ("TWO", true)], _vm.Sentences.Select(s => (_vm.TranslationFor(s)!.Text, _vm.TranslationFor(s)!.NeedsReview)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTranslationIsWhatIsSavedByItselfEvenWhileTheOriginalIsShown(bool inTheBackground)
    {
        var video = await OpenWithTrack();
        _vm.TranslateLines();
        _engine.Jobs.Events.Writer.TryWrite(new EngineEvent.Translation("en", [Line(1, "one")]));
        await Make.Eventually(() => _vm.Translations.Count == 1, "first line");
        _vm.DisplayMode = SubtitleDisplay.Original;
        if (inTheBackground) _vm.OpenVideo(Video("b.mkv"));
        await FinishTranslation("one", "two");
        Assert.Equal("one|two", File.ReadAllText(Srt(video)));
    }

    /// <summary>Lets the model list, which is read again after a job, wait until the returned source is completed.</summary>
    private TaskCompletionSource HoldTheModelList()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.Jobs.ModelsReady = held.Task;
        return held;
    }

    [Fact]
    public async Task AJobThatWasReplacedDoesNotSaveWhatTheNextOneHasSoFar()
    {
        var video = await OpenWithTrack();
        var models = HoldTheModelList();
        _vm.TranslateLines();
        var first = _vm.CurrentJob;
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "one"), Line(2, "two")]));
        await Make.Eventually(() => _engine.Jobs.ModelsCalls == 1, "the end of the first job");
        _engine.Jobs.Reset();
        _vm.TranslationTarget = "es";
        _vm.TranslateLines();
        _engine.Jobs.Events.Writer.TryWrite(new EngineEvent.Translation("es", [Line(1, "uno")]));
        await Make.Eventually(() => _vm.TranslationLanguage == "es", "the second job");
        models.SetResult();
        await first.WaitAsync(Patience);
        Assert.False(File.Exists(Srt(video)));
        var second = _vm.CurrentJob;
        _engine.Jobs.Finish(new EngineEvent.Translation("es", [Line(1, "uno"), Line(2, "dos")]));
        await second.WaitAsync(Patience);
        Assert.Equal("uno|dos", File.ReadAllText(Srt(video)));
    }

    [Fact]
    public async Task TheLinesStayUntilTheirTranslationIsSaved()
    {
        var video = await OpenTranscribed(Text(3, "de"));
        _vm.AutoSaveSubtitle = true;
        await LoadTrack(3, "eins");
        var calls = _engine.Jobs.ModelsCalls;
        var models = HoldTheModelList();
        _vm.TranslateLines();
        var job = _vm.CurrentJob;
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "one")]));
        // The status says finished by now, but the file is not written yet.
        await Make.Eventually(() => _engine.Jobs.ModelsCalls > calls, "the end of the job");
        Assert.Equal(JobStatusKind.Finished, _vm.StatusKind);
        Assert.False(_vm.CanUndo);
        _vm.Undo();
        models.SetResult();
        await job.WaitAsync(Patience);
        Assert.Equal("one", File.ReadAllText(Srt(video)));
        Assert.True(_vm.CanUndo);
    }

    [Fact]
    public async Task StoppingBetweenTheTranscriptionAndItsTranslationStopsBoth()
    {
        _vm.OpenVideo(Video("a.mkv"));
        await _vm.TrackWork;
        var models = HoldTheModelList();
        _vm.GenerateAndTranslate();
        var job = _vm.CurrentJob;
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "bir")));
        await Make.Eventually(() => _engine.Jobs.ModelsCalls == 1, "the end of the transcription");
        _vm.Cancel();
        models.SetResult();
        await job.WaitAsync(Patience);
        Assert.Empty(_engine.Jobs.TranslateCalls);
        Assert.False(_vm.IsWorking);
        Assert.Equal(["bir"], Texts);
    }

    [Fact]
    public async Task TheTargetPickedDuringAJobStays()
    {
        await OpenWithTrack();
        _vm.TranslateLines();
        Assert.Equal("en", _engine.Jobs.TranslateCalls[^1].To);
        _vm.TranslationTarget = "es";
        await FinishTranslation("one", "two");
        Assert.Equal(("es", "es"), (_vm.TranslationTarget, _settings.GetString("translationTarget")));
        Assert.Equal("en", _vm.TranslationLanguage);
    }

    [Fact]
    public async Task ABatchRunLeavesTheToolbarsLanguagesAlone()
    {
        var video = Video("a.mkv");
        _vm.OpenVideo(video);
        await _vm.TrackWork;
        async Task Run(Action meanwhile)
        {
            _engine.Jobs.Reset();
            var calls = (_engine.Jobs.TranscribeCalls.Count, _engine.Jobs.TranslateCalls.Count);
            _vm.ClearPlaylist();
            _vm.AddToPlaylist([video]);
            var run = _vm.RunPlaylistAsync();
            await Make.Eventually(() => _engine.Jobs.TranscribeCalls.Count == calls.Item1 + 1, "transcription");
            meanwhile();
            // English is heard: also the target, so this video is translated to another language.
            _engine.Jobs.Finish(Make.Result("en", "", Line(1, "heard")));
            await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == calls.Item2 + 1, "translation");
            Assert.Equal("tr", _engine.Jobs.TranslateCalls[^1].To);
            _engine.Jobs.Finish(new EngineEvent.Translation("tr", [Line(1, "duyulan")]));
            await run.WaitAsync(Patience);
        }

        await Run(() => { });
        Assert.Equal(("en", ""), (_vm.TranslationTarget, _vm.Language));
        Assert.Null(_settings.GetString("translationTarget"));

        File.Delete(Srt(video));
        _vm.OpenVideo(Video("b.mkv"));
        _vm.OpenVideo(video = Video("c.mkv"));
        await _vm.TrackWork;
        await Run(() => (_vm.TranslationTarget, _vm.Language) = ("es", "de"));
        Assert.Equal(("es", "de"), (_vm.TranslationTarget, _vm.Language));
        Assert.Equal(("es", "de"), (_settings.GetString("translationTarget"), _settings.GetString("selectedLanguage")));
    }

    // MARK: - Batch runs and other jobs

    [Fact]
    public async Task ABatchRunWaitsUntilTheJobOfAnotherVideoIsThrough()
    {
        var video = await OpenWithTrack();
        _vm.TranslateLines();
        _vm.OpenVideo(Video("b.mkv"));
        await _vm.TrackWork;
        _vm.AddToPlaylist([Video("c.mkv")]);
        // It would stop that job, and its video would look busy for good.
        Assert.False(_vm.CanStartPlaylist || _vm.StartPlaylistCommand.CanExecute(null));
        _vm.StartPlaylist();
        Assert.False(_vm.IsPlaylistRunning);
        await FinishTranslation("one", "two");
        Assert.Equal("one|two", File.ReadAllText(Srt(video)));
        Assert.True(_vm.CanStartPlaylist && _vm.StartPlaylistCommand.CanExecute(null));
    }

    [Fact]
    public async Task TheVideoShownWhileABatchRunEndsIsNotLeftBusy()
    {
        _vm.AddToPlaylist([Video("a.mkv")]);
        var shown = await OpenWithTrack("b.mkv");
        var run = _vm.RunPlaylistAsync();
        await Make.Eventually(() => _engine.Jobs.TranscribeCalls.Count == 1, "transcription");
        _engine.Jobs.Finish(Make.Result("tr", "", Line(1, "duyulan")));
        await Make.Eventually(() => _engine.Jobs.TranslateCalls.Count == 1 && _vm.StatusKind == JobStatusKind.Working, "last translation");
        _vm.OpenVideo(Video("c.mkv"));
        _engine.Jobs.Finish(new EngineEvent.Translation("en", [Line(1, "heard")]));
        await run.WaitAsync(Patience);
        _vm.OpenVideo(shown);
        Assert.False(_vm.IsWorking);
        _vm.ChooseTrack(new TrackChoice.SubtitleOff());
        Assert.Empty(_vm.Sentences);
    }
}
