# Local publisher sample

Start the [isolated simulation](../../../../README.md#run-locally) and verify external sends are disabled. For shared payment receipts add `--utility` only after configuring V2 readers and publishing the template.

```sh
export BRIDGE_TEST_RECIPIENT=+14155552671
BRIDGE_REQUEST_ID="$(uuidgen)" dotnet run --project src/backend/samples/MessageBridge.SampleClient -- --direct
BRIDGE_REQUEST_ID="$(uuidgen)" dotnet run --project src/backend/samples/MessageBridge.SampleClient -- --outbox
```

Each invocation represents a new business event. Keep its ID when retrying. Check provider delivery separately from broker acknowledgement. Use a migrated transactional database for durable writes.

Use `--order-confirmation` only with authorized test recipients. A connected MetaTest worker can send a real message on each run.
