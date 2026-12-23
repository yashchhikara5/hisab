# ADR 0005 — JWT identifies the user; roles are checked in the database

## Decision
Access tokens (HS256 JWT, 8h) carry only `sub`, `email` and `jti`. Workspace
membership and role (owner / finance / viewer) are **not** baked into the
token; every workspace-scoped request joins `workspace_members` in SQL.

Passwords are hashed with PBKDF2-HMAC-SHA256 at 600,000 iterations
(OWASP recommendation), per-password salt, iteration count stored with the
hash so it can be raised later.

## Why
- Removing a member or demoting an owner takes effect on the next request,
  not at token expiry. For a finance product, stale authorisation is worse
  than one indexed join per request.
- Tenancy is enforced in SQL (`JOIN workspace_members`), so a missing check
  in an endpoint cannot leak another workspace's data. Non-members get 404,
  not 403 — workspace existence is not leaked either.
- No refresh-token machinery in the MVP; an 8h access token matches a
  finance-ops working day. Refresh tokens + revocation are a V2 item.

## Consequences
- One extra indexed query per workspace request (negligible next to file
  processing).
- Members must already have an account to be added; email invites with
  pending membership come later.
- A workspace always keeps at least one owner — enforced transactionally
  with `SELECT ... FOR UPDATE` on member rows.
