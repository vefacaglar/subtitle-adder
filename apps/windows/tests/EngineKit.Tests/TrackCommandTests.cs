namespace SubtitleAdder.EngineKit.Tests;

/// <summary>The track commands of the engine protocol: events, arguments, and events of a newer engine.</summary>
public class TrackCommandTests
{
    private const string Tracks = """
        {"event": "tracks", "audio": [{"index": 1, "language": "en", "title": "Director", "codec": "aac", "channels": 6, "default": true}], "subtitles": [{"index": 3, "language": "tr", "title": null, "codec": "subrip", "kind": "text", "default": false, "forced": true}, {"index": 4, "language": null, "title": null, "codec": "hdmv_pgs_subtitle", "kind": "picture", "default": true, "forced": false}, {"index": 5, "language": null, "title": null, "codec": "new", "kind": "hologram", "default": false, "forced": false}]}
        """;

    [Fact]
    public void DecodesTracks()
    {
        var tracks = Assert.IsType<EngineEvent.Tracks>(EngineEvent.Decode(Tracks)).Value;
        Assert.Equal(
            new MediaTracks(
                [new AudioTrackInfo { Index = 1, Language = "en", Title = "Director", Codec = "aac", Channels = 6, Default = true }],
                [
                    new SubtitleTrackInfo { Index = 3, Language = "tr", Codec = "subrip", Kind = SubtitleTrackKind.Text, Forced = true },
                    new SubtitleTrackInfo { Index = 4, Codec = "hdmv_pgs_subtitle", Kind = SubtitleTrackKind.Picture, Default = true },
                    new SubtitleTrackInfo { Index = 5, Codec = "new", Kind = SubtitleTrackKind.Unsupported },
                ]),
            tracks);
    }

    [Fact]
    public void DecodesSubtitleSnapshots()
    {
        Assert.Equal(
            new EngineEvent.Subtitles(3, false, [new Sentence(1, 0.5, 2, "Merhaba")]),
            EngineEvent.Decode("""{"event": "subtitles", "track": 3, "complete": false, "sentences": [{"id": 1, "start": 0.5, "end": 2, "text": "Merhaba", "speaker": null, "words": []}]}"""));
        Assert.Equal(new EngineEvent.Stage(EngineStage.ExtractingSubtitles, 0.25),
            EngineEvent.Decode("""{"event": "stage", "stage": "extracting_subtitles", "fraction": 0.25}"""));
    }

    [Fact]
    public void EveryPictureKeepsTheCanvasOfItsOwnEvent()
    {
        static SubtitlePicture Only(string json) => Assert.Single(Assert.IsType<EngineEvent.Pictures>(EngineEvent.Decode(json)).Items);
        var hd = Only("""{"event": "pictures", "track": 4, "complete": false, "width": 1920, "height": 1080, "pictures": [{"start": 12.5, "end": 15.1, "x": 600, "y": 900, "width": 720, "height": 110, "file": "C:\\t\\000001.png"}]}""");
        var sd = Only("""{"event": "pictures", "track": 4, "complete": true, "width": 720, "height": 576, "pictures": [{"start": 20, "end": 21, "x": 0, "y": 0, "width": 1, "height": 1, "file": "b.png"}]}""");
        Assert.Equal((1920, 1080, 600, @"C:\t\000001.png"), (hd.CanvasWidth, hd.CanvasHeight, hd.X, hd.File));
        Assert.Equal((720, 576), (sd.CanvasWidth, sd.CanvasHeight));
        Assert.Equal(new EngineEvent.Pictures(4, true, []),
            EngineEvent.Decode("""{"event": "pictures", "track": 4, "complete": true, "width": 1920, "height": 1080, "pictures": []}"""));
    }

    [Fact]
    public async Task AnUnknownEventIsSkippedAndTheJobGoesOn()
    {
        Assert.Null(EngineEvent.Decode("""{"event": "mystery", "payload": [1]}"""));
        var engine = Fake.Engine("""
            out {"event": "mystery", "payload": {"a": 1}}
            out {"event": "stage", "stage": "transcribing", "fraction": 0.5}
            out {"event": "another"}
            out {"event": "result", "language": "tr", "duration": 1, "audio": "a.wav", "outputs": [], "sentences": []}
            """);
        var events = await Fake.Collect(engine.Transcribe("v.mp4", "out"));
        Assert.Collection(events, e => Assert.IsType<EngineEvent.Stage>(e), e => Assert.IsType<EngineEvent.Result>(e));
    }

    [Fact]
    public async Task ListsTracks()
    {
        var args = Fake.TempPath("args");
        var engine = Fake.Engine($"args {args}\nout {Tracks.Trim()}");
        Assert.Equal(3, (await engine.TracksAsync(@"C:\v.mkv")).Subtitles.Count);
        Assert.Equal(@"tracks C:\v.mkv --json", Fake.Read(args));
        File.Delete(args);
    }

    [Fact]
    public async Task ReadsOneSubtitleTrack()
    {
        var args = Fake.TempPath("args");
        var engine = Fake.Engine($$"""
            args {{args}}
            out {"event": "stage", "stage": "extracting_subtitles", "fraction": null}
            out {"event": "subtitles", "track": 3, "complete": true, "sentences": []}
            """);
        var events = await Fake.Collect(engine.ExtractSubtitles(@"C:\v.mkv", 3));
        Assert.Equal(new EngineEvent.Subtitles(3, true, []), events[^1]);
        Assert.Equal(@"extract-subtitles C:\v.mkv --track 3 --json", Fake.Read(args));
        await Fake.Drain(engine.ExtractSubtitles(@"C:\v.mkv", 4, @"C:\out"));
        Assert.Equal(@"extract-subtitles C:\v.mkv --track 4 --json --out-dir C:\out", Fake.Read(args));
        File.Delete(args);
    }

    [Fact]
    public async Task OnlyAChosenAudioTrackIsPassedOn()
    {
        Assert.DoesNotContain("--audio-track", EngineClient.TranscribeArguments("v", "o", new TranscribeOptions()));
        Assert.Equal(["--audio-track", "2"], EngineClient.TranscribeArguments("v", "o", new TranscribeOptions { AudioTrack = 2 }).TakeLast(2));

        var args = Fake.TempPath("args");
        var engine = Fake.Engine($"args {args}");
        await engine.MakePreviewAsync(@"C:\v.rm", @"C:\p.mp4");
        Assert.Equal(@"preview C:\v.rm --output C:\p.mp4 --json", Fake.Read(args));
        await engine.MakePreviewAsync(@"C:\v.rm", @"C:\p.mp4", 2);
        Assert.Equal(@"preview C:\v.rm --output C:\p.mp4 --json --audio-track 2", Fake.Read(args));
        await Fake.Drain(engine.ExtractAudio(@"C:\v.rm", @"C:\out", 2));
        Assert.Equal(@"extract-audio C:\v.rm --out-dir C:\out --json --audio-track 2", Fake.Read(args));
        File.Delete(args);
    }

    [Fact]
    public async Task APreviewThatFailsCarriesTheEnginesMessage()
    {
        var engine = Fake.Engine("""
            out {"event": "error", "message": "Oynatılacak akış yok."}
            exit 1
            """);
        var error = await Assert.ThrowsAsync<EngineException>(() => engine.MakePreviewAsync("v", "p"));
        Assert.Equal("Oynatılacak akış yok.", error.Message);
    }
}
