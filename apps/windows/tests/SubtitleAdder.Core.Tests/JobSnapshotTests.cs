using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

/// <summary>A job keeps the languages and models it was started with; the toolbar only decides about the next one.</summary>
public class JobSnapshotTests
{
    private static async Task Until(Func<bool> condition, string because)
    {
        for (var i = 0; i < 3000; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail($"Timed out waiting for {because}");
    }

    private static Sentence[] Lines(int count) =>
        [.. Enumerable.Range(1, count).Select(i => new Sentence(i, i * 2, i * 2 + 1, $"English sentence {i}."))];

    private static EngineEvent Translated(PipelinedTestEngineClient.TranslateStreamCall call) =>
        new EngineEvent.Translation(call.To, [.. call.Sentences.Select(s => new Sentence(s.Id, s.Start, s.End, $"Çeviri {s.Id}"))]);

    /// <summary>Runs <paramref name="body"/> on a UI thread with an external server set up for background translation.</summary>
    private static async Task WithBackgroundTranslation(Func<SubtitleViewModel, PipelinedTestEngineClient, Task> body)
    {
        var previous = (ExternalLlmState.Shared.Enabled, ExternalLlmState.Shared.Url, ExternalLlmState.Shared.Model);
        using var ui = new UiThread();
        try
        {
            await ui.Run(async () =>
            {
                var engine = new PipelinedTestEngineClient();
                using var vm = new SubtitleViewModel(new ModelCatalog(engine), new InMemorySettingsStore(), new SynchronizationContextDispatcher());
                vm.OfflineMode = false;
                vm.AutoSaveSubtitle = false;
                vm.Diarize = false;
                vm.ExternalLlmEnabled = true;
                vm.ExternalLlmUrl = "http://translation.test/v1";
                vm.ExternalLlmModel = "remote-model";
                vm.ExternalLlmAsync = true;
                await body(vm, engine);
            });
        }
        finally
        {
            (ExternalLlmState.Shared.Enabled, ExternalLlmState.Shared.Url, ExternalLlmState.Shared.Model) = previous;
        }
    }

    [Fact]
    public Task ToolbarChangesDuringAJobReachNeitherTheBackgroundBatchesNorTheFinalPass() =>
        WithBackgroundTranslation(async (vm, engine) =>
        {
            vm.Language = "en";
            vm.TranslationTarget = "tr";
            vm.TranslationModel = "madlad-3b";
            vm.OpenVideo("snapshot.mp4");
            vm.GenerateAndTranslate();
            var transcription = Assert.Single(engine.TranscribeCalls);

            void ChangeToolbar()
            {
                vm.Language = "de";
                vm.TranslationTarget = "es";
                vm.TranslationModel = "nllb-1.3b";
            }

            // Before the first background batch is even formed.
            ChangeToolbar();
            transcription.Channel.Writer.TryWrite(new EngineEvent.Partial("en", Lines(14)));
            await Until(() => engine.TranslateCalls.Count == 1, "background batch");
            ChangeToolbar();
            engine.FinishTranslate(0, Translated(engine.TranslateCalls[0]));
            await Until(() => vm.Translations.Count == 12, "background batch applied");

            // And before the final pass, which translates the lines the background pass did not get.
            ChangeToolbar();
            engine.FinishTranscribe(0, Make.Result("en", "", Lines(17)));
            await Until(() => engine.TranslateCalls.Count == 2, "final pass");
            engine.FinishTranslate(1, Translated(engine.TranslateCalls[1]));
            await vm.CurrentJob;

            Assert.All(engine.TranslateCalls, call => Assert.Equal(("en", "tr", "madlad-3b"), (call.From, call.To, call.Model)));
            Assert.Equal(17, vm.Translations.Count);
            Assert.All(vm.Translations.Values, entry => Assert.Equal("tr", entry.Language));

            // The next job takes what the toolbar shows now.
            ChangeToolbar();
            vm.Translate();
            await Until(() => engine.TranslateCalls.Count == 3, "next job");
            Assert.Equal(("de", "es", "nllb-1.3b"), (engine.TranslateCalls[2].From, engine.TranslateCalls[2].To, engine.TranslateCalls[2].Model));
            engine.FinishTranslate(2, Translated(engine.TranslateCalls[2]));
            await vm.CurrentJob;
        });

    [Fact]
    public Task AFailedTranscriptionEndsItsBackgroundTranslationToo() =>
        WithBackgroundTranslation(async (vm, engine) =>
        {
            vm.Language = "en";
            vm.TranslationTarget = "tr";
            vm.OpenVideo("failing.mp4");
            vm.GenerateAndTranslate();
            engine.TranscribeCalls[0].Channel.Writer.TryWrite(new EngineEvent.Partial("en", Lines(14)));
            await Until(() => engine.TranslateCalls.Count == 1, "background batch");
            engine.TranscribeCalls[0].Channel.Writer.TryComplete(EngineException.Failed("boom"));
            await vm.CurrentJob;
            Assert.Equal(JobStatusKind.Failed, vm.StatusKind);
            // The batch is stopped: nothing it still says makes the video look busy again.
            engine.FinishTranslate(0, Translated(engine.TranslateCalls[0]));
            for (var i = 0; i < 20; i++) await Task.Delay(10);
            Assert.False(vm.IsWorking || vm.IsAsyncTranslating);
            Assert.True(vm.GenerateCommand.CanExecute(null));
        });

    [Fact]
    public async Task APlaylistRunKeepsTheModelsAndTheFormatItWasStartedWith()
    {
        var folder = Directory.CreateTempSubdirectory("playlist-snapshot-").FullName;
        string[] videos = [Path.Combine(folder, "one.mp4"), Path.Combine(folder, "two.mp4")];
        foreach (var video in videos) File.WriteAllBytes(video, [1, 2, 3]);
        using var ui = new UiThread();
        await ui.Run(async () =>
        {
            var engine = new PipelinedTestEngineClient { AutoCompleteExtractAudio = true };
            using var vm = new SubtitleViewModel(new ModelCatalog(engine), new InMemorySettingsStore(), new SynchronizationContextDispatcher());
            vm.OfflineMode = false;
            vm.Language = "en";
            vm.TranslationTarget = "tr";
            vm.Model = "small";
            vm.TranslationModel = "madlad-3b";
            vm.ExportFormat = SubtitleFormat.Srt;
            vm.Diarize = false;
            vm.AddToPlaylist(videos);
            vm.StartPlaylist();
            await Until(() => engine.TranscribeCalls.Count == 1, "first transcription");

            vm.Model = "medium";
            vm.TranslationModel = "nllb-1.3b";
            vm.ExportFormat = SubtitleFormat.Vtt;
            vm.Diarize = true;

            for (var i = 0; i < videos.Length; i++)
            {
                await Until(() => engine.TranscribeCalls.Count == i + 1, $"transcription {i + 1}");
                engine.FinishTranscribe(i, Make.Result("en", "", Lines(2)));
                await Until(() => engine.TranslateCalls.Count == i + 1, $"translation {i + 1}");
                engine.FinishTranslate(i, Translated(engine.TranslateCalls[i]));
            }
            await Until(() => vm.Playlist.All(p => p.State == PlaylistItemState.Completed), "the run");

            Assert.All(engine.TranscribeCalls, call => Assert.Equal(("small", false), (call.Options.Model, call.Options.Diarize)));
            Assert.All(engine.TranslateCalls, call => Assert.Equal("madlad-3b", call.Model));
            Assert.All(videos, video => Assert.True(File.Exists(Path.ChangeExtension(video, ".srt"))));
            Assert.All(videos, video => Assert.False(File.Exists(Path.ChangeExtension(video, ".vtt"))));
        });
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public Task ADetectedLanguageEqualToTheTargetGetsTheSameFallbackInEveryPass() =>
        WithBackgroundTranslation(async (vm, engine) =>
        {
            vm.Language = "";
            vm.TranslationTarget = "en";
            vm.OpenVideo("detected.mp4");
            vm.GenerateAndTranslate();
            engine.TranscribeCalls[0].Channel.Writer.TryWrite(new EngineEvent.Partial("en", Lines(14)));
            await Until(() => engine.TranslateCalls.Count == 1, "background batch");
            engine.FinishTranslate(0, Translated(engine.TranslateCalls[0]));
            await Until(() => vm.Translations.Count == 12, "background batch applied");
            engine.FinishTranscribe(0, Make.Result("en", "", Lines(14)));
            await Until(() => engine.TranslateCalls.Count == 2, "final pass");
            engine.FinishTranslate(1, Translated(engine.TranslateCalls[1]));
            await vm.CurrentJob;
            Assert.All(engine.TranslateCalls, call => Assert.Equal("tr", call.To));
            Assert.Equal(14, vm.Translations.Count);
        });
}
