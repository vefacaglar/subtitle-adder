using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

public class SubtitlePicturesTests
{
    private static SubtitlePicture Picture(double start, double end, string file = "a", double x = 0, double y = 0, double width = 10, double height = 10,
        double canvasWidth = 1920, double canvasHeight = 1080) => new()
        {
            Start = start, End = end, File = file, X = x, Y = y, Width = width, Height = height, CanvasWidth = canvasWidth, CanvasHeight = canvasHeight,
        };

    [Fact]
    public void ShowsWhateverIsOnScreenAtThePosition()
    {
        var timeline = new PictureTimeline();
        Assert.Empty(timeline.At(1));
        timeline.Add([Picture(1, 3, "a"), Picture(1, 3, "b"), Picture(4, 5, "c")]);
        Assert.Empty(timeline.At(0.99));
        Assert.Equal(["a", "b"], timeline.At(1).Select(p => p.File));
        Assert.Same(timeline.At(1), timeline.At(2.9));
        Assert.Empty(timeline.At(3));
        Assert.Equal(["c"], timeline.At(4.5).Select(p => p.File));
        // Seeking back.
        Assert.Equal(["a", "b"], timeline.At(1.5).Select(p => p.File));
    }

    [Fact]
    public void PicturesThatArriveLaterOrOutOfOrderFindTheirPlace()
    {
        var timeline = new PictureTimeline();
        timeline.Add([Picture(10, 100, "long"), Picture(50, 51, "short")]);
        timeline.Add([Picture(20, 21, "late")]);
        Assert.Equal(["long", "late"], timeline.At(20.5).Select(p => p.File));
        Assert.Equal(["long", "short"], timeline.At(50.5).Select(p => p.File));
        Assert.Equal(["long"], timeline.At(99).Select(p => p.File));
    }

    private static Box Place(SubtitlePicture picture, double containerWidth, double containerHeight, double videoWidth, double videoHeight) =>
        Assert.Single(PicturePlacement.Place([picture], containerWidth, containerHeight, videoWidth, videoHeight));

    private static void Same(Box expected, Box actual)
    {
        Assert.Equal(expected.X, actual.X, 6);
        Assert.Equal(expected.Y, actual.Y, 6);
        Assert.Equal(expected.Width, actual.Width, 6);
        Assert.Equal(expected.Height, actual.Height, 6);
    }

    [Fact]
    public void ScalesWithTheVideoAndSkipsTheBlackBars()
    {
        var picture = Picture(0, 1, x: 960, y: 900, width: 96, height: 54);
        Same(new Box(480, 450, 48, 27), Place(picture, 960, 540, 1920, 1080));
        // Bars above and below: the video sits 100 lower.
        Same(new Box(480, 550, 48, 27), Place(picture, 960, 740, 1920, 1080));
        // Bars at the sides.
        Same(new Box(580, 450, 48, 27), Place(picture, 1160, 540, 1920, 1080));
        Assert.Empty(PicturePlacement.Place([picture], 0, 540, 1920, 1080));
    }

    [Fact]
    public void ACanvasLargerThanACroppedVideoReachesIntoTheBars()
    {
        // 1920 × 800 cut out of 1080 lines, shown full screen at 1:1: the caption keeps its size and its place on the disc.
        Same(new Box(600, 960, 720, 60), Place(Picture(0, 1, x: 600, y: 960, width: 720, height: 60), 1920, 1080, 1920, 800));
        // No bars to reach into: moved up to stay visible, not squashed.
        Same(new Box(600, 740, 720, 60), Place(Picture(0, 1, x: 600, y: 960, width: 720, height: 60), 1920, 800, 1920, 800));
    }

    [Fact]
    public void ADiscCanvasIsStretchedWithTheVideo()
    {
        // 720 × 576 with wide pixels, shown as 1024 × 576.
        Same(new Box(512, 288, 142.2222222222, 100), Place(Picture(0, 1, x: 360, y: 288, width: 100, height: 100, canvasWidth: 720, canvasHeight: 576), 1024, 576, 1024, 576));
        // A 720 × 432 rip of a 720 × 576 frame: the video's own scale, the caption below the picture.
        Same(new Box(0, 504, 720, 72), Place(Picture(0, 1, y: 504, width: 720, height: 72, canvasWidth: 720, canvasHeight: 576), 720, 576, 720, 432));
    }

    [Fact]
    public void AnEventLargerThanThePlayerShrinksAsAWhole()
    {
        var sign = Picture(0, 1, "sign", y: 0, width: 1920, height: 100);
        var caption = Picture(0, 1, "caption", y: 980, width: 1920, height: 100);
        var boxes = PicturePlacement.Place([sign, caption], 1920, 540, 1920, 540);
        Assert.Equal(0, boxes[0].Y, 6);
        Assert.Equal(540, boxes[1].Y + boxes[1].Height, 6);
        Assert.Equal(960, boxes[0].Width, 6);
        Assert.Equal(480, boxes[0].X, 6);
    }
}
