"""`tracks`, `extract-subtitles` and `--audio-track`, against small files built with PyAV.

PGS has no FFmpeg encoder, so the picture track is a hand-made `.sup` (also stream-copied into Matroska).
"""
import io
import json
import struct
import zlib
from fractions import Fraction
from pathlib import Path

import av
import numpy as np
import pytest
from av.subtitles.subtitle import SubtitleSet
from conftest import read_wav

from subtitle_engine import cli, embedded, pipeline
from subtitle_engine.tracks import language_code

ASS_HEADER = (
    b"[Script Info]\nScriptType: v4.00+\n\n[V4+ Styles]\nFormat: Name, Fontname\nStyle: Default,Arial\n\n"
    b"[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n"
)


def run(argv, capsys):
    code = cli.main(argv)
    return code, [json.loads(line) for line in capsys.readouterr().out.splitlines()]


def _text_packet(stream, start_ms: int, length_ms: int, data: bytes) -> av.Packet:
    packet = av.Packet(data)
    packet.stream = stream
    packet.time_base = Fraction(1, 1000)
    packet.pts = packet.dts = start_ms
    packet.duration = length_ms
    return packet


def make_media(path: Path, subtitle_streams: list[tuple[str, list[tuple[int, int, str]]]]) -> Path:
    """Video-less file with two mono audio tracks (English 1 s, Turkish 3 s) followed by the subtitle tracks."""
    with av.open(str(path), "w") as out:
        audio = []
        for language, seconds in (("eng", 1), ("tur", 3)):
            stream = out.add_stream("aac", rate=16_000, layout="mono")
            stream.metadata["language"] = language
            audio.append((stream, seconds))
        audio[1][0].metadata["title"] = "Director"
        subtitles = []
        for codec, events in subtitle_streams:
            stream = out.add_stream(codec)
            stream.codec_context.subtitle_header = ASS_HEADER  # every text encoder needs one to open
            stream.metadata["language"] = "ger"
            subtitles.append((codec, stream, events))
        for codec, stream, events in subtitles:
            for order, (start, length, text) in enumerate(events):
                if codec == "ass":
                    data = f"{order},0,Default,,0,0,0,,{text}".encode()
                elif codec == "mov_text":
                    data = struct.pack(">H", len(text.encode())) + text.encode()
                else:
                    data = text.encode()
                out.mux(_text_packet(stream, start, length, data))
        for stream, seconds in audio:
            for i in range(seconds * 10):
                frame = av.AudioFrame.from_ndarray(np.zeros((1, 1600), np.float32), format="fltp", layout="mono")
                frame.sample_rate = 16_000
                frame.pts = i * 1600
                out.mux(stream.encode(frame))
            out.mux(stream.encode())
    return path


@pytest.fixture
def movie(tmp_path) -> Path:
    return make_media(
        tmp_path / "Film şarkı.mkv",
        [
            ("srt", [(500, 700, "Merhaba <i>dünya</i>"), (2000, 500, "{not a tag} iki\nsatır")]),
            ("ass", [(1000, 500, r"{\an8}Üst {note}yazı\Nalt"), (1600, 300, r"{\p1}m 0 0 l 9 9{\p0}")]),
        ],
    )


def _segment(pts: float, kind: int, body: bytes) -> bytes:
    return b"PG" + struct.pack(">II", round(pts * 90_000), 0) + bytes([kind]) + struct.pack(">H", len(body)) + body


def _pcs(state: int, number: int, shown: bool) -> bytes:
    body = struct.pack(">HHBHBBBB", 320, 240, 0x10, number, state, 0, 0, int(shown))
    return body + struct.pack(">HBBHH", 0, 0, 0, 10, 20) if shown else body


def make_sup(captions: list[tuple[float, float | None]]) -> bytes:
    """A 2x1 white picture at (10, 20) on a 320x240 canvas per (start, clear time or None)."""
    data = b""
    for number, (start, clear) in enumerate(captions):
        data += _segment(start, 0x16, _pcs(0x80, number * 2, True))
        data += _segment(start, 0x17, bytes([1, 0, 0, 10, 0, 20, 0, 2, 0, 1]))
        data += _segment(start, 0x14, bytes([0, 0, 1, 235, 128, 128, 255]))  # colour 1: opaque white
        data += _segment(start, 0x15, bytes([0, 0, 0, 0xC0, 0, 0, 8, 0, 2, 0, 1, 1, 1, 0, 0]))
        data += _segment(start, 0x80, b"")
        if clear is not None:
            data += _segment(clear, 0x16, _pcs(0, number * 2 + 1, False)) + _segment(clear, 0x80, b"")
    return data


def read_png(path: str) -> np.ndarray:
    data = Path(path).read_bytes()
    assert data[:8] == b"\x89PNG\r\n\x1a\n"
    width, height = struct.unpack(">II", data[16:24])
    assert data[24:26] == bytes([8, 6])  # 8 bit RGBA
    length = struct.unpack(">I", data[33:37])[0]
    rows = np.frombuffer(zlib.decompress(data[41 : 41 + length]), np.uint8).reshape(height, width * 4 + 1)
    return rows[:, 1:].reshape(height, width, 4)


@pytest.fixture
def sup(tmp_path) -> Path:
    path = tmp_path / "pictures.sup"
    path.write_bytes(make_sup([(1.0, 2.5), (3.0, None), (4.0, 5.0), (6.0, None)]))
    return path


@pytest.fixture
def pgs_movie(tmp_path, sup) -> Path:
    path = tmp_path / "pgs.mkv"
    with av.open(str(sup)) as source, av.open(str(path), "w") as out:
        audio = out.add_stream("aac", rate=16_000, layout="mono")
        track = out.add_stream_from_template(source.streams[0])
        frame = av.AudioFrame.from_ndarray(np.zeros((1, 16_000), np.float32), format="fltp", layout="mono")
        frame.sample_rate = 16_000
        frame.pts = 0
        out.mux(audio.encode(frame))
        out.mux(audio.encode())
        for packet in source.demux(source.streams[0]):
            if packet.size:
                packet.stream = track
                out.mux(packet)
    return path


def test_language_codes():
    assert [language_code(x) for x in ("eng", "TUR", "ger", "deu", "fre", "en-US", "en", "qaa", "und", "", None)] == [
        "en", "tr", "de", "de", "fr", "en", "en", "qaa", None, None, None,
    ]


def test_tracks_lists_streams_in_container_order(movie, capsys):
    code, events = run(["tracks", str(movie), "--json"], capsys)
    assert code == 0 and len(events) == 1
    event = events[0]
    assert event["event"] == "tracks"
    assert [(a["index"], a["language"], a["title"], a["codec"], a["channels"]) for a in event["audio"]] == [
        (0, "en", None, "aac", 1),
        (1, "tr", "Director", "aac", 1),
    ]
    assert [(s["index"], s["language"], s["codec"], s["kind"], s["forced"]) for s in event["subtitles"]] == [
        (2, "de", "subrip", "text", False),
        (3, "de", "ass", "text", False),
    ]
    assert set(event["audio"][0]) == {"index", "language", "title", "codec", "channels", "default"}
    assert set(event["subtitles"][0]) == {"index", "language", "title", "codec", "kind", "default", "forced"}


def test_tracks_names_picture_tracks(pgs_movie, capsys):
    code, events = run(["tracks", str(pgs_movie), "--json"], capsys)
    assert code == 0
    assert [(s["index"], s["codec"], s["kind"]) for s in events[0]["subtitles"]] == [(1, "hdmv_pgs_subtitle", "picture")]


def test_extract_text_subtitles(movie, capsys):
    code, events = run(["extract-subtitles", str(movie), "--track", "2", "--json"], capsys)
    assert code == 0
    fractions = [e["fraction"] for e in events if e["event"] == "stage"]
    assert fractions[0] is None and fractions[-1] == 1.0
    assert all(b - a >= 0.0099 for a, b in zip(fractions[1:-1], fractions[2:-1]))
    snapshots = [e for e in events if e["event"] == "subtitles"]
    assert events[-1] == snapshots[-1] and events[-1]["complete"] is True
    assert [e["complete"] for e in snapshots[:-1]] == [False] * (len(snapshots) - 1) and len(snapshots) >= 2
    assert all(e["track"] == 2 for e in snapshots)
    assert events[-1]["sentences"] == [
        {"id": 1, "start": 0.5, "end": 1.2, "text": "Merhaba dünya", "speaker": None, "words": []},
        {"id": 2, "start": 2.0, "end": 2.5, "text": "{not a tag} iki satır", "speaker": None, "words": []},
    ]


def test_extract_ass_drops_markup_comments_and_drawings(movie, capsys):
    code, events = run(["extract-subtitles", str(movie), "--track", "3", "--json"], capsys)
    assert code == 0
    assert [(s["start"], s["text"]) for s in events[-1]["sentences"]] == [(1.0, "Üst yazı alt")]


def test_extract_mov_text_from_mp4_and_srt_without_json(tmp_path, capsys):
    path = make_media(tmp_path / "clip.mp4", [("mov_text", [(0, 800, "First"), (1500, 500, "Second")])])
    assert cli.main(["extract-subtitles", str(path), "--track", "2"]) == 0
    assert capsys.readouterr().out == (
        "1\n00:00:00,000 --> 00:00:00,800\nFirst\n\n2\n00:00:01,500 --> 00:00:02,000\nSecond\n"
    )


@pytest.mark.parametrize("container", ["sup", "mkv"])
def test_extract_pictures(container, sup, pgs_movie, tmp_path, capsys):
    source, index = (sup, 0) if container == "sup" else (pgs_movie, 1)
    out = tmp_path / "out"
    code, events = run(["extract-subtitles", str(source), "--track", str(index), "-o", str(out), "--json"], capsys)
    assert code == 0, events
    batches = [e for e in events if e["event"] == "pictures"]
    assert events[-1] == batches[-1] and events[-1]["complete"] is True
    assert all((e["track"], e["width"], e["height"]) == (index, 320, 240) for e in batches)
    pictures = [p for e in batches for p in e["pictures"]]
    # Times are relative to the container start: 0 for the Matroska file (audio starts there), 1 s for the .sup.
    offset = 1.0 if container == "sup" else 0.0
    assert [(p["start"] + offset, p["end"] + offset) for p in pictures] == [
        (1.0, 2.5), (3.0, 4.0), (4.0, 5.0), (6.0, 36.0),
    ]
    assert all((p["x"], p["y"], p["width"], p["height"]) == (10, 20, 2, 1) for p in pictures)
    folder = out.resolve() / f"pictures-{pipeline.source_hash(source.resolve())}-{index}"
    assert [Path(p["file"]) for p in pictures] == [folder / f"{n:06}.png" for n in range(1, 5)]
    rgba = read_png(pictures[0]["file"])
    assert rgba.shape == (1, 2, 4)
    assert (rgba[..., 3] == 255).all() and (rgba[..., :3] >= 250).all()


def test_pictures_run_again_replaces_the_files(sup, tmp_path, capsys):
    argv = ["extract-subtitles", str(sup), "--track", "0", "-o", str(tmp_path / "out"), "--json"]
    first = run(argv, capsys)[1]
    second = run(argv, capsys)[1]
    assert first[-1]["pictures"] == second[-1]["pictures"]
    assert not list((tmp_path / "out").rglob("*.tmp"))


def test_palette_is_argb_with_straight_alpha_and_unknown_indices_are_transparent():
    palette = np.array([0x00000000, 0xFF102030, 0x80FF0000], np.uint32).tobytes()
    rgba = embedded.pal8_to_rgba(bytes([0, 1, 2, 9, 2, 1, 0]), 4, 3, 2, palette)
    assert rgba.tolist() == [
        [[0, 0, 0, 0], [16, 32, 48, 255], [255, 0, 0, 128]],
        [[255, 0, 0, 128], [16, 32, 48, 255], [0, 0, 0, 0]],
    ]


def test_vobsub_bitmap_is_read_with_its_palette():
    """A hand-made 4x2 subpicture at (8, 6): colour 1 of the index's palette, shown until the stop command."""
    rle = bytes([0x11, 0x11])  # one run of four pixels of colour 1 per line
    control = 4 + len(rle)
    start = bytes([0x01, 0x03, 0x32, 0x10, 0x04, 0xFF, 0xF0, 0x05, 0x00, 0x80, 0x0B, 0x00, 0x60, 0x07])
    start += bytes([0x06, 0x00, 0x04, 0x00, 0x05, 0xFF])
    stop_at = control + 4 + len(start)
    body = rle + struct.pack(">HH", 0, stop_at) + start + struct.pack(">HH", 100, stop_at) + b"\x02\xff"
    packet = av.Packet(struct.pack(">HH", 4 + len(body), control) + body)
    packet.pts = 0
    packet.time_base = Fraction(1, 1000)
    decoder = av.codec.CodecContext.create("dvdsub", "r")
    decoder.extradata = ("size: 720x576\npalette: " + ", ".join(["000000", "ff0000"] + ["00ff00"] * 14) + "\n").encode()
    [(x, y, rgba)] = embedded.bitmaps(decoder.decode2(packet).rects)
    assert (x, y, rgba.shape) == (8, 6, (2, 4, 4))
    assert (rgba == rgba[0, 0]).all() and rgba[0, 0, 3] == 255
    assert rgba[0, 0, 0] > 200 and rgba[0, 0, 1] < 60 and rgba[0, 0, 2] < 60  # red


def test_picture_events_replace_each_other(tmp_path):
    sent = []
    track = embedded.PictureTrack(lambda p, w, h, c: sent.append((p, w, h, c)), tmp_path, (720, 576))
    rects = [(0, 0, np.full((1, 1, 4), 255, np.uint8))]
    track.add(1.0, None, rects)
    track.add(1.0, 2.0, rects)  # same start: replaces
    track.add(1.5, None, [])  # clears before the own end
    track.add(3.0, 900.0, rects)  # an absurd end is capped
    track.add(400.0, None, rects)
    track.canvas = (1920, 1080)
    track.add(500.0, None, rects)
    track.finish()
    times = [(p["start"], p["end"], w) for batch, w, _, _ in sent for p in batch]
    assert times == [(1.0, 1.5, 720), (3.0, 303.0, 720), (400.0, 430.0, 720), (500.0, 530.0, 1920)]
    assert [c for *_, c in sent][-1] is True and not any(c for *_, c in sent[:-1])


def test_canvas_and_time_readers():
    assert embedded.vobsub_canvas(b"# VobSub\nsize: 720x480\npalette: 000000\n\0") == (720, 480)
    assert embedded.vobsub_canvas(None) is None
    dds = bytes([0x0F, 0x14, 0, 1, 0, 5, 0]) + struct.pack(">HH", 1919, 1079)
    assert embedded.dvb_canvas(bytes([0x20, 0x00]) + dds) == (1920, 1080)
    assert embedded.dvb_canvas(b"\x0f\x80\x00\x01\x00\x00") is None
    assert embedded.pgs_canvas(bytes([0x17, 0, 1, 0]) + bytes([0x16, 0, 11]) + _pcs(0, 0, False)) == (320, 240)
    assert embedded.xsub_times(b"[00:01:02.500-01:00:00.001]rest") == (62.5, 3600.001)
    assert embedded.xsub_times(b"[00:01:0x.500-01:00:00.001]") is None


def test_snapshot_events_are_throttled(monkeypatch):
    clock = [0.0]
    monkeypatch.setattr(embedded.time, "monotonic", lambda: clock[0])
    sent = []
    track = embedded._TextTrack(lambda s, c: sent.append((len(s), c)), literal_blocks=False)
    subtitle = SubtitleSet.create(b"0,0,Default,,0,0,0,,x", 0, 100)
    for now in (0.0, 0.1, 0.2, 0.6, 0.7):
        clock[0] = now
        track.add(subtitle, now, None)
        track.flush()
    track.finish()
    assert sent == [(1, False), (4, False), (5, True)]


@pytest.mark.parametrize("lang,fragment", [("tr", "altyazı izi"), ("en", "subtitle track")])
def test_extract_errors_are_localized(movie, capsys, lang, fragment):
    for index in ("0", "9"):  # an audio stream, no such stream
        code, events = run(["--lang", lang, "extract-subtitles", str(movie), "--track", index, "--json"], capsys)
        assert code == 1
        assert [e["event"] for e in events] == ["error"] and fragment in events[0]["message"]


@pytest.mark.parametrize("lang,fragment", [("tr", "--out-dir"), ("en", "output folder")])
def test_picture_track_needs_out_dir(sup, capsys, lang, fragment):
    code, events = run(["extract-subtitles", str(sup), "--track", "0", "--lang", lang, "--json"], capsys)
    assert code == 1 and [e["event"] for e in events] == ["error"]
    assert fragment in events[0]["message"]


@pytest.mark.parametrize("command", [["tracks"], ["extract-subtitles", "--track", "0"]])
def test_missing_and_unreadable_files(tmp_path, capsys, command):
    junk = tmp_path / "junk.mkv"
    junk.write_bytes(b"not a video" * 100)
    for path in (junk, tmp_path / "yok.mkv"):
        code, events = run([command[0], str(path), *command[1:], "--lang", "en", "--json"], capsys)
        assert code == 1 and [e["event"] for e in events] == ["error"]
        assert events[0]["message"].startswith(("Could not read the file", "Video not found"))


def test_a_media_file_cannot_open_other_files(movie, tmp_path, capsys):
    playlist = tmp_path / "list.m3u8"
    playlist.write_text(f"#EXTM3U\n#EXTINF:3,\n{movie.name}\n#EXT-X-ENDLIST\n", encoding="utf-8")
    code, events = run(["tracks", str(playlist), "--json"], capsys)
    assert code == 1 and events[0]["event"] == "error"


def test_extract_audio_of_one_track(movie, tmp_path, capsys):
    out = tmp_path / "out"

    def extract(*extra):
        code, events = run(["extract-audio", str(movie), "-o", str(out), "--json", *extra], capsys)
        assert code == 0, events
        return Path(events[-1]["audio"]), [e["fraction"] for e in events if e["event"] == "stage"]

    second, _ = extract("--audio-track", "1")
    assert second.name == pipeline.wav_path_for(movie.resolve(), out).name.replace(".wav", ".a1.wav")
    assert read_wav(second)[:2] == (16_000, 1) and read_wav(second)[2] == pytest.approx(3, abs=0.2)
    marker = json.loads(second.with_name(second.name + ".source.json").read_text(encoding="utf-8"))
    assert marker["audio_track"] == 1
    first, _ = extract("--audio-track", "0")
    assert first.name.endswith(".a0.wav") and read_wav(first)[2] == pytest.approx(1, abs=0.2)
    assert extract("--audio-track", "1") == (second, [1.0])  # reused
    default, stages = extract()
    assert default == pipeline.wav_path_for(movie.resolve(), out) and stages[0] is None
    assert "audio_track" not in json.loads(default.with_name(default.name + ".source.json").read_text("utf-8"))


@pytest.mark.parametrize("command", ["extract-audio", "transcribe", "preview"])
@pytest.mark.parametrize("lang,fragment", [("tr", "ses izi"), ("en", "audio track")])
def test_wrong_audio_track_fails_before_any_work(movie, tmp_path, capsys, monkeypatch, command, lang, fragment):
    monkeypatch.setattr("subtitle_engine.models.needs_download", lambda model_id: pytest.fail("download checked"))
    out = tmp_path / "out"
    target = ["--output", str(out)] if command == "preview" else ["-o", str(out)]
    code, events = run([command, str(movie), *target, "--audio-track", "2", "--lang", lang, "--json"], capsys)
    assert code == 1 and [e["event"] for e in events] == ["error"] and fragment in events[0]["message"]
    assert not out.exists()


def test_transcribe_uses_the_chosen_track(movie, tmp_path, capsys, monkeypatch):
    from conftest import make_words

    from subtitle_engine.models import Transcript

    heard = []

    class Fake:
        def transcribe(self, audio, language=None, on_progress=None):
            heard.append(audio)
            return Transcript(language="tr", duration=3.0, words=make_words("Merhaba."))

    monkeypatch.setattr("subtitle_engine.transcribe.FasterWhisperTranscriber", lambda model: Fake())
    monkeypatch.setattr("subtitle_engine.models.needs_download", lambda model_id: False)
    out = tmp_path / "out"
    code, events = run(["transcribe", str(movie), "-o", str(out), "--audio-track", "1", "--json"], capsys)
    assert code == 0, events
    assert heard[0].name.endswith(".a1.wav") and events[-1]["audio"] == str(heard[0])
    assert Path(events[-1]["outputs"][0]).name == f"{movie.stem}.srt"


def test_preview_takes_the_chosen_track(movie, tmp_path):
    output = tmp_path / "preview.mp4"
    assert cli.main(["preview", str(movie), "--output", str(output), "--audio-track", "1"]) == 0
    with av.open(io.BytesIO(output.read_bytes())) as result:
        assert len(result.streams.audio) == 1
        assert result.duration / av.time_base == pytest.approx(3, abs=0.2)
