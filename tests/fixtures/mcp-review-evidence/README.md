# Offline MCP review evidence fixture

This fixture checks **synthetic wire evidence only**. It starts one local Python fixture peer per case. It does not start Codex, an app-server, an actual MCP client or product transport, and does not look up or open the displayed targets. The two absolute `bin` paths and unchecked `obj` sibling are strings under `synthetic/<session>/` beneath this fixture; no such directories need to exist. No credentials, network, registry, native action, or affirmative input are used. **The real client's rendering, gesture and consent channel remain untested. Review is not consent.**

From `tests/fixtures/mcp-review-evidence` using a local Python 3 interpreter (tested with Python 3.14 on Windows; no dependencies):

```text
python -E -s -S -B -m unittest -v test_review_evidence
python -E -s -S -B collect_fixture.py
python -E -s -S -B collect_fixture.py partial-tail
```

The suite and default four valid scenarios should exit `0`; the explicit `partial-tail` control should exit `1` with `complete: false` and `issue: "truncated-frame"`. Each invocation uses fresh in-memory traces. The CLI accepts only built-in scenario names, not profile settings, peer executables, transcripts or paths.

The reader checks the complete JSON-RPC initialize exchange including explicit `elicitation.form` and `notifications/initialized`, then the expected tool call and elicitation request. Every record is tied to one synthetic connection via the collector's session envelope (not an MCP wire field). Init, tool, form and ping IDs are exact. The form must be in `form` mode and contain the exact disclaimer, action and two marked full paths in order; the unchecked sibling is omitted. The schema must have exactly the required Boolean `reviewed` titled `Revisé las rutas marcadas`, with no default key at all. No heuristic matching or inventory-only success.

| Case | What the trace supports |
|---|---|
| `recycle-eof` | A ping round trip, no form reply or tool result observed in the 100 ms window, then local stdin close, drained stdout EOF, native exit `0`. |
| `permanent-notification` | A matching scripted transport cancellation notification for the original tool request, not a form reply or proof of effect. The pending-form checkpoint and graceful closure are separately observed. |
| `scripted-cancel` | Exact protocol `cancel` response for the form ID, and the fixture's matching non-authorizing tool result. Not a human gesture. |
| `forced-exit` | The controller killed its still-running fixture peer with stdin open, drained stdout through EOF, and reaped a nonzero native exit. EOF alone would not distinguish this from graceful closure. |
| `partial-tail` | The peer wrote an unterminated line only after stdin closed. A verified form and an elapsed no-response window are still just prefix evidence; the terminal classification is unobserved. |

`complete` means the exact synthetic transcript reached a verified closure, not that any review was authorized. A `false` wire-prefix field means “not verified,” not “the actual client lacks this capability.” `no-response-observed` applies to the recorded window, not to an unobserved tail. Missing checkpoints, malformed/oversize input, timeout, unexpected records and missing EOF or exit fail closed; cleanup after rejection is not credited as a verified terminal event. Each case has a 10-second observation budget, a cap of 20 observations and a 4 KiB frame limit, with separate cleanup bounds. The collector holds a bounded in-memory queue, discards fixture stderr, writes no raw logs and returns only fixed redacted statuses plus the native exit code when verified.
