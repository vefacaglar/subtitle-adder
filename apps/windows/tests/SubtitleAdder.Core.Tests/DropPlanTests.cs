using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

public class DropPlanTests
{
    [Fact]
    public void OneVideoOpensInThePlayer()
    {
        var plan = DropPlan.For([@"C:\v\a.mp4"], playlistTabActive: false);
        Assert.Equal(@"C:\v\a.mp4", plan.Video);
        Assert.Null(plan.Subtitle);
        Assert.Empty(plan.PlaylistVideos);
        Assert.True(plan.OpensInPlayer);
    }

    [Fact]
    public void AVideoWithItsSubtitleAndASubtitleAloneOpenInThePlayer()
    {
        var both = DropPlan.For([@"C:\v\a.srt", @"C:\v\a.mp4", @"C:\v\b.vtt"], playlistTabActive: false);
        Assert.Equal((@"C:\v\a.mp4", @"C:\v\a.srt", true), (both.Video, both.Subtitle, both.OpensInPlayer));

        // On the playlist tab too: a subtitle is never a playlist entry.
        var subtitle = DropPlan.For([@"C:\v\a.srt"], playlistTabActive: true);
        Assert.Equal((null, @"C:\v\a.srt", true), (subtitle.Video, subtitle.Subtitle, subtitle.OpensInPlayer));
    }

    [Theory]
    [InlineData(false, new[] { @"C:\v\a.mp4", @"C:\v\b.mkv", @"C:\v\a.srt" }, new[] { @"C:\v\a.mp4", @"C:\v\b.mkv" })]
    [InlineData(true, new[] { @"C:\v\a.mp4" }, new[] { @"C:\v\a.mp4" })]
    public void SeveralVideosOrAnyOnThePlaylistTabGoToThePlaylist(bool playlistTab, string[] dropped, string[] expected)
    {
        var plan = DropPlan.For(dropped, playlistTab);
        Assert.Equal(expected, plan.PlaylistVideos);
        Assert.False(plan.OpensInPlayer);
    }

    [Fact]
    public void AnEmptyDropDoesNothing()
    {
        var plan = DropPlan.For([], playlistTabActive: false);
        Assert.False(plan.OpensInPlayer);
        Assert.Empty(plan.PlaylistVideos);
    }
}
