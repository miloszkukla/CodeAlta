# Browser state ownership

The application host owns [profile data](catalog-and-config.md#profile-storage) including
saved conversations, managed attachments, bookmarks, plugin records and Statistics.
Each host opens its own storage session. Clearing browser data can still lose work held
only by that browser.

| State | Current owner |
| --- | --- |
| Desktop draft text | The [composer](../src/CodeAlta/frontend/src/promptDraft.ts) uses local storage. The TUI has a separate [draft store](../src/CodeAlta.Catalog/PromptDraftStore.cs). |
| Unsent images | The Desktop composer holds them in memory. |
| Open tabs | The [main window](../src/CodeAlta/frontend/src/sessionTabs.ts) uses local storage. The host saves secondary window tabs in [desktop/windows.json](../src/CodeAlta/Desktop/Windows/DesktopWindowsFile.cs). |
| Session retention | [Retention](../src/CodeAlta/frontend/src/sessionRetention.ts) scans local storage and live image references and publishes claims to the host. |
| Phone drafts, settings and sign-in | [Mobile drafts](../src/CodeAlta/frontend/src/mobile/drafts.ts) and several choices use local storage. The [mobile API](../src/CodeAlta/frontend/src/mobile/api.ts) also keeps a device sign-in key there. |

The execution host runs Git, tools and agent processes. Profile storage alone cannot
recreate a live shell, an in-flight call or the bytes of an unsaved worktree.
