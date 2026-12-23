"""Installing the llama.cpp runtime: interrupted installs, installs of earlier versions, concurrent engines."""
import hashlib
import http.server
import io
import os
import subprocess
import sys
import threading
import time
import zipfile

import pytest

from subtitle_engine import llama, models
from subtitle_engine.models import ModelError

EXE = llama._server_binary_name()
LEGACY_TEMP = ".llama-test.zip.tmp"


def make_archive(files: dict[str, bytes]) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        for name, data in files.items():
            zf.writestr(name, data)
    return buf.getvalue()


ARCHIVE = make_archive({EXE: b"server", "ggml.dll": b"library"})


def fake_archive(url: str) -> llama._LlamaArchive:
    return llama._LlamaArchive("llama-test.zip", url, hashlib.sha256(ARCHIVE).hexdigest(), len(ARCHIVE))


@pytest.fixture
def root(monkeypatch, tmp_path):
    path = tmp_path / "llama"
    path.mkdir()
    monkeypatch.setenv(llama.LLAMA_DIR_ENV_VAR, str(path))
    monkeypatch.setitem(llama._LLAMA_ARCHIVES, sys.platform, fake_archive("https://example.invalid/llama.zip"))
    return path


def serve_archive(monkeypatch, payload: bytes = ARCHIVE):
    monkeypatch.setattr(llama.urllib.request, "urlopen", lambda url, timeout=60: io.BytesIO(payload))


def no_network(monkeypatch):
    monkeypatch.setattr(llama.urllib.request, "urlopen", lambda *a, **k: pytest.fail("must not download"))


def make_stale(path):
    old = time.time() - llama._STALE_AFTER - 60
    os.utime(path, (old, old))


def names(folder):
    return sorted(p.name for p in folder.iterdir() if p.name != llama._INSTALL_LOCK)


def test_a_fresh_install_is_marked_and_leaves_nothing_else(root, monkeypatch):
    serve_archive(monkeypatch)

    assert llama.ensure_llama() == root / EXE
    assert names(root) == sorted([llama.INSTALL_MARKER, "ggml.dll", EXE])


def test_a_complete_install_of_an_earlier_version_is_used_offline(root, monkeypatch):
    (root / EXE).write_bytes(b"old server")
    (root / ".editor-swap.tmp").write_bytes(b"not ours")
    monkeypatch.setenv(models.OFFLINE_ENV_VAR, "1")
    no_network(monkeypatch)

    assert llama.require_llama_download() is False
    assert llama.ensure_llama() == root / EXE


@pytest.mark.parametrize("leftover", [LEGACY_TEMP, ".llama-test.zip.4321.tmp"])
def test_an_interrupted_install_is_not_used_and_is_installed_again(root, monkeypatch, leftover):
    (root / EXE).write_bytes(b"truncated")
    (root / leftover).write_bytes(b"archive")
    assert llama.llama_server_path() is None

    monkeypatch.setenv(models.OFFLINE_ENV_VAR, "1")
    with pytest.raises(ValueError):
        llama.require_llama_download()
    monkeypatch.setenv(models.OFFLINE_ENV_VAR, "")
    serve_archive(monkeypatch)

    assert llama.ensure_llama().read_bytes() == b"server"


def test_a_failed_retry_does_not_make_an_interrupted_install_look_complete(root, monkeypatch):
    (root / EXE).write_bytes(b"truncated")
    (root / LEGACY_TEMP).write_bytes(b"archive")
    make_stale(root / LEGACY_TEMP)

    def fail(url, timeout=60):
        raise OSError("network unreachable")

    monkeypatch.setattr(llama.urllib.request, "urlopen", fail)
    with pytest.raises(ModelError):
        llama.ensure_llama()

    assert llama.llama_server_path() is None


def test_a_kill_while_moving_into_place_leaves_no_usable_install(root, monkeypatch):
    serve_archive(monkeypatch)
    real_replace = os.replace
    moved: list[str] = []

    class Killed(BaseException):
        pass

    def die_at_the_server(source, target):
        if os.path.basename(target) == EXE:
            raise Killed
        moved.append(os.path.basename(target))
        real_replace(source, target)

    monkeypatch.setattr(llama.os, "replace", die_at_the_server)
    with pytest.raises(Killed):
        llama.ensure_llama()

    assert moved == ["ggml.dll"]  # the server goes last
    assert llama.llama_server_path() is None and not (root / llama.INSTALL_MARKER).exists()


def test_a_bad_download_installs_nothing(root, monkeypatch):
    serve_archive(monkeypatch, make_archive({EXE: b"tampered"}))

    with pytest.raises(ModelError, match="SHA-256"):
        llama.ensure_llama()

    assert names(root) == []


def test_an_install_finished_by_another_process_is_not_replaced(root, monkeypatch):
    def finish_elsewhere(url, timeout=60):
        (root / EXE).write_bytes(b"theirs, maybe running")
        (root / llama.INSTALL_MARKER).write_text(llama.RELEASE_TAG)
        return io.BytesIO(ARCHIVE)

    monkeypatch.setattr(llama.urllib.request, "urlopen", finish_elsewhere)

    assert llama.ensure_llama().read_bytes() == b"theirs, maybe running"
    assert names(root) == sorted([llama.INSTALL_MARKER, EXE])


def test_only_stale_leftovers_of_other_processes_are_removed(root, monkeypatch):
    for name in ("old", "young"):
        (root / f".llama-{name}.zip.1.tmp").write_bytes(b"partial")
        (root / f".staging-{1 if name == 'old' else 2}").mkdir()
    (root / "notes.tmp").write_bytes(b"not ours")
    for name in (".llama-old.zip.1.tmp", ".staging-1", "notes.tmp"):
        make_stale(root / name)
    serve_archive(monkeypatch)

    llama.ensure_llama()

    assert names(root) == sorted(
        [".llama-young.zip.1.tmp", ".staging-2", "notes.tmp", llama.INSTALL_MARKER, "ggml.dll", EXE]
    )


CHILD = """
import sys
from subtitle_engine import llama
llama._LLAMA_ARCHIVES[sys.platform] = llama._LlamaArchive("llama-test.zip", sys.argv[1], sys.argv[2], int(sys.argv[3]))
print(llama.ensure_llama())
"""


def test_two_engines_installing_at_once_both_get_a_good_install(root):
    both_downloading = threading.Barrier(2, timeout=120)

    class Handler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            both_downloading.wait()  # neither answer before both processes have started installing
            self.send_response(200)
            self.send_header("Content-Length", str(len(ARCHIVE)))
            self.end_headers()
            self.wfile.write(ARCHIVE)

        def log_message(self, *args):
            pass

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    archive = fake_archive(f"http://127.0.0.1:{server.server_address[1]}/llama.zip")
    env = {**os.environ, "NO_PROXY": "*", "no_proxy": "*"}
    try:
        children = [
            subprocess.Popen(
                [sys.executable, "-c", CHILD, archive.url, archive.sha256, str(archive.size)],
                stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env,
            )
            for _ in range(2)
        ]
        results = [(child.communicate(timeout=180), child.returncode) for child in children]
    finally:
        server.shutdown()

    assert [code for _, code in results] == [0, 0], results
    assert (root / EXE).read_bytes() == b"server" and (root / "ggml.dll").read_bytes() == b"library"
    assert names(root) == sorted([llama.INSTALL_MARKER, "ggml.dll", EXE])
