# A stateless browser client

**Design goal, partially implemented.** After a user signs in on a clean device, the service should
return every piece of work it acknowledged. Saved drafts, bookmarks and references that protect a session from automatic deletion must
survive clearing site data, closing a tab or losing a phone. An unsaved edit can still be lost. Show that distinction to the user.

## Where the data lives today

| Data | Current owner | Next step |
| --- | --- | --- |
| Saved conversations, managed attachments, bookmarks, plugin state and Statistics | The application host and [profile storage](catalog-and-config.md). Ordinary CLI commands share profile bookmarks and plugin tables. Temporary CLI databases are private. | Keep these operations behind authenticated application commands. Rebuild disposable indexes on the host. |
| Desktop draft text | [The composer](../src/CodeAlta/frontend/src/promptDraft.ts) writes to local storage. The TUI has a separate [draft store](../src/CodeAlta.Catalog/PromptDraftStore.cs). | Give each session and new-session scope a versioned draft. Distinguish account, profile, host, project or space, and session. |
| Unsent images | The Desktop composer holds them in memory. | Upload to a draft before acknowledging a save. Transfer ownership on send and reclaim abandoned uploads after checking references. |
| Open tabs and retention | [Session tabs](../src/CodeAlta/frontend/src/sessionTabs.ts) are local. [Retention](../src/CodeAlta/frontend/src/sessionRetention.ts) scans local storage and live image references and publishes claims to the host. | Derive durable protection from saved drafts, tabs and bookmarks. Combine it with live claims before running cleanup. |
| Phone drafts, settings and sign-in | [Mobile drafts](../src/CodeAlta/frontend/src/mobile/drafts.ts) and several choices use local storage. The [mobile API](../src/CodeAlta/frontend/src/mobile/api.ts) also keeps a device sign-in key there. | Move drafts and user preferences behind the same service. Treat device authentication separately. Never include a sign-in key in exported preferences. |
| Window size, focus, scroll position and rendered results | The view | Keep these disposable. Partition caches by signed-in identity and profile. Clear them on switch or sign-out. |

The browser may send a domain command such as saving a draft. It must never receive a database
certificate, issue SQL, open a profile path or run a plugin. The service derives the owner from the
authenticated session and checks access to the target workspace on every read and write.
Keep the plugin API independent of the database. Use scoped JSON state for small values and
domain operations for shared records. Existing SQL callbacks run on the host.

See the [migration plan and acceptance tests](../.alta/plans/stateless-browser.md) for the rollout.

## Losing the execution host is a different failure

The execution host is the machine running Git, tools and agent processes. Making it replaceable
would require recording the repository and exact commit, protecting uncommitted changes and
untracked files, pinning tools, plugins and skills, restoring external agent state, remapping paths
and reacquiring credentials securely. A replacement host would need to fence off the old owner
before resuming work. A profile alone cannot recreate a live shell, an in-flight call or the bytes
of an unsaved worktree. Host recovery is a separate project.
