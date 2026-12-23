# ADR: Transactional outbox for alerts

Alerts are written to an outbox table in the same transaction as the exception that caused them, then relayed with a delivery ledger, retries and DLQ replay. No alert is lost because a process died after committing.
