"""Fixture subprocess: one review-only script; no target or client access."""

import json
from pathlib import Path
import re
import sys


def recv():
    return sys.stdin.buffer.readline(4097)


def frame_bytes(body):
    return (json.dumps({"jsonrpc": "2.0", **body}, ensure_ascii=False, sort_keys=True) + "\n").encode("utf-8")


def send(body):
    sys.stdout.buffer.write(frame_bytes(body))
    sys.stdout.buffer.flush()


def expect(body):
    # This peer accepts only bytes from the fixture's scripted controller, not arbitrary clients.
    if recv() != frame_bytes(body):
        raise SystemExit(2)


def main(session, selection, tail):
    labels = {"recycle": "Mover a la Papelera", "permanent": "Eliminar permanentemente"}
    if not re.fullmatch(r"[a-f0-9]{32}", session) or selection not in labels or tail not in ("normal", "partial"):
        raise SystemExit(2)
    expect({"id": 100, "method": "initialize", "params": {
        "protocolVersion": "2025-11-25", "capabilities": {"elicitation": {"form": {}}},
        "clientInfo": {"name": "scripted-offline", "version": "1"},
    }})
    send({"id": 100, "result": {"protocolVersion": "2025-11-25", "capabilities": {"tools": {}},
                               "serverInfo": {"name": "offline-review-fixture", "version": "1.0"}}})
    expect({"method": "notifications/initialized"})
    expect({"id": 102, "method": "tools/call", "params": {
        "name": "review_selection", "arguments": {"selection": selection},
    }})
    root = Path(__file__).resolve().parent / "synthetic" / session
    selected = (("Proyecto Álamo", "bin", True), ("Proyecto Álamo", "obj", False),
                ("Proyecto Ñandú", "bin", True))
    paths = [str(root / parent / leaf) for parent, leaf, marked in selected if marked]
    callback = "review-" + selection
    send({"id": callback, "method": "elicitation/create", "params": {
        "mode": "form", "message": "\n".join(("Solo revisión; no autoriza ni ejecuta la acción.",
                    f"Acción solicitada: {labels[selection]}", "Rutas marcadas:", *paths)),
        "requestedSchema": {"type": "object", "properties": {
            "reviewed": {"title": "Revisé las rutas marcadas", "type": "boolean"},
        }, "required": ["reviewed"]},
    }})
    next_frame = recv()
    if next_frame == frame_bytes({"id": callback, "result": {"action": "cancel"}}):
        send({"id": 102, "result": {"content": [{
            "type": "text", "text": "Review input ignored; nothing authorized or executed.",
        }]}})
        next_frame = recv()
    elif next_frame == frame_bytes({"method": "notifications/cancelled", "params": {
            "requestId": 102, "reason": "scripted transport control"}}):
        next_frame = recv()  # The notification is not a form reply.
    if next_frame != frame_bytes({"id": 103, "method": "ping"}):
        raise SystemExit(2)
    send({"id": 103, "result": {}})
    if recv():
        raise SystemExit(2)
    if tail == "partial":
        sys.stdout.buffer.write(b'{"jsonrpc":"2.0","id":102')  # Deliberately no LF, after stdin closes.
        sys.stdout.buffer.flush()


if __name__ == "__main__":
    main(*sys.argv[1:])
