# A stateless browser client

**Design goal, partially implemented.** After a user signs in on a clean device, the service should
return every piece of work it acknowledged. Clearing site data, closing a tab or losing a phone must
never be the only way to lose a saved draft, a bookmark, or a reference that protects a session
from automatic deletion. An unsaved edit can still be lost. Show that distinction to the user.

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

## Migration and acceptance tests

1. **Drafts first.** Load a draft with its version. Save against that version and acknowledge only
   after the store commits. Show a pending state while typing and retain the edit on failure.
   If a second device edits the same draft, offer both texts. Sending clears only the version sent.
   A failed or repeated send must neither erase a newer edit nor submit a message twice.
2. **Protect sessions before removing local state.** Import legacy drafts and tabs only for a
   verified owner. Keep the original until the service confirms the import. Repeating the import
   must be safe. When the inventory is incomplete, defer automatic deletion. A missing browser
   connection cannot release durable protection. Explicit deletion still requires confirmation and
   warns that Statistics may lose uncounted activity. Archiving remains reversible.
3. **Prove recovery from an empty browser.** Save text, an image, a bookmark and a tab on device A.
   Clear all browser storage. Sign in on B, verify the exact content and check that cleanup skips
   the session. Repeat with a stale writer, a dropped acknowledgement, denied browser storage,
   two accounts sharing the same browser and two machines with identical session IDs.
4. **Remove each local dependency after verification.** Keep preferences that should follow a user
   in the profile. Check that the view works with no persistent browser storage after sign-in.
   Never upload an indiscriminate copy of local storage.

## Losing the execution host is a different failure

The execution host is the machine running Git, tools and agent processes. Making it replaceable
would require recording the repository and exact commit, protecting uncommitted changes and
untracked files, pinning tools, plugins and skills, restoring external agent state, remapping paths
and reacquiring credentials securely. A replacement host would need to fence off the old owner
before resuming work. A profile alone cannot recreate a live shell, an in-flight call or the bytes
of an unsaved worktree. Host recovery is a separate project.
