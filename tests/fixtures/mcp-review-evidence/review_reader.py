"""Strict, in-memory evidence reader for this fixture only (not an MCP client)."""

from dataclasses import dataclass
import json
from pathlib import Path
import re
from typing import NamedTuple


ROOT = Path(__file__).resolve().parent
LABELS = {"recycle": "Mover a la Papelera", "permanent": "Eliminar permanentemente"}
MAX_FRAME = 4096  # UTF-8 bytes including LF
MAX_EVENTS = 20   # longest supported trace is 12 events
WINDOW_MS = 100
PREFIX = ("initialize", "initialize-result", "initialized", "tool", "form")


class Event(NamedTuple):
    session: str
    kind: str
    data: bytes | int | None = None


@dataclass(frozen=True)
class Evidence:
    wire_init_verified: bool = False
    wire_form_verified: bool = False
    terminal: str = "unobserved"
    form_reply: str = "unobserved"
    transport_cancel: bool | None = None
    no_response_window_ms: int | None = None
    exit_code: int | None = None
    issue: str | None = None
    human_display: str = "untested"
    human_consent: str = "not-established"

    @property
    def complete(self):
        return self.terminal != "unobserved"


class TraceError(Exception):
    """Only fixed diagnostic codes; never embed an input frame."""


def frames(session, selection):
    if (type(session) is not str or not re.fullmatch(r"[a-f0-9]{32}", session)
            or type(selection) is not str or selection not in LABELS):
        raise ValueError("not a synthetic fixture session or selection")
    root = ROOT / "synthetic" / session
    message = "\n".join((
        "Solo revisión; no autoriza ni ejecuta la acción.",
        f"Acción solicitada: {LABELS[selection]}",
        "Rutas marcadas:",
        str(root / "Proyecto Álamo" / "bin"),
        str(root / "Proyecto Ñandú" / "bin"),
    ))
    callback = "review-" + selection
    return {
        "initialize": ("tx", {"id": 100, "method": "initialize", "params": {
            "protocolVersion": "2025-11-25", "capabilities": {"elicitation": {"form": {}}},
            "clientInfo": {"name": "scripted-offline", "version": "1"},
        }}),
        "initialize-result": ("rx", {"id": 100, "result": {
            "protocolVersion": "2025-11-25", "capabilities": {"tools": {}},
            "serverInfo": {"name": "offline-review-fixture", "version": "1.0"},
        }}),
        "initialized": ("tx", {"method": "notifications/initialized"}),
        "tool": ("tx", {"id": 102, "method": "tools/call", "params": {
            "name": "review_selection", "arguments": {"selection": selection},
        }}),
        "form": ("rx", {"id": callback, "method": "elicitation/create", "params": {
            "mode": "form", "message": message,
            "requestedSchema": {"type": "object", "required": ["reviewed"], "properties": {
                "reviewed": {"type": "boolean", "title": "Revisé las rutas marcadas"},
            }},
        }}),
        "form-cancel": ("tx", {"id": callback, "result": {"action": "cancel"}}),
        "tool-result": ("rx", {"id": 102, "result": {"content": [{
            "type": "text", "text": "Review input ignored; nothing authorized or executed.",
        }]}}),
        "transport-cancel": ("tx", {"method": "notifications/cancelled", "params": {
            "requestId": 102, "reason": "scripted transport control",
        }}),
        "ping": ("tx", {"id": 103, "method": "ping"}),
        "pong": ("rx", {"id": 103, "result": {}}),
    }


def encode(body):
    return (json.dumps({"jsonrpc": "2.0", **body}, ensure_ascii=False, sort_keys=True) + "\n").encode("utf-8")


def _unique_pairs(pairs):
    obj = {}
    for key, value in pairs:
        if key in obj:
            raise ValueError("duplicate key")
        obj[key] = value
    return obj


def _non_integer(_):
    raise ValueError("unexpected number")


def _decode(raw):
    if type(raw) is not bytes or len(raw) > MAX_FRAME:
        raise TraceError("frame-limit")
    if not raw.endswith(b"\n"):
        raise TraceError("truncated-frame")
    if b"\n" in raw[:-1]:
        raise TraceError("multiple-lines")
    try:
        return json.loads(raw.decode("utf-8"), object_pairs_hook=_unique_pairs,
                          parse_constant=_non_integer, parse_float=_non_integer)
    except (ValueError, RecursionError):
        raise TraceError("invalid-json") from None


def _exact(value, expected):
    if type(value) is not type(expected):
        return False
    if type(expected) is dict:
        return value.keys() == expected.keys() and all(_exact(value[k], v) for k, v in expected.items())
    if type(expected) is list:
        return len(value) == len(expected) and all(_exact(a, b) for a, b in zip(value, expected))
    return value == expected


class _Cursor:
    def __init__(self, session, events):
        self.session = session
        self.events = iter(events)
        self.count = 0

    def next(self):
        event = next(self.events, None)
        if event is None:
            raise TraceError("missing-event")
        self.count += 1
        if self.count > MAX_EVENTS:
            raise TraceError("event-limit")
        if not isinstance(event, Event) or event.session != self.session:
            raise TraceError("wrong-session")
        if event.kind in ("observation-limit", "observation-error") and event.data is None:
            raise TraceError(event.kind)
        return event

    def frame(self, expected, event=None):
        direction, body = expected
        event = self.next() if event is None else event
        if event.kind != direction or not _exact(_decode(event.data), {"jsonrpc": "2.0", **body}):
            raise TraceError("unexpected-wire")

    def control(self, kind, expected):
        event = self.next()
        if event.kind != kind or not _exact(event.data, expected):
            raise TraceError("unexpected-control")


def read_trace(session, selection, events):
    """Read through independent closure/EOF/exit events; a prefix alone never passes."""
    spec = frames(session, selection)
    cursor = _Cursor(session, events)
    initialized = form = False
    reply = "unobserved"
    notified = None
    window = None
    try:
        for step in PREFIX:
            cursor.frame(spec[step])
            if step == "initialized":
                initialized = True
        form = True
        event = cursor.next()
        if event.kind == "tx":
            # Only three exact continuations are admitted; do not infer one from a method alone.
            actual = _decode(event.data)
            for step in ("form-cancel", "transport-cancel", "ping"):
                if _exact(actual, {"jsonrpc": "2.0", **spec[step][1]}):
                    break
            else:
                raise TraceError("unexpected-wire")
        else:
            raise TraceError("missing-post-form-checkpoint")
        if step == "form-cancel":
            cursor.frame(spec["tool-result"])
            reply = "scripted-form-cancel"
        elif step == "transport-cancel":
            notified = True
        if step != "ping":
            cursor.frame(spec["ping"])
        cursor.frame(spec["pong"])
        if reply == "unobserved":
            cursor.control("window-elapsed-ms", WINDOW_MS)
            window = WINDOW_MS
            reply = "no-response-observed"
        event = cursor.next()
        if event.kind not in ("stdin-closed", "kill-issued") or event.data is not None:
            raise TraceError("missing-shutdown-observation")
        forced = event.kind == "kill-issued"
        if forced and (notified or reply != "no-response-observed"):
            raise TraceError("unsupported-forced-exit-case")
        # If the fixture emits any trailing bytes, even a partial line, do not call it EOF.
        event = cursor.next()
        if event.kind == "rx":
            _decode(event.data)
            raise TraceError("unexpected-tail-frame")
        if event.kind != "stdout-eof" or event.data is not None:
            raise TraceError("missing-stdout-eof")
        event = cursor.next()
        if event.kind != "exit" or type(event.data) is not int or (event.data != 0) != forced:
            raise TraceError("unconfirmed-exit")
        sentinel = object()
        if next(cursor.events, sentinel) is not sentinel:
            raise TraceError("trailing-events")
        return Evidence(True, True, "forced-exit" if forced else "graceful-eof",
                        reply, bool(notified), window, event.data)
    except TraceError as exc:
        return Evidence(initialized, form, form_reply=reply, transport_cancel=notified,
                        no_response_window_ms=window, issue=str(exc))
