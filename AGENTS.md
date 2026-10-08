# RutubeBrowserClient agent notes

- Work on `codex/` branches in `.worktrees/`; preserve other worktrees with local changes.
- `is_hidden` / `hidden`, when present, is the authoritative live video's visibility. `access_status` gates live startup and may be `private` even for a public (`is_hidden:false`) waiting broadcast. Fall back to the legacy access field only if explicit hidden visibility is missing.
- Validate changes with `dotnet test RutubeBrowserClient.slnx -c Release`.
- Release packages locally (GitHub Actions is unavailable): pack once, merge and push `main`, then create a GitHub release with that exact `.nupkg`. KundaliniHub consumes the published file with a version/SHA-256 pin, not a rebuilt package. Update both Hub Infrastructure and MediaWorker references.
