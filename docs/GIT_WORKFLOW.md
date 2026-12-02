# Git workflow — axil-rep-BE

Remote: https://github.com/mohamedelshorbagi/axil-rep-BE

## Branches
- `dev` is the integration branch. GitHub blocks force-push and deletion on it but does NOT block direct pushes (owner's choice, checked 2026-12-03). The rule stays: never push to `dev`; every change goes through a PR.
- The very first `dev` is created once from the initial commit (user-approved setup). After that every branch is cut from the latest `dev`.
- `feature/AXILR-<n>-short-name`, `bugfix/AXILR-<n>-short-name`, `docs/AXILR-<n>-short-name`. The ID is the real Plane sequence ID. One task per branch; never reuse another task's branch.

## Commits
Format `type(AXILR-<n>): summary`, e.g. `feat(AXILR-56): implement pharmacy registration endpoint`. Small, meaningful commits. Verify changed files and absence of secrets before every commit. Commit trailers required by the session (co-author and session link) are added when Claude commits.

## Push and PR
Push only the task branch. PR title `[AXILR-<n>] Title`, source the task branch, target `dev`.

```markdown
## Plane Task
AXILR-<n> (Plane URL)

## Summary
## Changes
## Testing
- [ ] Build
- [ ] Unit tests
- [ ] Integration tests
- [ ] Lint / Static analysis
## Dependencies
## Known Issues
## Acceptance Criteria
```

## Conflicts
Sync with `dev` before starting and before requesting review. Resolve conflicts on the task branch (rebase or merge `dev` into it, never rewrite shared history), re-run tests afterwards. No force push. Keep tasks small, avoid overlapping files, identify shared files in the task description, and never merge with an incomplete dependency.

## Merge
Only through an approved PR into `dev`. After the merge, verify it on the remote, record the merge commit in PROGRESS.md.
