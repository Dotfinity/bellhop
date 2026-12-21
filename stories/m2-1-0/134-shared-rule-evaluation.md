# ST-134 — Share the SQL stores' rule evaluation flow

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** ST-133 · **Kind:** refactor

## Context

The three SQL stores each hold a copy of the flow that evaluates an alert rule. Only the SQL and parameters differ. The
transaction stays: a crash between a mark and its delivery would lose an alert, and a node that lost its lease could
alert twice.

## Acceptance criteria

- One internal type holds the flow; each store supplies its SQL, parameters and transaction.
- SQL text, statement order and lock order are unchanged.
- If the result is not clearly smaller and easier to read, the change is dropped and Notes say why.

## Notes
