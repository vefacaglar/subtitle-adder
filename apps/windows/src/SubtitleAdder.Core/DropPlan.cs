namespace SubtitleAdder.Core;

/// <summary>
/// What a drop on the main window does: several videos (or any video on the playlist tab) go to the playlist;
/// otherwise the video and the first subtitle file open in the player.
/// </summary>
public sealed record DropPlan(IReadOnlyList<string> PlaylistVideos, string? Video, string? Subtitle)
{
    /// <summary>Something opens in the player, so the player has to be visible.</summary>
    public bool OpensInPlayer => Video is not null || Subtitle is not null;

    public static DropPlan For(IEnumerable<string> files, bool playlistTabActive)
    {
        var all = files.ToList();
        var videos = all.Where(f => !SubtitleParser.IsSubtitleFile(f)).ToList();
        return videos.Count > 1 || (playlistTabActive && videos.Count > 0)
            ? new DropPlan(videos, null, null)
            : new DropPlan([], videos.FirstOrDefault(), all.FirstOrDefault(SubtitleParser.IsSubtitleFile));
    }
}
