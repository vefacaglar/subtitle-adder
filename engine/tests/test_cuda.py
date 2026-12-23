"""Tests for automatic CUDA runtime discovery and wheel extraction."""
import hashlib
import io
import os
import re
import sys
import time
import zipfile
from pathlib import Path

import pytest

from subtitle_engine import cuda, llama, models, translate
from subtitle_engine.models import Sentence


def _make_fake_wheel(subdir: str, lib_folder: str, filename: str, payload: bytes = b"dll-bytes") -> tuple[bytes, str]:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        zf.writestr(f"nvidia/{subdir}/{lib_folder}/{filename}", payload)
        zf.writestr(f"nvidia/{subdir}/include/header.h", b"// ignored")
    raw = buf.getvalue()
    return raw, hashlib.sha256(raw).hexdigest()


def test_every_pinned_checksum_is_a_sha256():
    pinned = [w.sha256 for wheels in cuda._CUDA_WHEELS.values() for w in wheels]
    pinned += [a.sha256 for a in llama._LLAMA_ARCHIVES.values()]

    assert len(pinned) == 9
    assert [digest for digest in pinned if not re.fullmatch(r"[0-9a-f]{64}", digest)] == []


def test_cuda_cache_dir_respects_env_override(monkeypatch, tmp_path):
    custom = tmp_path / "custom-cuda"
    monkeypatch.setenv(cuda.CUDA_DIR_ENV_VAR, str(custom))
    assert cuda.cuda_cache_dir() == custom


def test_ensure_cuda_downloads_and_extracts_wheel_binaries(monkeypatch, tmp_path):
    cache_dir = tmp_path / "cuda-cache"
    monkeypatch.setenv(cuda.CUDA_DIR_ENV_VAR, str(cache_dir))
    monkeypatch.setattr(cuda, "sys", type("FakeSys", (), {"platform": "win32", "path": []})())

    raw_whl, sha = _make_fake_wheel("cublas", "bin", "cublas64_12.dll")
    fake_wheel = cuda._CudaWheel(subdir="cublas", url="https://example.invalid/cublas.whl", sha256=sha, size=len(raw_whl))
    monkeypatch.setitem(cuda._CUDA_WHEELS, "win32", (fake_wheel,))
    monkeypatch.setattr(cuda, "needs_cuda_download", lambda: True)
    monkeypatch.setattr(cuda, "register_libraries", type("FakeCacheFn", (), {"__call__": lambda self: None, "cache_clear": lambda self: None})())
    monkeypatch.setattr(cuda, "cuda_usable", type("FakeUsableFn", (), {"__call__": lambda self: True, "cache_clear": lambda self: None})())
    monkeypatch.setattr(cuda.urllib.request, "urlopen", lambda url, timeout=60: io.BytesIO(raw_whl))

    progress: list[float] = []
    assert cuda.ensure_cuda(on_progress=progress.append) is True
    assert (cache_dir / "nvidia" / "cublas" / "bin" / "cublas64_12.dll").read_bytes() == b"dll-bytes"
    assert not (cache_dir / "nvidia" / "cublas" / "include" / "header.h").exists()
    assert progress[-1] == 1.0


def test_ensure_cuda_returns_false_on_network_error(monkeypatch, tmp_path):
    monkeypatch.setenv(cuda.CUDA_DIR_ENV_VAR, str(tmp_path / "cuda-cache"))
    monkeypatch.setattr(cuda, "needs_cuda_download", lambda: True)

    def fail_open(url, timeout=60):
        raise OSError("network unreachable")

    monkeypatch.setattr(cuda.urllib.request, "urlopen", fail_open)
    assert cuda.ensure_cuda() is False


def test_needs_cuda_download_is_false_in_strict_offline_mode(monkeypatch):
    monkeypatch.setenv(models.OFFLINE_ENV_VAR, "1")
    monkeypatch.setattr(cuda, "has_nvidia_gpu", lambda: True)
    monkeypatch.setattr(cuda, "cuda_usable", lambda: False)
    assert cuda.needs_cuda_download() is False


def test_translator_falls_back_to_cpu_on_cuda_library_error(monkeypatch):
    loads: list[str] = []

    class BrokenThenWorkingCt2:
        def __init__(self, device: str):
            self.device = device

        def translate_batch(self, source, **kwargs):
            if self.device == "cuda":
                raise RuntimeError("Library cublas64_12.dll is not found")
            from types import SimpleNamespace
            return [SimpleNamespace(hypotheses=[["hola"]]) for _ in source]

    monkeypatch.setattr(cuda, "cuda_usable", lambda: True)
    monkeypatch.setattr(models, "model_dir", lambda mid: Path("/cache") / mid)
    monkeypatch.setattr(
        translate,
        "_load_tokenizer",
        lambda directory, model_id: type("Tok", (), {"encode": lambda self, t: t.split(), "decode": lambda self, t: " ".join(t)})(),
    )
    monkeypatch.setattr(
        translate,
        "_load_ct2_translator",
        lambda path, device, compute_type: (loads.append(device), BrokenThenWorkingCt2(device))[1],
    )

    tr = translate.Ct2Translator("madlad-3b")
    out = tr.translate([Sentence(id=1, start=0.0, end=1.0, text="Merhaba.")], "es")

    assert loads == ["cuda", "cpu"]
    assert out[0].text == "hola"


_REAL_NEEDS_CUDA_DOWNLOAD = cuda.needs_cuda_download  # conftest stubs it for every test


def test_stale_temps_of_killed_downloads_are_removed_and_live_ones_kept(monkeypatch, tmp_path):
    monkeypatch.setenv(cuda.CUDA_DIR_ENV_VAR, str(tmp_path))
    monkeypatch.setattr(cuda, "sys", type("FakeSys", (), {"platform": "win32"})())
    monkeypatch.setattr(cuda, "has_nvidia_gpu", lambda: False)
    lib_dir = tmp_path / "nvidia" / "cublas" / "bin"
    lib_dir.mkdir(parents=True)
    stale = [tmp_path / ".cublas.whl.tmp", tmp_path / ".cudnn.123.whl.tmp", lib_dir / "cublas64_12.dll.123.part"]
    kept = [tmp_path / ".cublas.456.whl.tmp", lib_dir / "cublas64_12.dll.456.part",
            tmp_path / ".other.123.whl.tmp", lib_dir / "cublas64_12.dll"]
    for path in stale + kept:
        path.write_bytes(b"x")
    old = time.time() - cuda._STALE_AFTER - 60
    for path in stale + kept[2:]:
        os.utime(path, (old, old))

    assert _REAL_NEEDS_CUDA_DOWNLOAD() is False

    assert [p for p in stale if p.exists()] == []
    assert all(p.exists() for p in kept)


def test_download_temp_is_private_to_the_process(monkeypatch, tmp_path):
    monkeypatch.setenv(cuda.CUDA_DIR_ENV_VAR, str(tmp_path))
    monkeypatch.setattr(cuda, "sys", type("FakeSys", (), {"platform": "win32", "stderr": sys.stderr, "path": []})())
    monkeypatch.setitem(cuda._CUDA_WHEELS, "win32", (cuda._CudaWheel("cublas", "https://example.invalid/w", "0" * 64, 3),))
    monkeypatch.setattr(cuda, "needs_cuda_download", lambda: True)
    seen: list[str] = []

    class Response(io.BytesIO):
        def read(self, size=-1):
            seen.extend(p.name for p in tmp_path.glob(".*.tmp"))
            return super().read(size)

    monkeypatch.setattr(cuda.urllib.request, "urlopen", lambda url, timeout=60: Response(b"bad"))

    assert cuda.ensure_cuda() is False  # the checksum does not match
    assert set(seen) == {f".cublas.{os.getpid()}.whl.tmp"}
    assert list(tmp_path.glob(".*")) == []


def test_an_interrupted_extraction_leaves_no_library(monkeypatch, tmp_path):
    monkeypatch.setattr(cuda, "sys", type("FakeSys", (), {"platform": "win32"})())
    whl = tmp_path / "w.whl"
    with zipfile.ZipFile(whl, "w") as zf:
        zf.writestr("nvidia/cudnn/bin/cudnn64_9.dll", b"main")
        zf.writestr("nvidia/cudnn/bin/cudnn_ops64_9.dll", b"ops")
    real_replace = os.replace
    renamed: list[str] = []

    def die_at_the_probed_library(source, target):
        if os.path.basename(target) == "cudnn64_9.dll":
            raise KeyboardInterrupt
        renamed.append(os.path.basename(target))
        real_replace(source, target)

    monkeypatch.setattr(cuda.os, "replace", die_at_the_probed_library)

    with pytest.raises(KeyboardInterrupt):
        cuda._extract_wheel_libs(whl, tmp_path / "cache")

    assert renamed == ["cudnn_ops64_9.dll"]
    assert [p.name for p in (tmp_path / "cache" / "nvidia" / "cudnn" / "bin").iterdir()] == ["cudnn_ops64_9.dll"]
