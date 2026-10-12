# Codex app-server protocol client

`CodeAlta.Codex` is the low-level app-server client. `CodeAlta.Codex.Generator`
produces its checked-in contracts from a pruned JSON Schema snapshot. These
projects have no runtime JSON-RPC dependency. `CodeAlta.Agent.Codex` is the native
harness adapter, registered by `CodeAlta.Hosting` as `codex-app-server`. The existing
`codex` provider still uses CodeAlta's own agent loop.

The snapshot was exported from Codex CLI **0.162.1**, including experimental
contracts. `CodexProtocol.Version` and `SchemaSha256` identify the compiled
snapshot. Dynamic tool registration requires the caller to set
`InitializeCapabilities.ExperimentalApi`; including its DTOs does not enable it.

## Generated surface

- Eighteen client requests: initialize, account/read, account/rateLimits/read,
  model/list, thread/start, thread/resume, thread/read, thread/list, thread/unsubscribe,
  thread/inject_items, thread/turns/list, thread/items/list, thread/compact/start,
  thread/backgroundTerminals/list, thread/backgroundTerminals/terminate,
  turn/start, turn/steer and turn/interrupt.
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
String enums use their original wire values. Twelve explicitly approved untagged
unions retain a `JsonElement` through generated converters: approval policies and
command decisions, Codex error details, function-call output, MCP enum/primitive
schemas, multi-agent mode, session/subagent source and the history item cursor.
The cursor can be an opaque string or an anchor object; callers preserve either
wire shape through its generated converter. Simple string variants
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

## Native runtime adapter

`CodeAlta.Agent.Codex` starts one owned app-server connection per CodeAlta session.
The native reader drains independently of the CodeAlta segment consumer. Native
coding tool calls are projected as owned wait-only definitions; they cannot fall
back to a registered CodeAlta tool. Text, reasoning, plans, diffs, command output,
usage and terminal outcomes retain native thread/turn/item identities.

During a fresh thread start, early native events are staged in a bounded FIFO.
Routing, tools and interactions begin only after the root identity and its durable
checkpoint are acknowledged. The gate wakes without requiring another native
event; failed startup or overflow closes the connection before a coding turn.

A new native binding gives prior CodeAlta history as quoted context once, without
executing historical calls. Subsequent turns send incremental user input. A
changed history prefix creates a new binding. Input attempts are checkpointed
before turn/start; an ambiguous acknowledgement prevents automatic repetition.
Binding fingerprints use canonical history, so ordinary image pruning in the
provider view does not discard a valid thread. Cancellation or failure during a
native tool wait joins interruption and connection cleanup before the run ends.

CodeAlta's system and developer context is passed as native developerInstructions,
without replacing Codex baseInstructions. Changed instruction generations require
a process restart and cold thread/resume; an idle loaded thread cannot apply them.
Native configuration therefore restores canonical instructions during compaction.
Injected developer messages are not used as durable instruction updates.

The adapter exposes an acknowledged checkpoint hook in AgentSession. Provider
state is persisted before native effects are allowed to proceed. Its replay policy
preserves pending external calls for later reconciliation rather than synthesizing
an observed failure. Other providers retain their existing replay behavior.
Native window usage remains authoritative when compaction reduces the context;
the previous larger local estimate cannot overwrite that reduced snapshot.

## Tool and interaction bridge

New native threads register the stable `codealta` namespace with `alta`,
`list_tools` and `call_tool` functions. Discovery and invocation use the current
run registry, including tools activated or replaced during the same native turn.
Codex's own tools remain native; only these explicitly registered bridge calls
execute host tools.

Every bridge invocation records intent before execution. CodeAlta prepares tool
images and commits the canonical tool result to its journal before the adapter
records the observed result and replies to Codex. The checkpoint retains the
exact reply, frame-written status and observed native completion separately.
Duplicate native requests share one execution. An intent with no observed result
is uncertain and cannot execute again automatically. A persistence failure
prevents delivery; failed delivery does not permit repeating the tool effect.

Approvals, path/network grants and questions use the current owned run handlers.
Their asynchronous waits do not block the native reader. Replies are checked
against the current thread, turn and run before delivery. MCP scalar forms
support strings, string enums, booleans and numbers with required-field and
bound validation. URL forms, specialized schemas and command requests requiring
unsupported grants are explicitly canceled. Optional policy proposals do not block
plain command approval when a supported choice is available; CodeAlta never applies
the proposed amendment. Incomplete commands and proposal-only choices are canceled
before prompting. Cancellation remains the safe fallback for malformed choices.
Scalar numeric values
retain their exact JSON representation; integer checks and bounds do not round
through floating point. Numeric tokens over 256 characters or a scale outside
plus/minus 1024 are unsupported. Stale, malformed and unsupported requests never
grant permission. Interaction callbacks wait for the acknowledged binding to be
durable, and affirmative replies remain bound to their run through write admission.
A binding-acknowledgement timeout fails its owned connection, so a delayed
checkpoint cannot leave Codex waiting for a consumed interaction request.
MCP questions retain the originating server and its message alongside the scalar
field prompts.

## Controls, recovery and ownership

Immediate steering targets both the active CodeAlta run and native turn. Each
accepted input has a unique durable client message ID, even when two inputs are
identical. The canonical writer records accepted input without sending it again.
Steering waits for the durable turn-start acknowledgement, then checks that the
original run and native turn are still active before admitting its input.
Native initiated turns add no synthetic user prompt. Explicit interruption stops
the owned turn; background terminals use their own list and terminate operations.
An initiated turn waits for its own run attachment while the prior turn finishes
its projection; its tools and interactions retain that distinct run ownership.
Local summary compaction stays disabled. Manual compaction requires an observed
completed context-compaction item and successful native terminal, rather than
just the request acknowledgement.

A native command can outlive its originating turn. A matching live terminal after
turn completion produces one observed running-state tool result; the native
command keeps its own lease until its final outcome is committed. Disappearance
from the live list does not establish success. Late output and the final native
item are durable content events under the original thread/turn/item identity,
without a second canonical tool result. The reader never waits for their journal
writer. Output bursts are coalesced with a 128 KiB pending limit and an explicit
truncation marker; the final native item retains its aggregated output.

Fresh-process recovery runs before generic missing-result normalization. It
pages native turns and items, matches accepted input IDs, restores canonical
observed tool results, and projects missing native outcomes by stable identity.
Input intents include the target accepted-user count. A lost acknowledgement on
any turn can therefore be reconciled without resending that turn's input.
Canonical calls and results are reconciled independently of timeline content IDs.
Synthetic interrupted results have a distinct origin and cannot establish an
observed tool outcome. A missing observed bridge output can be repaired through
`thread/inject_items` after committing its unique response-item identity and
exact payload. Recovery never repeats that delivery attempt when its receipt is
uncertain, and never repeats the tool effect. Unresolved input, tool or delivery
attempts appear in history and block automatic continuation of that binding.

Attachment tokens identify a particular process owner; cleanup from an old
session cannot detach a replacement. Native descendants, background terminals
and in-flight operations hold separate leases. Append-only owner checkpoints
remain in the original root journal after attachment retirement, and retired
owners cannot update the replacement provider's canonical state. Conversation
fingerprints acknowledge committed journal history; a pending assistant
projection cannot advance an owner checkpoint's history revision. Instruction
changes remain pending while retained work prevents a cold rebind. Explicit
runtime shutdown cancels and joins owned work with bounded cleanup; a failure to
join retains the dependencies and reports the failure.
Before explicit owner shutdown cancels readers, the adapter verifies native
descendant ancestry and drains each loaded thread's paginated terminal list.
Failure to obtain or confirm that native cleanup retains the connection for an
explicit retry. A native empty list acknowledges manager state, not OS exit.
The owned client terminates processes before closing stdin, and concurrent
disposal callers join the same cleanup.

On Linux x64/arm64, ownership uses instance-held pidfds (Linux 5.3 or newer with
accessible procfs and pidfd syscalls). Descendant censuses run while background
terminals are observed, immediately before each native termination and before process disposal.
They retain identities through wrapper exit and reparenting. Signals use the
retained descriptors, never a recycled numeric PID. Captured descendants are
terminated before their wrappers and CLI,
and one bounded deadline observes their exit. Children that spawn and reparent
between censuses cannot be established by this mechanism; it is not OS sandbox
containment. Other platforms retain the existing process-tree termination path.
Unsupported Linux ownership support fails visibly rather than signaling an
unverified process.

Transient background-list failures preserve observed tasks and leases and retry
the read. Completed worker failures are reported after joined resources are
released; only an unfinished worker deadline retains its dependencies.

Releasing a parent through `AgentHub` retires its attachment while the hub retains
the original runtime lease for native work. That runtime is reaped after its
process owners retire. Explicit hub shutdown cancels and joins both attached and
retired runtimes. Automatic-retention claims follow that original runtime until
physical cleanup completes; retiring an attachment does not release its journal
or its descendants' journals. Native resume claims the target and original
lineage before journal access, including unavailable-provider journal views.
Child context preparation claims the child, parent and root before journal
creation. Uncertain cleanup retains these claims with the actual dependency.

## Mixed delegation

Owned coding processes enable `multi_agent_v2` and
`multi_agent_v2_dynamic_tools`. Account/model probes leave these overrides off and
start no coding turns. Native descendants share their original process; ordinary
CodeAlta delegates have their own runtimes and remain editable.

The reader routes each native thread into its own bounded mailbox. Admission
retains a provisional descendant lease before asynchronous ancestry checks. A
child must have a complete `parentThreadId` chain to the original root and the
same native session identity. The spawning turn is established only by a
`subAgentActivity` `started` item in its immediate parent's native history or
notifications. Unknown spawning provenance keeps effects paused. Cycles, foreign
roots, foreign sessions and direct-input threads cannot borrow the root context.

Bindings record stable local/native identities, the immutable original owner,
immediate parent and spawning turn, provider, native workspace and original
catalog directory. They are
committed before host tools, interactions or subscriptions become available.
Each turn rebuilds a child-scoped tool registry; tools activated within a turn
remain immediately callable. Its observed bridge results commit to the child's
journal before native delivery. Passive views project the existing native turn
without issuing `thread/start` or `turn/start`. They support history, status and
exact targeted interruption, and reject direct prompts, steering, compaction and
provider changes. CodeAlta's automatic parent-notification prompts are suppressed
for these views because Codex already owns native result delivery.

Cold child recovery reads the original owner's append-only checkpoint, resumes
the original root before native parents and children, and reconciles child history
before generic replay repair. It does not load a replacement provider's root
state. Missing or changed original executable/profile configuration permits a
journal-only view with unavailable live controls. Native child discovery uses
paginated `thread/list` with an ancestor filter; spawning proof uses paginated
`thread/items/list`.

A resumed child with an in-progress native turn adopts that turn even when
`thread/resume` emits no new `turn/started`. Existing native commands are observed
through their original identities; recovery never executes them again. Warm root
reattachment acquires the original runtime while retained descendants own it.
Completed native items and turns are reconciled before buffered notifications
are projected, including children without a first local checkpoint. Only
unfinished items create active observation waits. A child tool infrastructure
failure immediately quarantines its view, interrupts the captured native turn
and joins its workers. Duplicate and later callbacks are explicitly denied;
root and sibling routing continues unless the shared protocol transport fails.
An uncertain host effect is never executed automatically again.
Late child terminal output and final outcomes publish through the original
child view only after their journal append succeeds, including after parent
attachment retirement.

Idle descendants conservatively retain ownership because their native parent can
wake them later. Parent attachment retirement therefore leaves descendants on
their original connection and keeps changed instructions visibly pending. New
turns of a detached root drain into owner-tagged `codex.retiredRoot.*` events;
without an original run, all host callbacks receive explicit denial/cancellation.
They never write replacement canonical conversation or provider state. Physical
owner shutdown cancels and joins child routing, projections and interactions
before releasing the shared connection.

## Configuration and Desktop

The disabled built-in **Codex App Server** entry uses `codex-app-server` for both
its default key and its adapter type. Every existing key and type keeps its
meaning; `codex` continues to use CodeAlta's loop with subscription authentication.
Enable the new entry in Desktop Settings → Providers, or configure a separate
key with the same type:

```toml
[providers.codex-app-server]
enabled = true
display_name = "Codex App Server"
type = "codex-app-server"
# command = "/absolute/path/to/codex"
# codex_home = "/absolute/path/to/a/cli/profile"
# model = "model-id-from-the-cli-catalog"
# reasoning_effort = "low"
# single_model_id = "model-id-from-the-cli-catalog"
# models_include_regex = "^model-prefix"
# permission_mode = "default"
```

`command` names an executable, not a shell command; Windows requires the native
`.exe`. `codex_home` must be an absolute directory and becomes the owned
process's `CODEX_HOME`. An omitted profile follows the CLI's inherited profile.
Use `codex login` for that profile. CodeAlta neither imports nor writes its
credentials, approval policy or sandbox configuration. Arbitrary CLI arguments,
API credentials and endpoint fields are rejected for this adapter.

`permission_mode` selects CodeAlta's host approval preference: `default`,
`acceptEdits` or `bypassPermissions`. It applies to host tools and owned
interactions, and never overrides Codex's native sandbox or approval settings.
Executable/profile fields, the default model/effort, a single selectable model
and a discovered-model regular expression round-trip through Desktop settings.
Account, rate-limit and model probes launch short-lived processes in this
profile and send no `thread/start` or `turn/start`.

Native descendant views stay in their original catalog scope even if Codex gives
them another working directory. Desktop displays their history, owned questions
and approvals, runtime status, background tasks and targeted stop controls.
They have no direct composer, provider selector, steering or compaction control.
Ordinary CodeAlta delegates retain their editable session controls. New UI
behavior is confined to Desktop; the TUI uses the shared registered adapter.

## Validation

Deterministic coverage lives in `CodeAlta.Agent.Codex.Tests` and
`CodeAlta.Codex.Tests`. Live acceptance requires an explicitly selected model
and an isolated CLI profile. Keep run-specific results in session artifacts,
with deterministic, live and environment-skip evidence recorded separately.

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
