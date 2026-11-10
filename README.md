# Porchlight

Porchlight is an open-source, self-hosted platform for AI agents that serve several people at
once: a cleaner, multi-user alternative to Hermes Agent, written in .NET. People are real — every
turn knows who is speaking from authentication, never from the model — and visibility is enforced
by the system: a conversation can use only what its whole audience may see.

## Build and test

Requirements: .NET SDK 10.0.300+, Node 24 with pnpm, and Docker (for Testcontainers) or a
Postgres you point `PORCHLIGHT_TEST_PG` at.

```bash
dotnet build
dotnet test                 # starts pgvector/pgvector:pg17 via Testcontainers
# or: PORCHLIGHT_TEST_PG="Host=localhost;Port=5432;Database=porchlight_test;Username=postgres;Password=postgres" dotnet test
```

The design lives in `docs/superpowers/specs/2026-11-09-porchlight-design.md`.

## License

MIT — see `LICENSE`.
