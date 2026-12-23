namespace SubtitleAdder.Core;

/// <summary>
/// What of the player's floating controls (and, in full screen, the mouse pointer) is visible. The view reports pointer
/// movement and restarts an idle timer whenever <see cref="WantsIdleTimer"/> holds after a change; when it fires, it calls
/// <see cref="Idle"/>.
/// </summary>
public sealed class PlayerHud
{
    private bool _overPlayer;
    private bool _idle;
    private (double X, double Y)? _lastPointer;

    public bool IsPlaying { get; set; }
    public bool IsFullScreen { get; set; }

    /// <summary>The pointer is over a panel of the controls: they stay.</summary>
    public bool OverPanel { get; private set; }

    /// <summary>A slider is being dragged or a menu of the controls is open: they stay.</summary>
    public bool IsInteracting { get; set; }

    /// <summary>The transport controls.</summary>
    public bool ShowsTransport => (_overPlayer && !_idle) || IsInteracting || OverPanel;

    /// <summary>The panels at the top; also while paused.</summary>
    public bool ShowsPanels => ShowsTransport || !IsPlaying;

    /// <summary>
    /// Full screen only: the pointer goes away with the controls while the video plays and comes back with them on the next
    /// movement, on a pause and over a panel. Never in a window.
    /// </summary>
    public bool HidesPointer => IsFullScreen && IsPlaying && _overPlayer && _idle && !IsInteracting && !OverPanel;

    /// <summary>The controls are visible only because the pointer moved a moment ago.</summary>
    public bool WantsIdleTimer => _overPlayer && !IsInteracting && !OverPanel;

    /// <summary>
    /// The pointer moved over the player. <c>false</c> when it did not really move: a layout change under a resting pointer
    /// (the controls fading out) is reported as a movement too, and must not bring them back.
    /// </summary>
    public bool PointerMoved(double x, double y)
    {
        if (_overPlayer && _lastPointer == (x, y)) return false;
        _lastPointer = (x, y);
        Reveal();
        return true;
    }

    public void PointerExited()
    {
        _overPlayer = false;
        _idle = false;
        _lastPointer = null;
    }

    public void PanelEntered()
    {
        OverPanel = true;
        _idle = false;
    }

    public void PanelExited() => OverPanel = false;

    /// <summary>Shows the controls again, e.g. after a key press (only the pointer over the player keeps them visible).</summary>
    public void KeyPressed() => _idle = false;

    /// <summary>The idle delay passed. Paused playback keeps everything visible.</summary>
    public void Idle()
    {
        if (IsPlaying && WantsIdleTimer) _idle = true;
    }

    private void Reveal()
    {
        _overPlayer = true;
        _idle = false;
    }
}
