# Stateless browser migration

See [browser state ownership](../../doc/stateless-browser.md) for what the host and the browser keep today.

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
