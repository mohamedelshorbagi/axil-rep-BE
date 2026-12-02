# Development workflow — axil-rep-BE

This workflow is mandatory for every Plane task in this repository.

1. Select task. In the Plane project `axil-rep` (identifier `AXILR`), choose an approved task for this repo (label `Backend`, title tag matching this repo). Read the full description, acceptance criteria and dependencies. Confirm every mandatory dependency is Done and the task is not Blocked. Read `CLAUDE.md` and the relevant docs. If anything is unclear, ask. Move the task to In Progress only when you really start.
2. Synchronise GitHub. Confirm you are in `axil-rep-BE`; `git fetch`; confirm `dev` exists on the remote; `git switch dev`; `git pull`; confirm the working tree is clean. If the repo has no commits or no `dev`, stop and ask the user to approve the initial setup.
3. Create the branch from the latest `dev`: `feature/AXILR-<n>-short-name` (bugfix/ and docs/ prefixes for those types). One task per branch.
4. Develop only what the task requires. Review architecture and affected modules first; reuse existing code; no unapproved dependencies; do not touch other repositories. Out-of-scope needs become a new or proposed Plane task.
5. Test and validate: run what exists for this repo (build, unit, integration, lint, static analysis, type checks, security checks) per `TESTING.md`. Record real results; never claim an unrun check.
6. Update `docs/PROGRESS.md` on the branch, distinguishing: implemented not pushed, pushed with PR, approved not merged, merged into dev.
7. Commit (`feat(AXILR-<n>): summary`), verify the changed files and that no secrets are included, push the branch. Never push to `dev`.
8. Open a PR to `dev` using the template in `GIT_WORKFLOW.md`.
9. Immediately after the PR exists: Plane status In Review, add PR URL, branch, summary, test results and known limitations. If PR creation failed, do not touch Plane.
10. After review: changes requested leads to Changes Requested in Plane, fixes pushed to the same branch and PR. When merged: verify the merge, record the merge commit, update PROGRESS.md, move the task to Done with the PR URL, and check which dependent tasks can now start.

A PR is not Done. Done means merged into `dev`.
