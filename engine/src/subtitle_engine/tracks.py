"""Opening a media file safely with PyAV and listing its audio and subtitle streams (nothing is decoded)."""
import contextlib
import os
from collections.abc import Callable, Iterator
from pathlib import Path

import av

from .i18n import t

TEXT_SUBTITLE_CODECS = frozenset({"subrip", "ass", "ssa", "mov_text", "webvtt", "text"})
PICTURE_SUBTITLE_CODECS = frozenset({"hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle", "xsub"})

# ISO 639-1 codes, and every ISO 639-2 code (bibliographic and terminology) that has one.
_ISO_639 = (
    "aa:aar ab:abk ae:ave af:afr ak:aka am:amh an:arg ar:ara as:asm av:ava ay:aym az:aze ba:bak be:bel bg:bul bh:bih "
    "bi:bis bm:bam bn:ben bo:tib,bod br:bre bs:bos ca:cat ce:che ch:cha co:cos cr:cre cs:cze,ces cu:chu cv:chv "
    "cy:wel,cym da:dan de:ger,deu dv:div dz:dzo ee:ewe el:gre,ell en:eng eo:epo es:spa et:est eu:baq,eus fa:per,fas "
    "ff:ful fi:fin fj:fij fo:fao fr:fre,fra fy:fry ga:gle gd:gla gl:glg gn:grn gu:guj gv:glv ha:hau he:heb hi:hin "
    "ho:hmo hr:hrv,scr ht:hat hu:hun hy:arm,hye hz:her ia:ina id:ind ie:ile ig:ibo ii:iii ik:ipk io:ido is:ice,isl "
    "it:ita iu:iku ja:jpn jv:jav ka:geo,kat kg:kon ki:kik kj:kua kk:kaz kl:kal km:khm kn:kan ko:kor kr:kau ks:kas "
    "ku:kur kv:kom kw:cor ky:kir la:lat lb:ltz lg:lug li:lim ln:lin lo:lao lt:lit lu:lub lv:lav mg:mlg mh:mah "
    "mi:mao,mri mk:mac,mkd ml:mal mn:mon mr:mar ms:may,msa mt:mlt my:bur,mya na:nau nb:nob nd:nde ne:nep ng:ndo "
    "nl:dut,nld nn:nno no:nor nr:nbl nv:nav ny:nya oc:oci oj:oji om:orm or:ori os:oss pa:pan pi:pli pl:pol ps:pus "
    "pt:por qu:que rm:roh rn:run ro:rum,ron,mol ru:rus rw:kin sa:san sc:srd sd:snd se:sme sg:sag si:sin sk:slo,slk "
    "sl:slv sm:smo sn:sna so:som sq:alb,sqi sr:srp,scc ss:ssw st:sot su:sun sv:swe sw:swa ta:tam te:tel tg:tgk th:tha "
    "ti:tir tk:tuk tl:tgl tn:tsn to:ton tr:tur ts:tso tt:tat tw:twi ty:tah ug:uig uk:ukr ur:urd uz:uzb ve:ven vi:vie "
    "vo:vol wa:wln wo:wol xh:xho yi:yid yo:yor za:zha zh:chi,zho zu:zul"
)
_ISO_639_1 = {
    code: entry.partition(":")[0]
    for entry in _ISO_639.split()
    for code in [entry.partition(":")[0], *entry.partition(":")[2].split(",")]
}


def language_code(tag: str | None) -> str | None:
    """The ISO 639-1 code of a container language tag, else the tag lowercased; None for none or `und`."""
    value = (tag or "").strip().lower()
    primary = value.replace("_", "-").partition("-")[0]
    if primary in ("", "und"):
        return None
    return _ISO_639_1.get(primary, value)


class _WatchedFile:
    """A read-only file that reports the position after every read, so long reads can show progress."""

    def __init__(self, file, on_read: Callable[[int], None]):
        self._file = file
        self._on_read = on_read
        self.name = file.name

    def read(self, size: int = -1) -> bytes:
        data = self._file.read(size)
        self._on_read(self._file.tell())
        return data

    def seek(self, offset: int, whence: int = os.SEEK_SET) -> int:
        return self._file.seek(offset, whence)

    def tell(self) -> int:
        return self._file.tell()


@contextlib.contextmanager
def open_media(path: Path, on_read: Callable[[int], None] | None = None) -> Iterator["av.container.InputContainer"]:
    """Opens only `path`: the demuxer gets the already opened file and may not open other files or URLs."""
    with path.open("rb") as file:
        source = file if on_read is None else _WatchedFile(file, on_read)
        with av.open(source, options={"protocol_whitelist": "pipe"}, metadata_errors="replace") as container:
            yield container


def codec_name(stream) -> str:
    """FFmpeg's codec name (`aac`, `subrip`, `hdmv_pgs_subtitle`), not the name of the decoder that reads it."""
    context = stream.codec_context
    return "unknown" if context is None else context.codec.canonical_name


def subtitle_kind(codec: str) -> str | None:
    """"text", "picture", or None for a codec the engine does not read (teletext, unknown ones)."""
    if codec in TEXT_SUBTITLE_CODECS:
        return "text"
    if codec in PICTURE_SUBTITLE_CODECS:
        return "picture"
    return None


def _flag(stream, name: str) -> bool:
    return bool(stream.disposition & getattr(av.stream.Disposition, name))


def _common(stream) -> dict:
    return {
        "index": stream.index,
        "language": language_code(stream.metadata.get("language")),
        "title": stream.metadata.get("title", "").strip() or None,
        "codec": codec_name(stream),
    }


def list_tracks(path: Path) -> tuple[list[dict], list[dict]]:
    """The audio and the subtitle streams of `path`, in container order."""
    if not path.is_file():
        raise ValueError(t("video_not_found", video=path))
    audio: list[dict] = []
    subtitle: list[dict] = []
    try:
        with open_media(path) as container:
            for stream in container.streams:
                if stream.type == "audio":
                    context = stream.codec_context
                    audio.append({
                        **_common(stream),
                        "channels": 0 if context is None else context.channels,
                        "default": _flag(stream, "default"),
                    })
                elif stream.type == "subtitle" and (kind := subtitle_kind(codec_name(stream))):
                    subtitle.append({
                        **_common(stream),
                        "kind": kind,
                        "default": _flag(stream, "default"),
                        "forced": _flag(stream, "forced"),
                    })
    except (av.FFmpegError, OSError) as exc:
        raise ValueError(t("media_read_failed", error=exc)) from exc
    return audio, subtitle
