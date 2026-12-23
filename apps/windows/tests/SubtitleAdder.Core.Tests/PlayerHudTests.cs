using SubtitleAdder.Core;

namespace SubtitleAdder.Core.Tests;

public class PlayerHudTests
{
    [Fact]
    public void ControlsHideWhenIdleOnlyWhilePlaying()
    {
        var hud = new PlayerHud();
        Assert.True(hud.ShowsPanels && !hud.ShowsTransport);
        hud.IsPlaying = true;
        Assert.False(hud.ShowsPanels);
        Assert.True(hud.PointerMoved(5, 5));
        Assert.True(hud.ShowsTransport && hud.ShowsPanels && hud.WantsIdleTimer);
        hud.Idle();
        Assert.False(hud.ShowsTransport || hud.ShowsPanels);
        hud.PointerMoved(6, 5);
        Assert.True(hud.ShowsTransport);
        hud.IsPlaying = false;
        hud.Idle();
        Assert.True(hud.ShowsTransport && hud.ShowsPanels);
        hud.PointerExited();
        Assert.False(hud.ShowsTransport || hud.WantsIdleTimer);
    }

    [Fact]
    public void ThePointerHidesWithTheControlsInFullScreenOnly()
    {
        var hud = new PlayerHud { IsPlaying = true };
        hud.PointerMoved(5, 5);
        hud.Idle();
        Assert.False(hud.HidesPointer);
        hud.IsFullScreen = true;
        Assert.True(hud.HidesPointer);
        Assert.True(hud.PointerMoved(6, 5));
        Assert.False(hud.HidesPointer);
        hud.Idle();
        Assert.True(hud.HidesPointer);
        // Away from the player it never hides, however long it rests.
        hud.PointerExited();
        hud.Idle();
        Assert.False(hud.HidesPointer);
        hud.PointerMoved(5, 5);
        hud.Idle();
        hud.IsPlaying = false;
        Assert.False(hud.HidesPointer);
    }

    [Fact]
    public void AMovementReportedWithoutMovingDoesNotBringTheControlsBack()
    {
        var hud = new PlayerHud { IsPlaying = true, IsFullScreen = true };
        hud.PointerMoved(5, 5);
        hud.Idle();
        Assert.False(hud.PointerMoved(5, 5));
        Assert.True(hud.HidesPointer);
        hud.PointerExited();
        Assert.True(hud.PointerMoved(5, 5));
        Assert.True(hud.ShowsTransport);
    }

    [Fact]
    public void PanelsMenusAndDraggingKeepEverythingVisible()
    {
        var hud = new PlayerHud { IsPlaying = true, IsFullScreen = true };
        hud.PointerMoved(5, 5);
        hud.PanelEntered();
        hud.Idle();
        Assert.True(hud.ShowsTransport && !hud.WantsIdleTimer && !hud.HidesPointer);
        hud.PanelExited();
        hud.IsInteracting = true;
        hud.Idle();
        Assert.True(hud.ShowsTransport && !hud.HidesPointer);
        hud.IsInteracting = false;
        hud.Idle();
        Assert.True(hud.HidesPointer);
        hud.KeyPressed();
        Assert.True(hud.ShowsTransport && !hud.HidesPointer);
    }
}
