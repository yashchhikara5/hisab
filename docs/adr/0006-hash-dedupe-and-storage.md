# ADR 0006 — Hash-addressed storage and dedupe by content

## Decision
Uploads stream to a temp file while SHA-256 is computed incrementally
(bounded buffer, size cap enforced mid-stream). The file then commits to a
hash-addressed key `{workspace_id}/{sha256}.csv`, and the `source_files` row
is inserted under `UNIQUE (workspace_id, sha256)` with
`ON CONFLICT DO NOTHING`. A `file.uploaded` outbox event is written in the
same transaction.

Re-uploading identical content returns **200 with `duplicate: true`** and
the original record — visibly a no-op, never an error, never a second copy.
Concurrent identical uploads race on the unique constraint; the loser
returns the winner's row.

Storage is behind `IFileStorage`. Dev/demo uses local disk; production gets
an S3 implementation with pre-signed URLs behind the same interface, so
endpoints and dedupe logic do not change.

## Why
- Month-end finance re-uploads the same settlement file constantly. Dedupe
  by content (not filename) makes that safe by construction — the same
  effectively-once idea as the lease lock (ADR 0003), applied at ingestion.
- Hash-addressed keys make storage idempotent and let integrity be verified
  by re-hashing; the original filename is metadata, not identity.
- Streaming with an incremental hash keeps memory flat for large files —
  the same property the matching worker relies on.

## Consequences
- Multipart through the API for now (ASP.NET spools large bodies to disk);
  direct-to-S3 pre-signed upload is the production path and needs the
  client to send the hash first for the dedupe check.
- Identical files in different workspaces are stored separately — tenancy
  isolation beats cross-tenant dedupe savings.
- `status` starts as `uploaded`; the matching worker (next slice) claims
  files via lease lock and drives processing/processed/failed.
