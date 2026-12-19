# Local publisher sample

Use `--direct --utility` or `--outbox --utility` for the synthetic shared payment receipt. Follow the [isolated simulated worker exercise](../../docs/phase-2.md#worker-and-product-configuration) for required settings, operator publication and verification. Keep v2 writers off until readers are configured.

Start the [Compose stack](../../docs/local-development.md). In its default configuration the worker blocks external sends. The following commands use synthetic data and print only the broker acknowledgment.

```sh
export BRIDGE_TEST_RECIPIENT=+14155552671
BRIDGE_REQUEST_ID="$(uuidgen)" dotnet run --project samples/MessageBridge.SampleClient -- --direct
BRIDGE_REQUEST_ID="$(uuidgen)" dotnet run --project samples/MessageBridge.SampleClient -- --outbox
```

The sample uses the local broker and prefix `local` by default. Override with `RABBITMQ_PORT`, `RABBITMQ_USERNAME`, `RABBITMQ_PASSWORD` and `BRIDGE_PREFIX` when needed. Each example creates a distinct business event. Retain the same ID for a retry. The optional `BRIDGE_CORRELATION_ID` links the request to its processing record.

The outbox sample uses EF in-memory storage for demonstration. Use a migrated transactional database for durable production writes. See the [publisher guide](../../docs/publisher.md) and [Phase 1 test restrictions](../../docs/phase-1.md).

Append `--order-confirmation` after `--direct` or `--outbox` to select Meta's synthetic Jasper's Market order instead of Hello World. The sample uses John Doe, order 123456 and today's local date in US English. Each invocation can submit a separate message when connected to an authorized MetaTest worker.
