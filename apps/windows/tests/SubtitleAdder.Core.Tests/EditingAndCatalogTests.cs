using System.Text.Json.Nodes;
using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

public class EditingTests
{
    private static SubtitleViewModel MakeModel()
    {
        var (vm, _, _) = Make.ViewModel(engine: false);
        vm.Sentences =
        [
            new Sentence(1, 0, 2, "one two"),
            new Sentence(2, 2, 4, "three four"),
            new Sentence(3, 4, 6, "five"),
        ];
        return vm;
    }

    [Fact]
    public void DraftIsNotUndoableUntilCommitted()
    {
        var vm = MakeModel();
        var first = vm.Sentences[0];
        vm.BeginEditing(first);
        vm.UpdateDraft("changed", first.Uid);
        Assert.Equal("changed", vm.DraftText(first));
        Assert.Equal("one two", vm.Sentences[0].Text);
        Assert.False(vm.CanUndo);
        vm.CommitDraft();
        Assert.Equal("changed", vm.Sentences[0].Text);
        Assert.Null(vm.Draft);
        Assert.Equal("Metni Değiştir", vm.UndoStack.UndoActionKey);
    }

    [Fact]
    public void DraftNewlinesBecomeSpaces()
    {
        var vm = MakeModel();
        vm.UpdateDraft("a\nb\r\nc", vm.Sentences[0].Uid);
        vm.CommitDraft();
        Assert.Equal("a b c", vm.Sentences[0].Text);
    }

    [Fact]
    public void UpdatingAnotherLineCommitsThePreviousDraft()
    {
        var vm = MakeModel();
        vm.UpdateDraft("first", vm.Sentences[0].Uid);
        vm.UpdateDraft("second", vm.Sentences[1].Uid);
        Assert.Equal("first", vm.Sentences[0].Text);
        Assert.Equal(vm.Sentences[1].Uid, vm.Draft?.Uid);
    }

    [Fact]
    public void UndoWithUncommittedDraftRevertsTheTyping()
    {
        var vm = MakeModel();
        vm.SetText("edited", vm.Sentences[1].Uid);
        vm.UpdateDraft("typing", vm.Sentences[0].Uid);
        vm.Undo();
        Assert.Equal("one two", vm.Sentences[0].Text);
        Assert.Equal("edited", vm.Sentences[1].Text);
        Assert.Null(vm.Draft);
        vm.Redo();
        Assert.Equal("typing", vm.Sentences[0].Text);
    }

    [Fact]
    public void StructuralCommandWithDraftUndoesAsOneGroup()
    {
        var vm = MakeModel();
        vm.Selection = vm.Sentences[0].Uid;
        vm.UpdateDraft("draft", vm.Sentences[0].Uid);
        vm.Nudge(TimingEdge.Start, 0.5);
        Assert.Equal("draft", vm.Sentences[0].Text);
        Assert.Equal(0.5, vm.Sentences[0].Start, 9);
        Assert.Equal("Zamanlamayı Değiştir", vm.UndoStack.UndoActionKey);
        vm.Undo();
        Assert.Equal("one two", vm.Sentences[0].Text);
        Assert.Equal(0, vm.Sentences[0].Start, 9);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public void DeleteSelectsNextLineAndUndoRestores()
    {
        var vm = MakeModel();
        vm.Selection = vm.Sentences[2].Uid;
        vm.DeleteSelected();
        Assert.Equal(2, vm.Sentences.Count);
        Assert.Equal(vm.Sentences[1].Uid, vm.Selection);
        vm.Undo();
        Assert.Equal(3, vm.Sentences.Count);
        Assert.Equal([1, 2, 3], vm.Sentences.Select(s => s.Id));
    }

    [Fact]
    public async Task DeleteRemovesEverySelectedLineAsOneUndoStep()
    {
        using var language = new LanguageScope(UILanguage.Tr);
        var (vm, engine, _) = Make.ViewModel();
        using var lifetime = vm;
        vm.Language = "en";
        vm.TranslationTarget = "tr";
        vm.Sentences = Enumerable.Range(1, 6).Select(i => new Sentence(i, i, i + 1, $"Line {i}")).ToList();
        vm.Translate();
        engine.Finish(new EngineEvent.Translation("tr", [.. vm.Sentences.Select(s => s with { Text = $"Satır {s.Id}" })]));
        await vm.CurrentJob;
        var before = vm.Sentences.ToList();

        // The active line is the last one clicked, not the first one of the selection.
        vm.SetSelectedLines([before[1].Uid, before[2].Uid, before[4].Uid], before[4].Uid);
        vm.UpdateDraft("typed", before[4].Uid);
        vm.DeleteSelected();

        Assert.Equal(["Line 1", "Line 4", "Line 6"], vm.Sentences.Select(s => s.Text));
        Assert.Equal([1, 2, 3], vm.Sentences.Select(s => s.Id));
        Assert.Equal(3, vm.Translations.Count);
        Assert.Equal(before[3].Uid, vm.Selection);
        Assert.Equal(before[3].Uid, Assert.Single(vm.SelectedUids));
        Assert.Equal("Satırları Sil İşlemini Geri Al", vm.UndoTitle);

        vm.Undo();
        Assert.Equal(before.Select(s => (s.Uid, s.Id, s.Text)), vm.Sentences.Select(s => (s.Uid, s.Id, s.Text)));
        Assert.Equal(Enumerable.Range(1, 6).Select(i => $"Satır {i}"), vm.ExportSentences(true).Select(s => s.Text));
        Assert.False(vm.CanUndo);
        vm.Redo();
        Assert.Equal(["Line 1", "Line 4", "Line 6"], vm.Sentences.Select(s => s.Text));
    }

    [Fact]
    public void DeletingAllLinesLeavesNothingSelected()
    {
        var vm = MakeModel();
        vm.SetSelectedLines(vm.Sentences.Select(s => s.Uid).ToList());
        vm.DeleteSelected();
        Assert.Empty(vm.Sentences);
        Assert.Null(vm.Selection);
        Assert.Empty(vm.SelectedUids);
        vm.DeleteSelected();   // nothing selected: no second undo record
        vm.Undo();
        Assert.Equal(3, vm.Sentences.Count);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public void SetSelectedTimeAndSplitAvailability()
    {
        var vm = MakeModel();
        Assert.False(vm.CanSplitSelected(1));
        Assert.False(vm.CanMergeSelected);
        vm.Selection = vm.Sentences[0].Uid;
        Assert.True(vm.CanSplitSelected(1));
        Assert.True(vm.CanMergeSelected);
        Assert.True(vm.MergeSelectedCommand.CanExecute(null));
        vm.SetSelected(TimingEdge.Start, 0.5);
        Assert.Equal(0.5, vm.Sentences[0].Start, 9);
        Assert.Equal("00:00.50", vm.SelectedStartText);
        vm.Selection = vm.Sentences[2].Uid;
        Assert.False(vm.CanMergeSelected);
    }

    [Fact]
    public void NoOpEditsLeaveNoUndoRecord()
    {
        var vm = MakeModel();
        vm.SetText("one two", vm.Sentences[0].Uid);
        vm.SetSpeaker(null, vm.Sentences[0].Uid);
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public void NewEditClearsRedo()
    {
        var vm = MakeModel();
        vm.SetText("a", vm.Sentences[0].Uid);
        vm.Undo();
        Assert.True(vm.CanRedo);
        vm.SetText("b", vm.Sentences[0].Uid);
        Assert.False(vm.CanRedo);
    }

    [Fact]
    public void UndoTitlesAreLocalized()
    {
        using var _ = new LanguageScope(UILanguage.En);
        var vm = MakeModel();
        Assert.Equal("Undo", vm.UndoTitle);
        vm.Selection = vm.Sentences[0].Uid;
        vm.DeleteSelected();
        Assert.StartsWith("Undo ", vm.UndoTitle);
        Assert.NotEqual("Undo Satırı Sil", vm.UndoTitle);
        LanguageState.Shared.Language = UILanguage.Tr;
        Assert.Equal("Satırı Sil İşlemini Geri Al", vm.UndoTitle);
    }

    [Fact]
    public void SpeakerTitles()
    {
        using var _ = new LanguageScope(UILanguage.Tr);
        Assert.Equal("Konuşmacı 1", SubtitleViewModel.SpeakerTitle(0));
        Assert.Equal("Konuşmacı yok", SubtitleViewModel.SpeakerTitle(null));
    }
}

public class UndoStackTests
{
    [Fact]
    public void GroupsUndoTogetherInReverseOrder()
    {
        var stack = new UndoStack();
        var log = new List<string>();
        using (stack.BeginGroup())
        {
            stack.Register("a", () => log.Add("undo a"));
            stack.Register("b", () => log.Add("undo b"));
        }
        Assert.Equal("b", stack.UndoActionKey);
        stack.Undo();
        Assert.Equal(["undo b", "undo a"], log);
        Assert.False(stack.CanUndo);
        Assert.False(stack.CanRedo);   // nothing registered while undoing
    }

    [Fact]
    public void RegistrationsWhileUndoingFillRedo()
    {
        var stack = new UndoStack();
        var value = 0;
        void Set(int v)
        {
            var old = value;
            value = v;
            stack.Register("set", () => Set(old));
        }
        Set(1);
        Set(2);
        stack.Undo();
        Assert.Equal(1, value);
        stack.Redo();
        Assert.Equal(2, value);
        stack.Undo();
        stack.Undo();
        Assert.Equal(0, value);
        Assert.False(stack.CanUndo);
        stack.Redo();
        Assert.Equal(1, value);
        stack.Clear();
        Assert.False(stack.CanRedo);
    }
}

public class ModelCatalogTests
{
    [Fact]
    public void ListsByKindAndLanguage()
    {
        var catalog = new ModelCatalog(null);
        Assert.Equal(
            ["nllb-1.3b", "qwen3.5-4b", "madlad-3b", "gemma-4-e4b", "qwen3.5-9b", "gemma-4-12b"],
            catalog.TranslationModels.Select(m => m.Id));
        Assert.Equal(["speaker-diarization"], catalog.DiarizationModels.Select(m => m.Id));
        Assert.DoesNotContain(catalog.TranscriptionModels, m => m.IsTranslation || m.IsDiarization);
        Assert.Equal(["base", "small", "medium", "large-v3-turbo", "large-v3"], catalog.ModelsFor("").Select(m => m.Id));
        Assert.Contains(catalog.ModelsFor("ru"), m => m.Id == "gigaam-v3");
        Assert.DoesNotContain(catalog.ModelsFor("tr"), m => m.Id == "parakeet-v3");
        Assert.Contains(catalog.ModelsFor("pt"), m => m.Id == "canary-1b-v2");
        Assert.Equal(0, catalog.TotalDiskMB);
    }

    [Fact]
    public async Task LoadWithoutEngineReportsNotFound()
    {
        var catalog = new ModelCatalog(null);
        await catalog.LoadAsync();
        Assert.NotNull(catalog.LoadError);
        Assert.Equal(ModelCatalog.FallbackModels, catalog.Models);
    }

    [Fact]
    public async Task LoadErrorKeepsTheList()
    {
        var engine = new FakeEngineClient { ModelsError = EngineException.Failed("boom") };
        var catalog = new ModelCatalog(engine);
        await catalog.LoadAsync();
        Assert.Equal("boom", catalog.LoadError?.Text);
        Assert.Equal(ModelCatalog.FallbackModels, catalog.Models);
        engine.ModelsError = null;
        engine.CatalogModels = [Make.Model("base", downloaded: true, diskMB: 140)];
        await catalog.LoadAsync();
        Assert.Null(catalog.LoadError);
        Assert.Equal(140, catalog.TotalDiskMB);
    }

    [Fact]
    public async Task DeleteMarksRowNotDownloadedAndReturnsFreedMB()
    {
        var engine = new FakeEngineClient
        {
            CatalogModels = [Make.Model("small", downloaded: true, diskMB: 464), Make.Model("base", downloaded: true)],
            Delete = _ => 464,
        };
        var catalog = new ModelCatalog(engine);
        await catalog.LoadAsync();
        var small = catalog.Models[0];
        Assert.True(catalog.CanDelete(small));
        Assert.Equal(464, await catalog.DeleteAsync(small));
        Assert.False(catalog.Models[0].Downloaded);
        Assert.Null(catalog.Models[0].DiskMB);
        Assert.Empty(catalog.Deleting);
        Assert.Equal(["small"], engine.DeleteCalls);
        Assert.False(catalog.TranscriptionRows[0].ShowsDeleteButton);
        // Not downloaded any more: no second call.
        Assert.Null(await catalog.DeleteAsync(catalog.Models[0]));
        Assert.Single(engine.DeleteCalls);
    }

    [Fact]
    public async Task ActiveModelsCannotBeDeleted()
    {
        var engine = new FakeEngineClient { CatalogModels = [Make.Model("base", downloaded: true)] };
        var catalog = new ModelCatalog(engine);
        await catalog.LoadAsync();
        catalog.ActiveModels = new HashSet<string> { "base" };
        Assert.False(catalog.CanDelete(catalog.Models[0]));
        Assert.False(catalog.TranscriptionRows[0].CanDelete);
        Assert.Null(await catalog.DeleteAsync(catalog.Models[0]));
        Assert.Empty(engine.DeleteCalls);
    }

    [Fact]
    public async Task DeleteErrorIsKeptPerModel()
    {
        var engine = new FakeEngineClient
        {
            CatalogModels = [Make.Model("base", downloaded: true)],
            Delete = _ => throw EngineException.Failed("kısmen silindi"),
        };
        var catalog = new ModelCatalog(engine);
        await catalog.LoadAsync();
        Assert.Null(await catalog.DeleteAsync(catalog.Models[0]));
        Assert.Equal("kısmen silindi", catalog.DeleteErrors["base"].Text);
        Assert.Equal("kısmen silindi", catalog.TranscriptionRows[0].ErrorText);
        Assert.True(catalog.Models[0].Downloaded);
    }

    [Fact]
    public void ModelLabels()
    {
        using var _ = new LanguageScope(UILanguage.Tr);
        var madlad = ModelCatalog.FallbackModels.First(m => m.Id == "madlad-3b");
        Assert.Equal("MADLAD-400 3B", ModelLabel.Name("madlad-3b"));
        Assert.Equal("unknown-id", ModelLabel.Name("unknown-id"));
        Assert.Equal("2,8 GB", ModelLabel.SizeText(2839));
        Assert.Equal("3 GB", ModelLabel.SizeText(3000));
        Assert.Equal("465 MB", ModelLabel.SizeText(465));
        Assert.Equal("tr, en, pt…", ModelLabel.LanguageSummary(madlad));
        Assert.Equal("Tüm diller", ModelLabel.LanguageSummary(ModelCatalog.FallbackModels[0]));
        Assert.Equal("Dilden bağımsız", ModelLabel.LanguageSummary(ModelCatalog.FallbackModels.First(m => m.IsDiarization)));
        Assert.Equal("Lisans: Apache-2.0", ModelLabel.LicenseText(madlad));
        Assert.Equal("Dengeli · ilk kullanımda ~465 MB indirilir", ModelLabel.MenuTitle(ModelCatalog.FallbackModels[2]));
        Assert.Equal("Yüklü — diskte 120 MB", ModelLabel.StorageStatus(Make.Model("x", downloaded: true, diskMB: 120)));
        using var en = new LanguageScope(UILanguage.En);
        Assert.Equal("2.8 GB", ModelLabel.SizeText(2839));
        Assert.True(ModelCatalog.FallbackModels.First(m => m.Id == "nllb-1.3b").HasNonCommercialLicense);
    }
}

public class PresentationTests
{
    [Fact]
    public void SubtitleLanguages()
    {
        using var _ = new LanguageScope(UILanguage.En);
        Assert.Equal(["", "tr", "pt", "es", "ru", "en", "de", "fr", "ja", "zh"], SubtitleLanguage.All.Select(l => l.Code));
        Assert.Equal(["tr", "pt", "es", "ru", "en", "de", "fr", "ja", "zh"], SubtitleLanguage.TranslationTargets.Select(l => l.Code));
        Assert.Equal(SubtitleLanguage.German, SubtitleLanguage.FromCode("de"));
        Assert.Equal(SubtitleLanguage.French, SubtitleLanguage.FromCode("fr"));
        Assert.Equal(SubtitleLanguage.Japanese, SubtitleLanguage.FromCode("ja"));
        Assert.Equal(SubtitleLanguage.Chinese, SubtitleLanguage.FromCode("zh"));
        Assert.Null(SubtitleLanguage.FromCode("ko"));
        Assert.Equal("Turkish", SubtitleLanguage.Turkish.ShortName);
        LanguageState.Shared.Language = UILanguage.Tr;
        Assert.Equal("Türkçe (tr)", SubtitleLanguage.Turkish.Title);
        Assert.Equal("Portekizce – Brezilya", SubtitleLanguage.Portuguese.TargetName);
    }

    [Fact]
    public void DisplayModesRoundTrip()
    {
        foreach (var mode in SubtitleDisplays.All) Assert.Equal(mode, SubtitleDisplays.Parse(mode.RawValue()));
        Assert.Null(SubtitleDisplays.Parse("x"));
    }

    [Fact]
    public void SpeakerPaletteWrapsAndHandlesNegatives()
    {
        Assert.Equal(SpeakerPalette.Color(0), SpeakerPalette.Color(SpeakerPalette.Count));
        Assert.Equal(SpeakerPalette.Color(SpeakerPalette.Count - 1), SpeakerPalette.Color(-1));
        Assert.Equal("#007AFF", SpeakerPalette.Color(0).Hex);
        Assert.NotEqual(SpeakerPalette.Color(0), SpeakerPalette.Color(0, dark: true));
    }

    [Fact]
    public void SubtitleTimeFormat()
    {
        Assert.Equal("01:05.25", SubtitleTime.Short(65.25));
        Assert.Equal("00:00.00", SubtitleTime.Short(0));
    }

    [Fact]
    public void LocalizedMessageComparesById()
    {
        Assert.Equal(LocalizedMessage.Key("Hazır"), LocalizedMessage.Key("Hazır"));
        Assert.NotEqual(LocalizedMessage.Key("Hazır"), LocalizedMessage.Verbatim("Hazır"));
        using var _ = new LanguageScope(UILanguage.En);
        var message = LocalizedMessage.Key("Hazır");
        Assert.Equal("Ready", message.Text);
        LanguageState.Shared.Language = UILanguage.Tr;
        Assert.Equal("Hazır", message.Text);
    }

    [Fact]
    public void BindableStringsRaiseIndexerOnLanguageChange()
    {
        using var _ = new LanguageScope(UILanguage.Tr);
        var strings = new LocalizedStrings(LanguageState.Shared);
        var raised = new List<string?>();
        strings.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.Equal("Altyazı üret", strings["Altyazı üret"]);
        LanguageState.Shared.Language = UILanguage.En;
        Assert.Contains("Item[]", raised);
        Assert.Equal("Generate Subtitles", strings["Altyazı üret"]);
    }
}

public class AppLanguageAndSettingsTests
{
    [Fact]
    public void AppLanguageAppliesImmediatelyAndPersists()
    {
        using var _ = new LanguageScope(UILanguage.Tr);
        var settings = new InMemorySettingsStore();
        var state = new LanguageState();
        var language = new AppLanguage(settings, () => ["tr-TR"], state);
        Assert.Equal(LanguageChoice.System, language.Choice);
        Assert.Equal(UILanguage.Tr, state.Language);
        language.Choice = LanguageChoice.English;
        Assert.Equal(UILanguage.En, state.Language);
        Assert.Equal("en", settings.GetString("uiLanguage"));
        var reloaded = new AppLanguage(settings, () => ["tr-TR"], state);
        Assert.Equal(LanguageChoice.English, reloaded.Choice);
        reloaded.Choice = LanguageChoice.System;
        Assert.Equal(UILanguage.Tr, state.Language);
        Assert.Equal(UILanguage.En, new AppLanguage(new InMemorySettingsStore(), () => ["de-DE", "fr-FR"], state).Effective);
    }

    [Fact]
    public async Task JsonFileStoreSavesOffThreadAfterADebounce()
    {
        var path = Path.Combine(Path.GetTempPath(), $"subtitle-adder-settings-{Guid.NewGuid()}", "settings.json");
        try
        {
            using var store = new JsonFileSettingsStore(path, TimeSpan.FromMilliseconds(50));
            for (var tick = 0; tick < 20; tick++) store.SetDouble("overlayOpacity", tick / 20.0);
            Assert.Equal(0.95, store.GetDouble("overlayOpacity"));   // memory is updated at once
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!File.Exists(path) && DateTime.UtcNow < deadline) await Task.Delay(20);
            await Task.Delay(100);
            Assert.Equal(0.95, new JsonFileSettingsStore(path).GetDouble("overlayOpacity"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void JsonFileStoreRoundTripsAndSurvivesCorruption()
    {
        var path = Path.Combine(Path.GetTempPath(), $"subtitle-adder-settings-{Guid.NewGuid()}", "settings.json");
        try
        {
            var store = new JsonFileSettingsStore(path);
            store.SetString("selectedModel", "small");
            store.SetBool("diarizeSpeakers", false);
            store.SetInt("speakerCount", 3);
            store.SetDouble("overlayFontSize", 0.07);
            store.Flush();
            var reloaded = new JsonFileSettingsStore(path);
            Assert.Equal("small", reloaded.GetString("selectedModel"));
            Assert.False(reloaded.GetBool("diarizeSpeakers"));
            Assert.Equal(3, reloaded.GetInt("speakerCount"));
            Assert.Equal(0.07, reloaded.GetDouble("overlayFontSize"));
            Assert.Null(reloaded.GetString("speakerCount"));   // wrong type reads as missing
            Assert.Equal("small", JsonNode.Parse(File.ReadAllText(path))!["selectedModel"]!.GetValue<string>());

            File.WriteAllText(path, "{ not json");
            var corrupt = new JsonFileSettingsStore(path);
            Assert.Null(corrupt.GetString("selectedModel"));
            corrupt.SetString("selectedModel", "base");
            corrupt.Dispose();
            Assert.Equal("base", new JsonFileSettingsStore(path).GetString("selectedModel"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void AppearanceSettingsReadClampedValuesAndReset()
    {
        var store = new InMemorySettingsStore();
        var appearance = new AppearanceSettings(store);
        Assert.Equal(ThemeChoice.System, appearance.Theme);
        Assert.Equal(OverlayStyle.Standard, appearance.Style);
        var raised = new List<string?>();
        appearance.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        appearance.Theme = ThemeChoice.Dark;
        appearance.Size = 1;
        appearance.Background = OverlayBackground.Shadow;
        Assert.Equal("dark", store.GetString("appTheme"));
        Assert.Equal(OverlayStyle.MaxSize, appearance.Style.SizeFraction);
        Assert.Equal("shadow", store.GetString("overlayBackgroundStyle"));
        Assert.Contains(nameof(AppearanceSettings.Theme), raised);
        Assert.Contains(nameof(AppearanceSettings.Style), raised);
        appearance.ResetOverlay();
        Assert.Equal(OverlayStyle.Standard, appearance.Style);
        Assert.Equal(ThemeChoice.Dark, appearance.Theme);
    }

    [Fact]
    public async Task MultiInstanceConcurrentStoresAndCleanupNeverThrowOrCorrupt()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"subtitle-adder-multi-instance-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var settingsPath = Path.Combine(tempRoot, "settings.json");
            var providersPath = Path.Combine(tempRoot, "translation-providers.json");
            var profilesPath = Path.Combine(tempRoot, "profiles.json");
            var indexPath = Path.Combine(tempRoot, "media-index.json");

            // Simulate two application instances reading/writing the exact same JSON files simultaneously.
            using var settingsA = new JsonFileSettingsStore(settingsPath, TimeSpan.FromMilliseconds(5));
            using var settingsB = new JsonFileSettingsStore(settingsPath, TimeSpan.FromMilliseconds(5));
            var providersA = new TranslationProviderManager(providersPath);
            var providersB = new TranslationProviderManager(providersPath);
            var profilesA = new LocalProfileManager(profilesPath);
            var profilesB = new LocalProfileManager(profilesPath);
            var indexA = new MediaLibraryIndex(indexPath);
            var indexB = new MediaLibraryIndex(indexPath);

            var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
            {
                settingsA.SetInt("speakerCount", i);
                settingsA.Flush();
                settingsB.SetString("selectedModel", $"model-{i}");
                settingsB.Flush();
                _ = AtomicFileStore.ReadAllTextShared(settingsPath);

                var p = providersA.AddProvider("lan", baseUrl: $"http://127.0.0.1:{11434 + i}", model: $"qwen:{i}");
                providersB.UpdateProviderModel(p.Id, $"gemma:{i}");

                profilesA.Register($"userA_{i}", "pass1234", out _);
                profilesB.Register($"userB_{i}", "pass1234", out _);

                var sampleVideo = Path.Combine(tempRoot, $"v{i}.mp4");
                await File.WriteAllBytesAsync(sampleVideo, [1, 2, 3, 4]);
                await indexA.ScanDirectoryAsync(tempRoot);
                _ = indexB.Search("v");
            }));

            await Task.WhenAll(tasks);

            // Verify all files remain valid JSON and readable by a fresh instance.
            Assert.NotNull(AtomicFileStore.ReadAllTextShared(settingsPath));
            Assert.NotNull(AtomicFileStore.ReadAllTextShared(providersPath));
            Assert.NotNull(AtomicFileStore.ReadAllTextShared(profilesPath));
            Assert.NotNull(AtomicFileStore.ReadAllTextShared(indexPath));

            // Verify CleanupTempDirectory does not throw even when another process holds an exclusive lock on a temp .wav file.
            var sharedTempDir = Path.Combine(Path.GetTempPath(), "SubtitleAdder");
            Directory.CreateDirectory(sharedTempDir);
            var lockedWav = Path.Combine(sharedTempDir, $"locked-{Guid.NewGuid():N}.wav");
            await using (var lockStream = new FileStream(lockedWav, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                await lockStream.WriteAsync(new byte[] { 1, 2, 3, 4 });
                await lockStream.FlushAsync();
                SubtitleViewModel.CleanupTempDirectory();
                Assert.True(File.Exists(lockedWav));
            }
            File.Delete(lockedWav);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
