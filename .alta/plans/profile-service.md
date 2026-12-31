# Profile persistence service

## Scope and starting point

Each [application host](../../doc/architecture.md#composition) currently opens the
[selected provider](../../doc/catalog-and-config.md#profile-storage) in its own process.
The fleet coordinator owns separate records. A single authenticated service responsible
for each profile is **planned**. UI changes are out of scope.

Start with an empty profile namespace. Keep other namespaces and local files untouched.
Skip historical imports, dual writes, cutover and rollback tooling. A restart must reopen
the current profile with all acknowledged writes intact. An inaccessible or incompatible
store is an error. It must never trigger initialization of a replacement profile.

## Work and acceptance criteria

1. **Establish authority.** Bind the authenticated principal to a profile on the service.
   Authorize each project, space and session operation. Only the service needs access to
   the profile store and its credentials. Check that two accounts with identical session
   IDs cannot read or overwrite each other's records.
2. **Move profile operations behind the service.** Route ordinary host and CLI calls through
   the same commands for sessions, managed attachments, bookmarks, drafts and plugin state.
   Keep the disposable session index separate. Verify that isolated and ephemeral runs leave
   the durable profile unchanged. Keep Git working directories and tool execution on the
   execution host.
3. **Protect concurrent work.** Save drafts with an expected version. Reject stale writes
   without losing either edit. A send consumes only its own draft version and transfers its
   attachment references. Repeat the command after a lost response and verify that the
   session contains a single submission. Acknowledge only after the store commits.
4. **Protect retention.** Combine durable draft, bookmark and other saved references with
   live claims. A disconnected caller cannot release a durable reference. Defer automatic
   cleanup when the inventory or required Statistics archive is unavailable. Preserve
   explicit deletion with a warning about uncounted activity. Archiving remains reversible.
5. **Verify persistence.** Exercise the same commands against local and document storage.
   Save a session, draft, attachment, bookmark and plugin state item. Restart the service,
   reconnect from a second host and compare the stored content. Test unavailable storage,
   stale writers, concurrent plugins and interrupted requests. Check for unexpected local
   profile writes when using document storage.
