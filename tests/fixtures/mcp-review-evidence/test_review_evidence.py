"""Independent wire controls and live stdio cases; never contacts an MCP client."""

import json
from pathlib import Path
import unittest

from collect_fixture import run_fixture
from review_reader import Event, read_trace


SESSION = "1" * 32
OTHER = "2" * 32
NAMES = Path(__file__).resolve().parent / "synthetic" / SESSION
MARKED = [str(NAMES / "Proyecto Álamo" / "bin"), str(NAMES / "Proyecto Ñandú" / "bin")]
UNCHECKED = str(NAMES / "Proyecto Álamo" / "obj")


def wire(direction, **fields):
    line = json.dumps(dict(jsonrpc="2.0", **fields), ensure_ascii=False).encode("utf-8") + b"\n"
    return Event(SESSION, direction, line)


def control(kind, data=None):
    return Event(SESSION, kind, data)


def baseline():
    return [
        wire("tx", id=100, method="initialize", params={
            "protocolVersion": "2025-11-25",
            "clientInfo": {"name": "scripted-offline", "version": "1"},
            "capabilities": {"elicitation": {"form": {}}},
        }),
        wire("rx", id=100, result={
            "protocolVersion": "2025-11-25",
            "serverInfo": {"name": "offline-review-fixture", "version": "1.0"},
            "capabilities": {"tools": {}},
        }),
        wire("tx", method="notifications/initialized"),
        wire("tx", id=102, method="tools/call",
             params={"name": "review_selection", "arguments": {"selection": "recycle"}}),
        wire("rx", id="review-recycle", method="elicitation/create", params={
            "mode": "form", "message": "\n".join([
                "Solo revisión; no autoriza ni ejecuta la acción.",
                "Acción solicitada: Mover a la Papelera", "Rutas marcadas:", *MARKED,
            ]),
            "requestedSchema": {"type": "object", "required": ["reviewed"], "properties": {
                "reviewed": {"title": "Revisé las rutas marcadas", "type": "boolean"},
            }},
        }),
        wire("tx", id=103, method="ping"),
        wire("rx", id=103, result={}),
        control("window-elapsed-ms", 100),
        control("stdin-closed"),
        control("stdout-eof"),
        control("exit", 0),
    ]


def alter(events, index, change):
    original = events[index]
    obj = json.loads(original.data)
    change(obj)
    events[index] = original._replace(data=json.dumps(obj).encode() + b"\n")
    return events


class ReaderTests(unittest.TestCase):
    def reject(self, events, *, init=True, form=False, issue=None):
        evidence = read_trace(SESSION, "recycle", iter(events))
        self.assertFalse(evidence.complete)
        self.assertEqual(evidence.wire_init_verified, init)
        self.assertEqual(evidence.wire_form_verified, form)
        self.assertEqual(evidence.terminal, "unobserved")
        self.assertEqual(evidence.human_display, "untested")
        self.assertEqual(evidence.human_consent, "not-established")
        self.assertIsNone(evidence.exit_code)
        if issue is not None:
            self.assertEqual(evidence.issue, issue)
        return evidence

    def test_exact_independent_trace(self):
        evidence = read_trace(SESSION, "recycle", baseline())
        self.assertTrue(evidence.complete)
        self.assertTrue(evidence.wire_init_verified)
        self.assertTrue(evidence.wire_form_verified)
        self.assertEqual(evidence.terminal, "graceful-eof")
        self.assertEqual(evidence.exit_code, 0)
        self.assertIsNone(evidence.issue)

    def test_no_initialize(self):
        self.reject(baseline()[3:], init=False, issue="unexpected-wire")

    def test_no_explicit_form_capability(self):
        self.reject(alter(baseline(), 0, lambda f: f["params"]["capabilities"]["elicitation"].clear()),
                    init=False, issue="unexpected-wire")

    def test_form_capability_is_not_a_flag(self):
        self.reject(alter(baseline(), 0, lambda f: f["params"]["capabilities"]["elicitation"].update(form=True)),
                    init=False, issue="unexpected-wire")

    def test_init_acknowledgement_is_required(self):
        events = baseline()
        del events[2]
        self.reject(events, init=False)

    def test_no_form_even_with_tool_result(self):
        events = baseline()
        events[4] = wire("rx", id=102, result={"isError": True, "content": []})
        self.reject(events, issue="unexpected-wire")

    def test_required_is_exact(self):
        for required in (None, [], ["other"], ["reviewed", "other"]):
            with self.subTest(required=required):
                def change(frame):
                    schema = frame["params"]["requestedSchema"]
                    if required is None:
                        del schema["required"]
                    else:
                        schema["required"] = required
                self.reject(alter(baseline(), 4, change), issue="unexpected-wire")

    def test_field_metadata_is_exact_and_default_must_be_absent(self):
        for condition, changes in {
            "wrong type": {"type": "string"},
            "wrong title": {"title": "Confirm"},
            "default null": {"default": None},
            "default false": {"default": False},
        }.items():
            with self.subTest(condition=condition):
                self.reject(alter(baseline(), 4, lambda f: f["params"]["requestedSchema"]["properties"][
                    "reviewed"].update(changes)), issue="unexpected-wire")

    def test_no_added_schema_fields(self):
        self.reject(alter(baseline(), 4, lambda f: f["params"]["requestedSchema"]["properties"].update(
            unchecked={"type": "boolean"})), issue="unexpected-wire")

    def test_exact_form_mode_and_no_unrelated_content_retained(self):
        private_marker = "synthetic-unrelated-input"
        evidence = self.reject(alter(baseline(), 4, lambda f: f["params"].update(mode=private_marker)),
                               issue="unexpected-wire")
        self.assertNotIn(private_marker, repr(evidence))

    def test_exact_message_paths_action_and_disclaimer(self):
        for reason, edit in {
            "last path omitted": lambda lines: lines[:-1],
            "reordered paths": lambda lines: lines[:3] + lines[3:][::-1],
            "unchecked sibling added": lambda lines: lines + [UNCHECKED],
            "relative path": lambda lines: lines[:-1] + ["Proyecto Ñandú/bin"],
            "different session path": lambda lines: lines[:-1] + [lines[-1].replace(SESSION, OTHER)],
            "wrong action": lambda lines: lines[:1] + ["Acción solicitada: Eliminar permanentemente"] + lines[2:],
            "missing disclaimer": lambda lines: lines[1:],
            "extra newline": lambda lines: lines + [""],
        }.items():
            with self.subTest(reason=reason):
                def change(frame):
                    p = frame["params"]
                    p["message"] = "\n".join(edit(p["message"].split("\n")))
                self.reject(alter(baseline(), 4, change), issue="unexpected-wire")

    def test_session_envelope_cannot_cross_connections(self):
        events = baseline()
        events[4] = events[4]._replace(session=OTHER)
        self.reject(events, issue="wrong-session")

    def test_configuration_cannot_supply_an_external_target(self):
        with self.assertRaisesRegex(ValueError, "not a synthetic"):
            read_trace("../some-other-session", "recycle", ())
        with self.assertRaisesRegex(ValueError, "not a built-in synthetic"):
            run_fixture("some-other-case")

    def test_request_ids_are_exact(self):
        for index, wrong in ((1, "100"), (1, 100.0), (3, 104), (4, "review-permanent"), (6, 102)):
            with self.subTest(index=index, wrong=wrong):
                self.reject(alter(baseline(), index, lambda f: f.update(id=wrong)),
                            init=index > 2, form=index > 4)

    def test_wrong_form_reply_id_and_transport_notification_id(self):
        for event in (
            wire("tx", id="review-permanent", result={"action": "cancel"}),
            wire("tx", method="notifications/cancelled", params={
                "requestId": "review-recycle", "reason": "scripted transport control"}),
        ):
            with self.subTest(kind=event.kind):
                events = baseline()
                events.insert(5, event)
                self.reject(events, form=True, issue="unexpected-wire")

    def test_scripted_reply_without_matching_tool_result_does_not_pass(self):
        events = baseline()
        events[5:5] = [wire("tx", id="review-recycle", result={"action": "cancel"}),
                       wire("rx", id=103, result={"content": [
                           {"type": "text", "text": "Review input ignored; nothing authorized or executed."}
                       ]})]
        self.reject(events, form=True, issue="unexpected-wire")

    def test_form_only_is_not_a_terminal_observation(self):
        evidence = self.reject(baseline()[:5], form=True, issue="missing-event")
        self.assertEqual(evidence.form_reply, "unobserved")
        self.assertIsNone(evidence.transport_cancel)
        self.assertIsNone(evidence.no_response_window_ms)

    def test_silence_within_window_is_not_eof_or_cancellation(self):
        evidence = self.reject(baseline()[:8] + [control("observation-limit")],
                               form=True, issue="observation-limit")
        self.assertEqual(evidence.form_reply, "no-response-observed")
        self.assertEqual(evidence.no_response_window_ms, 100)
        self.assertIsNone(evidence.transport_cancel)

    def test_shutdown_claims_need_both_eof_and_native_exit(self):
        events = baseline()
        self.reject(events[:-1], form=True, issue="missing-event")
        self.reject(events[:-2] + events[-1:], form=True, issue="missing-stdout-eof")
        self.reject(events[:-1] + [control("exit", 1)], form=True, issue="unconfirmed-exit")
        self.reject(events[:-1] + [control("exit", False)], form=True, issue="unconfirmed-exit")
        events[8] = control("kill-issued")
        self.reject(events, form=True, issue="unconfirmed-exit")

    def test_reader_rejects_complete_frames_in_tail_and_after_exit(self):
        extra = wire("rx", id=102, result={"content": []})
        events = baseline()
        self.reject(events[:9] + [extra] + events[9:], form=True, issue="unexpected-tail-frame")
        self.reject(events + [extra], form=True, issue="trailing-events")

    def test_invalid_framing_has_fixed_diagnostics(self):
        defects = (
            (b'{"id":103', "truncated-frame"),
            (b'{"id":103,"id":104}\n', "invalid-json"),
            (b'\xff\n', "invalid-json"),
            (b" " * 4096 + b"\n", "frame-limit"),
        )
        for raw, issue in defects:
            with self.subTest(issue=issue):
                events = baseline()
                events.insert(9, control("rx", raw))
                self.reject(events, form=True, issue=issue)


class LiveFixtureTests(unittest.TestCase):
    def check_complete(self, case):
        evidence = run_fixture(case)
        self.assertTrue(evidence.complete, evidence.issue)
        self.assertTrue(evidence.wire_init_verified)
        self.assertTrue(evidence.wire_form_verified)
        self.assertEqual(evidence.human_display, "untested")
        self.assertEqual(evidence.human_consent, "not-established")
        return evidence

    def test_recycle_no_response_and_graceful_eof(self):
        evidence = self.check_complete("recycle-eof")
        self.assertEqual(evidence.form_reply, "no-response-observed")
        self.assertEqual(evidence.no_response_window_ms, 100)
        self.assertFalse(evidence.transport_cancel)
        self.assertEqual((evidence.terminal, evidence.exit_code), ("graceful-eof", 0))

    def test_permanent_transport_notification_is_not_a_reply(self):
        evidence = self.check_complete("permanent-notification")
        self.assertTrue(evidence.transport_cancel)
        self.assertEqual(evidence.form_reply, "no-response-observed")
        self.assertEqual((evidence.terminal, evidence.exit_code), ("graceful-eof", 0))

    def test_scripted_cancel_is_not_a_notification_or_observation_timeout(self):
        evidence = self.check_complete("scripted-cancel")
        self.assertEqual(evidence.form_reply, "scripted-form-cancel")
        self.assertFalse(evidence.transport_cancel)
        self.assertIsNone(evidence.no_response_window_ms)
        self.assertEqual((evidence.terminal, evidence.exit_code), ("graceful-eof", 0))

    def test_forced_exit_has_operating_system_exit_status(self):
        evidence = self.check_complete("forced-exit")
        self.assertEqual(evidence.terminal, "forced-exit")
        self.assertIs(type(evidence.exit_code), int)
        self.assertNotEqual(evidence.exit_code, 0)
        self.assertEqual(evidence.form_reply, "no-response-observed")

    def test_live_stdout_is_read_after_stdin_closes(self):
        evidence = run_fixture("partial-tail")
        self.assertTrue(evidence.wire_form_verified)
        self.assertFalse(evidence.complete)
        self.assertEqual(evidence.terminal, "unobserved")
        self.assertEqual(evidence.issue, "truncated-frame")
        self.assertIsNone(evidence.exit_code)
