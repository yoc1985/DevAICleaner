"""Run only the built-in synthetic scenarios and print their redacted summaries."""

from contextlib import closing
from dataclasses import asdict
import json
import os
from queue import Empty, Queue
import subprocess
import sys
from threading import Thread
import time
import uuid

from review_reader import Evidence, Event, MAX_EVENTS, MAX_FRAME, PREFIX, ROOT, WINDOW_MS, encode, frames, read_trace


CASES = {
    "recycle-eof": ("recycle", ()),
    "permanent-notification": ("permanent", ("transport-cancel",)),
    "scripted-cancel": ("permanent", ("form-cancel", "tool-result")),
    "forced-exit": ("recycle", ()),
    "partial-tail": ("recycle", ()),
}
OBSERVATION_SECONDS = 10
CLEANUP_SECONDS = 5


def _pump(pipe, session, queue):
    """Keep reading past the form and through stdout EOF; never queue unlimited bytes."""
    try:
        for _ in range(MAX_EVENTS):
            line = pipe.readline(MAX_FRAME + 1)
            if not line:
                queue.put_nowait(Event(session, "stdout-eof"))
                return
            queue.put_nowait(Event(session, "rx", line))
            if len(line) > MAX_FRAME:
                return
        queue.put_nowait(Event(session, "observation-limit"))
    except OSError:
        queue.put_nowait(Event(session, "observation-error"))


def _fixture_trace(session, case):
    selection, continuation = CASES[case]
    spec = frames(session, selection)
    tail = "partial" if case == "partial-tail" else "normal"
    deadline = time.monotonic() + OBSERVATION_SECONDS
    # Windows may need SystemRoot for the interpreter; do not inherit client or user settings.
    env = {key: os.environ[key] for key in ("SystemRoot", "WINDIR") if key in os.environ}
    with subprocess.Popen([sys.executable, "-I", "-S", "-B", "-u", str(ROOT / "peer.py"),
                           session, selection, tail], cwd=ROOT, env=env, shell=False,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL) as child:
        queue = Queue(maxsize=MAX_EVENTS + 1)
        reader = Thread(target=_pump, args=(child.stdout, session, queue))
        reader.start()

        def remaining():
            return max(0, deadline - time.monotonic())

        def receive():
            event = queue.get(timeout=remaining())
            if not remaining():
                raise Empty
            return event

        try:
            for step in (*PREFIX, *continuation, "ping", "pong"):
                direction, frame = spec[step]
                if direction == "tx":
                    if not remaining():
                        yield Event(session, "observation-limit")
                        return
                    line = encode(frame)
                    child.stdin.write(line)
                    child.stdin.flush()
                    yield Event(session, "tx", line)
                else:
                    yield receive()

            if case != "scripted-cancel":
                # The pong is a checkpoint, not a result for the pending review.
                if remaining() < WINDOW_MS / 1000:
                    yield Event(session, "observation-limit")
                    return
                try:
                    unscheduled = queue.get(timeout=WINDOW_MS / 1000)
                except Empty:
                    yield Event(session, "window-elapsed-ms", WINDOW_MS)
                else:
                    yield unscheduled
                    return
            if case == "forced-exit":
                if child.poll() is not None:
                    yield Event(session, "observation-error")
                    return
                child.kill()  # Test control with stdin still open, not an EOF inference.
                yield Event(session, "kill-issued")
            else:
                child.stdin.close()
                yield Event(session, "stdin-closed")
            while remaining():
                event = receive()
                yield event
                if event.kind == "stdout-eof":
                    code = child.wait(timeout=remaining())
                    if not remaining():
                        raise Empty
                    yield Event(session, "exit", code)
                    return
            yield Event(session, "observation-limit")
        except (Empty, subprocess.TimeoutExpired):
            yield Event(session, "observation-limit")
        except OSError:
            yield Event(session, "observation-error")
        finally:
            # Also runs when the evidence reader rejects a frame and closes the generator.
            if child.poll() is None:
                child.kill()
            child.wait(timeout=CLEANUP_SECONDS)
            reader.join(timeout=CLEANUP_SECONDS)
            if reader.is_alive():
                raise RuntimeError("fixture stdout reader did not stop")


def run_fixture(case):
    if case not in CASES:
        raise ValueError("not a built-in synthetic scenario")
    session = uuid.uuid4().hex
    with closing(_fixture_trace(session, case)) as events:
        try:
            return read_trace(session, CASES[case][0], events)
        except OSError:
            return Evidence(issue="observation-error")


def main(args):
    if args and (len(args) != 1 or args[0] not in CASES):
        print("usage: collect_fixture.py [" + "|".join(CASES) + "]", file=sys.stderr)
        return 2
    success = True
    for case in args or [case for case in CASES if case != "partial-tail"]:
        evidence = run_fixture(case)
        print(json.dumps({"case": case, "complete": evidence.complete, **asdict(evidence)}), flush=True)
        success &= evidence.complete
    return 0 if success else 1


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
