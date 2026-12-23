"""Step 1: extracts audio from a video -> 16 kHz mono 16-bit WAV (the format Whisper expects).

PyAV ships the ffmpeg libraries inside its wheel; no system ffmpeg is needed.
"""
import contextlib
import wave
from collections.abc import Callable
from pathlib import Path

import av

from .i18n import t
from .tracks import open_media

ProgressFn = Callable[[float], None]

SAMPLE_RATE = 16_000
GAP_TOLERANCE = SAMPLE_RATE // 20  # drifts under 50 ms are not padded
MAX_MIDSTREAM_GAP_SAMPLES = 60 * SAMPLE_RATE  # ignore bogus PTS spikes > 60s in damaged AVI/WMV files
MAX_INITIAL_DELAY_SAMPLES = 600 * SAMPLE_RATE  # allow up to 10 min initial audio delay
MAX_CONSECUTIVE_DEMUX_ERRORS = 512


def _write_silence(wav, samples: int) -> None:
    block = 16_000
    while samples > 0:
        n = min(block, samples)
        wav.writeframes(bytes(n * 2))
        samples -= n


class AudioExtractionError(RuntimeError):
    pass


def _iter_audio_frames(container, stream):
    """Demuxes and decodes audio frames while skipping corrupt packets (common in long WMV/ASF/AVI/MKV files).

    Raises the underlying `av.FFmpegError` only if no valid audio frames could be decoded at all.
    """
    decoded_any = False
    first_error: av.FFmpegError | None = None
    demux_errors = 0
    decode_errors = 0
    demuxer = iter(container.demux(stream))
    while True:
        try:
            packet = next(demuxer)
        except StopIteration:
            break
        except av.FFmpegError as exc:
            if first_error is None:
                first_error = exc
            demux_errors += 1
            if demux_errors >= MAX_CONSECUTIVE_DEMUX_ERRORS:
                break
            continue

        demux_errors = 0
        # Skip mid-stream corrupt or empty non-flush packets in ASF/AVI containers.
        if getattr(packet, "is_corrupt", False):
            continue

        try:
            frames = packet.decode()
        except av.FFmpegError as exc:
            if first_error is None:
                first_error = exc
            decode_errors += 1
            if decode_errors >= 2:
                with contextlib.suppress(Exception):
                    stream.codec_context.flush_buffers()
            continue

        decode_errors = 0
        for frame in frames:
            decoded_any = True
            yield frame

    if not decoded_any and first_error is not None:
        raise first_error


def _stream_duration_seconds(container, stream) -> float | None:
    if stream.duration is not None and stream.time_base is not None:
        dur = float(stream.duration * stream.time_base)
        if dur > 0:
            return dur
    if container.duration is not None and container.duration > 0:
        return float(container.duration / av.time_base)
    return None


def _extract_stream_to_wav(
    container, stream, out_wav: Path, on_progress: ProgressFn | None = None
) -> int:
    """Decodes `stream` into `out_wav` and returns the number of decoded frames."""
    raw_start = container.start_time
    origin = (raw_start / av.time_base) if (raw_start is not None and abs(raw_start) < 10**15) else 0.0
    total_duration = _stream_duration_seconds(container, stream)
    last_reported = -1.0
    cursor = 0.0  # input time covered so far, in exact 16 kHz samples (float avoids per-frame rounding drift)
    skip_samples = 0
    frame_count = 0
    resampler = av.AudioResampler(format="s16", layout="mono", rate=SAMPLE_RATE)
    with wave.open(str(out_wav), "wb") as wav:
        wav.setnchannels(1)
        wav.setsampwidth(2)
        wav.setframerate(SAMPLE_RATE)
        for frame in _iter_audio_frames(container, stream):
            # If the audio stream starts late, has gaps, or overlaps, pad or trim so the WAV
            # timeline stays aligned with the container timeline (no subtitle drift).
            if frame.time is not None:
                target = (frame.time - origin) * SAMPLE_RATE
                diff = target - cursor
                max_pad = MAX_INITIAL_DELAY_SAMPLES if frame_count == 0 else MAX_MIDSTREAM_GAP_SAMPLES
                if GAP_TOLERANCE < diff <= max_pad:
                    pad = round(diff)
                    _write_silence(wav, pad)
                    cursor += pad
                elif GAP_TOLERANCE < -diff <= MAX_MIDSTREAM_GAP_SAMPLES:
                    drop = round(-diff)
                    skip_samples += drop
                    cursor -= drop
                elif abs(diff) > max_pad and frame_count > 0:
                    # Bogus timestamp spike in a damaged AVI/WMV container: resync cursor to avoid
                    # writing gigabytes of silence or dropping the remainder of a multi-hour video.
                    cursor = target
            frame_count += 1
            cursor += frame.samples * SAMPLE_RATE / frame.sample_rate
            if on_progress is not None and total_duration and total_duration > 0:
                fraction = min(max(cursor / (total_duration * SAMPLE_RATE), 0.0), 1.0)
                if fraction - last_reported >= 0.01 or fraction >= 1.0:
                    last_reported = fraction
                    on_progress(fraction)
            for chunk in resampler.resample(frame):
                pcm = chunk.to_ndarray().tobytes()
                if skip_samples > 0:
                    drop_bytes = min(len(pcm), skip_samples * 2)
                    pcm = pcm[drop_bytes:]
                    skip_samples -= drop_bytes // 2
                if pcm:
                    wav.writeframes(pcm)
        for chunk in resampler.resample(None):
            pcm = chunk.to_ndarray().tobytes()
            if skip_samples > 0:
                drop_bytes = min(len(pcm), skip_samples * 2)
                pcm = pcm[drop_bytes:]
                skip_samples -= drop_bytes // 2
            if pcm:
                wav.writeframes(pcm)
    return frame_count


def _audio_stream(container, index: int):
    stream = next((s for s in container.streams.audio if s.index == index), None)
    if stream is None:
        raise AudioExtractionError(t("not_audio_track", index=index))
    return stream


def check_audio_track(video: Path, index: int) -> None:
    """Raises unless stream `index` of `video` is an audio stream (only the container header is read)."""
    if not video.is_file():
        raise AudioExtractionError(t("video_not_found", video=video))
    try:
        with open_media(video) as container:
            _audio_stream(container, index)
    except (av.FFmpegError, OSError) as exc:
        raise AudioExtractionError(t("audio_read_failed", error=exc)) from exc


def extract_audio(
    video: Path, out_wav: Path, on_progress: ProgressFn | None = None, audio_track: int | None = None
) -> Path:
    """Writes the WAV of the best audio stream (falling back to the others), or of stream `audio_track` alone."""
    if not video.is_file():
        raise AudioExtractionError(t("video_not_found", video=video))
    out_wav.parent.mkdir(parents=True, exist_ok=True)
    try:
        with av.open(str(video)) if audio_track is None else open_media(video) as container:
            if audio_track is not None:
                candidates = [_audio_stream(container, audio_track)]
                if candidates[0].codec_context is None:
                    raise AudioExtractionError(t("audio_read_failed", error="codec"))
                for other in container.streams:
                    if other.index != audio_track:
                        other.discard = av.stream.Discard.all
            elif not container.streams.audio:
                raise AudioExtractionError(t("no_audio_track"))
            else:
                best = container.streams.best("audio") or container.streams.audio[0]
                candidates = [best, *[s for s in container.streams.audio if s != best]]
            last_err: av.FFmpegError | None = None
            for idx, stream in enumerate(candidates):
                try:
                    if idx > 0:
                        container.seek(0)
                    count = _extract_stream_to_wav(container, stream, out_wav, on_progress=on_progress)
                    if count > 0 or idx == len(candidates) - 1:
                        break
                except av.FFmpegError as exc:
                    last_err = exc
                    if idx == len(candidates) - 1:
                        raise
            else:
                if last_err is not None:
                    raise last_err
    except av.FFmpegError as exc:
        raise AudioExtractionError(t("audio_read_failed", error=exc)) from exc
    return out_wav
