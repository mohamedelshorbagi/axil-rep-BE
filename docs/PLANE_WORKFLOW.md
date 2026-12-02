# Plane workflow — axil-rep-BE

Project: Plane project `axil-rep` (identifier `AXILR`). Task IDs are `AXILR-<n>`. Hierarchy: Epic, then User Story (parent = epic), then Task (parent = story). Labels: Backend, Frontend, database, Mobile (Mobile covers both apps; the task title tag `[Mobile]` or `[Mobile-ph]` says which). This repo works on tasks labelled `Backend` whose title tag matches `axil-rep-BE`.

## Statuses and when to use them
| Event | Plane status |
|---|---|
| Not started | Backlog |
| Mandatory dependencies Done | Ready for Development |
| Development actually started | In Progress |
| PR successfully created | In Review |
| Reviewer requests changes | Changes Requested |
| Approved, ready to merge | Ready to Merge |
| PR merged into dev | Done |
| Dependency or external blocker | Blocked |

(Todo and Cancelled also exist; Cancelled is used only on the user's instruction.)

## Rules
- Status must always match the real GitHub state. Never set Done after a push or PR.
- Never start a task whose mandatory dependencies are not Done. Dependencies are listed in each task description; the DB task for a schema must be merged before the BE task that uses it.
- On PR creation add to the task: PR URL, branch name, summary, test results, remaining work/limitations.
- If Plane cannot be updated, report the error plainly; do not claim sync succeeded.
- Traceability: branch name, commit prefix, PR title and PROGRESS.md entries all carry the same `AXILR-<n>`.
- Stories and epics are not worked directly; they close when all their tasks are Done.
- Requirements are not invented: if the task, BRD/SRS and prototype disagree, stop and ask.
