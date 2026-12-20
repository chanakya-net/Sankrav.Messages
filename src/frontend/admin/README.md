# MessageBridge Admin

The Angular 22 application runs on the Admin HTTPS origin. The ASP.NET Core host serves
`/`, `/templates` and `/sign-in`, and retains responsibility for sessions, CSRF checks and authorization.
The client uses relative requests. It needs no separate API origin or stored browser credentials.

## Build and test

Use Node.js 24.15 or newer in the 24.x series and Bun 1.4.5. From the repository root run

```sh
bun install --frozen-lockfile --ignore-scripts
node --test scripts/quality/*.test.mjs
bun run lint
bun run test
bun run build
bun x playwright install chromium
bun run test:ui
```

Build before running the Admin host, its .NET tests, or a local publish. The build replaces
`src/MessageBridge.Admin/wwwroot` with generated assets. Keep all source files here in
`src/frontend/admin/src`. The Admin Dockerfile builds assets in a separate stage.

## Browser checks

`bun run test:ui` exercises the compiled Angular bundle on desktop Chromium and an emulated Pixel 7.
The Playwright fixtures serve the local build with the Admin content security policy, intercept API
requests and fail unexpected traffic. No account or database is needed. CI runs both profiles.
Failed runs keep local traces and screenshots under `.ui-audit/test-results`.

For a separate end-to-end check against the real Admin host, follow the [local catalog setup](../../../docs/phase-2.md) to migrate a disposable database and seed a
simulation. For the browser test, install Chromium with `bun x playwright install chromium` or point
`MB_CHROMIUM` to a compatible executable. Set `MB_TEST_IDENTITY_IDENTIFIER`, `MB_TEST_IDENTITY_PASSWORD` and `MB_TEST_IDENTITY_TOTP_SECRET` for an
independently approved synthetic Sankrav Account, then run `bun run test:browser`. The browser tests use
`https://messages.sankrav.test:5187` and `https://accounts.sankrav.test:8443` with trusted TLS.
See the [federation guide](../../../docs/federation.md).
The test modifies simulated templates and product access. Use only an isolated local simulation.

## Frontend conventions

- Keep standalone OnPush components in feature folders. Use `templateUrl` and a sibling `.html` file.
  ESLint rejects inline component templates, including templates held in a TypeScript constant.
- Put shared HTTP and session handling in `app/core` and reusable presentation helpers in `app/shared`.
  The session facade owns browser events and hands state to NgRx SignalStore. Each authenticated
  catalog has a separate store and facade. Edit a local copy of the saved draft. The browser never
  accepts an operator password or provider token. Keep sample files, tab secrets and CSRF tokens out of the stores.
- Use the existing SCSS theme, Tailwind utilities, Spartan Brain controls and Lucide icons.
  Global styles are linked externally to respect the Admin content security policy.
- TypeScript limits are 500 lines per file, 80 per function, 20 functions per file including
  methods and callbacks, six parameters, four nesting levels, complexity 15 and 140 characters
  per non-URL line. The [quality fixtures](../../../scripts/quality/frontend.test.mjs) exercise
  the rules in CI alongside Angular template accessibility checks and Stylelint.
