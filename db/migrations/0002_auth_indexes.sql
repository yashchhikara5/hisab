-- Auth/workspace lookups: list a user's workspaces (workspace_members PK is
-- workspace-first, so user-first queries need their own index).
CREATE INDEX IF NOT EXISTS ix_workspace_members_user
    ON workspace_members (user_id);
