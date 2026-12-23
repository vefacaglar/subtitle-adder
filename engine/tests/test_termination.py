"""Stopping the engine with a signal must not leave a `llama-server` child behind.

The macOS app stops the engine with SIGTERM, usually twice within milliseconds (`EngineClient.stream` terminates the
process and then cancels the task that waits for it, which terminates it again), so cleanup must survive a second one.
"""
import io
import json
import os
import signal
import subprocess
import sys
import threading
import time
import urllib.error
from pathlib import Path
from types import SimpleNamespace

import pytest

from subtitle_engine import cli, llama, models, pipeline, translate

STOP_SIGNALS = [getattr(signal, name) for name in ("SIGTERM", "SIGHUP") if hasattr(signal, name)]
SENTENCES = json.dumps([{"id": 1, "start": 0.0, "end": 2.0, "text": "Merhaba.", "words": []}])


@pytest.fixture(autouse=True)
def _default_signal_actions():
    """Start from the default action whatever the test runner inherited, and leave no handler to later tests."""
    before = {signum: signal.signal(signum, signal.SIG_DFL) for signum in STOP_SIGNALS}
    yield
    for signum, handler in before.items():
        signal.signal(signum, handler)


def deliver(signum: int) -> None:
    """Sends the signal to this process; a missing handler is a failure instead of the end of the test run."""
    assert callable(signal.getsignal(signum)), "no handler: the default action would kill the process here"
    signal.raise_signal(signum)


class FakeServer:
    """Stands in for the `subprocess.Popen` object of `llama-server`."""

    def __init__(self):
        self.returncode = None
        self.calls: list[str] = []
        self.on_terminate = lambda: None

    def poll(self):
        return self.returncode

    def terminate(self):
        self.calls.append("terminate")
        self.on_terminate()

    def wait(self, timeout=None):
        self.calls.append("wait")
        self.returncode = -15
        return self.returncode

    def kill(self):
        self.calls.append("kill")


class Engine:
    """`subtitle-engine translate` with a local GGUF model whose server and HTTP requests are fakes."""

    def __init__(self):
        self.server = FakeServer()
        self.at_exit = []
        self.on_spawn = self.on_health = self.on_request = lambda: None

    def translate(self) -> int:
        return cli.main(["translate", "--to", "es", "--model", "qwen3.5-4b", "--json"])

    def exit(self) -> None:
        """What the interpreter does last."""
        for callback in reversed(self.at_exit):
            callback()


@pytest.fixture
def engine(monkeypatch, tmp_path) -> Engine:
    fake = Engine()

    def spawn(cmd, **kwargs):
        fake.on_spawn()
        return fake.server

    def health(url, timeout):
        fake.on_health()
        return io_response(200)

    def request(req, timeout):
        fake.on_request()
        return io_response(200, {"choices": [{"message": {"content": "[1] Hola."}}]})

    monkeypatch.setattr(sys, "stdin", io.StringIO(SENTENCES))
    monkeypatch.setattr(models, "needs_download", lambda model_id: False)
    monkeypatch.setattr(models, "model_file", lambda model_id: tmp_path / "model.gguf")
    monkeypatch.setattr(llama, "llama_server_path", lambda: tmp_path / "llama-server")
    monkeypatch.setattr(translate.subprocess, "Popen", spawn)
    monkeypatch.setattr(translate.urllib.request, "urlopen", health)
    monkeypatch.setattr(translate, "_urlopen", request)
    monkeypatch.setattr(translate.atexit, "register", fake.at_exit.append)
    monkeypatch.delenv(translate.EXTERNAL_LLM_URL_ENV_VAR, raising=False)
    return fake


def io_response(status: int, payload: dict | None = None):
    body = io.BytesIO(json.dumps(payload or {}).encode())
    body.status = status
    return body


# The handler, in process (works on Windows too: `raise_signal` runs the handler there as well)


@pytest.mark.parametrize("signum", STOP_SIGNALS)
def test_stop_during_a_request_stops_the_server_and_exits_with_the_signal_code(engine, signum, capsys):
    engine.on_request = lambda: deliver(signum)

    with pytest.raises(SystemExit) as stopped:
        engine.translate()

    assert stopped.value.code == 128 + signum
    assert engine.server.calls == ["terminate", "wait"]
    events = [json.loads(line)["event"] for line in capsys.readouterr().out.splitlines()]
    assert set(events) == {"stage"}  # a stop is not reported as an engine error


def test_server_is_registered_for_cleanup_before_the_health_wait(engine):
    registered = []
    engine.on_health = lambda: registered.append(bool(engine.at_exit))

    assert engine.translate() == 0

    assert registered == [True]


@pytest.mark.parametrize("signum", STOP_SIGNALS)
def test_stop_during_the_health_wait_stops_the_server(engine, signum):
    engine.on_health = lambda: deliver(signum)

    with pytest.raises(SystemExit) as stopped:
        engine.translate()
    engine.exit()

    assert stopped.value.code == 128 + signum
    assert engine.server.calls == ["terminate", "wait"]


def test_ctrl_c_during_the_health_wait_stops_the_server(engine):
    def interrupt():
        raise KeyboardInterrupt

    engine.on_health = interrupt

    with pytest.raises(KeyboardInterrupt):
        engine.translate()
    engine.exit()

    assert engine.server.calls == ["terminate", "wait"]


def test_stop_while_the_server_is_being_spawned_does_not_lose_it(engine):
    """The child can exist before `Popen` returns, when nothing refers to it yet."""
    engine.on_spawn = lambda: deliver(signal.SIGTERM)
    engine.on_health = lambda: pytest.fail("the stop must take effect before the health wait")

    with pytest.raises(SystemExit) as stopped:
        engine.translate()
    engine.exit()

    assert stopped.value.code == 143
    assert engine.server.calls == ["terminate", "wait"]


def test_second_stop_does_not_interrupt_the_cleanup(engine):
    engine.on_request = lambda: deliver(signal.SIGTERM)
    engine.server.on_terminate = lambda: deliver(signal.SIGTERM)

    with pytest.raises(SystemExit) as stopped:
        engine.translate()

    assert stopped.value.code == 143
    assert engine.server.calls == ["terminate", "wait"]


def test_handler_stays_while_the_process_exits(engine):
    """After a stop during the health wait only `atexit` cleans up; the default action would kill it before that."""
    engine.on_health = lambda: deliver(signal.SIGTERM)
    engine.server.on_terminate = lambda: deliver(signal.SIGTERM)

    with pytest.raises(SystemExit):
        engine.translate()
    with pytest.raises(SystemExit):  # the second signal, held back until the server is gone
        engine.exit()

    assert engine.server.calls == ["terminate", "wait"]


@pytest.mark.parametrize("failure", [None, urllib.error.URLError("refused")])
def test_default_action_returns_after_the_translation(engine, failure):
    def request():
        if failure is not None:
            raise failure

    engine.on_request = request

    engine.translate()

    assert engine.server.calls == ["terminate", "wait"]
    assert [signal.getsignal(signum) for signum in STOP_SIGNALS] == [signal.SIG_DFL] * len(STOP_SIGNALS)


def test_ignored_signal_stays_ignored(engine):
    """`nohup` starts the engine with SIGHUP ignored."""
    signum = STOP_SIGNALS[-1]
    signal.signal(signum, signal.SIG_IGN)
    during = []
    engine.on_request = lambda: during.append(signal.getsignal(signum))

    assert engine.translate() == 0

    assert during == [signal.SIG_IGN]
    assert signal.getsignal(signum) is signal.SIG_IGN


def test_translate_works_off_the_main_thread(engine):
    """Python allows installing a signal handler only on the main thread."""
    codes = []
    worker = threading.Thread(target=lambda: codes.append(engine.translate()))
    worker.start()
    worker.join()

    assert codes == [0]


# Native work: a Python handler waits until the native call returns, the default action does not


def test_transcribe_keeps_the_default_action(monkeypatch):
    during = []

    def run(*args, **kwargs):
        during.extend(signal.getsignal(signum) for signum in STOP_SIGNALS)
        raise RuntimeError("far enough")

    monkeypatch.setattr(pipeline, "run", run)

    assert cli.main(["transcribe", "video.mp4", "--json"]) == 1

    assert during == [signal.SIG_DFL] * len(STOP_SIGNALS)


@pytest.mark.parametrize(
    ("model", "url"), [("madlad-3b", None), ("qwen3.5-4b", "http://127.0.0.1:1234")], ids=["ctranslate2", "external"]
)
def test_translate_without_a_server_child_keeps_the_default_action(monkeypatch, model, url):
    during = []

    def translate_all(sentences, target, source=None, on_progress=None):
        during.extend(signal.getsignal(signum) for signum in STOP_SIGNALS)
        return sentences

    if url is None:
        monkeypatch.delenv(translate.EXTERNAL_LLM_URL_ENV_VAR, raising=False)
    else:
        monkeypatch.setenv(translate.EXTERNAL_LLM_URL_ENV_VAR, url)
    monkeypatch.setattr(sys, "stdin", io.StringIO(SENTENCES))
    monkeypatch.setattr(models, "needs_download", lambda model_id: False)
    monkeypatch.setattr(translate, "create_translator", lambda model_id: SimpleNamespace(translate=translate_all))

    assert cli.main(["translate", "--to", "es", "--model", model, "--json"]) == 0

    assert during == [signal.SIG_DFL] * len(STOP_SIGNALS)


# Real processes and real signals

posix_only = pytest.mark.skipif(sys.platform == "win32", reason="Windows cannot deliver SIGTERM to another process")

_CLI = """
import hashlib, signal, sys
from pathlib import Path
from subtitle_engine import cli, models, pipeline

signal.signal(signal.SIGINT, signal.default_int_handler)  # a test runner in the background passes on "ignored"
models.needs_download = lambda model_id: False
models.model_file = lambda model_id: Path("model.gguf")

def native_work(*args, **kwargs):
    print("busy", flush=True)
    hashlib.pbkdf2_hmac("sha256", b"x", b"y", 2**31 - 1)  # minutes in C without a chance to run Python code

pipeline.run = native_work
sys.exit(cli.main(sys.argv[1:]))
"""

_SERVER = """
import http.server, os, signal, sys, time
from pathlib import Path

mode, folder = sys.argv[1], Path(sys.argv[2])

def report(name):
    (folder / "partial").write_text(str(os.getpid()))
    (folder / "partial").replace(folder / name)

class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.end_headers()

    def do_POST(self):
        report("ready")
        time.sleep(600)

if mode == "stubborn":
    signal.signal(signal.SIGTERM, signal.SIG_IGN)
if mode == "loading":
    report("ready")
    time.sleep(600)
http.server.HTTPServer(("127.0.0.1", int(sys.argv[sys.argv.index("--port") + 1])), Handler).serve_forever()
"""


def _start_cli(folder: Path, *args: str, mode: str = "") -> subprocess.Popen:
    (folder / "server.py").write_text(_SERVER)
    server = folder / "llama-server"
    server.write_text(f'#!/bin/sh\nexec "{sys.executable}" "{folder}/server.py" {mode} "{folder}" "$@"\n')
    server.chmod(0o755)
    env = {**os.environ, llama.LLAMA_DIR_ENV_VAR: str(folder), "PYTHONPATH": os.pathsep.join(filter(None, sys.path))}
    env.pop(translate.EXTERNAL_LLM_URL_ENV_VAR, None)
    return subprocess.Popen(
        [sys.executable, "-c", _CLI, *args],
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=env, cwd=folder,
    )


def _server_pid(folder: Path, process: subprocess.Popen) -> int:
    """The pid of the fake server once it is in the state the test wants."""
    deadline = time.monotonic() + 60
    while not (folder / "ready").exists():
        assert process.poll() is None, process.communicate()
        assert time.monotonic() < deadline, "the fake server did not start"
        time.sleep(0.02)
    return int((folder / "ready").read_text())


def _alive(pid: int) -> bool:
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    return True


@posix_only
@pytest.mark.parametrize(
    ("name", "mode", "gap"),  # gap: seconds until the same signal comes again
    [
        ("SIGTERM", "loading", None), ("SIGTERM", "busy", None),
        ("SIGTERM", "loading", 0.001), ("SIGTERM", "busy", 0.001), ("SIGTERM", "stubborn", 0.3),
        ("SIGHUP", "busy", None),
        ("SIGINT", "loading", None), ("SIGINT", "busy", None),
    ],
)
def test_signal_leaves_no_server_behind(tmp_path, name, mode, gap):
    signum = getattr(signal, name)
    process = _start_cli(tmp_path, "translate", "--to", "es", "--model", "qwen3.5-4b", "--json", mode=mode)
    process.stdin.write(SENTENCES)
    process.stdin.close()
    process.stdin = None
    pid = _server_pid(tmp_path, process)
    try:
        started = time.monotonic()
        process.send_signal(signum)
        if gap is not None:
            time.sleep(gap)
            process.send_signal(signum)
        _, errors = process.communicate(timeout=30)
        took = time.monotonic() - started

        assert not _alive(pid)
        expected = {128 + signum}
        if signum == signal.SIGINT:
            expected = {-signum}  # how Python itself ends after Ctrl+C
        elif gap is not None:
            expected.add(-signum)  # Python drops its handlers at the very end of its shutdown, after `atexit`
        assert process.returncode in expected, errors
        assert took < (8 if mode == "stubborn" else 3)  # an unresponsive server is killed after 3 s
    finally:
        process.kill()
        if _alive(pid):
            os.kill(pid, signal.SIGKILL)


@posix_only
@pytest.mark.parametrize("name", ["SIGTERM", "SIGHUP"])
def test_signal_ends_native_work_at_once(tmp_path, name):
    signum = getattr(signal, name)
    process = _start_cli(tmp_path, "transcribe", "video.mp4", "--json")
    try:
        assert process.stdout.readline() == "busy\n", process.communicate()
        time.sleep(0.3)  # inside the native call
        started = time.monotonic()
        process.send_signal(signum)
        process.communicate(timeout=30)

        assert process.returncode == -signum
        assert time.monotonic() - started < 2
    finally:
        process.kill()
