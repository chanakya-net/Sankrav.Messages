# MessageBridge Admin

Use [build and test](../../../README.md#build-and-test) from the repository root. Build before running Admin, its .NET tests or a local publish. Never edit generated web assets.

## Browser checks

The UI fixtures use simulated traffic. Inspect failures in `.ui-audit/test-results`.

For a separate end-to-end check against the real Admin host, follow [local setup](../../../README.md#run-locally) to set up the local simulation. From `src/frontend`, install Chromium with `bun x playwright install chromium` or point
`MB_CHROMIUM` to a compatible executable. Set `MB_TEST_IDENTITY_IDENTIFIER`, `MB_TEST_IDENTITY_PASSWORD` and `MB_TEST_IDENTITY_TOTP_SECRET` for an
independently approved synthetic Sankrav Account, then run `bun run test:browser`. The browser tests use
`https://messages.sankrav.test:5187` and `https://accounts.sankrav.test:8443` with trusted TLS.
The test modifies simulated templates and product access. Use only an isolated local simulation.

## Session safety

Keep operator credentials and provider tokens out of the client. Exclude sample files, tab secrets and CSRF tokens from stores. Use external styles to respect the Admin content security policy.
