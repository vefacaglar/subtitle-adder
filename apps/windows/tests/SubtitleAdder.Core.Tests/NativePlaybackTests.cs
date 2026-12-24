using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

public class NativePlaybackTests
{
    [Theory]
    [InlineData("a.mkv", true, true, PlaybackGap.None)]
    [InlineData("a.mkv", false, true, PlaybackGap.Picture)]
    [InlineData("a.mkv", false, false, PlaybackGap.Picture)]
    [InlineData("a.mkv", true, false, PlaybackGap.Sound)]
    [InlineData("a.mkv", true, null, PlaybackGap.None)]      // a silent film
    [InlineData("a.mp4", null, true, PlaybackGap.None)]      // sound in an MP4
    [InlineData("a.OGM", null, true, PlaybackGap.Picture)]   // only its sound was understood
    [InlineData("a.mp3", null, true, PlaybackGap.None)]
    [InlineData("a.mka", false, true, PlaybackGap.None)]     // a cover picture nobody can decode
    [InlineData("a.mka", null, false, PlaybackGap.Sound)]
    public void ACopyIsNeededWhenAPartDoesNotPlay(string path, bool? video, bool? audio, PlaybackGap expected) =>
        Assert.Equal(expected, NativePlayback.Gap(path, video, audio));

    [Fact]
    public void RealMediaIsNeverTriedNatively()
    {
        Assert.True(NativePlayback.IsMistakenForAnother(@"C:\v\film.RMVB"));
        Assert.False(NativePlayback.IsMistakenForAnother(@"C:\v\film.mkv"));
    }
}
