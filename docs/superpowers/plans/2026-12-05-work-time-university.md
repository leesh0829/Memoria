# Work time / university implementation plan

**Goal:** Calendar-only work time and a separate university section in Memoria v0.15.0.
**Spec:** ../specs/2026-12-05-work-time-university-design.md
**Architecture:** SQLite metadata → item ViewModel/Write controls → company-only projection.
**Stack:** C# net9.0, WPF net9.0-windows, SQLite V9, existing xUnit Windows tests.

## Constraints / review focus
- No Windows binaries or WPF execution from WSL; use existing windows-latest CI.
- Original working tree AGENTS.md user change preserved; work in isolated feature worktree.
- Separate fields must survive metadata updates and asynchronous save races.
- Invalid times retain drafts and cannot quietly overwrite stored valid data.
- No university entries or bracketed time ranges in Read/weekly/company exports.
- Legacy labels/people/date annotations remain intact.

## Tasks
- [ ] Core: models, V9 migration, repository and output projection, regression tests.
- [ ] App: time controls, separate university section, validation/debounce/save, tests.
- [ ] Integration: version 0.15.0, changelog, static validation and independent review.
- [ ] Commit/merge/push master; inspect existing Windows CI. Fix confirmed failures.
- [ ] Reconcile all Memoria-only dates/maintenance; correct Dec4 company outputs.
- [ ] Export Nov30/Dec1/Dec2 and corrected Dec4 calendars into Downloads, school separate.
- [ ] Provide version/commit/push/validation evidence and Windows install handoff.
