"""Reads one embedded subtitle stream of a media file: text into sentences, pictures into PNG files.

Only the selected stream's packets leave the demuxer. Times are seconds on the player's clock (the container's
start time is subtracted).
"""
import contextlib
import ctypes
import math
import os
import struct
import time
import zlib
from collections.abc import Callable
from pathlib import Path

import av
import numpy as np

from .i18n import t
from .models import Sentence
from .tracks import codec_name, open_media, subtitle_kind

STAGE = "extracting_subtitles"
SNAPSHOT_SECONDS = 0.5

# Far beyond any real film or episode (a two-hour film has about 2000 lines).
MAX_EVENTS = 100_000
MAX_TEXT_CHARS = 16 << 20

# A text event without a duration lasts until the next one starts, at most this long; the last one this long.
OPEN_TEXT_MAX = 10.0
LAST_TEXT_DEFAULT = 3.0

# A picture without an end (PGS: always) is shown at most this long when no later event comes, and no picture is
# shown longer than PICTURE_MAX, whatever end it claims.
OPEN_PICTURE_MAX = 30.0
PICTURE_MAX = 300.0
MAX_EVENT_PIXELS = 3840 * 2160
MAX_SIDE = 8192
DEFAULT_CANVAS = (720, 576)

_NO_PTS = -(2**63)
_NO_END = 0xFFFFFFFF

StageFn = Callable[[str, float | None], None]
TextFn = Callable[[list[Sentence], bool], None]
# (pictures new since the last call, canvas width, canvas height, complete)
PictureFn = Callable[[list[dict], int, int, bool], None]


def _ms(seconds: float) -> float:
    return math.floor(max(seconds, 0.0) * 1000 + 0.5) / 1000


# --- text ---------------------------------------------------------------------------------------------------------


def _drawing_level(block: str) -> int | None:
    """The last `\\p<n>` of an override block (ASS drawing mode; `\\pos` and `\\pbo` are other tags)."""
    level = None
    for tag in block.split("\\")[1:]:
        digits = tag[1:].rstrip()
        if tag.startswith("p") and digits.isascii() and digits.isdigit():
            level = int(digits)
    return level


def plain_text(ass: str, literal_blocks: bool) -> str | None:
    """The plain text of an ASS event's `Text` field, or None when nothing is left (drawing or empty events).

    Override blocks are dropped, FFmpeg's escapes of literals undone, line breaks become spaces and drawing mode
    (`{\\p1}` ... `{\\p0}`) is skipped. A block without any tag (`{b}`) is a comment in ASS/SSA; in the other codecs
    it is the line's own text (FFmpeg passes literal braces through), so `literal_blocks` keeps it.
    """
    out: list[str] = []
    drawing = False
    i, length = 0, len(ass)
    while i < length:
        char = ass[i]
        i += 1
        if char == "\\":
            following = ass[i] if i < length else ""
            if following in ("{", "}", "\\"):
                i += 1
                if not drawing:
                    out.append(following)
            elif following in ("N", "n", "h"):
                i += 1
                out.append(" ")
            elif not drawing:
                out.append("\\")
        elif char == "{":
            end = ass.find("}", i)
            if end < 0:  # an unterminated brace is text
                if not drawing:
                    out.append(ass[i - 1:])
                break
            block = ass[i:end]
            i = end + 1
            if literal_blocks and block and "\\" not in block:
                if not drawing:
                    out.append("{" + block + "}")
            elif (level := _drawing_level(block)) is not None:
                drawing = level > 0
        elif not drawing:
            out.append(char)
    return " ".join("".join(out).split()) or None


def _event_text(rect) -> str | None:
    """The `Text` field of a decoded rectangle (FFmpeg's ASS line: the 9th comma-separated field)."""
    if rect.type == b"ass":
        line = rect.ass.decode("utf-8", errors="replace")
        fields = line.split(",", 8)
        return (fields[8] if len(fields) == 9 else line).rstrip("\r\n")
    if rect.type == b"text":
        text = rect.text.decode("utf-8", errors="replace")
        return text.replace("\\", "\\\\").replace("{", "\\{").replace("}", "\\}")
    return None


def sentences_of(events: list[tuple[float, float | None, str]]) -> list[Sentence]:
    """(start, end or None, text) events as sentences: by start (decode order for equal starts), open ends resolved,
    ids from 1, millisecond times."""
    ordered = sorted(events, key=lambda event: event[0])  # stable
    next_later: list[float | None] = [None] * len(ordered)
    for i in range(len(ordered) - 2, -1, -1):
        following = ordered[i + 1][0]
        next_later[i] = following if following > ordered[i][0] else next_later[i + 1]
    sentences = []
    for i, (start, end, text) in enumerate(ordered):
        if end is None:
            end = start + LAST_TEXT_DEFAULT if next_later[i] is None else min(next_later[i], start + OPEN_TEXT_MAX)
        sentences.append(Sentence(id=i + 1, start=_ms(start), end=_ms(max(end, start)), text=text))
    return sentences


class _TextTrack:
    def __init__(self, emit: TextFn, literal_blocks: bool):
        self._emit = emit
        self._literal_blocks = literal_blocks
        self._events: list[tuple[float, float | None, str]] = []
        self._chars = 0
        self._sent = 0
        self._sent_at: float | None = None

    def add(self, sub, at: float, packet_end: float | None) -> None:
        shown_from, shown_to = sub.start_display_time, sub.end_display_time
        start = at + shown_from / 1000
        end = packet_end
        if end is None and shown_from < shown_to != _NO_END:
            end = at + shown_to / 1000
        for rect in sub.rects:
            raw = _event_text(rect)
            text = None if raw is None else plain_text(raw, self._literal_blocks)
            if text is None:
                continue
            self._chars += len(text)
            if len(self._events) >= MAX_EVENTS or self._chars > MAX_TEXT_CHARS:
                raise ValueError(t("subtitle_too_large"))
            self._events.append((start, end, text))

    def flush(self) -> None:
        """Sends the lines read so far: the first at once, then spaced out (more for very long lists)."""
        count = len(self._events)
        if count == self._sent:
            return
        now = time.monotonic()
        if self._sent_at is not None and now - self._sent_at < max(SNAPSHOT_SECONDS, count * 20e-6):
            return
        self._sent, self._sent_at = count, now
        self._emit(sentences_of(self._events), False)

    def finish(self) -> None:
        self._emit(sentences_of(self._events), True)


# --- pictures -----------------------------------------------------------------------------------------------------


def write_png(path: Path, rgba: np.ndarray) -> None:
    """Writes an (height, width, 4) uint8 array as an RGBA PNG."""
    height, width = rgba.shape[:2]
    rows = np.zeros((height, width * 4 + 1), np.uint8)  # every row starts with filter type 0
    rows[:, 1:] = rgba.reshape(height, width * 4)

    def chunk(kind: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    path.write_bytes(
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
        + chunk(b"IDAT", zlib.compress(rows.tobytes(), 3))
        + chunk(b"IEND", b"")
    )


def pal8_to_rgba(indices: bytes, stride: int, width: int, height: int, palette: bytes) -> np.ndarray:
    """PAL8 rows (`stride` bytes apart) through native-endian 0xAARRGGBB words into straight-alpha RGBA. An index
    past the palette is transparent."""
    argb = np.frombuffer(palette, dtype=np.uint32)[:256]
    lut = np.zeros((256, 4), np.uint8)
    for channel, shift in enumerate((16, 8, 0, 24)):
        lut[: len(argb), channel] = (argb >> shift) & 0xFF
    pixels = np.frombuffer(indices, np.uint8)
    pixels = np.concatenate([pixels, np.zeros(stride * height - len(pixels), np.uint8)])
    return lut[pixels.reshape(height, stride)[:, :width]]


def _bitmap(rect) -> tuple[bytes, int, bytes] | None:
    """(indices, stride, palette) of a bitmap rectangle.

    PyAV exposes the index plane but not the palette (`data[1]` has no line size), so the `AVSubtitleRect` is located
    through the pointer the Python object holds, and accepted only if its position, size, colour count and index
    plane all agree with what PyAV reports. FFmpeg's layout: int x, y, w, h, nb_colors; uint8_t *data[4] (at 24);
    int linesize[4] (at 56).
    """
    if not rect.planes or rect.nb_colors <= 0:
        return None
    plane = np.frombuffer(rect.planes[0], np.uint8)
    expected = (rect.x, rect.y, rect.width, rect.height, rect.nb_colors)
    pointer_size = ctypes.sizeof(ctypes.c_void_p)
    for offset in range(object.__basicsize__, type(rect).__basicsize__, pointer_size):
        address = ctypes.c_void_p.from_address(id(rect) + offset).value
        if not address or address % pointer_size:
            continue
        if tuple((ctypes.c_int * 5).from_address(address)) != expected:
            continue
        data = (ctypes.c_void_p * 4).from_address(address + 24)
        stride = ctypes.c_int.from_address(address + 24 + 4 * pointer_size).value
        if data[0] != plane.ctypes.data or not data[1] or stride < rect.width:
            continue
        indices = ctypes.string_at(data[0], stride * (rect.height - 1) + rect.width)
        return indices, stride, ctypes.string_at(data[1], min(rect.nb_colors, 256) * 4)
    raise ValueError(t("subtitle_pictures_unreadable"))


def bitmaps(rects) -> list[tuple[int, int, np.ndarray]] | None:
    """The bitmap rectangles of an event as (x, y, RGBA), empty and fully transparent ones left out; None when the
    event is too large to be real."""
    out = []
    pixels = 0
    for rect in rects:
        if rect.type != b"bitmap" or rect.width <= 0 or rect.height <= 0:
            continue
        pixels += rect.width * rect.height
        if rect.width > MAX_SIDE or rect.height > MAX_SIDE or pixels > MAX_EVENT_PIXELS:
            return None
        found = _bitmap(rect)
        if found is None:
            continue
        indices, stride, palette = found
        rgba = pal8_to_rgba(indices, stride, rect.width, rect.height, palette)
        if rgba[..., 3].any():
            out.append((max(rect.x, 0), max(rect.y, 0), rgba))
    return out


def pgs_canvas(data: bytes) -> tuple[int, int] | None:
    """Width and height of the presentation composition segment (type 0x16) among the segments of a packet."""
    at = 0
    while at + 3 <= len(data):
        kind, length = data[at], int.from_bytes(data[at + 1 : at + 3], "big")
        if kind == 0x16 and at + 7 <= len(data):
            return struct.unpack_from(">HH", data, at + 3)
        at += 3 + length
    return None


def dvb_canvas(data: bytes) -> tuple[int, int] | None:
    """Width and height of a DVB display definition segment (type 0x14) among the segments of a packet."""
    at = data.find(0x0F)
    while 0 <= at and at + 6 <= len(data) and data[at] == 0x0F:
        kind, length = data[at + 1], int.from_bytes(data[at + 4 : at + 6], "big")
        if kind == 0x14 and at + 11 <= len(data):
            width, height = struct.unpack_from(">HH", data, at + 7)
            return width + 1, height + 1
        at += 6 + length
    return None


def vobsub_canvas(extradata: bytes | None) -> tuple[int, int] | None:
    """The `size: 720x576` line of a VobSub index, carried in the codec's extradata."""
    for line in (extradata or b"").decode("latin-1").splitlines():
        key, _, value = line.partition(":")
        if key.strip() == "size":
            width, _, height = value.strip(" \0").partition("x")
            if width.isdigit() and height.isdigit():
                return int(width), int(height)
    return None


def xsub_times(data: bytes) -> tuple[float, float] | None:
    """Start and end of an XSUB packet, which begins with `[HH:MM:SS.mmm-HH:MM:SS.mmm]`."""
    if len(data) < 27 or data[0:1] != b"[" or data[13:14] != b"-" or data[26:27] != b"]":
        return None
    times = []
    for part in (data[1:13], data[14:26]):
        fields = part.replace(b".", b":").split(b":")
        if len(fields) != 4 or not all(field.isdigit() for field in fields):
            return None
        hours, minutes, seconds, millis = map(int, fields)
        times.append(hours * 3600 + minutes * 60 + seconds + millis / 1000)
    return times[0], times[1]


class PictureTrack:
    """Turns decoded picture events into PNG files.

    Every event describes the whole screen: the next one (with pictures or clearing) ends it. So one event's pixels
    are held until the next arrives, then written out.
    """

    def __init__(self, emit: PictureFn, folder: Path, canvas: tuple[int, int]):
        self._emit = emit
        self._folder = folder
        self.canvas = canvas
        self._pending: tuple[float, float | None, tuple[int, int], list] | None = None
        self._ready: list[dict] = []
        self._ready_canvas = canvas
        self._sent_at: float | None = None
        self._last_start = 0.0
        self._files = 0

    def add(self, start: float, end: float | None, rects: list[tuple[int, int, np.ndarray]]) -> None:
        """One event; no `rects` means it clears the screen."""
        start = max(start, self._last_start)  # a damaged, out of order time does not break the start order
        self._last_start = start
        self._resolve(start)
        if rects:
            width, height = (min(max(side, 1), MAX_SIDE) for side in self.canvas)
            self._pending = (start, end, (width, height), rects)

    def _resolve(self, next_start: float | None) -> None:
        if self._pending is None:
            return
        start, own_end, canvas, rects = self._pending
        self._pending = None
        end = start + OPEN_PICTURE_MAX if own_end is None or own_end <= start else min(own_end, start + PICTURE_MAX)
        if next_start is not None:
            end = min(end, next_start)
        if _ms(end) <= _ms(start):
            return
        if canvas != self._ready_canvas:
            self._send(False)
            self._ready_canvas = canvas
        for x, y, rgba in rects:
            self._ready.append({
                "start": _ms(start),
                "end": _ms(end),
                "x": x,
                "y": y,
                "width": rgba.shape[1],
                "height": rgba.shape[0],
                "file": str(self._write(rgba)),
            })

    def _write(self, rgba: np.ndarray) -> Path:
        self._files += 1
        path = self._folder / f"{self._files:06}.png"
        temp = path.with_name(f"{path.name}.{os.getpid()}.tmp")
        try:
            write_png(temp, rgba)
            try:
                temp.replace(path)
            except OSError:  # the old picture of an earlier run is still open in the app
                path = path.with_name(f"{path.stem}-{os.getpid()}.png")
                temp.replace(path)
        except OSError as exc:
            with contextlib.suppress(OSError):
                temp.unlink(missing_ok=True)
            raise ValueError(t("subtitle_write_failed", error=exc)) from exc
        return path

    def _send(self, complete: bool) -> None:
        if not self._ready and not complete:
            return
        pictures, self._ready = self._ready, []
        self._sent_at = time.monotonic()
        self._emit(pictures, *self._ready_canvas, complete)

    def flush(self) -> None:
        if self._ready and (self._sent_at is None or time.monotonic() - self._sent_at >= SNAPSHOT_SECONDS):
            self._send(False)

    def finish(self) -> None:
        self._resolve(None)
        self._send(True)


def _picture_folder(out_dir: Path, source_hash: str, index: int) -> Path:
    folder = out_dir / f"pictures-{source_hash}-{index}"
    try:
        folder.mkdir(parents=True, exist_ok=True)
    except OSError as exc:
        raise ValueError(t("subtitle_write_failed", error=exc)) from exc
    for old in [*folder.glob("*.png"), *folder.glob("*.tmp")]:
        with contextlib.suppress(OSError):
            old.unlink()
    return folder


# --- reading ------------------------------------------------------------------------------------------------------


def _video_size(container) -> tuple[int, int] | None:
    for stream in container.streams.video:
        context = stream.codec_context
        if context is not None and context.width > 0 and context.height > 0:
            if not stream.disposition & stream.disposition.attached_pic:
                return context.width, context.height
    return None


def _packets(container, stream):
    """The stream's packets; a damaged tail ends the track there, as playback does."""
    demuxer = container.demux(stream)
    while True:
        try:
            packet = next(demuxer)
        except StopIteration:
            return
        except av.FFmpegError:
            return
        if packet.size:
            yield packet


def extract_subtitles(
    video: Path,
    index: int,
    out_dir: Path | None,
    source_hash: str,
    on_stage: StageFn,
    on_text: TextFn,
    on_pictures: PictureFn,
) -> None:
    """Reads subtitle stream `index` of `video`. A text track calls `on_text` with growing full snapshots, a picture
    track writes PNG files under `out_dir` and calls `on_pictures` with the new ones; the last call is complete."""
    if not video.is_file():
        raise ValueError(t("video_not_found", video=video))
    size = video.stat().st_size
    reported = 0.0
    track: _TextTrack | PictureTrack | None = None

    def on_read(position: int) -> None:
        nonlocal reported
        if track is None:  # still opening: the demuxer may jump to the end of the file
            return
        fraction = position / size if size else 0.0
        if reported + 0.01 <= fraction <= 0.99:
            reported = fraction
            on_stage(STAGE, fraction)
        track.flush()

    try:
        with open_media(video, on_read=on_read) as container:
            stream = next((s for s in container.streams if s.index == index), None)
            kind = None
            if stream is not None and stream.type == "subtitle":
                codec = codec_name(stream)
                kind = subtitle_kind(codec)
            if kind is None:
                raise ValueError(t("not_subtitle_track", index=index))
            if kind == "picture" and out_dir is None:
                raise ValueError(t("subtitle_out_dir_required"))
            for other in container.streams:
                if other.index != index:
                    other.discard = av.stream.Discard.all
            context = stream.codec_context
            raw_start = container.start_time
            origin = raw_start / av.time_base if raw_start is not None and abs(raw_start) < 10**15 else 0.0
            time_base = float(stream.time_base)

            video_size = _video_size(container)
            canvas = DEFAULT_CANVAS
            if codec == "dvd_subtitle":
                canvas = vobsub_canvas(context.extradata) or video_size or DEFAULT_CANVAS
            elif codec != "dvb_subtitle":
                canvas = video_size or DEFAULT_CANVAS

            on_stage(STAGE, None)
            if kind == "text":
                track = _TextTrack(on_text, literal_blocks=codec not in ("ass", "ssa"))
            else:
                track = PictureTrack(on_pictures, _picture_folder(out_dir, source_hash, index), canvas)

            last_ts: tuple[int, int] | None = None
            # VobSub splits a subpicture over packets of which only the first has a time: all of them are decoded.
            for packet in _packets(container, stream):
                ts = packet.pts if packet.pts is not None else packet.dts
                if ts is not None:
                    last_ts = (ts, packet.duration or 0)
                if kind == "text" and ts is None:
                    continue
                data = bytes(packet) if kind == "picture" else b""
                if codec == "hdmv_pgs_subtitle":
                    track.canvas = pgs_canvas(data) or track.canvas
                elif codec == "dvb_subtitle":
                    track.canvas = dvb_canvas(data) or track.canvas
                try:
                    sub = context.decode2(packet)
                except (av.FFmpegError, ValueError):
                    continue  # a damaged event
                if sub is None:
                    continue
                if kind == "text":
                    at = ts * time_base - origin
                    duration = packet.duration or 0
                    track.add(sub, at, at + duration * time_base if duration > 0 else None)
                else:
                    _add_picture(track, codec, sub, data, last_ts, time_base, origin)
                track.flush()
            on_stage(STAGE, 1.0)
            track.finish()
    except (av.FFmpegError, OSError) as exc:
        if isinstance(exc, BrokenPipeError):
            raise
        raise ValueError(t("media_read_failed", error=exc)) from exc


def _add_picture(track, codec, sub, data, last_ts, time_base, origin) -> None:
    if codec == "xsub":
        # XSUB carries its own times; AVI numbers the packets 0, 1, 2...
        times = xsub_times(data)
        if times is None:
            return
        start, end = times[0] - origin, times[1] - origin
    else:
        if sub.pts != _NO_PTS:
            base = sub.pts / av.time_base - origin
        elif last_ts is not None:
            base = last_ts[0] * time_base - origin
        else:
            return  # nothing says when
        shown_from, shown_to = sub.start_display_time, sub.end_display_time
        start = base + shown_from / 1000
        end = None
        if shown_from < shown_to != _NO_END:
            end = base + shown_to / 1000
        elif codec != "hdmv_pgs_subtitle" and last_ts is not None and last_ts[1] > 0:
            end = base + last_ts[1] * time_base
    rects = bitmaps(sub.rects)
    if rects is not None:
        track.add(start, end, rects)
