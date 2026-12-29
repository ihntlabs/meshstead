# Security Policy

## Reporting a Vulnerability

Please **do not** open a public GitHub issue for security vulnerabilities.

Instead, report vulnerabilities privately through **GitHub Security Advisories** ("Report a vulnerability" in the repository's **Security** tab). Include:

- A clear description of the issue and potential impact
- Steps to reproduce or a proof-of-concept
- Any affected endpoints, tools, or deployment configurations

We will acknowledge reports promptly and coordinate a fix before public disclosure.

## Supported Versions

Security fixes are applied to the latest release and the `main` / `dev` branches.

## Security Model Overview

Meshstead is designed around three structural security boundaries:

1. **Identity & Scope Wall (`Meshstead.Web` / `core`):**
   - Per-person authentication (Passkeys/WebAuthn, OIDC/SSO, or password with rate limiting) and role-based access control.
   - Rooms, memories, scheduled jobs, and `session_search` are strictly scoped to the owning person or room members.
   - Tool approvals (`ApprovalAuthority`) are bound to the person who holds them; other members cannot approve on another user's behalf, and unattended jobs never inherit interactive `yolo` mode.

2. **Execution Isolation Wall (`Meshstead.Sandbox` / `sandbox`):**
   - Agent commands never run on the host OS or inside `core`, and have no direct access to Postgres, LLM API keys, or `core` data.
   - **Container tier (default):** Isolates commands from the host OS and `core` inside a shared unprivileged `sandbox` container (`cap_drop: [ALL]`, `no-new-privileges:true`, read-only root filesystem). Workspaces on this tier share that container, so it is intended for personal or trusted-LAN use. Mutually distrusting multi-user installs should use the MicroVM tier.
   - **MicroVM tier (Linux `/dev/kvm`):** Runs each workspace inside a dedicated Cloud Hypervisor microVM with its own kernel, no direct network interface, and outbound traffic routed over a Unix socket through `core`'s egress listener and SSRF guard.

3. **Credential Custody Wall (`core`):**
   - Model provider keys, sealed secrets, and personal service connections are encrypted at rest in `core` and never exposed to shared workspaces.
   - Outbound HTTP/Git connections from workspaces are checked against SSRF floors (blocking loopback, link-local, metadata `169.254.169.254`, and private ranges unless explicitly allowed by an admin).

## Account & Instance Erasure

Admins can permanently erase a deactivated member's private data and credentials from **Admin -> Members**, which deletes private 1-on-1 rooms, workspaces, memories, jobs, personal apps, personal knowledge collections, personal boards, paired personal devices, and ASP.NET Identity rows. In shared rooms, message text and shared files stay visible to room members with the author shown as `Deleted user`, direct chats with remaining members are kept archived, and database or workspace backups (`pg_dump` and volume archives unless encrypted by your host) retain point-in-time snapshots until backup retention expires. Because Meshstead runs one organization per self-hosted instance, full organization erasure is an operator teardown procedure documented in [docs/hardened-deployment.md](docs/hardened-deployment.md#destroying-an-instance-organization-erasure).
