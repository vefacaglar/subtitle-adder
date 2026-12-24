using System.Collections.Concurrent;
using System.ComponentModel;

namespace SubtitleAdder.Core.Tests;

/// <summary>
/// A single-threaded SynchronizationContext pump, like the WinUI dispatcher: posted work runs on one dedicated thread,
/// so a state change made from the thread pool shows up as a wrong-thread notification.
/// </summary>
internal sealed class UiThread : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly Thread _thread;

    public UiThread()
    {
        _thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
        }) { IsBackground = true, Name = "test UI thread" };
        _thread.Start();
    }

    public int ThreadId => _thread.ManagedThreadId;

    /// <summary>Work posted after disposal is dropped, like a closed window's dispatcher.</summary>
    public override void Post(SendOrPostCallback d, object? state)
    {
        if (!_queue.IsAddingCompleted) _queue.TryAdd((d, state));
    }

    /// <summary>Runs <paramref name="body"/> on the UI thread; its awaits resume there too.</summary>
    public Task Run(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async _ =>
        {
            try
            {
                await body();
                done.SetResult();
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
        }, null);
        return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public void Dispose() => _queue.CompleteAdding();
}

public class UiThreadTests
{
    /// <summary>Builds a view model on the UI thread and records every notification raised on another thread.</summary>
    private static (SubtitleViewModel Vm, FakeEngineClient Engine, ConcurrentQueue<string> Violations) Make(UiThread ui)
    {
        var engine = new FakeEngineClient();
        var catalog = new ModelCatalog(engine);
        var settings = new InMemorySettingsStore();
        settings.SetBool(SubtitleViewModel.OfflineModeDefaultsKey, false);  // these jobs use models the catalog marks missing
        var vm = new SubtitleViewModel(catalog, settings, new SynchronizationContextDispatcher(), new LanguageState());
        var violations = new ConcurrentQueue<string>();
        PropertyChangedEventHandler check(string owner) => (_, e) =>
        {
            if (Environment.CurrentManagedThreadId != ui.ThreadId) violations.Enqueue($"{owner}.{e.PropertyName}");
        };
        vm.PropertyChanged += check("vm");
        catalog.PropertyChanged += check("catalog");
        return (vm, engine, violations);
    }

    private static async Task Settle()
    {
        // Lets the job's last posted callbacks (finally block, catalog reload) run on the pump.
        for (var i = 0; i < 5; i++) await Task.Delay(20);
    }

    [Fact]
    public async Task GenerateTranslateAndCatalogReloadNotifyOnTheUiThread()
    {
        using var ui = new UiThread();
        ConcurrentQueue<string>? violations = null;
        await ui.Run(async () =>
        {
            var (vm, engine, found) = Make(ui);
            using var _ = vm;
            violations = found;
            vm.OpenVideo("a.mp4");
            vm.Language = "tr";
            vm.Generate();
            engine.Events.Writer.TryWrite(new EngineEvent.Stage(EngineStage.Transcribing, 0.5));
            await Core.Tests.Make.Eventually(() => vm.StatusFraction == 0.5, "stage");
            engine.Finish(Core.Tests.Make.Result(new Sentence(1, 0, 1, "Bir."), new Sentence(2, 1, 2, "İki.")));
            await vm.CurrentJob;
            await Settle();
            Assert.Equal(JobStatusKind.Finished, vm.StatusKind);
            Assert.Equal(1, engine.ModelsCalls);

            engine.Reset();
            vm.Translate();
            var request = engine.TranslateCalls[^1].Sentences;
            engine.Finish(new EngineEvent.Translation("en", [.. request.Select(s => new Sentence(s.Id, s.Start, s.End, "T" + s.Id))]));
            await vm.CurrentJob;
            await Settle();
            Assert.Equal("T1", vm.TranslationFor(vm.Sentences[0])?.Text);
        });
        Assert.Empty(violations!);
    }

    /// <summary>
    /// The event arrives on a background thread. Until the UI thread takes it over, this window keeps the old provider for
    /// the engine as well as in the toolbar; then both change in one step.
    /// </summary>
    [Fact]
    public async Task AProviderChangedInAnotherWindowIsTakenOverOnTheUiThread()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"subtitle-adder-windows-{Guid.NewGuid():N}")).FullName;
        try
        {
            using var ui = new UiThread();
            using var uiIsFree = new ManualResetEventSlim();
            var path = Path.Combine(folder, "translation-providers.json");
            var other = new TranslationProviderManager(path);
            TranslationProviderManager manager = null!;
            SubtitleViewModel vm = null!;
            var threads = new ConcurrentQueue<int>();
            var takenOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await ui.Run(() =>
            {
                (vm, _, _) = Make(ui);
                manager = new TranslationProviderManager(path) { Dispatcher = new SynchronizationContextDispatcher() };
                manager.PropertyChanged += (_, _) =>
                {
                    threads.Enqueue(Environment.CurrentManagedThreadId);
                    manager.ApplyToViewModel(vm);
                };
                manager.Changed += (_, _) => takenOver.TrySetResult();
                return Task.CompletedTask;
            });

            var busy = ui.Run(() =>
            {
                uiIsFree.Wait(TimeSpan.FromSeconds(30));
                return Task.CompletedTask;
            });
            var added = other.AddProvider("groq", apiKey: "gsk-window-1");
            Assert.Null(manager.ActiveProviderId);
            Assert.Null(vm.ActiveProviderName);
            uiIsFree.Set();
            await busy;
            await takenOver.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(added.Id, manager.ActiveProviderId);
            Assert.Equal("Groq", vm.ActiveProviderName);
            Assert.All(threads, thread => Assert.Equal(ui.ThreadId, thread));
            await ui.Run(() =>
            {
                vm.Dispose();
                return Task.CompletedTask;
            });
        }
        finally
        {
            ExternalLlmState.Shared.Set(enabled: false, url: "", model: "", apiKey: "");
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task CancelAndStaleJobsNotifyOnTheUiThread()
    {
        using var ui = new UiThread();
        ConcurrentQueue<string>? violations = null;
        await ui.Run(async () =>
        {
            var (vm, engine, found) = Make(ui);
            using var _ = vm;
            violations = found;
            vm.OpenVideo("a.mp4");
            vm.Generate();
            var cancelled = vm.CurrentJob;
            vm.Cancel();
            await engine.StreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            engine.Finish(Core.Tests.Make.Result(new Sentence(1, 0, 1, "late")));
            await cancelled;

            engine.Reset();
            vm.Generate();
            var oldEvents = engine.Events;
            var oldJob = vm.CurrentJob;
            engine.Reset();
            vm.Generate();
            oldEvents.Writer.TryWrite(Core.Tests.Make.Result(new Sentence(1, 0, 1, "old")));
            oldEvents.Writer.TryComplete();
            await oldJob;
            Assert.True(vm.IsWorking);
            engine.Finish(Core.Tests.Make.Result(new Sentence(1, 0, 1, "new")));
            await vm.CurrentJob;
            await Settle();
            Assert.Equal("new", Assert.Single(vm.Sentences).Text);
        });
        Assert.Empty(violations!);
    }

    /// <summary>Notes on which thread each stream takes its first step: the real client starts the engine there.</summary>
    private sealed class StartThreadEngine : IEngineClient
    {
        public ConcurrentQueue<(string Command, int Thread)> Starts { get; } = new();

        public async IAsyncEnumerable<EngineEvent> ExtractAudio(
            string video, string outDir, int? audioTrack,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Starts.Enqueue(("extract-audio", Environment.CurrentManagedThreadId));
            await Task.Yield();
            yield return new EngineEvent.Stage(EngineStage.ExtractingAudio, 1);
        }

        public async IAsyncEnumerable<EngineEvent> Transcribe(
            string video, string outDir, TranscribeOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Starts.Enqueue(("transcribe", Environment.CurrentManagedThreadId));
            Sentence[] lines = [.. Enumerable.Range(1, 14).Select(i => new Sentence(i, i * 2, i * 2 + 1, $"English sentence {i}."))];
            await Task.Yield();
            yield return new EngineEvent.Partial("en", lines);
            yield return Core.Tests.Make.Result("en", "", lines);
        }

        public async IAsyncEnumerable<EngineEvent> Translate(
            IReadOnlyList<Sentence> sentences, string to, string? from = null, string model = "madlad-3b",
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Starts.Enqueue(("translate", Environment.CurrentManagedThreadId));
            await Task.Yield();
            yield return new EngineEvent.Translation(to, [.. sentences.Select(s => s with { Text = $"Çeviri {s.Id}" })]);
        }

        public Task<string> RenderAsync(IReadOnlyList<Sentence> sentences, SubtitleFormat format, CancellationToken cancellationToken = default) =>
            Task.FromResult("text");

        public Task<IReadOnlyList<EngineModel>> ModelsAsync(CancellationToken cancellationToken = default) => Task.FromResult(ModelCatalog.FallbackModels);

        public Task<int> DeleteModelAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchRunNeverStartsTheEngineOnTheUiThread(bool translatesInTheBackground)
    {
        var previous = (ExternalLlmState.Shared.Enabled, ExternalLlmState.Shared.Url, ExternalLlmState.Shared.Model);
        using var ui = new UiThread();
        var engine = new StartThreadEngine();
        try
        {
            await ui.Run(async () =>
            {
                using var vm = new SubtitleViewModel(new ModelCatalog(engine), new InMemorySettingsStore(), new SynchronizationContextDispatcher());
                vm.OfflineMode = false;
                vm.TranslationTarget = "tr";
                vm.ExternalLlmEnabled = translatesInTheBackground;
                vm.ExternalLlmUrl = "http://translation.test/v1";
                vm.ExternalLlmAsync = translatesInTheBackground;
                vm.AddToPlaylist(["one.mp4", "two.mp4"], "en");
                await vm.RunPlaylistAsync();
                Assert.All(vm.Playlist, item => Assert.Equal(PlaylistItemState.Completed, item.State));
            });
        }
        finally
        {
            (ExternalLlmState.Shared.Enabled, ExternalLlmState.Shared.Url, ExternalLlmState.Shared.Model) = previous;
        }
        Assert.Equal(["extract-audio", "transcribe", "translate"], engine.Starts.Select(s => s.Command).Distinct().Order());
        Assert.DoesNotContain(ui.ThreadId, engine.Starts.Select(s => s.Thread));
    }
}
