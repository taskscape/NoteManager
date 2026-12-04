# ADR 0001 · Prefer the newest Git revision and retain every version

**Status** Accepted

## Context

NoteManager can encounter conflicting versions of the same vault file when it
integrates a fetched branch with local commits or saved edits. Stopping every
cycle for manual intervention leaves the vault out of sync. Selecting a version
without preserving the others can silently destroy user work, including a draft
that exists only in the Git index.

## Decision

- Let Git merge changes it can combine cleanly. For a conflict that NoteManager
  can resolve safely, select the newest whole revision for the affected path.
  Use the committer timestamp of the last commit that changed the path on each
  side for committed versions. Use the captured UTC modification time for a
  local working copy and the time the cycle observed an uncommitted deletion.
  A deletion can win just like an edit. Use the local revision for an exact
  tie. These timestamps can reflect different clocks and do not establish when
  someone edited the content.
- Preserve the alternatives before choosing a winner. Keep both committed
  histories through a merge and protect local working-copy and index revisions
  before staging with a Git stash-shaped commit under
  `refs/notemanager/recovery/`. Record eligible local work in a commit, then
  prepare the two-parent merge away from the working tree and apply it with a
  non-forcing fast-forward. Retain the merge base, each competing version, and
  any deletion represented in those revisions. A losing version must remain
  recoverable after Git expires reflogs or prunes unreachable objects.
- Automate conflicts created by the synchronization cycle only when both sides
  and their ordering are known. Leave pre-existing Git operations and conflicts
  involving structural changes or nonregular files for manual resolution. For a
  structural conflict detected by the cycle, pin both tips under
  `refs/notemanager/conflicts/` without applying the merge. Stop the cycle if a
  necessary recovery snapshot cannot be created. Divergent integration requires
  Git 2.38 or newer for `merge-tree --write-tree`.
- Log the affected path, the chosen revision, and the Git references used for
  recovery. Log revision identifiers and paths without copying note contents
  into the application log.

## Consequences

A newer edit can supersede an older edit in the current vault without erasing
the older version from Git. Clean changes still merge normally. A merge of
divergent branches retains both histories and preserves work recorded only in
earlier merge commits.

List local snapshots with `git for-each-ref refs/notemanager/recovery/`. Inspect
the snapshot's working copy with `git show "<recovery-ref>:<path>"` and its staged
version with `git show "<recovery-ref>^2:<path>"`. These commands inspect the
stored revisions without touching the current working tree. A missing path in a
snapshot tree can be the recorded deletion.

Recovery refs stay in the local repository unless explicitly shared. Another
clone can recover revisions from the pushed merge parents. Keep the local
recovery refs for as long as their snapshots may be needed.

For a structural conflict stopped by sync, list the pinned `local` and `upstream`
tips with `git for-each-ref refs/notemanager/conflicts/`.

The audit findings that led to this decision describe the earlier behavior.
[NoteManager reliability audit](../../issues.md)
