# Store Order Intake Service

The service replays the OMS sample in arrival order, records acceptance or rejection events, and exposes the current capacity of each store for a given ship date.

## Run locally

Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). Run these commands from the repository root.

In Visual Studio, open `StoreOrderIntake.sln`, set `StoreIntake` as the startup project, and press F5. Use the URL printed in the application log to query the API.

```sh
dotnet run --project src/StoreIntake --no-launch-profile -- --urls http://localhost:5080
```

When the console reports `Input replay complete`, open [Swagger UI](http://localhost:5080/swagger) and select **Try it out**. For the sample, use store `101` and date `2026-11-23`. If you launched from Visual Studio, append `/swagger` to the URL shown in the log. The OpenAPI document is available at `/swagger/v1/swagger.json`.

You can also query the API from a second terminal.

```sh
curl http://localhost:5080/stores/101/capacity/2026-11-23
curl http://localhost:5080/stores/245/capacity/2026-11-24
```

The response includes the capacity source and applicable rationale or effective date, committed and remaining orders and items, carrier availability, and both local and UTC deadlines. An unknown store returns HTTP 404. An invalid date returns HTTP 400.

`state/decisions.json` is the local event channel and decision journal. Each non-null `receipt.decision` is a published event. Consumers can read the file as a snapshot and deduplicate by `eventId`. The host replays the source file on each startup and skips previously seen IDs. To demonstrate a clean replay, supply a fresh directory with `--Intake:State ./state/replay-2` at the end of the run command. Use `--Intake:Data <directory>` to supply another set of input files.

To exercise concurrent delivery, add `--Intake:Workers 4 --Intake:State ./state/parallel`. In this mode, whichever request acquires the commit lock first has priority for the last slot. The sample outcomes below use the default single-worker replay.

## Run the tests

```sh
dotnet test StoreOrderIntake.sln
```

In Visual Studio, open **Test > Test Explorer** and select **Run All Tests**. The xUnit suite covers sample replay and restart, simultaneous duplicates and cross-carrier capacity contention, replacement and reservation moves, capacity precedence, carrier availability, cutoff boundaries and DST, multiple rejection reasons, invalid inputs, and exclusive journal ownership.

## Sample replay

| Arrival | Message | Order | Outcome | Detail |
| ---: | --- | --- | --- | --- |
| 1 | m-001 | O-1001 | Accepted | 4 items at 101 on Nov 23 |
| 2 | m-001 | O-1001 | Duplicate | Original event and reservation retained |
| 3 | m-003 | O-1003 | Accepted | Version 2 reserves 5 items at 101 on Nov 23 |
| 4 | m-004 | O-1003 | Stale | Version 1 arrives after version 2 |
| 5 | m-005 | O-1004 | Accepted | 1 item at 101 on Nov 23, using the last order slot |
| 6 | m-006 | O-1005 | Rejected | `NO_ORDER_CAPACITY` |
| 7 | m-007 | O-1006 | Rejected | `PAST_CUTOFF`. 16:30 UTC arrives after 16:00 UTC in Detroit |
| 8 | m-008 | O-2001 | Rejected | `NO_ORDER_CAPACITY`, `NO_ITEM_CAPACITY`, `STORE_SHUT_OFF` |
| 9 | m-009 | O-2002 | Accepted | 16:30 UTC is before the 17:00 UTC cutoff in Chicago |
| 10 | m-010 | O-1007 | Rejected | `CARRIER_UNAVAILABLE`. PARCEL blackout |
| 11 | m-011 | O-0901 | Rejected | `PAST_CUTOFF`. Detroit cutoff is 15:00 UTC before the DST change |
| 12 | m-012 | O-0902 | Accepted | Detroit cutoff is 16:00 UTC after the DST change |
| 13 | m-013 | O-2003 | Rejected | `NO_ITEM_CAPACITY`. New schedule allows 10 items |
| 14 | m-014 | O-1008 | Accepted | 15 items fit the Black Friday override |
| 15 | m-015 | O-9999 | Invalid | Unknown store and zero quantity |
| 16 | m-016 | O-1009 | Rejected | `NO_ORDER_CAPACITY`, `NO_ITEM_CAPACITY`. LASTMILE shares the same limits |

## Design notes

### Assumptions and product questions

- Accept the full snapshot or reject it. An update can establish an order, and the highest decided version wins even if rejected. A successful update replaces the existing reservation and may move it to a new store or date. A rejected update leaves any accepted reservation in place. Ask OMS whether it sends complete snapshots, how it signals cancellation, and whether a rejected replacement should release the previous reservation.
- A send exactly at the cutoff qualifies. The message must carry a UTC timestamp or explicit offset. Calculate deadlines as local wall times on the ship date, allowing buffers to cross midnight. For a spring gap, advance to the first valid minute. For a fall overlap, use the earlier instant. An assigned but blacked-out carrier still has calculable times, so a late blackout order can fail both dimensions. Ask whether these DST, clock-skew, and blackout rules match operations.
- A date without a matching base weekday has zero capacity. Shut-off adds its own reason and sets both limits to zero. The read API floors remaining capacity at zero. Ask how configuration changes should affect existing reservations.
- Structurally invalid messages get a journal receipt and no business event. A nonblank message ID is single-use, including for invalid input. A correction needs a fresh ID. Stale and duplicate deliveries publish no new event. Malformed file framing stops the worker because the next message cannot reliably be located. Ask OMS which validation failures need a rerouting signal, and confirm the required dead-letter and retention policies.

### Local design

- Single-worker replay preserves fixture order so the same order wins the last slot on each fresh replay. With multiple workers the consumer dispatches overlapping calls, with validation, idempotency, reservation checks, and journal commit serialized around shared state. The lock gives each read a consistent snapshot of committed load.
- One JSON journal keeps decisions and reservation changes in the same commit and doubles as a local event channel. On a local filesystem the writer flushes a sibling temporary file and replaces the journal, then updates the in-memory indexes. Restart rebuilds version, reservation, and message-ID indexes. An exclusive lock file limits the journal to one writer process. This suits the small exercise fixture. Full-file rewrites, load scans, and global serialization limit throughput, and the implementation has no cross-node or power-loss durability guarantee.

### Azure target architecture

| Choice | Why it fits | Alternative considered |
| --- | --- | --- |
| Azure Service Bus queue | Peek-Lock supports retries and dead-lettering. Complete after the database commit so a redelivery can use the inbox key. [Service Bus settlement](https://learn.microsoft.com/azure/service-bus-messaging/message-transfers-locks-settlement) | Event Hubs centers on partitioned stream replay and offset management. |
| Azure SQL Database | A transaction can deduplicate the message ID, lock and check affected store/date rows, and commit order, load, and outbox changes together. Lock affected keys in a consistent order and retry deadlocks. | Cosmos DB transactional batches are confined to a logical partition, while a reservation move may touch two partitions. [Cosmos DB transactional batches](https://learn.microsoft.com/azure/cosmos-db/transactional-batch) |
| Azure Container Apps | Run intake workers scaled on queue depth and an independently scaled ASP.NET Core API. Keep workers and API stateless across revisions. [Container Apps scaling](https://learn.microsoft.com/azure/container-apps/scale-app) | AKS adds cluster management for this small set of services. |
| SQL outbox relay to a Service Bus topic | The same transaction records the decision and outbox row. A relay sends with a stable event ID for OMS deduplication and retries failed sends, with a separate OMS subscription. | A direct send after SQL commit leaves a crash window between the commit and publish. |

Alert on oldest pending intake and outbox age, dead letters, and SQL retries. Carry message, order, and event IDs through logs so an OMS reroute can be traced end to end.

## AI artifacts

See [AI-USAGE.md](AI-USAGE.md) for the prompt, decisions, correction, and verification record.
