# Local publisher sample

Use `--direct --utility` or `--outbox --utility` for the synthetic shared payment receipt. Use an isolated simulation with readers configured and the utility template published before enabling v2 writers. Keep v2 writers off until readers are configured.

Start the Compose stack as described in the repository README. In its default configuration the worker blocks external sends. The following commands use synthetic data and print only the broker acknowledgment.

```sh
export BRIDGE_TEST_RECIPIENT=+14155552671
BRIDGE_REQUEST_ID="$(uuidgen)" dotnet run --project src/backend/samples/MessageBridge.SampleClient -- --direct
BRIDGE_REQUEST_ID="$(uuidgen)" dotnet run --project src/backend/samples/MessageBridge.SampleClient -- --outbox
```

The sample uses the local broker and prefix `local` by default. Override with `RABBITMQ_PORT`, `RABBITMQ_USERNAME`, `RABBITMQ_PASSWORD` and `BRIDGE_PREFIX` when needed. Each example creates a distinct business event. Retain the same ID for a retry. The optional `BRIDGE_CORRELATION_ID` links the request to its processing record.

The outbox sample uses EF in-memory storage for demonstration. Use a migrated transactional database for durable production writes.

Append `--order-confirmation` after `--direct` or `--outbox` to select Meta's synthetic Jasper's Market order instead of Hello World. The sample uses John Doe, order 123456 and today's local date in US English. Each invocation can submit a separate message when connected to an authorized MetaTest worker.
