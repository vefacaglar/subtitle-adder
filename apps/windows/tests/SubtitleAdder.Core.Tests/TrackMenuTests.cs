using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

public class TrackMenuTests
{
    internal static AudioTrackInfo Audio(int index, string? language = null, string? title = null, string codec = "aac", int channels = 2, bool isDefault = false) =>
        new() { Index = index, Language = language, Title = title, Codec = codec, Channels = channels, Default = isDefault };

    internal static SubtitleTrackInfo Text(int index, string? language = null, bool isDefault = false, bool forced = false, string? title = null) =>
        new() { Index = index, Language = language, Title = title, Codec = "subrip", Kind = SubtitleTrackKind.Text, Default = isDefault, Forced = forced };

    internal static SubtitleTrackInfo Pictures(int index, string? language = null, bool isDefault = false, bool forced = false) =>
        new() { Index = index, Language = language, Codec = "hdmv_pgs_subtitle", Kind = SubtitleTrackKind.Picture, Default = isDefault, Forced = forced };

    [Fact]
    public void LabelsNameTheLanguageThenTheTitleThenCodecAndChannels()
    {
        using (new LanguageScope(UILanguage.En))
        {
            Assert.Equal("English — Commentary (AAC, stereo)", TrackLabels.Audio(Audio(1, "en", "Commentary"), 1));
            Assert.Equal("English (AC-3, 5.1)", TrackLabels.Audio(Audio(1, "eng", " english ", "ac3", 6), 1));
            Assert.Equal("Track 2 (DTS, 3 channels)", TrackLabels.Audio(Audio(2, "und", null, "dts", 3), 2));
            Assert.Equal("Track 1", TrackLabels.Audio(Audio(2, null, "", "unknown", 0), 1));
            Assert.Equal("KO (Opus, mono)", TrackLabels.Audio(Audio(2, "ko", null, "opus", 1), 1));
            Assert.Equal("Turkish — SDH (SRT, forced)", TrackLabels.Subtitle(Text(3, "tr", forced: true, title: "SDH"), 1));
        }
        using (new LanguageScope(UILanguage.Tr))
        {
            Assert.Equal("Türkçe (SRT, zorunlu)", TrackLabels.Subtitle(Text(3, "tur", forced: true), 1));
            Assert.Equal("Parça 2 (PGS)", TrackLabels.Subtitle(Pictures(3), 2));
            Assert.Equal("Okunuyor… %42", TrackLabels.Reading(0.429));
        }
    }

    [Fact]
    public void ThereIsAMenuOnlyWhenThereIsSomethingToChoose()
    {
        Assert.False(TrackMenu.HasChoices(MediaTracks.Empty));
        Assert.False(TrackMenu.HasChoices(new MediaTracks([Audio(1)], [])));
        Assert.True(TrackMenu.HasChoices(new MediaTracks([Audio(1), Audio(2)], [])));
        Assert.True(TrackMenu.HasChoices(new MediaTracks([Audio(1)], [Text(2)])));
        // One audio track is no choice.
        Assert.Empty(TrackMenu.Build(new MediaTracks([Audio(1)], [Text(2)]), new TrackMenuState()).Audio);
    }

    [Fact]
    public void TheMenuMarksWhatIsOn()
    {
        var tracks = new MediaTracks([Audio(1), Audio(2)], [Text(3), Pictures(4)]);
        var nothing = TrackMenu.Build(tracks, new TrackMenuState { ActiveAudio = 2 });
        Assert.Equal([false, true], nothing.Audio.Select(i => i.Active));
        Assert.Equal([true, false, false], nothing.Subtitles.Select(i => i.Active));
        Assert.All(nothing.Subtitles, i => Assert.True(i.Enabled));
        Assert.IsType<TrackChoice.SubtitleOff>(nothing.Subtitles[0].Choice);

        var loaded = TrackMenu.Build(tracks, new TrackMenuState { Loaded = 3, LoadedPristine = true });
        Assert.Equal([false, true, false], loaded.Subtitles.Select(i => i.Active));
        Assert.True(loaded.Subtitles[0].Enabled);
        // "Off" would throw the user's edits away.
        Assert.False(TrackMenu.Build(tracks, new TrackMenuState { Loaded = 3 }).Subtitles[0].Enabled);

        // A picture track over edited lines of a text track: the picture is the one shown, and "Off" hides it.
        var picture = TrackMenu.Build(tracks, new TrackMenuState { Loaded = 3, ShownPicture = 4 });
        Assert.Equal([false, false, true], picture.Subtitles.Select(i => i.Active));
        Assert.True(picture.Subtitles[0].Enabled);
    }

    [Fact]
    public void ATrackBeingReadShowsItsProgressAndAnUnknownKindCannotBeChosen()
    {
        using var _ = new LanguageScope(UILanguage.En);
        var tracks = new MediaTracks([], [Text(3), new SubtitleTrackInfo { Index = 9, Codec = "x" }]);
        var menu = TrackMenu.Build(tracks, new TrackMenuState { Reading = 3, ReadingFraction = 0.5 });
        Assert.Equal(("Reading… 50%", false), (menu.Subtitles[1].Hint, menu.Subtitles[1].Enabled));
        Assert.Equal(("Not supported", false), (menu.Subtitles[2].Hint, menu.Subtitles[2].Enabled));
        Assert.False(menu.Subtitles[0].Active);
        Assert.False(TrackMenu.Build(tracks, new TrackMenuState { LinesLocked = true }).Subtitles[1].Enabled);
    }

    [Fact]
    public void TheTrackTurnedOnByItselfIsTheUiLanguagesThenTheDefaultOneThenAPictureTrack()
    {
        static int? Choose(params SubtitleTrackInfo[] subtitles) => AutoTrack.Choose(new MediaTracks([], subtitles), "tr")?.Index;
        Assert.Equal(4, Choose(Text(2, "en", isDefault: true), Text(3, "tr", forced: true), Text(4, "tr")));
        Assert.Equal(3, Choose(Text(2, "en", isDefault: true), Text(3, "tur", forced: true)));
        Assert.Equal(5, Choose(Text(2, "en"), Text(5, "de", isDefault: true)));
        Assert.Null(Choose(Text(2, "en"), Text(5)));
        Assert.Equal(2, Choose(Text(2, "en", isDefault: true), Pictures(3, "tr")));
        Assert.Equal(3, Choose(Text(2, "en"), Pictures(3, "tr")));
        Assert.Equal(4, Choose(Pictures(3, "en"), Pictures(4, "de", isDefault: true)));
    }

    [Fact]
    public void FailuresFollowTheUiLanguage()
    {
        var message = TrackMessages.ReadFailed(" boom ");
        using (new LanguageScope(UILanguage.Tr)) Assert.Equal("Videodaki altyazı okunamadı: boom", message.Text);
        using (new LanguageScope(UILanguage.En))
        {
            Assert.Equal("The subtitles in the video could not be read: boom", message.Text);
            Assert.Equal("The audio track could not be played: Unknown error", TrackMessages.AudioFailed(null).Text);
        }
    }
}
