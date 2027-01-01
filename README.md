# SerialCommunications

SerialCommunications is a reusable .NET library for applications that need direct, explicit control over serial communications. It handles serial-port ownership, connection lifecycle and recovery, receive framing, message checks, transmit pacing, diagnostics, telemetry, and faithful byte-oriented message delivery without imposing instrument-specific command/response semantics.

It is the communications engine used by [SerialBench](https://github.com/RoyHinkley/SerialBench), an interactive serial-device workbench, but is designed to be used independently by automated applications such as instrument-control software.

## What the library provides

- Serial-port configuration and transport ownership.
- Explicit connection intent and connection state.
- Automatic recovery when a requested connection becomes unavailable.
- Message and inter-byte transmit pacing.
- Configurable frame layouts with literal start/end sequences and silence completion when no usable end sequence is present.
- Configurable CRC-16 message checking.
- Optional suppression of received messages that fail their configured check.
- Exact byte-oriented received-message evidence.
- Separate trace and error diagnostics.
- Lifetime communications telemetry.
- Reusable binary formatting and CRC helpers.

The library intentionally stops at the communications boundary. Request/response association, response timeouts, retries, polling policy, instrument state machines, protocol-specific field meanings, operator notification, persistence, and presentation belong to the consuming application.

## Adding it to a project

SerialCommunications currently targets .NET 10 and is maintained as a source repository rather than a NuGet package. Add `SerialCommunications.csproj` as a project reference from the consuming solution. For SerialBench development the two repositories are cloned as siblings, but another consumer may arrange the source tree differently and reference the project accordingly.

The library depends on `System.IO.Ports`.

## Basic use

```csharp
using SerialCommunications.Serial;

var configuration = new SerialChannelConfiguration(
    new SerialPortSettings("COM6", 9600, RtsEnable: true, DtrEnable: true))
{
    MaximumMillisecondsSilenceInMessage = 5,
    ProtocolSettings = SerialProtocolSettings.None()
};

using var channel = new SerialChannel(configuration);

channel.DataReceived += data =>
{
    Console.WriteLine(BinaryDataFormatter.ToEscapedText(data.PayloadBytes.Span));
};

channel.Trace += record => Console.WriteLine(record);
channel.Error += record => Console.Error.WriteLine(record);

if (channel.Connect() && !channel.Command(new byte[] { 0x52, 0x0D }))
    Console.Error.WriteLine("Command was not queued; decide how to proceed.");
```

`Command` accepts bytes rather than text. This is deliberate: encoding and protocol representation belong to the consumer. `BinaryDataFormatter` is available when escaped text or hexadecimal byte presentation is useful.

Call `Disconnect()` when the application no longer wants the connection. `SerialChannel` is disposable; disposal performs final teardown.

## Connection lifecycle

The library keeps three concepts separate:

1. **Connection intent** — `ConnectionRequested` records whether the consumer currently wants a connection.
2. **Transport availability** — `ConnectionState` and `Ready` describe whether the serial transport is actually connected and usable.
3. **Communications health** — timeouts, malformed messages, failed checks, and similar evidence describe communication quality rather than connection intent or physical availability.

`Connect()` establishes connection intent and attempts to acquire the transport. If the requested endpoint is unavailable, the configured `SerialRecoveryPolicy` governs subsequent automatic attempts. If an established transport later disappears, SerialChannel releases it and attempts to reacquire a fresh transport while connection intent remains true.

A `Connect()` request made while the channel is connecting, connected, or retiring a previously connected session is rejected and reported through `Error`. `Disconnect()` deliberately clears connection intent, abandons an in-progress acquisition, and stops recovery. A consumer that intentionally wants to cycle or supersede a connection should explicitly call `Disconnect()` and then `Connect()`. During intentional or automatic retirement, `ConnectionState` is `Disconnecting` and the previous session no longer accepts work. Transport cleanup occurs independently of the channel lifecycle lock. Concurrent disconnect/dispose requests cancel recovery and share the same bounded retirement result; disposal prevents new connection requests immediately.

Acquisition stages have independent quarantine deadlines. An intentionally abandoned acquisition may finish orderly release if its outstanding operation returns before its deadline; a quarantined session is never used for another transport operation. `MaximumOutstandingAbandonedSessions` (default 1) controls how many abandoned sessions with outstanding transport work may coexist when another acquisition begins. A value of 0 requires prior work to return first. If the replacement also hangs, the outstanding count can exceed the configured tolerance by one. Further acquisition is suspended, with connection intent preserved and an error reported, until capacity becomes available; automatic recovery remains subject to the recovery policy. Disconnecting and reconnecting do not reset the count. A late return does not establish that an abandoned OS handle was released.

Normal transport operation waits are bounded independently of the serial read/write timeout. A session uses separate reusable receive, transmit, and control execution workers. Quarantine releases waiting callers, prevents further calls, and does not cancel a native operation already executing; a late read or write uses only its isolated buffer. `Ready`, `Busy`, `Idle`, and `Free` report managed connection/transmit state without querying the driver. Maintenance checks availability and open state; pin notifications prompt a guarded signal snapshot and repeated notifications may coalesce. `Command()` returns true when its payload is admitted to the captured ready session, not when transmission succeeds. False means the submission was rejected, not merely that the channel was not ready: it will not be queued for later delivery. Consumers must handle rejection rather than assume eventual transmission. `HaveWork` includes all accepted but unfinished commands, including those undergoing framing or pacing. `WaitForIdle()` waits for the captured transmit session to finish its work, stop, or be quarantined; it never transfers its wait to a replacement session. An idle wait is not proof of successful transmission: it can return after failed commands, stop, or quarantine. An ordinary returned write error (including a serial write timeout) abandons the entire logical command, including any unsent remainder of a byte-paced frame, and reports the failure asynchronously through `Error`. Delivery may be partial or indeterminate. The failed command is not counted as transmitted, and is never retried by the library. Later independently queued commands may proceed if the session is still healthy; any retry or protocol resynchronization belongs to the consumer. Pacing for the next write is measured from the return of the failed attempt. Expiry of the independent mediation deadline instead quarantines the session; outstanding work is abandoned and never replayed on replacement. That does not establish that outstanding native operations returned or that an instrument received a command.

For command-specific transmission outcomes, use `CommandAsync(payload)` instead of `Command(payload)`. It admits and copies the same payload, returning a `Task<TransmissionResult>` that represents this submission only. Status values are `Rejected` (not admitted), `Written` (all local writes returned successfully), `Failed` (ordinary failure), `Abandoned` (session stopped), and `Quarantined` (session quarantined). `WriteRequested` is false if no write was authorized for that command; true means the outcome at the instrument may be indeterminate, even if the native invocation was not actually entered. `Failure` carries the invocation-specific exception for ordinary failures where available. Retiring or quarantining a session settles both queued and in-progress commands without waiting for a stuck native call. The first terminal decision is final, even if the native call returns late or an intentionally stopped session is subsequently quarantined. Completion is asynchronous and independent of the notification queues; tasks may complete out of order or after `WaitForIdle()` returns. A caller cancelling its wait does not cancel the command. Neither `Written` nor an idle channel establishes that the instrument executed the command.

## Framing and message checks

`SerialProtocolSettings` defines the wire frame using four symbols: S is a literal start sequence, P is the application payload, E is a literal end sequence, and C is the message check field. Supported layouts are `P`, `PE`, `PC`, `PEC`, `SP`, `SPE`, `SPC`, `SPEC`, and the exceptional legacy ordering `PCE`.

S and E may contain one or more arbitrary bytes and may also be empty. A layout containing C requires a configured check method. Configured S, E, or check values that are not named by the selected layout remain dormant rather than making the configuration invalid. Message checks cover P only; S and E do not participate.

CRC-16 is the currently supported reusable check calculation. Its initial remainder, polynomial, expected residue, post-inversion, bit order, and check-byte order are configurable through `CrcOptions`. Protocol-specific check selection, bypass values, textual check representations, field meanings, and ACK/NAK interpretation belong above this layer.

Transmit and receive use the same `SerialProtocolSettings` snapshot semantics. `Command()` accepts P and the channel constructs the complete wire frame. If protocol settings change while no incomplete received message is buffered, the new settings take effect immediately. If a message is already in progress, the existing decoder completes that message and the new settings take effect at its decoded boundary, including for following bytes in the same transport chunk. For a corrupt PCE frame whose recognized boundary requires lookahead, unassigned following bytes are passed to the new decoder; a receive-silence observation also resolves any remaining buffered candidates. Each transmitted command and each decoded frame retains one complete protocol snapshot. `StageProtocolSettings()` reports whether the request was admitted to the captured session; retirement or quarantine before admission returns false rather than silently applying the change to another session. Decoder-lock acquisition has a provisional two-second quarantine deadline.

## Receiving data

`DataReceived` supplies a `ReceivedData` value containing byte-oriented evidence about the completed message. `WireBytes` preserves the complete recognized wire frame, including framing and check elements; `PayloadBytes` contains P. Applicable check results and CRC-specific evidence are retained separately. Text decoding is intentionally not performed by the library. A candidate missing required framing/check fields is reported with `FramingValid=false` and exact `WireBytes`; unclassified remaining bytes are not assigned invented framing or check fields. A corrupt stream can yield multiple rejected candidates. Telemetry counts each recognized candidate even when invalid-message suppression prevents its delivery.

`SerialChannelTelemetry.MessagesReceived` counts framed/decoded messages even when a failed check causes a message to be suppressed from consumer delivery. `CheckFailures` independently counts failed checks. These counters advance at decoding, independently of consumer delivery. Bytes or decoded messages from a retired or quarantined session do not update the replacement's receive state.

Public events use conventional .NET event subscriptions, with asynchronous delivery. Lifecycle (`Connected`, `Disconnecting`), modem signal, trace and error notifications share one FIFO dispatcher per channel; received messages have a separate session-scoped dispatcher. Notifications represent observations when queued, not necessarily current state when handled. In particular, `Disconnecting` is a notification, not a synchronous opportunity to delay transport release. There is no ordering guarantee between the two dispatchers. Subscribers run sequentially within each dispatcher; exceptions are isolated, but a blocked subscriber can delay subsequent deliveries on that dispatcher. Pending receive deliveries are discarded on retirement; a delivery admitted before retirement may still finish afterward.

Neither queue has a fixed capacity: communications workers do not wait for slow consumers or discard messages or notifications merely because a handler is slow. As before, pending receive deliveries are abandoned when their session retires. Consumers must return promptly or supply their own admission policy to prevent backlog growth. Disconnect and disposal do not wait for consumer callbacks; already queued lifecycle, signal and diagnostic notifications may be delivered after disposal, while new ones are no longer admitted. Consumers needing orderly diagnostic journal closure may wait on `NotificationDeliveryCompleted` after disposal with their own finite timeout; this observes completion of the existing shared dispatcher, not receipt of abandoned native work or independent receive-data callbacks.

## Diagnostics and telemetry

`Trace` and `Error` are complementary diagnostic events, each delivering a `TraceRecord` with source UTC timestamp (observation time, not physical-wire time), endpoint, category, presentation flags, severity and typed `Observation`. `ToString()` optionally renders a diagnostic line. Consumers may pattern-match observations such as `TransmittedFrameTrace`, `ReceivedFrameTrace`, `CommandTrace`, `WriteAttemptTrace`, `AcquiredBytesTrace` and `SignalStateTrace` without parsing text. Irregular explanatory notices use `TraceText`. Subscribe to both for the complete diagnostic record; error messages (including quarantine diagnostics) are reported through `Error` and are not duplicated in `Trace`. `Trace` records command admission, rejection with reason, authorized write attempts, successful transmission and session abandonment. Write-attempt details include the exact framed wire bytes (or one byte when byte-paced) and elapsed time since the previous returned write attempt or transmit-worker start; they are recorded before requesting the transport write and do not establish that a native call was entered. Abandonment reports the number of discarded queued commands and whether an in-progress command had authorized a write; it does not enumerate the discarded payloads. Use `CommandAsync()` when a program needs a correlated result rather than parsing diagnostics.

Raw receive acquisitions are traced as detail. Recognized receive messages report their exact wire bytes as well as the payload representation; malformed framing and failed checks report the exact candidate once through `Error`, not also through `Trace`, with framing/check validity and suppression status. `ReceivedFrameTrace.Data` contains the exact prefix, payload, suffix, wire and check evidence; `TransmittedFrameTrace` likewise exposes exact prefix, payload and suffix slices of the encoded frame. These observations are admitted at decoding rather than when `DataReceived` subscribers execute. A blocked receive subscriber or retirement of its pending delivery queue cannot erase diagnostics already admitted to the channel's separate diagnostic dispatcher. A decoded-message trace is evidence of recognition, not proof that the application processed that message.

Transport diagnostics include the supplied port settings, protocol selection/admission/adoption, guarded acquisition/shutdown stage progress (including successful buffer discards without claiming knowledge of discarded bytes), and managed read/write entry and return. A transport-operation start is not proof of native entry. Ordinary successful availability, open-state and byte-count polling is not traced. Returned operation exceptions are distinct from guard deadlines; the former retain invocation-specific failure information, not an exception overwritten by another lane. A `TransportQuarantineTrace` identifies the failed guard operation and budget when known and gives conservative recovery guidance. A timed-out close does not prove a particular driver is at fault or that the OS port has been released. Observable OS serial-error notifications are forwarded as `SerialLineErrorTrace` without treating them as connection loss; drivers may omit, combine or delay them. Do not infer a particular damaged frame from such a notification. Raw acquisition evidence precedes decoder-gate admission; telemetry remains ordered with decoding.

Trace and Error records may carry `TraceFlags.Detail`, `TraceFlags.Noisy`, both, or neither. Identical recovery failures after the first three are still reported, marked Noisy rather than discarded. These are independent classifications so the consuming application can choose its own display, logging, and filtering policy.

`SerialChannelTelemetry` maintains lifetime counters for received bytes and messages, transmitted messages, message-check failures, receive notifications, recovery attempts, and successful recoveries. `Telemetry.Reset()` clears those measurements without changing channel operation, connection intent, or connection state.

## Building and testing

From the repository root:

```text
dotnet build SerialCommunications.slnx
dotnet test SerialCommunications.slnx --filter "Category!=Hardware"
```

The solution contains both the library and `SerialCommunications.Tests`. The ordinary test suite exercises framing, checks, receive processing, lifecycle/recovery behavior, telemetry, and related communications semantics without depending on a GUI or physical serial hardware. Real-port integration tests are opt-in so normal CI remains hardware-independent. To enable them, explicitly set `SERIAL_TEST_DUT_PORT` and `SERIAL_TEST_PEER_PORT` to the connected test endpoints and select the hardware category (or an individual test). There are no implicit COM-port defaults. RTS/CTS tests additionally require `SERIAL_TEST_RTS_CTS=1` and the specified modem-control wiring; operator-coordinated removal tests require `SERIAL_TEST_PHYSICAL_LOSS=1`. Run physical-loss and blocked-flow-control tests separately with suitable hardware and an operator present: a driver hang may leave the OS port unavailable even though the channel returns. The isolated `Diagnose_flow_controlled_write_and_shutdown` test additionally requires `SERIAL_TEST_BLOCKED_WRITE_DIAGNOSTIC=1`. It verifies observed CTS low, waits for managed write-start evidence, and records write and teardown outcomes. A quarantine is an acceptable bounded, diagnosed outcome, not evidence of native cancellation or port release. Do not repeat after a quarantine until the hardware is usable; the test cannot prove native Write entry. The active-transmit removal test records OS disappearance and channel-state observation times, the original command outcome, and peer-received byte count. It is skipped rather than credited if interruption was not established.

## Design boundary

SerialCommunications should remain useful to both interactive tools and unattended instrument software. In particular, it should report communications facts rather than decide application policy. It should not decide which response belongs to a request, how many responses an instrument should produce, when an application should retry a command, whether an operator should be notified, or how a protocol-specific state machine advances.

This boundary is intentional rather than an omission: those policies vary substantially between devices while the underlying serial mechanics are reusable.

## Serial control signals

`SerialPortSettings` configures RTS and DTR with `RtsEnable` and `DtrEnable`, both enabled by default. When RTS/CTS handshaking owns RTS, the transport ignores the explicit `RtsEnable` setting. `SerialSignalState.Rts` is nullable: `null` (rendered `RTS=?`) means RTS is handshake-owned and cannot be queried through `SerialPort.RtsEnable`. CTS and the other available signal values continue to be sampled. RTS Toggle is not supported; RS-485 transmit-direction control, where needed, should be provided by a suitable adapter.

## License and provenance

SerialCommunications is licensed under the GNU General Public License version 3; see `LICENSE.txt`.

The library was developed within SerialBench and extracted into this independent repository in October 2026. Earlier development history remains in the SerialBench repository, which was named `SerialPortTerminal` before the split.

## Receive silence and USB serial ports

`MaximumMillisecondsSilenceInMessage` measures elapsed silence between host-side receive acquisitions, not between physical UART characters. USB bridge buffering, driver notification latency and OS scheduling can produce acquisition gaps much longer than the wire character interval, even during a continuous transmission. Choose a conservative timeout for the actual hardware, software and protocol rather than deriving it from baud rate alone. For silence-delimited messages, the timeout must also be short enough to distinguish successive messages; explicit suffix framing normally completes a message without waiting for silence.

For example, physical qualification at 115200 baud using USB serial adapters observed a 22 ms acquisition gap within one transmitted frame, causing a 20 ms timeout to split it. A 100 ms timeout is a conservative choice for that bench setup, not a universal guarantee. The default of 5 ms is not suitable for every transport or protocol.
