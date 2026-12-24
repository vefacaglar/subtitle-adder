using System.IO;
using Microsoft.UI.Dispatching;
using SubtitleAdder.Core;
using SubtitleAdder.EngineKit;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using static SubtitleAdder.Core.Strings;

namespace SubtitleAdder;

/// <summary>
/// Preview player (port of PlayerModel): wraps <see cref="MediaPlayer"/>, tracks the ~10 Hz playback time and the
/// line currently playing. MediaPlayer events arrive on worker threads; everything here is marshalled to the UI thread.
/// Uses <see cref="BufferedVideoStream"/> (chunked 8 MB sequential read-ahead RAM cache) so mechanical HDDs are not
/// thrashed by continuous small random reads and video switching/seeking responds instantaneously.
/// A file Media Foundation can't play (or only without its picture or sound) plays from a copy the engine makes
/// (<see cref="PreviewConversion"/>); to everyone else the opened file stays the one that plays.
/// </summary>
public sealed class PlayerController : IDisposable
{
    private readonly DispatcherQueue _queue;
    private readonly DispatcherQueueTimer _timer;
    private readonly SemaphoreSlim _sourceGate = new(1, 1);
    private readonly PlayerSessionGate _sessionGate = new();
    private IReadOnlyList<Sentence> _sentences = [];
    private readonly PreviewConversion _conversion;
    private MediaSource? _source;                   // disposed when replaced so the old file is not kept open
    private MediaPlaybackItem? _item;               // what the player plays of it: gives access to its tracks
    private IRandomAccessStream? _randomAccessStream;
    private BufferedVideoStream? _bufferedStream;   // 8 MB chunked RAM read-ahead cache
    private volatile bool _mediaReady;
    private volatile bool _disposed;
    private readonly PlaybackTimeline _timeline = new();
    private string? _currentPath;
    private double? _seekWhenReady;
    private bool _autoPlayWhenReady;
    private bool _playsCopy;                        // the current source is the engine's copy of _currentPath
    private bool _heldForCopy;                      // the file is open, but waits because it has no picture
    private string? _failure;                       // why the file itself does not play, while a copy is made
    private AudioChoice? _wantedAudio;
    private AudioChoice? _playingAudio;             // the choice that is really in effect

    /// <param name="queue">The UI thread's queue; the controller must be created on that thread.</param>
    /// <param name="engine">The engine that makes copies of files Media Foundation can't play.</param>
    public PlayerController(DispatcherQueue queue, Func<IEngineClient?> engine)
    {
        _queue = queue;
        _conversion = new PreviewConversion(engine, new SynchronizationContextDispatcher());
        _conversion.Changed += () => PreparingChanged?.Invoke();
        _conversion.Ready += OnCopyReady;
        _conversion.Failed += OnCopyFailed;
        Player.AutoPlay = false;
        Player.MediaOpened += (_, _) =>
        {
            var eventToken = _sessionGate.CaptureEventToken();
            _queue.TryEnqueue(() =>
            {
                var isSourceOpened = _source?.State == MediaSourceState.Opened || _sessionGate.HasActiveSourceOpened;
                if (_disposed || !_sessionGate.ShouldAcceptMediaOpened(eventToken, Player.Source, isSourceOpened))
                {
                    return;
                }
                OnOpened();
            });
        };
        Player.MediaFailed += (sender, e) =>
        {
            var eventToken = _sessionGate.CaptureEventToken();
            var err = e.Error;
            var errMsg = e.ErrorMessage;
            var extErr = e.ExtendedErrorCode;
            _queue.TryEnqueue(() =>
            {
                var isSourceFailed = _source?.State == MediaSourceState.Failed || _sessionGate.HasActiveSourceFailed;
                if (_disposed || _currentPath is null || !_sessionGate.ShouldAcceptMediaFailed(eventToken, Player.Source, isSourceFailed))
                {
                    return;
                }
                var wasPlaying = HasMedia ? IsPlaying : _autoPlayWhenReady;
                var position = _seekWhenReady ?? CurrentTime;
                _mediaReady = false;
                IsPlaying = false;
                Ticked?.Invoke();
                if (err == MediaPlayerError.Aborted) return;
                var details = !string.IsNullOrWhiteSpace(errMsg)
                    ? errMsg.Trim()
                    : extErr is { } ex && !string.IsNullOrWhiteSpace(ex.Message)
                        ? $"{err}: {ex.Message.Trim()} (0x{ex.HResult:X8})"
                        : $"{err} (0x{extErr?.HResult ?? 0:X8})";
                // The plaintext log never names the video (no path, no file name): that would be a viewing record.
                DiagnosticLog.Write("Player", $"MediaFailed gen={eventToken.Generation}: {details}");
                if (!_playsCopy && err != MediaPlayerError.NetworkError && _conversion.CanStart)
                {
                    _failure = details;
                    _seekWhenReady = position > 0 ? position : null;
                    _autoPlayWhenReady = IsPlaying = wasPlaying;
                    _conversion.Start(_wantedAudio?.Index);
                    Ticked?.Invoke();
                    return;
                }
                Failed?.Invoke(details);
            });
        };
        Player.PlaybackSession.NaturalVideoSizeChanged += (_, _) =>
        {
            var eventToken = _sessionGate.CaptureEventToken();
            _queue.TryEnqueue(() =>
            {
                if (_disposed || !_sessionGate.ShouldAcceptEvent(eventToken, Player.Source))
                {
                    return;
                }
                UpdateVideoSize();
            });
        };
        _timer = queue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(100);
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    public MediaPlayer Player { get; } = new();

    public double CurrentTime => _timeline.Position;
    public double Duration => _timeline.Duration;
    public double BufferedRatio =>
        !_disposed && _bufferedStream is { } stream && Duration > 0
            ? stream.GetBufferedRatio(CurrentTime / Duration)
            : 0.0;
    public bool IsPlaying { get; private set; }
    public bool IsMuted => !_disposed && Player.IsMuted;
    public double Volume => _disposed ? 1.0 : Player.Volume;
    public bool HasMedia => !_disposed && _mediaReady;

    /// <summary>Natural video size; 16:9 until the real size is known.</summary>
    public (double Width, double Height) VideoSize { get; private set; } = (16, 9);

    /// <summary>Stable identity of the line currently playing; changes only when it changes.</summary>
    public Guid? ActiveId { get; private set; }

    public event Action? ActiveChanged;
    public event Action? VideoSizeChanged;
    public event Action? Ticked;
    public event Action<string>? Failed;
    public event Action? PlayEmptyRequested;

    /// <summary>The engine is making a copy to play (<see cref="CancelPreparing"/> stops it).</summary>
    public bool IsPreparing => _conversion.IsPreparing;
    public event Action? PreparingChanged;

    /// <summary>The audio track that plays without a choice: its position, and the length of the list it is a position in
    /// (<c>null</c>: the file's own).</summary>
    public event Action<int, int?>? PlayingAudioChanged;

    /// <summary>The wanted audio track can't be played; the first argument is the choice still in effect, the second why
    /// (<c>null</c>: the user did not want to wait).</summary>
    public event Action<AudioChoice?, string?>? AudioRejected;

    /// <summary>Opens a file (or none), with the audio track the user chose for it earlier, if any.</summary>
    public void Load(string? path, bool autoPlay = false, AudioChoice? audio = null)
    {
        _conversion.Reset(path);
        _currentPath = path;
        _wantedAudio = audio;
        _playingAudio = null;
        _heldForCopy = false;
        _failure = null;
        // Don't use the old video's aspect ratio until the new size arrives.
        VideoSize = (16, 9);
        VideoSizeChanged?.Invoke();
        if (path is not null && NativePlayback.IsMistakenForAnother(path) && _conversion.CanStart)
        {
            Open(null, isCopy: false, autoPlay: false, position: 0);
            _autoPlayWhenReady = IsPlaying = autoPlay;
            _conversion.Start(audio?.Index);
            return;
        }
        Open(path, isCopy: false, autoPlay, position: 0);
    }

    /// <summary>Makes <paramref name="path"/> (the opened file, its copy, or nothing) what the player plays.</summary>
    private void Open(string? path, bool isCopy, bool autoPlay, double position)
    {
        var generation = _sessionGate.BeginLoad();
        _playsCopy = isCopy;
        _heldForCopy = false;
        _mediaReady = false;
        _timeline.Reset();
        _seekWhenReady = position > 0 ? _timeline.Seek(position, DateTimeOffset.UtcNow) : null;
        _autoPlayWhenReady = path is not null && autoPlay;
        IsPlaying = _autoPlayWhenReady;
        Ticked?.Invoke();
        UpdateActive();

        // Run Media Foundation source swap and RAM read-ahead stream creation off the UI thread
        // so switching videos in the left sidebar responds instantaneously.
        _ = Task.Run(() => SwitchSourceAsync(path, isCopy, generation));
    }

    /// <summary>Media Foundation opened the source: starts it, unless a part of the file does not play and a copy is needed.</summary>
    private void OnOpened()
    {
        var gap = _playsCopy || !_conversion.CanStart
            ? PlaybackGap.None
            : NativePlayback.Gap(_currentPath!, Decodes(_item?.VideoTracks), Decodes(_item?.AudioTracks));
        if (gap == PlaybackGap.Picture)
        {
            DiagnosticLog.Write("Player", "No decoder for the picture: playing a copy");
            _heldForCopy = true;
            Player.Pause();
            UpdateVideoSize();
            _conversion.Start(_wantedAudio?.Index);
            return;
        }
        Begin();
        // Without its sound the video is still worth watching while the copy is made.
        if (gap == PlaybackGap.Sound && _wantedAudio is null) _conversion.Start(null);
        else ApplyAudio();
    }

    /// <summary>The opened source goes: to the position and into the state asked for while it was not ready.</summary>
    private void Begin()
    {
        _heldForCopy = false;
        _mediaReady = true;
        UpdateVideoSize();
        if (_seekWhenReady is { } target)
        {
            _seekWhenReady = null;
            Seek(target);
        }
        if (_autoPlayWhenReady)
        {
            _autoPlayWhenReady = false;
            Player.Play();
            IsPlaying = true;
        }
        Tick();
    }

    /// <summary>Whether the selected track of a list has a decoder; <c>null</c> without one.</summary>
    private static bool? Decodes(MediaPlaybackVideoTrackList? tracks) =>
        tracks is { Count: > 0 } && tracks.SelectedIndex >= 0 ? HasDecoder(tracks[tracks.SelectedIndex].SupportInfo.DecoderStatus) : null;

    private static bool? Decodes(MediaPlaybackAudioTrackList? tracks) =>
        tracks is { Count: > 0 } && tracks.SelectedIndex >= 0 ? HasDecoder(tracks[tracks.SelectedIndex].SupportInfo.DecoderStatus) : null;

    private static bool HasDecoder(MediaDecoderStatus status) => status is MediaDecoderStatus.FullySupported or MediaDecoderStatus.Degraded;

    // MARK: - Audio tracks

    /// <summary>Plays another audio track of the file. The answer is <see cref="AudioRejected"/> when that is not possible.</summary>
    public void SelectAudio(AudioChoice? choice)
    {
        if (_disposed || _wantedAudio == choice) return;
        _wantedAudio = choice;
        // Applied when the source opens.
        if (_currentPath is null || (!HasMedia && !IsPreparing)) return;
        ApplyAudio();
    }

    private void ApplyAudio()
    {
        // A copy made without a choice has the file's first audio track.
        if (HasMedia && _playsCopy && (_wantedAudio?.Position ?? 0) == (_playingAudio?.Position ?? 0))
        {
            // It was just opened, or the user went back to the track it has.
            _conversion.Cancel();
            _playingAudio = _wantedAudio;
            if (_wantedAudio is null) PlayingAudioChanged?.Invoke(0, null);
            return;
        }
        // The copy has one audio track only, and what the player can't decode it can't switch to.
        if (!SelectInFile()) _conversion.Start(_wantedAudio?.Index);
    }

    /// <summary>Switches the opened file itself to the wanted audio track, or reports the one it plays without a choice.</summary>
    private bool SelectInFile()
    {
        if (!HasMedia || _playsCopy || _item?.AudioTracks is not { } tracks) return false;
        if (_wantedAudio is not { } choice)
        {
            if (tracks.Count > 0) PlayingAudioChanged?.Invoke(tracks.SelectedIndex, tracks.Count);
            return true;
        }
        if (tracks.Count != choice.Count || !HasDecoder(tracks[choice.Position].SupportInfo.DecoderStatus)) return false;
        _conversion.Cancel();
        tracks.SelectedIndex = choice.Position;
        _playingAudio = choice;
        return true;
    }

    // MARK: - The engine's copy

    /// <summary>The user does not want to wait for the copy: the file plays as far as it can.</summary>
    public void CancelPreparing()
    {
        if (!IsPreparing) return;
        _conversion.Cancel();
        LeavePreparing(null);
    }

    private void OnCopyReady(string path)
    {
        if (_disposed) return;
        _playingAudio = _wantedAudio;
        _failure = null;
        Open(path, isCopy: true, autoPlay: HasMedia ? IsPlaying : _autoPlayWhenReady, position: HasMedia ? CurrentTime : _seekWhenReady ?? 0);
    }

    private void OnCopyFailed(string message)
    {
        if (_disposed) return;
        // The engine's message can name the file; the log must not.
        DiagnosticLog.Write("Player", "The engine could not make a copy");
        LeavePreparing(message);
    }

    private void LeavePreparing(string? error)
    {
        if (HasMedia)
        {
            // What played goes on, with the audio it has.
            _wantedAudio = _playingAudio;
            AudioRejected?.Invoke(_playingAudio, error);
            return;
        }
        if (_heldForCopy)
        {
            Begin();
            if (!SelectInFile())
            {
                _wantedAudio = null;
                AudioRejected?.Invoke(null, null);
            }
            if (error is not null) Failed?.Invoke(error);
            return;
        }
        _autoPlayWhenReady = IsPlaying = false;
        Ticked?.Invoke();
        Failed?.Invoke(error ?? _failure ?? L("Bu biçim oynatılamıyor."));
    }

    private async Task SwitchSourceAsync(string? path, bool isCopy, int generation)
    {
        await _sourceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            static void DisposeMediaTuple(MediaSource? src, IRandomAccessStream? ras, BufferedVideoStream? buf)
            {
                if (src is null && ras is null && buf is null) return;
                _ = Task.Run(() =>
                {
                    try { src?.Dispose(); } catch { }
                    try { ras?.Dispose(); } catch { }
                    try { buf?.Dispose(); } catch { }
                });
            }

            // Never touch _source, _randomAccessStream, or _bufferedStream if this request is already stale or disposed.
            if (_disposed || !_sessionGate.IsCurrentLoad(generation))
            {
                return;
            }

            MediaSource? newSource = null;
            MediaPlaybackItem? newItem = null;
            IRandomAccessStream? newRandomStream = null;
            BufferedVideoStream? newBufferedStream = null;

            if (path is not null)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        // The copy must neither end up in the encrypted video cache nor outlive the player: Windows deletes
                        // it with the last handle, also when the app is closed or crashes while it plays.
                        newBufferedStream = isCopy
                            ? new BufferedVideoStream(new FileStream(
                                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose))
                            : new BufferedVideoStream(path);
                        newRandomStream = newBufferedStream.AsRandomAccessStream();
                        newSource = MediaSource.CreateFromStream(newRandomStream, BufferedVideoStream.GetMimeType(path));
                    }
                    else
                    {
                        newSource = MediaSource.CreateFromUri(new Uri(path));
                    }
                }
                catch
                {
                    try { newRandomStream?.Dispose(); } catch { }
                    try { newBufferedStream?.Dispose(); } catch { }
                    newRandomStream = null;
                    newBufferedStream = null;
                    newSource = MediaSource.CreateFromUri(new Uri(path));
                }

                if (_disposed || !_sessionGate.IsCurrentLoad(generation))
                {
                    DisposeMediaTuple(newSource, newRandomStream, newBufferedStream);
                    return;
                }

                newItem = new MediaPlaybackItem(newSource);
                var boundSource = newSource;
                var boundGen = generation;
                var boundToken = _sessionGate.CreateBoundToken(boundGen, newItem);
                boundSource.StateChanged += (_, args) =>
                {
                    if (args.NewState == MediaSourceState.Opened)
                    {
                        _sessionGate.NotifySourceStateChanged(boundToken, isOpened: true, isFailed: false);
                    }
                    else if (args.NewState == MediaSourceState.Failed)
                    {
                        _sessionGate.NotifySourceStateChanged(boundToken, isOpened: false, isFailed: true);
                    }
                };
                boundSource.OpenOperationCompleted += (_, args) =>
                {
                    var openErr = args.Error?.ExtendedError;
                    if (openErr is null)
                    {
                        _sessionGate.NotifySourceOpenCompleted(boundToken, succeeded: true);
                        return;
                    }
                    _sessionGate.NotifySourceOpenCompleted(boundToken, succeeded: false, openErr.Message);
                    _queue.TryEnqueue(() =>
                    {
                        var isSourceFailed = _source?.State == MediaSourceState.Failed || _sessionGate.HasActiveSourceFailed;
                        if (_disposed || !_sessionGate.ShouldAcceptMediaFailed(boundToken, Player.Source, isSourceFailed))
                        {
                            return;
                        }
                        DiagnosticLog.Write("Player", $"OpenOperationCompleted error gen={boundGen}:{openErr.Message} (0x{openErr.HResult:X8})");
                    });
                };
            }

            MediaSource? oldSourceToDispose = null;
            IRandomAccessStream? oldRandomToDispose = null;
            BufferedVideoStream? oldBufferedToDispose = null;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!_queue.TryEnqueue(() =>
                {
                    if (_disposed || !_sessionGate.IsCurrentLoad(generation))
                    {
                        tcs.TrySetResult(false);
                        return;
                    }

                    oldSourceToDispose = _source;
                    oldRandomToDispose = _randomAccessStream;
                    oldBufferedToDispose = _bufferedStream;
                    _source = newSource;
                    _item = newItem;
                    _randomAccessStream = newRandomStream;
                    _bufferedStream = newBufferedStream;

                    try
                    {
                        _sessionGate.ClearActiveSource();
                        Player.Pause();
                        Player.Source = null;

                        if (newItem is not null && _sessionGate.TryActivateSource(generation, newItem))
                        {
                            Player.Source = newItem;
                            if (_autoPlayWhenReady)
                            {
                                Player.Play();
                                IsPlaying = true;
                                Ticked?.Invoke();
                            }
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        tcs.TrySetResult(true);
                    }
                }))
            {
                DisposeMediaTuple(newSource, newRandomStream, newBufferedStream);
                return;
            }

            var applied = await tcs.Task.ConfigureAwait(false);
            if (!applied)
            {
                DisposeMediaTuple(newSource, newRandomStream, newBufferedStream);
                return;
            }

            DisposeMediaTuple(oldSourceToDispose, oldRandomToDispose, oldBufferedToDispose);
        }
        catch (Exception error)
        {
            if (!_disposed && _sessionGate.IsCurrentLoad(generation) && !string.IsNullOrWhiteSpace(error.Message))
            {
                var message = error.Message;
                _queue.TryEnqueue(() => Failed?.Invoke(message));
            }
        }
        finally
        {
            _sourceGate.Release();
        }
    }

    public void SetSentences(IReadOnlyList<Sentence> sentences)
    {
        _sentences = sentences;
        UpdateActive();
    }

    public void Seek(double seconds)
    {
        if (_disposed) return;
        if (HasMedia)
            _timeline.Observe(CurrentTime, Player.PlaybackSession.NaturalDuration.TotalSeconds, DateTimeOffset.UtcNow);
        var target = _timeline.Seek(seconds, DateTimeOffset.UtcNow);
        if (HasMedia) Player.PlaybackSession.Position = TimeSpan.FromSeconds(target);
        else _seekWhenReady = target;
        UpdateActive();
        Ticked?.Invoke();
    }

    public void TogglePlayback()
    {
        if (_disposed) return;
        if (!HasMedia)
        {
            if (_currentPath is not null)
            {
                _autoPlayWhenReady = !_autoPlayWhenReady;
                IsPlaying = _autoPlayWhenReady;
                if (IsPreparing)
                {
                    // Only noted: a file without its picture may be open meanwhile.
                }
                else if (_autoPlayWhenReady)
                {
                    try { Player.Play(); } catch { }
                }
                else
                {
                    try { Player.Pause(); } catch { }
                }
                Ticked?.Invoke();
            }
            else
            {
                PlayEmptyRequested?.Invoke();
            }
            return;
        }
        var session = Player.PlaybackSession;
        if (session.PlaybackState != MediaPlaybackState.Playing)
        {
            var duration = session.NaturalDuration.TotalSeconds;
            if (duration > 0 && CurrentTime >= duration - 0.05) Seek(0);
            Player.Play();
            IsPlaying = true;
        }
        else
        {
            Player.Pause();
            IsPlaying = false;
        }
        Ticked?.Invoke();
    }

    public void ToggleMute()
    {
        if (_disposed) return;
        Player.IsMuted = !Player.IsMuted;
        Ticked?.Invoke();
    }

    public void SetVolume(double volume)
    {
        if (_disposed) return;
        var clamped = Math.Clamp(volume, 0.0, 1.0);
        Player.Volume = clamped;
        if (clamped > 0 && Player.IsMuted) Player.IsMuted = false;
        Ticked?.Invoke();
    }

    private void Tick()
    {
        if (_disposed || !HasMedia) return;
        var session = Player.PlaybackSession;
        var playing = session.PlaybackState == MediaPlaybackState.Playing;
        // Also follows scrubbing with the transport controls while paused.
        var seconds = session.Position.TotalSeconds;
        _timeline.Observe(seconds, session.NaturalDuration.TotalSeconds, DateTimeOffset.UtcNow);
        IsPlaying = playing;
        UpdateActive();
        Ticked?.Invoke();
    }

    private void UpdateVideoSize()
    {
        if (_disposed) return;
        var session = Player.PlaybackSession;
        if (session.NaturalVideoWidth > 1 && session.NaturalVideoHeight > 1)
        {
            VideoSize = (session.NaturalVideoWidth, session.NaturalVideoHeight);
            VideoSizeChanged?.Invoke();
        }
    }

    private void UpdateActive()
    {
        Guid? id = _sentences.ActiveIndex(CurrentTime) is { } index ? _sentences[index].Uid : null;
        if (id == ActiveId) return;
        ActiveId = id;
        ActiveChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _mediaReady = false;
        _sessionGate.BeginLoad();
        _sessionGate.ClearActiveSource();
        _timer.Stop();
        _conversion.Dispose();
        var player = Player;
        // Media Foundation pipeline/decoder teardown can block for up to a second on the UI thread;
        // dispose the agile WinRT MediaPlayer, MediaSource, and RAM cache stream on the thread pool after detaching from XAML.
        _ = Task.Run(async () =>
        {
            await _sourceGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var source = _source;
                var randomStream = _randomAccessStream;
                var bufferedStream = _bufferedStream;
                _source = null;
                _item = null;
                _randomAccessStream = null;
                _bufferedStream = null;
                player.Pause();
                player.Source = null;
                source?.Dispose();
                randomStream?.Dispose();
                bufferedStream?.Dispose();
                player.Dispose();
            }
            catch
            {
                // Ignore teardown errors during window shutdown.
            }
            finally
            {
                _sourceGate.Release();
            }
        });
    }
}
