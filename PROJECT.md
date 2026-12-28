# SerialCommunications project notes

> Development handoff for unresolved work and easy-to-lose constraints. Settled user-facing behavior belongs in code, tests, XML documentation, and README.md; completed history belongs in Git. Keep this file short and current rather than accumulating a development log.

## Project boundary

SerialCommunications is an independent reusable .NET serial-device communications library and is the completed communications foundation for current SerialBench development. Existing and prospective consumers are useful requirements sources, but adapting those consumers to this library is work in their own projects and is not a SerialCommunications deliverable. In particular, SerialBench's current migration from its older CRC/termination configuration model to the library's `FrameLayout`/start/end/check model is SerialBench work; do not add compatibility API merely to make that migration convenient.

The library owns serial configuration, transport lifecycle and automatic recovery, receive acquisition and framing, message checks, message pacing, diagnostics, telemetry, and faithful byte-oriented message delivery. It does not own application presentation, persistence, operator notification, or instrument-specific command/response semantics.

Keep these concepts distinct:

- connection intent;
- transport availability;
- communications health.

Malformed messages, failed checks, timeouts, and isolated I/O errors are diagnostic evidence and do not by themselves imply physical transport loss.

## Agreed semantics and constraints

- `ReceivedData` is byte-oriented evidence. Text decoding and presentation belong to consumers; consumers do not construct receive records themselves.
- `SerialChannelTelemetry.MessagesReceived` counts decoded/framed messages, including invalid messages suppressed from delivery. `CheckFailures` records the independent failed-check fact. Recovery-period attempt state remains distinct from lifetime telemetry.
- Logical transmit telemetry/trace occurs only after the complete write succeeds. Failed writes are errors but are not counted or narrated as completed transmissions.
- Event-subscriber exceptions are consumer faults, not communications errors; isolate them and report them only as detailed diagnostics.
- `TraceFlags.Detail` and `TraceFlags.Noisy` are independent diagnostic categories.
- Unexpected transport loss is recovered automatically while connection intent remains true. Intentional reconnection is expressed with `Disconnect()` / `Connect()`; communications-health failures do not implicitly mean transport loss.
- `Connect()` while already connecting or connected is rejected and reports an `Error`; `Disconnect()` is the explicit way to abandon an in-progress acquisition before requesting another connection.
- Live protocol changes apply immediately when the receive decoder has no incomplete message. If bytes are buffered, the old decoder completes that message and the staged decoder takes over exactly at its boundary, including when following bytes occur in the same transport chunk. Each transmitted command uses one complete protocol snapshot.
- Frame layouts describe wire order using S (start), P (payload), E (end), and C (check): `P`, `PE`, `PC`, `PEC`, `SP`, `SPE`, `SPC`, `SPEC`, plus the exceptional legacy `PCE`. S and E are literal byte sequences and may be empty. A C-bearing layout requires a configured check method; otherwise configured but unused framing/check values are dormant rather than errors. Checks cover P only.
- CRC-16 is the currently demonstrated generic message-check method. Additional check algorithms belong here only when a concrete reusable requirement appears.
- Receive decoder/pump/dispatch types are implementation details. Consumer dispatch is asynchronous and deliberately unbounded so the communications layer does not stall reception or silently discard messages because application code is slow. Consumers that need bounded admission impose that policy above the library. Disposal remains non-blocking with respect to arbitrary consumer code.
- Protocol-specific byte selection, bypass rules, field names, textual check representations, request/response association, retries, polling, expected-response counts, ACK/NAK interpretation, addressing, and instrument state machines belong above the generic communications layer.
- Configuration snapshots belong in the library (`SerialChannelConfiguration` / `SerialProtocolSettings`); live editing, persistence, profiles, and UI defaults belong to consumers.
- Maintain concise XML documentation where public API semantics benefit from it: contracts and invariants, units, defaults and special values, ownership/lifetime/threading behavior, and non-obvious algorithms. Do not narrate obvious code, repeat identifiers, or enable CS1591 merely to require comments on every public identifier.
- Avoid a generic conversation/protocol DSL or other speculative API unless concrete common behavior is demonstrated by multiple consumers.
- Genuinely unframed streaming is not a current requirement; add it only for a demonstrated use case.

## TransportSession and configuration checkpoint (2026-11-04)

- The transport/session ownership refactor is in progress. `SerialChannel` owns connection intent, recovery policy, protocol processing and workers. `TransportSession` owns its underlying `ISerialTransport`, creates it via an injected `ISerialTransportFactory`, mediates I/O/status calls and forwards transport notifications only during mediation. `SerialChannel` does not directly create or operate `ISerialTransport`.
- `SerialPortSettings` is the platform-neutral public connection description: endpoint name, baud, data bits, `SerialParity`, `SerialStopBits`, `SerialHandshake`, `RtsEnable` and `DtrEnable`. Our enums have explicit values matching `System.IO.Ports`; translation belongs solely to the concrete transport. Defaults are 115200, 8N1, no handshake, RTS enabled and DTR enabled. When RTS/CTS handshaking owns RTS, ignore `RtsEnable`. Unsupported configurations fail explicitly. `SerialChannelConfiguration` separately owns protocol, pacing, receive-silence and recovery settings; no RTS mode exists there.
- **RTS Toggle has been deliberately removed, not deferred.** Its historical use for the MTI/Yudian AIBUS furnace was likely tied to an older RS-485 adapter, not an AIBUS protocol requirement. If needed, use a contemporary adapter with automatic transmit-direction control. Do not reintroduce Windows-specific toggle support without a new demonstrated requirement.
- Session phase is acquisition / mediation / shutdown / closed, orthogonal to irreversible quarantine. The agreed quarantine transition is a common internal request/handler: atomically establish the flag, set a persistent session-wide manual-reset quarantine signal, then raise `Quarantined` once. No dedicated watchdog or repeated notification. Every cooperative wait must be able to observe quarantine (ordinary signal OR quarantine signal); loops exit cooperatively. Healthy inactivity is not a fault; deadline expiration for an operation that should complete, or for required worker termination, triggers evaluation/quarantine. Stop admitting transport operations, release safe resources, drop references to abandoned ones, and never treat reference clearing as confirmed OS resource release. An already executing native call may never return. Normal intentional shutdown is not quarantine. The channel owns replacement decisions; the quarantine handler must not depend on a potentially blocked lock or external call.
- **Explicitly deferred:** reusing a closed, healthy `TransportSession` for a later acquisition. For now `SerialChannel` creates a fresh session for every acquisition attempt, even if the previous one closed normally. Do not implement reuse during the next work phase unless the user revisits this decision.
- **Build/test status:** user confirmed `dotnet build SerialCommunications.slnx` succeeds on 2026-11-04 after `a3d0232`. Tests deliberately not run pending quarantine semantics and blocking-operation guard design; assistant environment has no .NET SDK.
- **Immediate next checkpoint:** review operation-by-operation quarantine guard design before implementation or tests. The current source audit identifies: acquisition and mediation calls are unbounded; shutdown event removal is outside its guard and late `Close()` completion can enter `Dispose()` after quarantine; maintenance ignores `Quarantined` as an availability-query failure; lifecycle and decoder locks enclose blocking calls/callbacks; receive and transmit completion paths need session identity isolation. Define admission, deadlines, safe teardown, and limits on outstanding abandoned calls before implementing. In particular, settle ordinary shutdown with active I/O: existing fake tests assume `Close`/`Dispose` can interrupt an outstanding write, which must not be assumed safe after a quarantine deadline. Hardware tests inspecting the old transport field via reflection need adjustment. Keep hardware tests opt-in.

## Remaining work before project completion

- **TODO — bounded external calls / FTDI close hang (2026-11-03).** Windows hardware RTS/CTS integration test: COM6 FTDI DUT, COM7 peer RTS low, 256 KiB transmit queued; first run after USB replug succeeds, second run without replug hangs in FTSER2K.sys during IRP_MJ_CLOSE. Both the original 2.12.36.4 and updated FTDI driver reproduce the hang. WinDbg disassembly showed an indefinite KeWaitForMultipleObjects waiting for three internal completion events; suspected worker shutdown-handshake failure is unproven. Root cause could involve FTDI, Windows, USB stack, or interactions. Preserve the test and investigation details, but defer more disassembly. Design requirement: every potentially blocking external operation must have a bounded caller-facing wait and explicit timeout/failure reporting. A timed-out synchronous native call may continue indefinitely: quarantine its transport/session, never concurrently reuse, retry, close, or dispose that object, and never report confirmed resource release without evidence. Audit Open, Close, Dispose, Read, Write, property/status queries, acquisition, receive teardown, and WaitForIdle. Avoid holding lifecycle locks during guarded waits; prevent unbounded accumulation of abandoned workers. Implement a small canonical guard primitive plus operation-specific ownership rules, not a universal wrapper that pretends to cancel native calls. Add deterministic fake-transport tests for permanently blocked operations and late completion. Optionally classify Windows COM ports using PnP metadata (USB, built-in, virtual, unknown) collected outside failure paths, and offer cautious, actionable user guidance; USB replug may help when physically accessible and safe.

- Earlier channel/worker wait audit findings to address in this checkpoint:
  - `Connect()` waits indefinitely for an acquisition attempt to complete if the underlying transport `Open()` never returns. `Disconnect()` from another thread can abandon and release the waiter, but the public synchronous call is not intrinsically bounded.
  - `ReceivePump.Dispose()` performs an unbounded worker join. The receive worker may be blocked in transport acquisition (`BytesToRead` / `Read`), and current teardown disposes the receive pipeline before closing/disposing the transport, so a wedged transport call can prevent teardown from reaching the operation that might release it. A later correction should preserve receive-session isolation and avoid disposing synchronization objects while an abandoned worker could still return and use them.
  - `WaitForIdle()` has no timeout or cancellation path and can wait indefinitely if a transmit operation never returns. Revisit its public API contract rather than imposing an arbitrary hidden timeout.
  - The transmit worker's post-write-error delay uses a non-interruptible `Thread.Sleep(Math.Max(20, MillisecondsBetweenMessages))`; a very large configured interval can leave an obsolete isolated worker alive for that duration, although teardown itself uses a bounded join and does not wait indefinitely for it.
  - Recovery delays and transmit idle waits already have ordinary wake-up signals; add the quarantine escape for session-bound waits. Maintenance acquisition waits are released by explicit abandonment; message dispatch deliberately does not join arbitrary consumer code.
  Reassess these findings in the current blocking-operation design checkpoint; no guard implementation is yet agreed.
- Complete physical hardware qualification on Windows and Linux. Exercise the same behavioral contract on both platforms, using known underlying implementation differences to choose stress points rather than to define different success criteria. Include connection/acquisition and teardown under active I/O, unplug/replug recovery, session isolation, configuration and signal behavior, framing/check correctness, sustained traffic/performance, and relevant timing/edge conditions. Keep hardware tests opt-in so ordinary CI remains hardware-independent.

Except for those items, the current library is considered feature-complete. New capabilities should be driven by demonstrated serial-communications requirements rather than by prospective compatibility.

## Next-conversation orientation

Start by fetching and reading this entire file and current `main` (not an old chat summary). Verify the actual implementation, especially `SerialChannel`, `TransportSession`, `ISerialTransport`, `SerialPortSettings`, `SerialChannelConfiguration`, the new enums, and lifecycle/fake-transport tests. Build succeeded on the user machine; tests are intentionally deferred until quarantine and operation guards are designed. Evaluate session ownership, blocking operations, and shutdown semantics without broadening scope. Respect the explicit deferral of healthy closed-session reuse. Treat this file as constraints and handoff, not as evidence that untested code works. Record only unresolved decisions and easy-to-lose constraints here; put stable public contracts in code/XML docs and README.

## Development rules

- Work directly on `main`; use small coherent commits and re-fetch files immediately before writing.
- Keep library behavior testable without UI dependencies.
- Preserve characterized behavior while modernizing structure; correctness and explicit ownership/semantics outrank convenience.
- Avoid speculative API and naive O(N²) work where scale can matter.
- Proceed autonomously through coherent work; ask for consumer testing at useful checkpoints rather than after every commit.
- Do not claim tests ran unless they actually ran.
