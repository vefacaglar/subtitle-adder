"""Turns a stop signal into a normal exit while the engine has a child process to clean up.

Python leaves SIGTERM and SIGHUP at the default action, which ends the process without running `finally` or `atexit`.
That is what most commands want: it is immediate, while a Python handler runs only between bytecodes of the main thread
and so waits for a native call (faster-whisper, ctranslate2, onnxruntime, sherpa-onnx, PyAV) to return. The exception is
a translation with a local `llama-server`, which would be orphaned with the model in memory. That command only waits on
sockets and sleeps, which a signal interrupts, so the handler is installed for it alone (`cli._translate`).
"""
import contextlib
import signal
import threading
from collections.abc import Iterator

_SIGNALS = [getattr(signal, name) for name in ("SIGTERM", "SIGHUP") if hasattr(signal, name)]  # no SIGHUP on Windows

_deferrals = 0
_pending: int | None = None


def _exit(signum: int, frame: object) -> None:
    global _pending
    if _deferrals:
        _pending = signum
    else:
        raise SystemExit(128 + signum)


@contextlib.contextmanager
def deferred() -> Iterator[None]:
    """Holds a stop back until the block is done, for steps that would lose the child process if cut in half.

    The macOS app sends SIGTERM twice within milliseconds, so the second one usually arrives during the cleanup.
    """
    global _deferrals, _pending
    _deferrals += 1
    try:
        yield
    finally:
        _deferrals -= 1
        if _pending is not None and not _deferrals:
            signum, _pending = _pending, None
            raise SystemExit(128 + signum)


@contextlib.contextmanager
def exit_on_signals() -> Iterator[None]:
    """Makes SIGTERM and SIGHUP raise `SystemExit(128 + signal)` inside the block.

    A signal that is ignored (`nohup`) or already handled is left alone. After a stop the handler stays installed:
    `atexit` may still have to end the child, and the default action would kill the process before that.
    """
    installed = []
    if threading.current_thread() is threading.main_thread():  # Python allows it nowhere else
        installed = [signum for signum in _SIGNALS if signal.getsignal(signum) is signal.SIG_DFL]
    for signum in installed:
        signal.signal(signum, _exit)
    stopping = True
    try:
        yield
        stopping = False
    except Exception:
        stopping = False
        raise
    finally:
        if not stopping:
            for signum in installed:
                signal.signal(signum, signal.SIG_DFL)
