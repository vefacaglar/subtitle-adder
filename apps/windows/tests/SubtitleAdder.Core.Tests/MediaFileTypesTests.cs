using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

public class MediaFileTypesTests
{
    [Fact]
    public void AcceptsTheSame103TypesAsTheMacApp()
    {
        Assert.Equal(103, MediaFileTypes.All.Count);
        Assert.Equal(103, MediaFileTypes.All.Distinct().Count());
        Assert.All(MediaFileTypes.All, e => Assert.Matches(@"^\.[a-z0-9-]+$", e));
        var swift = File.ReadAllText(Path.Combine(RepoRoot(), "apps", "macos", "Sources", "EngineKit", "MediaFileTypes.swift"));
        var listed = System.Text.RegularExpressions.Regex.Matches(swift[..swift.IndexOf("mediaExtensions =", StringComparison.Ordinal)], "\"([a-z0-9-]+)\"")
            .Select(m => "." + m.Groups[1].Value);
        Assert.Equal(listed, MediaFileTypes.All);
    }

    [Fact]
    public void EveryPlaceUsesTheOneList()
    {
        Assert.Equal(MediaFileTypes.All, MediaLibraryIndex.SupportedExtensions);
        Assert.Equal([".mp4", ".mkv", ".mov", ".m4v", ".avi"], SubtitleParser.CompanionVideoExtensions.Take(5));
        Assert.Equal(MediaFileTypes.All.Order(), SubtitleParser.CompanionVideoExtensions.Order());
        Assert.True(MediaLibraryIndex.IsMediaFile(@"C:\v\FILM.VOB"));
        Assert.True(MediaLibraryIndex.IsAudioFile(@"C:\v\a.mka"));
        Assert.False(MediaLibraryIndex.IsAudioFile(@"C:\v\a.vob"));
        Assert.False(MediaLibraryIndex.IsMediaFile(@"C:\v\a.srt"));
        Assert.False(MediaLibraryIndex.IsMediaFile(@"C:\v\noextension"));
    }

    [Fact]
    public void OnlyTheCommonTypesAreRegisteredAsTheAppsOwn()
    {
        Assert.Equal(22, MediaFileTypes.Associated.Count);
        Assert.Equal(81, MediaFileTypes.OpenWithOnly.Count);
        Assert.Empty(MediaFileTypes.Associated.Intersect(MediaFileTypes.OpenWithOnly));
        Assert.Contains(".mkv", MediaFileTypes.Associated);
        Assert.Contains(".vob", MediaFileTypes.OpenWithOnly);
        Assert.Contains(".dts", MediaFileTypes.OpenWithOnly);
    }

    [Theory]
    [InlineData("a.mkv", "video/x-matroska")]
    [InlineData("a.MK3D", "video/x-matroska")]
    [InlineData("a.vob", "video/mpeg")]
    [InlineData("a.m2t", "video/mp2t")]
    [InlineData("a.mka", "audio/x-matroska")]
    [InlineData("a.oga", "audio/ogg")]
    [InlineData("a.xyz", "video/mp4")]
    [InlineData(null, "video/mp4")]
    public void MimeTypeFollowsTheExtension(string? path, string expected) =>
        Assert.Equal(expected, BufferedVideoStream.GetMimeType(path));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "apps", "macos"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
