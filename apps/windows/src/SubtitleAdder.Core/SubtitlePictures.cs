using SubtitleAdder.EngineKit;

namespace SubtitleAdder.Core;

/// <summary>A rectangle in device-independent pixels (Core has no UI types).</summary>
public readonly record struct Box(double X, double Y, double Width, double Height);

/// <summary>
/// The pictures of a picture subtitle track in the order they start, and which of them are on screen at a time.
/// Pictures arrive while the track is read, so the list grows during playback.
/// </summary>
public sealed class PictureTimeline
{
    private readonly List<SubtitlePicture> _pictures = [];
    private double _longest;
    private IReadOnlyList<SubtitlePicture> _shown = [];

    public int Count => _pictures.Count;

    public void Add(IEnumerable<SubtitlePicture> pictures)
    {
        foreach (var picture in pictures)
        {
            _longest = Math.Max(_longest, picture.End - picture.Start);
            // The engine sends them in start order; anything late still finds its place.
            var at = _pictures.Count;
            while (at > 0 && _pictures[at - 1].Start > picture.Start) at--;
            _pictures.Insert(at, picture);
        }
    }

    /// <summary>
    /// Everything on screen at <paramref name="seconds"/> (one event can have several pictures). Returns the same list
    /// instance until the set changes, so a view can compare by reference.
    /// </summary>
    public IReadOnlyList<SubtitlePicture> At(double seconds)
    {
        int low = 0, high = _pictures.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_pictures[middle].Start <= seconds) low = middle + 1;
            else high = middle;
        }
        var found = new List<SubtitlePicture>();
        for (var i = low - 1; i >= 0 && _pictures[i].Start >= seconds - _longest; i--)
        {
            if (seconds < _pictures[i].End) found.Add(_pictures[i]);
        }
        found.Reverse();
        if (!found.SequenceEqual(_shown)) _shown = found;
        return _shown;
    }
}

/// <summary>
/// Where subtitle pictures go over the video. The subtitle's canvas is laid over the shown video rectangle:
/// <list type="bullet">
/// <item><description>stretched with it when it is the picture's own raster: the video's size, or a DVD/DVB raster (at most
/// 720 wide, 480 or 576 high), whose pixels are not square;</description></item>
/// <item><description>otherwise in its own shape, just large enough to cover the video and centred on it. On a video cropped to
/// 1920 × 800 the 1920 × 1080 canvas of a Blu-ray then reaches into the black bars, where the disc put the lines.</description></item>
/// </list>
/// An event that would leave the player area is moved (and, when larger, shrunk) into it as a whole.
/// </summary>
public static class PicturePlacement
{
    /// <summary>The rectangle a video of this shape takes in its container (centred, aspect-fit).</summary>
    public static Box FitVideo(double containerWidth, double containerHeight, double videoWidth, double videoHeight)
    {
        var aspect = videoWidth > 0 && videoHeight > 0 ? videoWidth / videoHeight : 16.0 / 9.0;
        var width = Math.Min(containerWidth, containerHeight * aspect);
        var height = width / aspect;
        return new Box((containerWidth - width) / 2, (containerHeight - height) / 2, width, height);
    }

    /// <summary>The place of every picture of <paramref name="shown"/>, in the container's coordinates and in the same order.</summary>
    public static IReadOnlyList<Box> Place(
        IReadOnlyList<SubtitlePicture> shown, double containerWidth, double containerHeight, double videoWidth, double videoHeight)
    {
        if (shown.Count == 0 || containerWidth <= 0 || containerHeight <= 0) return [];
        var video = FitVideo(containerWidth, containerHeight, videoWidth, videoHeight);
        var boxes = shown.Select(picture => OnVideo(picture, video, videoWidth, videoHeight)).ToList();

        var left = boxes.Min(b => b.X);
        var top = boxes.Min(b => b.Y);
        var width = boxes.Max(b => b.X + b.Width) - left;
        var height = boxes.Max(b => b.Y + b.Height) - top;
        if (width <= 0 || height <= 0) return boxes;
        var scale = Math.Min(1, Math.Min(containerWidth / width, containerHeight / height));
        var newLeft = Math.Clamp(left + width * (1 - scale) / 2, 0, containerWidth - width * scale);
        var newTop = Math.Clamp(top + height * (1 - scale) / 2, 0, containerHeight - height * scale);
        return [.. boxes.Select(b => new Box(
            newLeft + (b.X - left) * scale, newTop + (b.Y - top) * scale, b.Width * scale, b.Height * scale))];
    }

    private static Box OnVideo(SubtitlePicture picture, Box video, double videoWidth, double videoHeight)
    {
        var canvasWidth = Math.Max(1, picture.CanvasWidth);
        var canvasHeight = Math.Max(1, picture.CanvasHeight);
        var scaleX = video.Width / canvasWidth;
        var scaleY = video.Height / canvasHeight;
        var discRaster = canvasWidth <= 720 && canvasHeight is 480 or 576;
        var ownRaster = discRaster || (canvasWidth == videoWidth && canvasHeight == videoHeight);
        // A landscape canvas is never the raster of a video shown upright.
        if (!ownRaster || (canvasWidth > canvasHeight && videoHeight > videoWidth))
        {
            scaleX = scaleY = Math.Max(scaleX, scaleY);
        }
        else if (discRaster && videoWidth == canvasWidth && videoHeight > 0 && videoHeight < canvasHeight)
        {
            // The same raster with its black bars cut off (a 720 × 432 rip of a 720 × 576 frame): the video's own scale.
            scaleY = video.Height / videoHeight;
        }
        return new Box(
            video.X + (video.Width - canvasWidth * scaleX) / 2 + picture.X * scaleX,
            video.Y + (video.Height - canvasHeight * scaleY) / 2 + picture.Y * scaleY,
            picture.Width * scaleX,
            picture.Height * scaleY);
    }
}
