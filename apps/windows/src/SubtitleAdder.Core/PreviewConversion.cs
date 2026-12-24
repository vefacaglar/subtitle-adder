using SubtitleAdder.EngineKit;

namespace SubtitleAdder.Core;

/// <summary>
/// A private folder below the app's temp folder. <see cref="Dispose"/> deletes it in the background and tries again for a
/// while when a file in it is still open (the player lets go of a file a moment later); whatever is left is removed with the
/// whole temp folder at the next launch or exit.
/// </summary>
public sealed class ScratchFolder : IDisposable
{
    private int _disposed;

    private ScratchFolder(string path) => FullPath = path;

    public string FullPath { get; }

    /// <summary>Completes when the folder is gone or was given up on (tests).</summary>
    internal Task Deletion { get; private set; } = Task.CompletedTask;

    /// <summary>Creates <c>%TEMP%\SubtitleAdder\&lt;prefix&gt;-&lt;random&gt;</c>.</summary>
    public static ScratchFolder Create(string prefix, string? root = null)
    {
        var path = Path.Combine(root ?? Path.Combine(Path.GetTempPath(), "SubtitleAdder"), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return new ScratchFolder(path);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Deletion = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    Directory.Delete(FullPath, recursive: true);
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                }
            }
        });
    }
}

/// <summary>
/// The MP4 copy a video plays from when Media Foundation can't play the file itself. The engine makes it in a scratch
/// folder; the opened video stays the source of everything else (subtitles, history, export). Call on the UI thread; the
/// events are raised there.
/// </summary>
public sealed class PreviewConversion(Func<IEngineClient?> engine, IUiDispatcher ui, string? scratchRoot = null) : IDisposable
{
    private CancellationTokenSource? _cancellation;
    private ScratchFolder? _folder;
    private bool _refused;

    /// <summary>The opened video, when it is one a copy can be made of.</summary>
    public string? Source { get; private set; }

    /// <summary>The engine is making a copy right now.</summary>
    public bool IsPreparing => _cancellation is not null;

    /// <summary>The finished copy that plays instead of <see cref="Source"/>; it stays usable while the next one is made.</summary>
    public string? PreviewPath { get; private set; }

    /// <summary>The audio stream the current (or coming) copy was asked for with; <c>null</c>: the engine's choice.</summary>
    public int? AudioTrack { get; private set; }

    /// <summary>
    /// Whether a copy may be made because the file does not play: once per opened video, not after a cancel, and not without
    /// an engine (then the player's own reason says more).
    /// </summary>
    public bool CanStart => Source is not null && !_refused && !IsPreparing && PreviewPath is null && engine() is not null;

    /// <summary><see cref="IsPreparing"/> changed.</summary>
    public event Action? Changed;

    /// <summary>The copy is ready to play (its path).</summary>
    public event Action<string>? Ready;

    /// <summary>No copy could be made (the engine's message).</summary>
    public event Action<string>? Failed;

    /// <summary>The running conversion (tests).</summary>
    internal Task Current { get; private set; } = Task.CompletedTask;

    /// <summary>Another video (or none) was opened: drops the old copy and anything still being made.</summary>
    public void Reset(string? source)
    {
        Stop();
        _folder?.Dispose();
        _folder = null;
        PreviewPath = null;
        AudioTrack = null;
        _refused = false;
        Source = MediaFileTypes.IsMedia(source) ? source : null;
    }

    /// <summary>
    /// Starts making a copy, instead of one still being made. A finished copy is kept until the new one is ready.
    /// </summary>
    public void Start(int? audioTrack)
    {
        if (Source is not { } source) return;
        if (engine() is not { } client)
        {
            _refused = true;
            Failed?.Invoke(EngineException.NotFound().Message);
            return;
        }
        Stop(notify: false);
        AudioTrack = audioTrack;
        var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        Changed?.Invoke();
        Current = RunAsync(client, source, audioTrack, cancellation);
    }

    /// <summary>The user does not want to wait: nothing is converted for this video again unless they ask for it.</summary>
    public void Cancel()
    {
        if (!IsPreparing) return;
        _refused = true;
        Stop();
    }

    private void Stop(bool notify = true)
    {
        if (_cancellation is not { } cancellation) return;
        _cancellation = null;
        cancellation.Cancel();
        if (notify) Changed?.Invoke();
    }

    private async Task RunAsync(IEngineClient client, string source, int? audioTrack, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        ScratchFolder? folder = null;
        string? path = null;
        string? failure = null;
        try
        {
            folder = ScratchFolder.Create("preview", scratchRoot);
            path = Path.Combine(folder.FullPath, "preview.mp4");
            await client.MakePreviewAsync(source, path, audioTrack, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            failure = error.Message;
        }
        await ui.InvokeAsync(() =>
        {
            // Cancelled, or replaced by a newer conversion or another video meanwhile.
            if (_cancellation != cancellation)
            {
                folder?.Dispose();
                return;
            }
            _cancellation = null;
            if (failure is null)
            {
                // The player still has the old copy open; the folder's deletion waits for that.
                _folder?.Dispose();
                _folder = folder;
                PreviewPath = path;
                Changed?.Invoke();
                Ready?.Invoke(path!);
            }
            else
            {
                folder?.Dispose();
                _refused = true;
                Changed?.Invoke();
                Failed?.Invoke(failure);
            }
        }).ConfigureAwait(false);
        cancellation.Dispose();
    }

    public void Dispose() => Reset(null);
}
