# Sankrav Messages

Use the [setup and test guide](README.md) and the source for current behavior.

## Product boundaries

- Products choose recipients and supply the message or link. Verify provider delivery independently of queue acknowledgement. MetaTest and MetaDev can send real messages. Keep MetaLive locked. Use isolated simulation for local checks.
- Coordinate shared authentication and MFA with [Identity](https://github.com/chanakya-net/Sankrav.Identity). Preserve independent approval for scoped Messages access.
- Rollbacks leave database changes in place. Support the currently running version and delay destructive changes until it no longer uses the data.

## Before submitting

- Run `sh eng/verify-identity-feed.sh` before restore. Preserve [feed provenance](eng/identity-packages.md). Use the root Docker context.
- Install under `src/frontend` and build the UI before Admin tests. Integration tests need Docker and `DOTNET_ENVIRONMENT=Test`. Use Playwright Chromium for browser checks.
- Preserve dependency boundaries and update Buf and CI paths when moving contracts. Keep secrets and generated assets out of Git. Fresh checkouts must work without the ignored local `docs/` directory.

## CodeGraph

When `.codegraph/` exists, use CodeGraph tools for symbol lookup, call relationships, context and impact analysis. If absent at the start of a session, ask whether to run `codegraph init -i`. Tell any Explore agent working in a CodeGraph-enabled project to use its tools.
