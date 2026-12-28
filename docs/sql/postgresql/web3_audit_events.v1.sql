-- The audit table web3_audit_events, baseline v1, for PostgreSQL 18.
-- Written from the package's migration helper: do not edit. Run it once, in one transaction, on a database without the table.
-- For a host that does not use EF Core migrations. See docs/migrations.md in the repository.

CREATE TABLE web3_audit_events (
    scope character varying(64) COLLATE "C" NOT NULL,
    event_id character varying(64) COLLATE "C" NOT NULL,
    producer character varying(64) NOT NULL,
    operation_id character varying(64) COLLATE "C" NOT NULL,
    item_ordinal integer NOT NULL,
    attempt_id character varying(64) NOT NULL,
    kind character varying(16) NOT NULL,
    observed_at_ms bigint NOT NULL,
    parent_event_id character varying(64),
    disposition character varying(16),
    outcome character varying(16),
    action_withheld boolean NOT NULL,
    content_fingerprint character(16) NOT NULL,
    schema_version integer NOT NULL,
    record text NOT NULL,
    CONSTRAINT pk_web3_audit_events PRIMARY KEY (scope, event_id)
);

CREATE INDEX ix_web3_audit_events_scope_operation_item_event ON web3_audit_events (scope, operation_id, item_ordinal, event_id);

CREATE INDEX ix_web3_audit_events_scope_observed_event ON web3_audit_events (scope, observed_at_ms, event_id);
