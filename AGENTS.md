# computer-power-tracker — agent notes

Operational summary for AI agents; `CONTRIBUTING.md` is the full human-facing guide.

## Verify before reporting — all three must pass

```sh
dotnet build
dotnet test
dotnet format --verify-no-changes
```

## House rules per ticket

- One commit; imperative subject; message body ends with `(#NN)` = this issue's number.
- Add a `Closes #NN` trailer to the squash-commit body AND the PR body — squash merges only auto-close issues via that trailer (#87/#88 lacked it → manual closure; #97 onward carries it in both → auto-close works).
- Build warning-free (nullable reference types enabled).
- Full suite green — report the actual test count (baseline 1016, Dec 2026); the suite must not shrink.
- Stay within ticket scope; report out-of-scope discoveries instead of expanding.

## PR lifecycle

- Draft PR against `main` at branch creation (CI runs on drafts, two-OS signal on every push).
- Never mark a PR ready yourself — the orchestrator does that after review + verification.

## Key conventions (details in CONTRIBUTING.md)

- Sensor keys: normalized, deterministic, `<component>-<index>.<role>`; map 1:1 to MQTT topics / HA entities.
- Hardware access behind `ISensorCollector`; tests never touch real hardware (`fake_hardware: true`).
- No local persistence — telemetry collector, not a database.
- Config schema changes must update `config.example.yaml` AND the first-run template (drift-guarded tests pin both).

## Role agents

- `dotnet-dev` (implementation), `tester` (tests only, never `src/**`), `reviewer` (read-only review, APPROVE / REQUEST CHANGES verdict).
- Spawn them by agent ID from `.opencode/agents/` so their permission rules apply.
