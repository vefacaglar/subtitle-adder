using SubtitleAdder.EngineKit;
using static SubtitleAdder.Core.Strings;

namespace SubtitleAdder.Core;

/// <summary>
/// The audio and subtitle tracks inside the opened video.
/// <para>
/// A text subtitle track is read into the line list. While the list holds nothing the user made, the lines go in as they
/// are read; otherwise the complete track replaces them at the end, as one undo step, unless they changed meanwhile. Lines
/// read from the video are not the user's work until they are edited, translated or saved
/// (<see cref="IsUntouchedTrack"/>): a batch run ignores them, "Off" and another track clear them, and a subtitle file next
/// to the video wins over them. While a job works on them nothing clears or replaces them (<see cref="AreLinesLocked"/>).
/// </para>
/// <para>A picture subtitle track is only shown over the video; nothing of it reaches the list or a file.</para>
/// </summary>
public sealed partial class SubtitleViewModel
{
    /// <summary>
    /// The lines of a session that came out of subtitle stream <paramref name="Track"/>. <paramref name="Lines"/> is the very
    /// list the read put into the session: as long as the session still holds that instance, nobody changed it.
    /// <paramref name="Language"/> is the track's language as the translation engine takes it, empty for one it has no code
    /// for, <c>null</c> when the track does not say.
    /// </summary>
    internal sealed record TrackLines(int Track, string? Language, bool Complete, IReadOnlyList<Sentence> Lines);

    /// <summary>The opened video's lines with everything that belongs to them; what loading a track replaces and undo restores.</summary>
    private sealed record LinesState(
        IReadOnlyList<Sentence> Sentences,
        IReadOnlyDictionary<Guid, TranslationEntry> Translations,
        string? TranslationLanguage,
        string? DetectedLanguage,
        string? LoadedSubtitlePath,
        string? SavedSubtitleName,
        ExportLanguage ExportLanguage,
        TrackLines? Track,
        IReadOnlyList<Sentence>? StoppedTranscript = null,
        int SavedAt = 0)
    {
        /// <summary>No lines, as for a video that was just opened.</summary>
        public static LinesState None { get; } = new(
            [], new Dictionary<Guid, TranslationEntry>(), null, null, null, null, ExportLanguage.Original, null);

        public static LinesState OfFile(string path, IReadOnlyList<Sentence> lines) => None with { Sentences = [.. lines], LoadedSubtitlePath = path };

        public JobStatus Status => Sentences.Count == 0 && Translations.Count == 0 ? JobStatus.IdleStatus : JobStatus.FinishedStatus;
    }

    /// <summary>The text track being read; at most one.</summary>
    private sealed class TextRead
    {
        public required string Video { get; init; }
        public required int Track { get; init; }

        /// <summary>Turned on for the user when the video opened: its failures are not reported.</summary>
        public required bool Automatic { get; set; }

        /// <summary>Snapshots go into the list while it is read.</summary>
        public required bool Progressive { get; init; }

        /// <summary>The list holds an earlier read of this track that the user edited before it ended: only the rest is added.</summary>
        public required bool AddsRest { get; init; }

        /// <summary>The lines and translations as they were when the read started or its last snapshot left them.</summary>
        public required IReadOnlyList<Sentence> Lines { get; set; }
        public required IReadOnlyDictionary<Guid, TranslationEntry> Translations { get; set; }

        public bool Applied { get; set; }
        public double Fraction { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
    }

    /// <summary>The picture track shown over the video; its files live as long as it is shown.</summary>
    private sealed class PictureTrack
    {
        public required int Track { get; init; }

        /// <summary>Turned on for the user when the video opened: it gives way to lines, and its failure is not reported.</summary>
        public required bool Automatic { get; set; }
        public required ScratchFolder Folder { get; init; }
        public PictureTimeline Timeline { get; } = new();
        public bool IsReading { get; set; } = true;
        public double Fraction { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
    }

    private MediaTracks _tracks = MediaTracks.Empty;
    private CancellationTokenSource? _tracksCancellation;
    private (int Position, int? Count)? _playingAudio;
    private TextRead? _textRead;
    private PictureTrack? _pictureTrack;

    /// <summary>What the running batch run told the engine to extract for a video, so that it transcribes the same WAV.</summary>
    private readonly Dictionary<string, int?> _batchAudioTracks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Videos whose own subtitles the user turned off; kept while the app runs.</summary>
    private readonly HashSet<string> _ownSubtitlesOff = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A track still has to be chosen for the video that just opened.</summary>
    private bool _autoTrackPending;

    /// <summary>A subtitle file next to the opened video is still being looked for; it wins over the video's own tracks.</summary>
    private bool _sidecarPending;

    /// <summary>A track could not be used; the view shows the message.</summary>
    public event Action<LocalizedMessage>? TrackFailed;

    /// <summary>The background work of the opened video's tracks (tests).</summary>
    internal Task TrackWork { get; private set; } = Task.CompletedTask;

    /// <summary>The streams of the opened video; empty until the engine listed them.</summary>
    public MediaTracks Tracks => _tracks;

    public bool HasTrackChoices => TrackMenu.HasChoices(_tracks);

    /// <summary>The menu as it is now; raised as changed whenever it may look different.</summary>
    public TrackMenu TrackMenu => TrackMenu.Build(_tracks, new TrackMenuState
    {
        ActiveAudio = ActiveAudioTrack,
        ShownPicture = _pictureTrack?.Track,
        Loaded = ForegroundTrackLines?.Track,
        LoadedPristine = ForegroundIsUntouchedTrack,
        Reading = _textRead?.Track ?? (_pictureTrack is { IsReading: true } picture ? picture.Track : null),
        ReadingFraction = _textRead?.Fraction ?? _pictureTrack?.Fraction ?? 0,
        LinesLocked = AreLinesLocked,
        PartlyLoaded = ForegroundHoldsHalfTrack,
    });

    /// <summary>A job or a batch run works on the opened video's lines: they are neither cleared nor replaced as a whole.</summary>
    private bool AreLinesLocked => AreLinesLockedIn(_video);

    /// <summary>The same for any video, opened or in the background.</summary>
    private bool AreLinesLockedIn(string? video) => HasJob(video) || IsInRunningBatch(video);

    /// <summary>
    /// A job of <paramref name="video"/> runs or waits for its turn. It does so until its result is saved, which is later than
    /// the status says.
    /// </summary>
    private bool HasJob(string? video)
    {
        var (status, translating) = IsForegroundVideo(video)
            ? (_status, _isAsyncTranslating)
            : (GetOrCreateSession(video).Status, GetOrCreateSession(video).IsAsyncTranslating);
        return status is JobStatus.Working || translating
            || (_isJobRunning && IsSamePath(_activeJobVideo, video))
            || _queuedVideoJobs.Any(job => IsSamePath(job.VideoPath, video));
    }

    private bool _knownLock;

    /// <summary>Raises what depends on <see cref="AreLinesLocked"/> when it is not what it was: the track menu, undo and redo.</summary>
    private void NoteLock()
    {
        if (_isRestoringSession || _knownLock == AreLinesLocked) return;
        _knownLock = !_knownLock;
        RaiseTracks();
        RaiseUndoState();
    }

    /// <summary>A track is being read out of the video.</summary>
    public bool IsReadingTrack => _textRead is not null || _pictureTrack is { IsReading: true };

    // MARK: - Audio

    /// <summary>The audio track the user chose for the opened video; <c>null</c> until they do.</summary>
    public AudioChoice? AudioChoice => GetOrCreateSession(_video).AudioChoice;

    /// <summary>Container index of the audio stream that plays: the user's choice, else what the player reported.</summary>
    public int? ActiveAudioTrack =>
        AudioChoice?.Index
        ?? GetOrCreateSession(_video).PlayingAudioTrack
        ?? (_tracks.Audio.FirstOrDefault(t => t.Default) ?? _tracks.Audio.FirstOrDefault())?.Index;

    /// <summary>
    /// The player opened the video and plays the audio track at this position of its own list of <paramref name="count"/>
    /// tracks. A list of another length than the file's can't be matched by position, so what plays is not known then;
    /// without a count the position is the file's.
    /// </summary>
    public void SetPlayingAudio(int position, int? count)
    {
        _playingAudio = (position, count);
        NotePlayingAudio();
        RaiseTracks();
    }

    private void NotePlayingAudio()
    {
        if (_playingAudio is not { } playing || _tracks.Audio.Count == 0) return;
        GetOrCreateSession(_video).PlayingAudioTrack = (playing.Count ?? _tracks.Audio.Count) == _tracks.Audio.Count && _tracks.Audio.Count > 1
            ? _tracks.Audio.ElementAtOrDefault(playing.Position)?.Index
            : null;
    }

    /// <summary>The player could not switch to the chosen audio track and still plays <paramref name="kept"/>.</summary>
    public void AudioTrackRejected(AudioChoice? kept, string? details)
    {
        SetAudioChoice(kept);
        if (details is not null) TrackFailed?.Invoke(TrackMessages.AudioFailed(details));
    }

    private void SetAudioChoice(AudioChoice? choice)
    {
        var session = GetOrCreateSession(_video);
        if (session.AudioChoice == choice) return;
        session.AudioChoice = choice;
        OnPropertyChanged(nameof(AudioChoice));
        RaiseTracks();
    }

    /// <summary>
    /// <c>--audio-track</c> for transcribing <paramref name="video"/>: the user's choice, else the track that plays when the
    /// file has several (the engine's own pick can be another one than the player's), else <c>null</c> for the engine's pick.
    /// </summary>
    public int? EngineAudioTrack(string? video)
    {
        var session = GetOrCreateSession(video);
        if (session.AudioChoice is { } choice) return choice.Index;
        return video is not null && _batchAudioTracks.TryGetValue(video, out var extracted) ? extracted : session.PlayingAudioTrack;
    }

    /// <summary><see cref="EngineAudioTrack"/> for extracting a batch item's audio ahead; its transcription then keeps to it.</summary>
    private int? PinBatchAudioTrack(string video) => _batchAudioTracks[video] = EngineAudioTrack(video);

    // MARK: - Choosing

    /// <summary>Carries out a menu entry for the opened video.</summary>
    public void ChooseTrack(TrackChoice choice)
    {
        switch (choice)
        {
            case TrackChoice.Audio audio:
                for (var i = 0; i < _tracks.Audio.Count; i++)
                {
                    if (_tracks.Audio[i].Index == audio.Index) SetAudioChoice(new AudioChoice(i, audio.Index, _tracks.Audio.Count));
                }
                break;
            case TrackChoice.Subtitle subtitle when _tracks.Subtitles.FirstOrDefault(t => t.Index == subtitle.Index) is { } track:
                ChooseSubtitle(track);
                break;
            case TrackChoice.SubtitleOff:
                _autoTrackPending = false;
                FinishEditing();
                if (_video is { } off) _ownSubtitlesOff.Add(off);
                HidePictures();
                CancelTextRead();
                ClearUntouchedTrack(_video);
                RaiseTracks();
                break;
        }
    }

    private void ChooseSubtitle(SubtitleTrackInfo track)
    {
        _autoTrackPending = false;
        // Text being typed is the user's: committed before the choice is weighed (it may make the lines theirs).
        FinishEditing();
        if (_video is { } video) _ownSubtitlesOff.Remove(video);
        switch (track.Kind)
        {
            case SubtitleTrackKind.Picture:
                if (_pictureTrack is { } shown && shown.Track == track.Index)
                {
                    shown.Automatic = false;
                    return;
                }
                // Like any other choice of a subtitle track, it replaces the one before; the user's own lines stay, and so do
                // lines a job works on.
                CancelTextRead();
                ClearUntouchedTrack(_video);
                ShowPictures(track.Index, automatic: false);
                break;
            case SubtitleTrackKind.Text when !AreLinesLocked:
                HidePictures();
                var lines = ForegroundTrackLines;
                var untouched = ForegroundIsUntouchedTrack;
                if (lines?.Track == track.Index && lines.Complete)
                {
                    RaiseTracks();
                    return;
                }
                StartTextRead(track.Index, automatic: false, addsRest: lines?.Track == track.Index && !untouched);
                break;
        }
    }

    // MARK: - Opening a video

    /// <summary>Another video is about to open: stops everything that belongs to the current one.</summary>
    private void LeaveTracks()
    {
        _tracksCancellation?.Cancel();
        _tracksCancellation = null;
        CancelTextRead();
        // The video starts empty, and is read again, when it opens again.
        DropHalfTrack(_video);
        HidePictures();
        _tracks = MediaTracks.Empty;
        _playingAudio = null;
        _autoTrackPending = false;
        _sidecarPending = false;
    }

    /// <summary>A video opened: lists its tracks and then turns on the one its viewer would want, if any.</summary>
    private void EnterTracks()
    {
        RaiseTracks();
        if (_video is not { } video || Catalog.Engine is not { } engine) return;
        _autoTrackPending = true;
        var cancellation = new CancellationTokenSource();
        _tracksCancellation = cancellation;
        TrackWork = LoadTracksAsync(engine, video, cancellation);
    }

    private async Task LoadTracksAsync(IEngineClient engine, string video, CancellationTokenSource cancellation)
    {
        MediaTracks tracks;
        try
        {
            tracks = await engine.TracksAsync(video, cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // No menu then. The log must not name the video, and an engine message may.
            if (!cancellation.IsCancellationRequested) DiagnosticLog.Write("Tracks", $"Listing failed: {error.GetType().Name}");
            return;
        }
        await _ui.InvokeAsync(() =>
        {
            if (_tracksCancellation != cancellation) return;
            _tracks = tracks;
            NotePlayingAudio();
            RaiseTracks();
            ConsiderAutoTrack();
        }).ConfigureAwait(false);
    }

    /// <summary>The search for a subtitle file next to the opened video ended (it may have loaded one).</summary>
    private void SidecarSearchEnded()
    {
        _sidecarPending = false;
        ConsiderAutoTrack();
    }

    /// <summary>
    /// Turns on one of the video's own subtitle tracks (<see cref="AutoTrack"/>), once, when nothing else is going on: an
    /// empty idle session, no subtitle file next to the video, not queued for a batch run, and not turned off by the user.
    /// </summary>
    private void ConsiderAutoTrack()
    {
        if (!_autoTrackPending || _sidecarPending || _tracks.Subtitles.Count == 0 || _video is not { } video) return;
        _autoTrackPending = false;
        var untouched = _sentences.Count == 0 && _translations.Count == 0 && _loadedSubtitlePath is null
            && _status is JobStatus.Idle && !_isAsyncTranslating
            && !_ownSubtitlesOff.Contains(video)
            && !_playlist.Any(i => IsSamePath(i.VideoPath, video) && i.State is PlaylistItemState.Pending or PlaylistItemState.Working);
        if (!untouched || AutoTrack.Choose(_tracks, _languageState.Language.Code()) is not { } track) return;
        if (track.Kind == SubtitleTrackKind.Text) StartTextRead(track.Index, automatic: true, addsRest: false);
        else ShowPictures(track.Index, automatic: true);
    }

    // MARK: - Lines from a track

    private TrackLines? ForegroundTrackLines => GetOrCreateSession(_video).TrackLines;

    /// <summary>The session holds only the first part of a track: its read stopped (the user edited the lines) and did not go on.</summary>
    private static bool HoldsHalfTrack(VideoSessionState session) => session.TrackLines is { Complete: false } && session.Sentences.Count > 0;

    private bool ForegroundHoldsHalfTrack => _textRead is null && HoldsHalfTrack(GetOrCreateSession(_video));

    /// <summary>
    /// The session's lines are what a transcription left behind that was stopped or failed on the way, edited or not: they
    /// end where it ended.
    /// </summary>
    private static bool HoldsStoppedTranscript(VideoSessionState session) => session.StoppedTranscript is not null && session.Sentences.Count > 0;

    /// <summary>The session's lines are only a part of the subtitles: they must not be saved or passed on as all of them unasked.</summary>
    private static bool HoldsOnlyAPart(VideoSessionState session) => HoldsHalfTrack(session) || HoldsStoppedTranscript(session);

    /// <summary>The session holds lines of a track that nobody edited, translated or saved.</summary>
    internal static bool IsUntouchedTrack(VideoSessionState session) =>
        session.TrackLines is { } lines && ReferenceEquals(session.Sentences, lines.Lines)
        && session.Translations.Count == 0 && session.SavedSubtitleName is null;

    private bool ForegroundIsUntouchedTrack => IsUntouchedTrack(GetOrCreateSession(_video)) && !HasTypedDraft;

    private bool IsUntouchedTrackOf(string? video) =>
        IsForegroundVideo(video) ? ForegroundIsUntouchedTrack : IsUntouchedTrack(GetOrCreateSession(video));

    /// <summary>Text is being typed into a line.</summary>
    private bool HasTypedDraft =>
        _draft is { } draft && _sentences.FirstOrDefault(s => s.Uid == draft.Uid)?.Text != draft.Text;

    /// <summary>
    /// A track is still filling the list: translating, saving and exporting wait for the rest. Once the user changed the
    /// lines they are theirs and can be saved at once.
    /// </summary>
    public bool IsTrackFillingLines => _textRead is { Progressive: true } && (_sentences.Count == 0 || ForegroundIsUntouchedTrack);

    private bool IsInRunningBatch(string? video) =>
        _isPlaylistRunning && _playlist.Any(i => IsSamePath(i.VideoPath, video) && i.State is PlaylistItemState.Pending or PlaylistItemState.Working);

    private static bool IsSamePath(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Takes lines of a track nobody changed out of a session, as if nothing had been loaded. Not while a job works on them:
    /// its results would have no lines to go to, and what it saves would be empty.
    /// </summary>
    private void ClearUntouchedTrack(string? video)
    {
        if (!AreLinesLockedIn(video) && IsUntouchedTrackOf(video)) ClearLines(video, K("Altyazı Parçasını Kapat"));
    }

    /// <summary>
    /// Empties a session. For the opened video that is a step of its own to undo when undo could still bring something back:
    /// the transcription a track had replaced, for example.
    /// </summary>
    private void ClearLines(string? video, string actionKey) => PutLines(video, LinesState.None, actionKey);

    /// <summary>
    /// No read will complete the track the session holds: untouched lines of a track that stopped early go, so the list never
    /// shows half a track as if it were all of it.
    /// </summary>
    private void DropHalfTrack(string? video)
    {
        if (GetOrCreateSession(video).TrackLines is { Complete: false }) ClearUntouchedTrack(video);
    }

    /// <summary>
    /// A batch run gets to <paramref name="video"/> and takes over what the queue was to do with it. Lines of a track nobody
    /// changed are no lines to it, and neither is what a stopped transcription left behind while the user changed neither a
    /// line nor a translation, so it transcribes the video. Text being typed into them is committed first; then they are the user's.
    /// </summary>
    private void DropLinesForBatch(string video)
    {
        DropQueuedJob(video);
        if (IsForegroundVideo(video))
        {
            FinishEditing();
            CancelTextRead();
            _autoTrackPending = false;
        }
        var session = GetOrCreateSession(video);
        // Not AreLinesLockedIn: what works on the video is the run itself.
        if (!HasJob(video))
        {
            if (IsUntouchedTrack(session)) ClearLines(video, K("Altyazı Parçasını Kapat"));
            else if (HoldsStoppedTranscript(session) && ReferenceEquals(session.Sentences, session.StoppedTranscript) &&
                     !session.Translations.Values.Any(t => t.ByHand))
                ClearLines(video, K("Altyazı Üret"));
        }
        RaiseTracks();
    }

    // MARK: - Reading a text track

    private void StartTextRead(int track, bool automatic, bool addsRest)
    {
        if (_video is not { } video || Catalog.Engine is not { } engine) return;
        if (_textRead is { } running && running.Track == track && StillApplies(running))
        {
            running.Automatic &= automatic;
            return;
        }
        CancelTextRead();
        // Only over nothing at all or another untouched track. An empty list the user emptied is not nothing: undo fills it.
        var progressive = !addsRest && !WouldLoseLines;
        var read = new TextRead
        {
            Video = video, Track = track, Automatic = automatic, Progressive = progressive, AddsRest = addsRest,
            Lines = _sentences, Translations = _translations,
        };
        _textRead = read;
        RaiseReading();
        TrackWork = Task.Run(() => ReadTextAsync(engine, read));
    }

    private void CancelTextRead()
    {
        if (_textRead is not { } read) return;
        _textRead = null;
        read.Cancellation.Cancel();
        RaiseReading();
    }

    /// <summary>Nobody changed the lines, the translations or a line being typed since the read last touched them.</summary>
    private bool StillApplies(TextRead read) =>
        IsForegroundVideo(read.Video) && ReferenceEquals(_sentences, read.Lines) && ReferenceEquals(_translations, read.Translations)
        && !HasTypedDraft;

    private async Task ReadTextAsync(IEngineClient engine, TextRead read)
    {
        var token = read.Cancellation.Token;
        IReadOnlyList<Sentence>? complete = null;
        string? failure = null;
        try
        {
            await foreach (var engineEvent in engine.ExtractSubtitles(read.Video, read.Track, null, token).ConfigureAwait(false))
            {
                switch (engineEvent)
                {
                    case EngineEvent.Stage { Fraction: { } fraction }:
                        await _ui.InvokeAsync(() =>
                        {
                            if (_textRead != read) return;
                            read.Fraction = fraction;
                            RaiseReading();
                        }).ConfigureAwait(false);
                        break;
                    case EngineEvent.Subtitles { Complete: true } all:
                        complete = all.Sentences;
                        break;
                    case EngineEvent.Subtitles snapshot when read.Progressive:
                        await _ui.InvokeAsync(() =>
                        {
                            if (_textRead == read) ApplySnapshot(read, snapshot.Sentences, complete: false);
                        }).ConfigureAwait(false);
                        break;
                    case EngineEvent.Error error:
                        failure = error.Message;
                        break;
                }
            }
        }
        catch (Exception error)
        {
            failure = error.Message;
        }
        if (token.IsCancellationRequested) return;
        await _ui.InvokeAsync(() =>
        {
            if (_textRead != read) return;
            _textRead = null;
            // Text being typed is the user's work, and makes the lines theirs.
            FinishEditing();
            if (complete is not null && failure is null) FinishTextRead(read, complete);
            else FailTextRead(read, failure);
            RaiseReading();
        }).ConfigureAwait(false);
    }

    /// <summary>Puts the lines read so far into the list, unless something changed there since the last time.</summary>
    private void ApplySnapshot(TextRead read, IReadOnlyList<Sentence> lines, bool complete)
    {
        // Text being typed into them makes the lines the user's: written down first, so it can neither be lost nor taken
        // back later, leaving half a track that looks untouched.
        if (HasTypedDraft) FinishEditing();
        if (!StillApplies(read) || AreLinesLocked)
        {
            StopOvertakenRead(read, lines, complete);
            return;
        }
        if (lines.Count == 0) return;
        if (read.Applied)
        {
            lines = KeepIdentities(_sentences, lines);
            GetOrCreateSession(read.Video).TrackLines = new TrackLines(read.Track, TrackLanguage(read.Track), complete, lines);
            Sentences = lines;
        }
        else
        {
            SetLines(OfTrack(read.Track, lines, complete));
            UndoStack.Clear();
        }
        read.Applied = true;
        read.Lines = _sentences;
        read.Translations = _translations;
    }

    /// <summary>The user or a job changed the list under a progressive read: what is there stays, the rest is not added.</summary>
    private void StopOvertakenRead(TextRead read, IReadOnlyList<Sentence> lines, bool complete)
    {
        if (_textRead == read) CancelTextRead();
        var session = GetOrCreateSession(read.Video);
        if (!read.Applied)
        {
            if (!read.Automatic) TrackFailed?.Invoke(TrackMessages.Outdated);
        }
        else if (session.TrackLines is { } kept && kept.Track == read.Track && _status is not JobStatus.Working)
        {
            // Everything was in the list already when the user started editing.
            if (complete && kept.Lines.Count == lines.Count) session.TrackLines = kept with { Complete = true };
            else TrackFailed?.Invoke(TrackMessages.StoppedByEdit);
        }
    }

    private void FinishTextRead(TextRead read, IReadOnlyList<Sentence> lines)
    {
        if (lines.Count == 0)
        {
            DropHalfTrack(_video);
            if (!read.Automatic) TrackFailed?.Invoke(TrackMessages.NoLines);
        }
        else if (read.Progressive)
        {
            ApplySnapshot(read, lines, complete: true);
        }
        else if (read.AddsRest)
        {
            AddRest(read, lines);
        }
        else if (!StillApplies(read) || AreLinesLocked)
        {
            TrackFailed?.Invoke(TrackMessages.Outdated);
        }
        else
        {
            // The list may hold a transcription that exists nowhere else: it comes back with undo.
            ReplaceLines(OfTrack(read.Track, lines, complete: true), K("Altyazı Parçasını Yükle"));
        }
    }

    private void FailTextRead(TextRead read, string? failure)
    {
        // What the user asked for stays as far as it was read, and they are told; what nobody asked for goes silently, as
        // does what is left of the track this one was to replace.
        if (read.Automatic || !read.Applied) DropHalfTrack(_video);
        if (!read.Automatic) TrackFailed?.Invoke(read.Applied ? TrackMessages.ReadFailedPartWay(failure) : TrackMessages.ReadFailed(failure));
    }

    /// <inheritdoc cref="TrackLines"/>
    private string? TrackLanguage(int index)
    {
        var tag = _tracks.Subtitles.FirstOrDefault(t => t.Index == index)?.Language;
        return TrackLabels.Language(tag) is null ? null : TrackLabels.LanguageCode(tag) ?? "";
    }

    private LinesState OfTrack(int track, IReadOnlyList<Sentence> lines, bool complete) => new(
        lines, new Dictionary<Guid, TranslationEntry>(), null, null, null, null, ExportLanguage.Original,
        new TrackLines(track, TrackLanguage(track), complete, lines));

    private LinesState CurrentLines => new(
        _sentences, _translations, _translationLanguage, _detectedLanguage, _loadedSubtitlePath, _savedSubtitleName, _exportLanguage,
        ForegroundTrackLines, GetOrCreateSession(_video).StoppedTranscript, SavesOf(_savedSubtitleName));

    /// <summary>How often the file of this name next to the opened video was written so far.</summary>
    private int SavesOf(string? name) => name is null ? 0 : GetOrCreateSession(_video).Saves.GetValueOrDefault(name);

    /// <summary>
    /// Replaces the opened video's lines. The choice of what to show over the video is left alone (without translations the
    /// original is shown anyway), and so is the translation target.
    /// </summary>
    private void SetLines(LinesState lines)
    {
        TranslationDraft = null;
        Draft = null;
        _loadedSubtitlePath = lines.LoadedSubtitlePath;
        // The file was written again since these lines were saved into it: they are not in it any more.
        _savedSubtitleName = SavesOf(lines.SavedSubtitleName) == lines.SavedAt ? lines.SavedSubtitleName : null;
        // First the marks, so that whoever reacts to the new lines already knows where they are from.
        var session = GetOrCreateSession(_video);
        session.TrackLines = lines.Track;
        session.StoppedTranscript = lines.StoppedTranscript;
        DetectedLanguage = lines.DetectedLanguage;
        Translations = lines.Translations;
        TranslationLanguage = lines.TranslationLanguage;
        Sentences = lines.Sentences;
        if (_exportLanguage != lines.ExportLanguage)
        {
            // Not through the property: it would switch what is shown over the video along.
            _exportLanguage = lines.ExportLanguage;
            OnPropertyChanged(nameof(ExportLanguage));
            OnPropertyChanged(nameof(ExportsTranslation));
        }
        Status = lines.Status;
        SaveCurrentVideoSession();
        OnPropertyChanged(nameof(TranslationSource));
        OnPropertyChanged(nameof(TranslationTargetHelp));
        OnPropertyChanged(nameof(ExportFileName));
        OnPropertyChanged(nameof(VideoSubtitlePath));
        OnPropertyChanged(nameof(StatusText));
        RaiseCommands();
        RaiseTracks();
    }

    /// <summary>
    /// <see cref="SetLines"/> as one undo step that brings everything back, where the lines came from included. Undo and redo
    /// don't take such a step while a job works on the lines (<see cref="CanUndo"/>).
    /// </summary>
    private void ReplaceLines(LinesState lines, string actionKey)
    {
        var previous = CurrentLines;
        SetLines(lines);
        UndoStack.Register(actionKey, () => ReplaceLines(previous, actionKey), replacesList: true);
    }

    /// <summary>
    /// Replacing the opened video's lines without an undo step would lose something for good: lines that are not simply
    /// what a track holds, or what undo can still bring back.
    /// </summary>
    private bool WouldLoseLines =>
        UndoStack.CanUndo || ((_sentences.Count > 0 || _translations.Count > 0) && !ForegroundIsUntouchedTrack);

    /// <summary>
    /// Puts other lines in place of a video's. For the opened one that is an undo step if anything would be lost, else a fresh
    /// start.
    /// </summary>
    private void PutLines(string? video, LinesState lines, string actionKey)
    {
        if (!IsForegroundVideo(video))
        {
            var session = GetOrCreateSession(video);
            session.TrackLines = lines.Track;
            session.StoppedTranscript = lines.StoppedTranscript;
            session.Sentences = lines.Sentences;
            session.Translations = new Dictionary<Guid, TranslationEntry>(lines.Translations);
            session.TranslationLanguage = lines.TranslationLanguage;
            session.DetectedLanguage = lines.DetectedLanguage;
            session.LoadedSubtitlePath = lines.LoadedSubtitlePath;
            session.SavedSubtitleName = lines.SavedSubtitleName;
            session.ExportLanguage = lines.ExportLanguage;
            session.Status = lines.Status;
        }
        else if (!WouldLoseLines)
        {
            SetLines(lines);
            UndoStack.Clear();
        }
        else if (_sentences.Count == 0 && _translations.Count == 0 && UndoStack.UndoReplacesList)
        {
            // The step that emptied the list brings back what was there; another one would only bring back the empty list.
            SetLines(lines);
            UndoStack.DropEdits();
        }
        else
        {
            ReplaceLines(lines, actionKey);
        }
    }

    /// <summary>
    /// Adds the lines an earlier read of the track had not delivered when the user started editing, by start time among
    /// theirs, as one undo step.
    /// </summary>
    private void AddRest(TextRead read, IReadOnlyList<Sentence> all)
    {
        if (!IsForegroundVideo(read.Video) || AreLinesLocked || ForegroundTrackLines is not { } earlier || earlier.Track != read.Track)
        {
            TrackFailed?.Invoke(TrackMessages.Outdated);
            return;
        }
        var delivered = earlier.Lines.GroupBy(LineKey).ToDictionary(g => g.Key, g => g.Count());
        var rest = new Queue<Sentence>();
        foreach (var line in all)
        {
            var key = LineKey(line);
            if (delivered.TryGetValue(key, out var count) && count > 0) delivered[key] = count - 1;
            else rest.Enqueue(line);
        }
        var merged = new List<Sentence>(_sentences.Count + rest.Count);
        foreach (var line in _sentences)
        {
            while (rest.TryPeek(out var next) && next.Start < line.Start) merged.Add(rest.Dequeue());
            merged.Add(line);
        }
        merged.AddRange(rest);
        merged.Renumber();
        ReplaceLines(CurrentLines with { Sentences = merged, Track = earlier with { Complete = true } }, K("Kalan Satırları Ekle"));
    }

    private static (long StartMs, string Text) LineKey(Sentence line) => ((long)Math.Round(line.Start * 1000), line.Text);

    /// <summary>
    /// Gives the lines of a newer snapshot the identities they had in the one before (selection and rows follow them). The
    /// end is not compared: the end of a last line can still move.
    /// </summary>
    internal static IReadOnlyList<Sentence> KeepIdentities(IReadOnlyList<Sentence> before, IReadOnlyList<Sentence> now)
    {
        var known = new Dictionary<(long, string), Queue<Guid>>(before.Count);
        foreach (var line in before)
        {
            if (!known.TryGetValue(LineKey(line), out var uids)) known[LineKey(line)] = uids = new Queue<Guid>();
            uids.Enqueue(line.Uid);
        }
        return [.. now.Select(line => known.TryGetValue(LineKey(line), out var uids) && uids.TryDequeue(out var uid) ? line with { Uid = uid } : line)];
    }

    // MARK: - Translating

    /// <summary>
    /// Translates the opened video's lines, or the selected ones. Lines of a subtitle track inside the video are translated
    /// from the track's own language; the toolbar's language is the one that is spoken.
    /// </summary>
    public void TranslateLines(bool selectedOnly = false)
    {
        if (selectedOnly && !CanTranslateSelected) return;
        TranslateLines(selectedOnly ? SelectedUids.ToHashSet() : null);
    }

    private void TranslateLines(IReadOnlySet<Guid>? selected)
    {
        TranslateCoreForVideo(_video, reuseExistingTranslations: false, selected, sourceLanguageOverride: ForegroundTrackLines?.Language);
        // A model that offline mode kept from downloading: the retry must name the language again.
        if (CanGoOnlineAndRetry) _offlineRetry = () => TranslateLines(selected);
    }

    // MARK: - Pictures

    /// <summary>The pictures to show over the video at this playback time; the same instance until they change.</summary>
    public IReadOnlyList<SubtitlePicture> PicturesAt(double seconds) => _pictureTrack?.Timeline.At(seconds) ?? [];

    private void ShowPictures(int track, bool automatic)
    {
        HidePictures();
        if (_video is not { } video || Catalog.Engine is not { } engine) return;
        PictureTrack shown;
        try
        {
            shown = new PictureTrack { Track = track, Automatic = automatic, Folder = ScratchFolder.Create("pictures") };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!automatic) TrackFailed?.Invoke(TrackMessages.PicturesFailed(error.Message));
            return;
        }
        _pictureTrack = shown;
        RaiseTracks();
        TrackWork = Task.Run(() => ReadPicturesAsync(engine, video, shown));
    }

    private void HidePictures()
    {
        if (_pictureTrack is not { } shown) return;
        _pictureTrack = null;
        shown.Cancellation.Cancel();
        // The engine may still be writing into the folder: while it reads, the reader deletes it once the engine is gone.
        if (!shown.IsReading) shown.Folder.Dispose();
        RaiseTracks();
    }

    private async Task ReadPicturesAsync(IEngineClient engine, string video, PictureTrack shown)
    {
        var token = shown.Cancellation.Token;
        string? failure = null;
        var complete = false;
        try
        {
            await foreach (var engineEvent in engine.ExtractSubtitles(video, shown.Track, shown.Folder.FullPath, token).ConfigureAwait(false))
            {
                switch (engineEvent)
                {
                    case EngineEvent.Stage { Fraction: { } fraction }:
                        await _ui.InvokeAsync(() =>
                        {
                            if (_pictureTrack != shown) return;
                            shown.Fraction = fraction;
                            RaiseTracks();
                        }).ConfigureAwait(false);
                        break;
                    case EngineEvent.Pictures pictures:
                        complete |= pictures.Complete;
                        await _ui.InvokeAsync(() =>
                        {
                            if (_pictureTrack == shown) shown.Timeline.Add(pictures.Items);
                        }).ConfigureAwait(false);
                        break;
                    case EngineEvent.Error error:
                        failure = error.Message;
                        break;
                }
            }
        }
        catch (Exception error)
        {
            failure = error.Message;
        }
        await _ui.InvokeAsync(() =>
        {
            shown.IsReading = false;
            if (_pictureTrack != shown)
            {
                shown.Folder.Dispose();
                return;
            }
            if (failure is not null || !complete)
            {
                HidePictures();
                if (!shown.Automatic) TrackFailed?.Invoke(TrackMessages.PicturesFailed(failure));
                return;
            }
            RaiseTracks();
        }).ConfigureAwait(false);
    }

    // MARK: - Change notification

    /// <summary>The line list changed: the menu marks where its lines are from, and lines of the user's own replace pictures nobody chose.</summary>
    private void OnLinesChanged()
    {
        if (_pictureTrack is { Automatic: true } && _sentences.Count > 0) HidePictures();
        else if (_tracks.Subtitles.Count > 0) RaiseTracks();
    }

    private void RaiseTracks()
    {
        OnPropertyChanged(nameof(HasTrackChoices));
        OnPropertyChanged(nameof(TrackMenu));
    }

    private void RaiseReading()
    {
        RaiseTracks();
        OnPropertyChanged(nameof(IsTrackFillingLines));
        OnPropertyChanged(nameof(StatusText));
        RaiseCommands();
    }
}
