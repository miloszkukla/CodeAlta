# Codex app-server protocol client

`CodeAlta.Codex` is the low-level app-server client. `CodeAlta.Codex.Generator`
produces its checked-in contracts from a pruned JSON Schema snapshot. These
projects have no runtime JSON-RPC dependency. They are not registered as a model
provider: the existing `codex` provider still uses CodeAlta's own agent loop.

The snapshot was exported from Codex CLI **0.162.1**, including experimental
contracts. `CodexProtocol.Version` and `SchemaSha256` identify the compiled
snapshot. Dynamic tool registration requires the caller to set
`InitializeCapabilities.ExperimentalApi`; including its DTOs does not enable it.

## Generated surface

- Twelve client requests: initialize, account/read, account/rateLimits/read,
  model/list, thread/start, thread/resume, thread/read, thread/unsubscribe,
  thread/compact/start, turn/start, turn/steer and turn/interrupt.
- The initialized client notification.
- Six server request contracts: command/file approval, user input, MCP elicitation,
  additional permissions and dynamic tool calls.
- Twenty-six server notifications for thread/turn/item lifecycle, text and
  reasoning deltas, output, plans, diffs, usage, compaction and errors.

Client methods, incoming dispatch and JSON metadata are generated together.
Consumers match `CodexNotification<TParams>` and
`CodexServerRequest<TParams, TResult>` instead of comparing method strings.
Requests expose typed `ReplyAsync` and `RejectAsync`; a reply can be attempted
only once, including when delivery fails.

Tagged unions such as `UserInput` and `ThreadItem` use generated derived records.
String enums use their original wire values. Eleven explicitly approved untagged
unions retain a `JsonElement` through generated converters: approval policies and
command decisions, Codex error details, function-call output, MCP enum/primitive
schemas, multi-agent mode and session/subagent source. Simple string variants
have named members such as `AskForApproval.Never` and
`CommandExecutionApprovalDecision.Accept`. Open/schema-valued fields also retain
JSON. The generator is specific to this selected protocol surface, not a general
JSON Schema validator; inline structural constraints are not all encoded in C#.
New untagged unions fail generation until their representation is reviewed.

`ServiceTier` on `ThreadStartParams`, `ThreadResumeParams` and `TurnStartParams`
uses `CodexOptionalString` to preserve omission, a string and explicit null.
Leave it at its default to omit the override, set `ServiceTier = new("fast")`
to request a tier, or set `ServiceTier = new(null)` to clear the tier override.
The generator maps these three fields explicitly because JSON Schema does not
identify the upstream nested-option semantics.

## Connection ownership

`CodexClient.ConnectAsync` takes an absolute executable path, process options,
connection limits and `InitializeParams`. It starts `codex app-server`, drains
stderr without retaining its content, performs initialize then initialized, and
returns the client. Dispose terminates only that owned process tree. Windows
callers must provide the native Codex executable rather than a `.cmd` shim.
`CodexHome` can isolate a profile; when omitted, Codex uses its inherited profile
and manages its own authentication. The client does not import or refresh OAuth
credentials. Raw protocol payloads are never logged.

The stream constructor is useful for testing and other process hosts; those
callers perform the handshake themselves. The streams must support cancellation
of asynchronous I/O. `LeaveOpen` controls stream disposal.

The reader correlates client responses independently of the incoming channel.
It never waits for consumers or response writes. Unknown requests are rejected
with method-not-found on a separate bounded writer queue; unknown notifications
are retained as `CodexUnknownNotification`. A known notification whose payload
cannot be decoded is also retained raw, so new enum/union values do not close
unrelated calls. Undecodable known server requests receive invalid-params on the
same writer queue. Both numeric and string server IDs preserve their original
wire type. Typed response decoding failures affect only their own client call.

Drain `Messages` continuously. The default queue holds 256 messages; overflow
fails the connection and all pending calls without dropping events. Malformed
frames, EOF and write failures also fail pending calls and reject future calls.
Frames are limited to 8 MiB of UTF-8 data, excluding the final LF delimiter.
Calls and writes have a thirty-second deadline by default. Caller cancellation
can stop admission or the response wait; after a write starts its complete
JSONL frame is sent or the connection closes. Cancellation of a client wait
does not interrupt a Codex turn; use `TurnInterruptAsync` for that operation.

The protocol client does not map CodeAlta sessions to Codex threads, execute
CodeAlta tools, handle permissions, project events to the UI or register a
provider. Those responsibilities belong to a subsequent harness adapter.

## Regeneration

From `src`, regenerate the checked-in contracts without launching a server:

```sh
dotnet run --project CodeAlta.Codex.Generator -c Release -- \
  CodeAlta.Codex/schema/protocol.json CodeAlta.Codex/generated
```

To deliberately update the pinned version, export its schema and import the
selected surface first (supply the version reported by `codex --version`):

```sh
codex app-server generate-json-schema --experimental --out /tmp/codealta-codex-schema
dotnet run --project CodeAlta.Codex.Generator -c Release -- \
  --import /tmp/codealta-codex-schema CodeAlta.Codex/schema/protocol.json 0.162.1
```

Then regenerate, review the schema/contracts together and run
`CodeAlta.Codex.Tests`. Its deterministic tests compare generated files with the
checked-in files, round-trip unions, and exercise interleaving, cancellation,
deadlines, overload and process cleanup. Set `CODEALTA_TEST_CODEX_PATH` to an
absolute installed CLI path to include the isolated initialize/model-list smoke
test. It starts no coding turn and uses no model credentials.
