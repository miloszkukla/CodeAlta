# Codex app-server validation

The adapter and selected wire schema target Codex CLI **0.162.1**. Deterministic
transport/runtime tests and live model acceptance are separate evidence. Passing
scripted tests does not establish live model behavior or every native sandbox
configuration.

## Deterministic checks

Builds and tests are serialized because the desktop build shares frontend output
and generated RPC contracts. Use the configuration that leaves a running CodeAlta
application's binaries alone; see [the development guide](development-guide.md).
The TUI remains part of the solution build and test run.

```sh
cd src
dotnet build -c Release
dotnet test -c Release --no-build -m:1
cd CodeAlta/frontend
npm test
cd ../../../site
lunet build
```

The native suite covers instruction generations, context bootstrap, interleaved
and parallel items, images, approvals/forms, dynamic tool activation, intent/result
persistence, duplicate delivery, uncertain recovery, native controls, retained
ownership and child routing. Hosting/catalog/Desktop suites cover compatibility,
profile isolation, probes, optional generated RPC fields and passive controls.

Linux process cleanup has its own real-process regressions. The client closes
stdin only after owned termination, retains captured pidfds through native
wrapper exit and reparenting, and joins concurrent disposal. A separate process
must survive that cleanup. Native terminal-manager acknowledgements and actual
OS process exit are asserted separately.

## Opt-in live checks

Live tests require an explicitly selected executable and isolated CLI profile.
The test fixture never reads or copies credentials, changes profile configuration,
or prints account identity or raw protocol frames. Sign in and configure the
owned profile before running it. Do not select the user's working profile for
these disposable scenarios.

```sh
CODEALTA_TEST_CODEX_CLI=/absolute/path/to/codex \
CODEALTA_TEST_CODEX_HOME=/absolute/isolated-profile \
CODEALTA_TEST_CODEX_MODEL=gpt-6-luna \
CODEALTA_TEST_CODEX_TURN=1 \
dotnet test src/CodeAlta.Agent.Codex.Tests/CodeAlta.Agent.Codex.Tests.csproj \
  -c Release --filter TestCategory=CodexLive
```

The model must appear in that account's CLI catalog. Missing opt-in variables
skip live cases; an expected file effect, callback or identity that does not occur
fails its scenario. Select individual methods to repeat only a failed scenario.
Ordinary suite runs never consume model access implicitly.

The turn cases use the production native adapter, `AgentRuntime` and a durable
file journal. Task-owned bridge handlers make their effects observable. They
exercise the adapter and native CLI, separately from the Desktop inspection.

The owned validation profile uses CLI settings rather than adapter overrides:
`approval_policy = "on-request"`, `sandbox_mode = "workspace-write"`, low reasoning,
and `features.default_mode_request_user_input = true`. The installed 0.162.1 CLI
rejects `approval_policy = "untrusted"` as removed. A profile under `/tmp` also
prevents Codex from creating native helper aliases, so this run uses a task-owned
profile outside `/tmp` and disposable workspaces under `/tmp`.

## Desktop inspection

The isolated Desktop was driven through its MCP server on Linux GTK4/WebKitGTK6,
with owned Xvfb, catalog, data and discovery roots. The real provider form was
inspected in dark and light themes at 760 pixels. A separately mounted actual
native child panel exposed information and targeted stop, no editing controls,
and made zero host mutation calls.

The initial acceptance run skipped browser component tests because its launcher
searched only Windows Edge locations. The new native panel fixture
was additionally bundled and mounted in the actual WebKit surface through MCP;
this verifies the component, not an end-to-end live child RPC attachment.

At 420 pixels the Linux fallback title bar triggered a React update loop in the
unchanged FlexLayout overflow path. The candidate does not alter that path. A
phase-start binary was not executed, so this is an environment observation with
source attribution, not a proven baseline comparison. The 760-pixel provider
inspection and component checks completed successfully. GTK/WebKit dependencies
were extracted into a task-owned directory and exposed in a private mount
namespace; system packages and the normal application were not changed. The
inner WebKit sandbox was disabled only inside that disposable outer isolation.

## Recorded results

Acceptance on **2026-10-10** used Codex CLI **0.162.1**, an isolated ChatGPT
profile and **GPT-6 Luna**, with low reasoning effort. The accepted named live
runs passed all **12 cases**, with no failures or skips:

| Scenario | Cases | Observed evidence |
|---|---:|---|
| Account, models and usage | 1 | Configured profile, three probe processes, unchanged native thread list |
| Native coding | 1 | File correction and executed stdout token; zero host executions of native tools |
| Dynamic bridge activation | 1 | Current registry discovered the activated tool; one observed effect and durable reply |
| Questions and command approvals | 3 | Owned answer callback; approved file effect; denied effect absent |
| Steering | 1 | Stale identities rejected; accepted input journaled once; no invocation replay |
| Targeted interruption | 1 | Exact run canceled and its bridge worker joined |
| Background terminal | 1 | Stable running identity, targeted termination and final native stdout; no canonical result replacement |
| Explicit owner shutdown | 1 | Exact owned CLI ancestry and uniquely identified native OS process; actual process exit after shutdown |
| Native compaction and fresh-process resume | 1 | Completed compaction, same thread in a new process, developer requirement retained, bridge effect not repeated |
| Mixed delegation | 1 | Native child shared its owner; ordinary delegate used a separate editable runtime; child-scoped effects and targeted stop |

Mixed acceptance explicitly uses the pinned V2 `collaboration.spawn_agent` API
with `task_name`, `message` and `fork_turns = "none"`. Its `alta` acceptance handler
creates an actual `AgentRuntime` delegate; it does not prove the entire desktop
RPC or `alta` command-service path end to end.

Initial live runs exposed two adapter defects: events could arrive before a fresh
root binding was acknowledged, and optional native policy proposals suppressed
ordinary command approvals. Failed-before regressions reproduced both; the five
startup cases and 23 approval cases pass after correction. The native
deterministic cases passed **305/305**. The ordinary native suite separately skips
its 12 opt-in live cases; their accepted evidence is recorded above.

Live OS observation also reproduced a Linux cleanup defect: the native manager
could remove a terminal while its nested Python process survived reparenting.
Process-first disposal fixed the stdin ordering regression; retained pidfds and
verified native cleanup fixed the observed orphan. The final owner-shutdown live
case passes. Deterministic process regressions cover concurrent disposal,
reparented leaves, unrelated-process survival and exited-descriptor release.
Eight native shutdown rows cover pagination, fresh empty confirmation, failed
cleanup retry and exact descendant ownership. An existing polling deadline test
now asserts the earlier native-terminal shutdown stage.

Astra's final review found a further census ordering gap: shutdown could observe
a terminal created during its awaited native reads, then reap the wrapper before
capturing the new leaf. The gated real-process regression reproduced successful
shutdown with that leaf still alive. Refreshing ownership immediately before each
native termination retains the leaf's pidfd before reparenting. The regression
also checks exact root/wrapper/leaf ancestry, a fresh empty native list and an
unrelated process that survives cleanup. All 11 focused shutdown rows pass after
the correction; the final live OS owner-cleanup repeat passes on Luna in nine
seconds. Initial fixture setup errors were
corrected before obtaining this failed-before evidence.

| Requirement | Regression or live evidence |
|---|---|
| Owned process join before stdin close | `ConcurrentDisposal_TerminatesNativeDescendantsBeforeClosingStdin` |
| Reparented leaf retained; foreign process survives | `CapturedNativeDescendant_IsTerminatedAfterItsWrapperExits` |
| Exited pidfds do not accumulate | `CompletedNativeDescendant_ReleasesItsRetainedPidfdOnTheNextCensus` |
| Late shutdown terminal retains its nested leaf | `TerminalBornAfterInitialShutdownCensus_RemainsOwnedAfterItsWrapperIsReaped` |
| Terminal pagination and fresh empty proof | `ExplicitOwnerShutdown_PaginatesTerminalsAndWaitsForFreshEmptyProof` |
| Cleanup failures permit explicit retry | `FailedNativeCleanup_RetainsConnectionAndAllowsExplicitRetry` |
| Native ancestry authorizes only owned cleanup | `ShutdownTargetsOwnedDescendantsByTheirOwnThreadIdsAndIgnoresForeignCensusRows`, `InvalidDescendantAncestry_RetainsConnectionWithoutTerminatingUnverifiedThreads` |
| Actual live OS exit | `OwnerShutdown_TerminatesTheActualNativeBackgroundProcess` |
| Native compaction and durable continuation | `CompactionAndFreshProcessResume_PreserveInstructionsAndNeverReplayTheBridgeEffect` |
| Native and CodeAlta delegation coexist | `MixedDelegation_CliChildSharesItsOwnerAndCodeAltaDelegateOwnsAnEditableRuntime` |
| Archive reply releases admission before a follow-up | `CompletedArchiveEvidence_AllowsImmediateSequentialAdmission` |
| Canceled archive wait preserves owned write and shutdown drain | `AdmittedArchiveWrite_CallerCancellationPreservesAdmissionAndCloseJoinsSettlement` |
| Directory completion reply releases admission before a follow-up | `CompletedRead_AllowsImmediateSequentialAdmission` |
| Canceled directory read preserves admission and shutdown drain | `CanceledWaitAndClose_RetainAdmissionUntilWorkSettles` |
| Strict journal reads share the injected writer's gate | `RetiredRootInitiatedTurn_DeniesHostEffectsAndKeepsItsRetainedProcessAlive`, `NativeChildAndWarmRootReattachment_ShareTheOriginalRuntimeThroughParentRetirement`; internal `GetJournalStore`, unchanged `AgentHub` journal wiring |

The question fixture needed explicit user-input activation, and background output
acceptance needed the final native aggregate rather than an assumed early delta.
The initial mixed prompt also failed to invoke native spawning; the explicit V2
prompt passed on Luna. An early Sol question retry used the same incomplete
fixture and failed; the corrected accepted question used Luna. These were fixture
and prompting corrections, not evidence of adapter ownership failures.

A later final-tree mixed-delegation repeat on Luna invoked `alta` before native
spawning, contrary to the required first-call sequence. The fixture held that
request without creating an ordinary runtime and reached its bounded deadline.
This model-ordering failure is recorded separately from the accepted earlier
Luna case and from deterministic ownership evidence.
The unchanged focused mixed scenario then passed on **GPT-6 Sol**, low reasoning,
in 27 seconds. Background controls and compaction/fresh-process resume also
passed their Luna repeats; the earlier OS owner-shutdown case passed on Luna in
seven seconds.

Full-suite validation also exposed an existing Desktop archive admission race.
The archive RPC and its surrounding catalog/admission sources are byte-identical
to the pre-feature commit `dece5c27790d60f7519343119792be391414d139`. A matched
baseline Desktop run passed; this does not disprove the timing race. The new
immediate-follow-up stress regression reproduced `busy` at request 10 before the
fix. Archive settlement now releases its admission slot and publishes its reply
under the same gate, while retaining admitted writes through caller cancellation
and host close. This focused correction is committed separately.

The final serial confirmation reproduced the same existing settlement race in
directory completion. Its production RPC was unchanged from the pre-feature
baseline. A new sequential-read regression returned `busy` at request 56 before
the correction. Directory settlement now releases admission and publishes its
reply under the same gate. All seven directory-completion tests pass, including
canceled-wait and close ownership; the full Desktop suite passes 888 cases with
one Windows-only skip. This correction is also committed separately.

The complete validation uses a task-owned `TMPDIR` outside a Git ancestor. An
existing empty `/tmp/.git` directory caused six root-resolution failures in the
initial run and was left untouched. Parallel suite runs also produced intermittent
stream/reader/Claude ordering failures; the five affected narrow methods passed
on both the immutable pre-feature baseline and candidate under matched serial
execution. Those narrow results establish no deterministic regression in that
comparison, not universal baseline attribution for every timing failure.

A new shutdown fixture also exposed its own observation race: the client could
consume the empty proof and finish before the fake server's post-reply counter
continuation ran. The test now joins an explicit post-reply signal before reading
that counter; its checks for connection retention, fresh proof and targeted
termination remain intact.

The retained-root fixture's independent strict journal reader could also observe
an in-progress append. The fixture now reuses the store already injected into its
native attachment, through the internal `CodexTurnExecutor.GetJournalStore`
accessor. Reads share the owner's existing journal gate; no reflection, public
API change, global lock or tolerance for malformed records is added. An attempted
full-retirement wait was rejected by the child-view test because retained views
correctly keep their owner alive. Production journal wiring remains unchanged.

The full Release solution build passed with **zero warnings and errors**,
including Desktop and TUI. Frontend tests passed **952 cases**, failed **0** and
skipped **21** because Edge was unavailable. The latest accepted .NET results
cover all nine suites in one final serial run: **6,049 passed**, **0 failed**,
**44 skipped**. This run includes both fixture observation corrections, both
separately committed Desktop admission fixes and the late-terminal regression.
All 15 focused shutdown,
retirement and native-child cases also passed with the shared journal store.

| .NET suite | Passed | Skipped |
|---|---:|---:|
| Native Codex adapter | 305 | 12 |
| Codex protocol/process | 58 | 1 |
| Catalog | 343 | 3 |
| Desktop | 888 | 1 |
| Hosting | 367 | 17 |
| Orchestration | 395 | 0 |
| Plugin abstractions | 45 | 0 |
| Plugins | 218 | 0 |
| Core/shared providers | 3,430 | 10 |

The ordinary run skips 12 authorized-profile Codex live cases, one installed-CLI
protocol probe and 10 Claude live cases. Hosting skips 16 opt-in lock/probe cases
without their audited apphost/root and one disabled API-inventory case. Catalog
skips its incremental watcher case and two Windows ACL cases; Desktop skips the
Windows shortcut case. These skips establish no live, lock/probe or Windows
qualification. The accepted live Codex evidence is recorded separately above.
The final Lunet build passed and processed **185 files**. No coverage or mutation
score is claimed by these acceptance checks.

## Automated Chrome follow-up

On **2026-10-11**, the shared browser launcher was extended to prefer Edge and
then discover Chrome/Chromium in standard Windows, macOS and Linux locations.
The Edge relaunch switch remains specific to Windows Edge. This follow-up used
the already-installed **Google Chrome 154.0.8037.57 on Linux**, with isolated
test profiles and the existing DevTools protocol fixtures; no browser automation
package was added.

The native-child fixture initially failed while deleting a profile before its
browser had exited. It now requests browser close, joins owned process exit and
retries transient profile cleanup. The first complete Chrome run passed 970
cases and failed three: Markdown and timeline fixtures called Windows-only
`taskkill`, and the project-row fixture required a hover-capable pointer on a
headless host with no pointing device. Those fixtures now use platform-specific
cleanup with a bounded owned-process join, and the pointer fixture explicitly
selects desktop mouse capabilities using the same Blink settings as
[Playwright's Chromium launcher](https://github.com/microsoft/playwright/blob/main/packages/playwright-core/src/server/chromium/chromium.ts).
Its existing hover, position, visibility
and keyboard assertions remain intact. The four affected fixtures pass.

The final `npm test` run passed **973 cases**, failed **0** and skipped **0**,
including all 21 browser cases that skipped during the initial acceptance.
`native child panels expose targeted stop and information without editing
controls or prompt effects` also passed its final focused repeat. This is
automated component evidence for mounted production controls, their absent
editing affordances and zero unsolicited host mutations; it does not qualify
live child creation or targeted cancellation through the native Desktop RPC.
The added Windows/macOS browser-discovery paths were not executed on this host.

The follow-up Release solution build passed with zero warnings/errors. Its serial
whole-solution .NET run passed **6,048 cases**, failed **1** and skipped **44**.
The failure was the unchanged
`ExactFlatAndLegacySources_UpdateOnlyDisplayName_AndRefuseStaleOrWrongTargets
(True)` case: a follow-up rename returned `busy` instead of `conflict`. The
unchanged rename RPC publishes its completion before releasing admission in
`finally`; the observed response matches that existing settlement race. No
rename production code or test assertion was changed for browser portability.
The complete Desktop repeat passed **888 cases**, failed **0** and skipped **1**;
the other eight suites passed in the whole-solution run. Thus all nine suites
ultimately passed, with the initial whole-run failure retained separately rather
than described as a clean single-run result.
The follow-up Lunet build also passed and processed **185 files**. The browser
change modifies no provider, runtime, TUI control or production React behavior.
