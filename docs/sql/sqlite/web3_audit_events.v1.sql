-- The audit table web3_audit_events, baseline v1, for SQLite.
-- Written from the package's migration helper: do not edit. Run it once, in one transaction, on a database without the table.
-- For a host that does not use EF Core migrations. See docs/migrations.md in the repository.

CREATE TABLE "web3_audit_events" (
    "scope" TEXT NOT NULL,
    "event_id" TEXT NOT NULL,
    "producer" TEXT NOT NULL,
    "operation_id" TEXT NOT NULL,
    "item_ordinal" INTEGER NOT NULL,
    "attempt_id" TEXT NOT NULL,
    "kind" TEXT NOT NULL,
    "observed_at_ms" INTEGER NOT NULL,
    "parent_event_id" TEXT NULL,
    "disposition" TEXT NULL,
    "outcome" TEXT NULL,
    "action_withheld" INTEGER NOT NULL,
    "content_fingerprint" TEXT NOT NULL,
    "schema_version" INTEGER NOT NULL,
    "record" TEXT NOT NULL,
    CONSTRAINT "pk_web3_audit_events" PRIMARY KEY ("scope", "event_id")
);

CREATE INDEX "ix_web3_audit_events_scope_operation_item_event" ON "web3_audit_events" ("scope", "operation_id", "item_ordinal", "event_id");

CREATE INDEX "ix_web3_audit_events_scope_observed_event" ON "web3_audit_events" ("scope", "observed_at_ms", "event_id");
