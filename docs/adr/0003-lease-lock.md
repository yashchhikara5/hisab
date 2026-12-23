# ADR: Lease lock in PostgreSQL over Redis

Effectively-once file processing uses an insert-based lease lock with heartbeat and conditional takeover in the same database as the data. One less system to operate, and lock state is transactional with processing state.
