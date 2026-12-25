# Tarol.Messaging.Npgsql

The in-database message bus of [Tarol.Messaging](https://github.com/CLorat/Tarol-Net) on plain Npgsql: systems that share a
PostgreSQL server exchange messages through a `bus` schema, with no broker to run. Publishing is one statement
(deduplicated by event, contract and version, one delivery per subscription); consumers claim with `FOR UPDATE SKIP LOCKED`
in publish order; the database stamps the publisher's role, and row-level security binds a role to its contract prefix.
Also the consumer's dead letters in `messages_dead`, for any transport. Native-AOT ready.

## Install

```bash
dotnet add package Tarol.Messaging.Npgsql      # brings Tarol.Messaging and Npgsql
```

## 30 seconds

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Invoice>())
    .UseNpgsqlStore(connectionString)                           // registers the NpgsqlDataSource the dead letters use
    .AddReactionWorker()                                        // publishes the outbox's publication rows
    .AddMessaging("billing", m => m
        .Consume(GeneratedConsumers.Set)
        .Publish(GeneratedPublications.Set)
        .Trust("artflow", t => t.AnyTenant())
        .UseNpgsqlBus(busConnectionString, new NpgsqlBusOptions { Notify = true })
        .UseNpgsqlDeadLetters());                               // tarol.messages_dead, created at start
```

## The bus

| Table | Content |
|---|---|
| `bus.messages` | one row per (event id, contract, version): headers (`jsonb`), data, `publisher` = `session_user` |
| `bus.subscriptions` | (contract, subscription) rows, added by `Prepare` |
| `bus.deliveries` | one row per (subscription, message) until it is acknowledged; `due_at` is the next delivery (a lease or a retry) |

* **Publish**: `INSERT … ON CONFLICT (id, type, version) DO NOTHING`, fanned out to one delivery per subscription in the
  same statement; a republish after a crash is dropped. A contract without subscribers is stored and delivered to nobody.
* **Consume**: `Subscription.Concurrency` loops claim up to `Batch` due deliveries; the claim sets a lease of
  `Subscription.Lease` and is ordered **after** `UPDATE … RETURNING`, so one subscription with concurrency 1 receives its
  messages in publish order. An acknowledgement deletes the delivery, a retry makes it due later; both present the claim,
  so a late answer after a lost lease changes nothing.
* **NOTIFY** (`Notify = true`, opt-in): a `NOTIFY` in the publish's statement batch wakes the consumers; else they poll
  every `PollInterval` (100 ms).
* **Retention**: `NpgsqlBus.PurgeMessages(olderThan, batch, ct)` deletes delivered messages. With a job host (`AddJobs` of
  `Tarol.Jobs`) `UseNpgsqlBus` schedules it as the system job `tarol.purge-messages` (hourly, once per cluster) with
  `NpgsqlBusOptions.Retention` (7 days) and `PurgeBatch` (1000).

## Schema versions (step 15)

`NpgsqlBus.EnsureSchema` and `NpgsqlMessageDeadLetters.EnsureSchema` use the store's upgrader (`NpgsqlSchemaUpgrader` of
`Tarol.Persistence.Npgsql`): a polled session advisory lock per PostgreSQL schema, the version 1 script only on an empty
schema, steps with `lock_timeout` and retries, and `compatible_from` so old and new code share a schema. The bus stays at
version 1 (it gains `compatible_from`); `messages_dead` gets its own version table `messages_dead_version` and version 2
(`operations_audit`, a `dead_at` index built `CONCURRENTLY`). With a migration tool: `NpgsqlBusSchema.UpgradeScript(schema,
from)`, `DeadLettersUpgradeScript(schema, from)` and `NpgsqlBusOptions.SchemaMode = SchemaMode.VerifyOnly`.

## Who may publish under a prefix

Give each system a login role named like its prefix, and let the schema's owner run:

```csharp
NpgsqlBusSchema.Script("bus")                       // the tables
NpgsqlBusSchema.RowLevelSecurityScript("bus")       // the policies and the fan-out trigger
NpgsqlBusSchema.GrantScript("billing", "bus")       // per system
```

### Upgrading from 0.8.0-beta.4 or earlier: run both scripts again

The earlier ones let a role write `publisher` itself and change every system's deliveries. With `Roles` set, a consumer warns at its
start (event 11104) while the policies are missing.

1. **First: every application connects as a login role with its own name** (`AddMessaging("shop", …)` as role `shop`). One with
   another name than its role receives nothing once the policies are there, without an error in its log. This lists applications
   without a role; one that has a role but connects as another you must find in its connection string:

   ```sql
   SELECT DISTINCT split_part(name, '.', 1) AS application FROM bus.subscriptions
   WHERE NOT EXISTS (SELECT 1 FROM pg_roles r WHERE r.rolcanlogin AND starts_with(name, r.rolname || '.'));
   ```

   Give it a role (`CREATE ROLE shop LOGIN …`, `GrantScript("shop")`) and change its connection string; nothing is lost. Or rename
   the application: stop it, run this as the owner, start it with the new name (it goes on where it was):

   ```sql
   BEGIN;
   LOCK TABLE bus.messages IN SHARE MODE;        -- no publish in between
   UPDATE bus.subscriptions SET name = 'artflow' || substr(name, length('shop') + 1) WHERE starts_with(name, 'shop.');
   UPDATE bus.deliveries SET subscription = 'artflow' || substr(subscription, length('shop') + 1) WHERE starts_with(subscription, 'shop.');
   COMMIT;
   ```

   Its dead letters keep the old name and cannot be re-driven under the new one: re-drive them before, or rename them in the
   application's own database (here the schema `tarol`):

   ```sql
   UPDATE tarol.messages_dead SET subscription = 'artflow' || substr(subscription, length('shop') + 1) WHERE starts_with(subscription, 'shop.');
   ```

   An application that connects as the owner of the schema is not limited: `RowLevelSecurityScript("bus", ["shop"])`.
2. **Delete the subscriptions of applications that no longer exist**, or that were renamed without the statement above. No system can
   see them, but every message is still delivered to them and never purged, so the bus grows without limit:

   ```sql
   BEGIN;
   LOCK TABLE bus.messages IN SHARE MODE;
   DELETE FROM bus.subscriptions WHERE starts_with(name, 'old.');
   DELETE FROM bus.deliveries WHERE starts_with(subscription, 'old.');        -- what was still waiting is lost
   COMMIT;
   ```
3. **Run the scripts** as the owner. They are idempotent. Publishers and consumers of either version whose name is their role's
   keep running, and waiting deliveries stay. The policy script changes nothing and fails with a message when it finds an
   application of step 1 or 2, and when it got no moment without traffic for 20 s: run it again then.

| A role `billing` | |
|---|---|
| publishes | only `billing.*` with source `billing`; `publisher` is stamped, it has no right to write the column |
| subscriptions and deliveries | sees, adds, acknowledges and deletes only `billing.*`: so name the application (`AddMessaging("billing", …)`) like the role, else `Prepare` fails with an `InvalidOperationException` |
| delivers to other systems | through the trigger `fan_out`, which runs with the owner's rights |
| messages | **reads every system's messages**, and may subscribe to every contract: put nothing on the bus that a system must not see |
| retention | cannot purge: run `PurgeMessages` (or the job host) as the owner |

Then `billing` inserting an `artflow.*` message fails with SQLSTATE 42501. Connect each system as its role with
`EnsureSchema = false` and map the roles to sources, so consumers check the stamped role too:

```csharp
new NpgsqlBusOptions { EnsureSchema = false, Roles = new Dictionary<string, string> { ["artflow"] = "artflow", ["billing"] = "billing" } }
```

With the map, a message whose role is not its contract's prefix is buried (`Messaging.SourceMismatch`); an unknown role is never a source. Without the map (all systems as one role) the stamp proves nothing.

Design: docs/architecture/messaging.md §6. Licence: AGPL-3.0-only, see LICENSE; a commercial licence is available from the owner (NOTICE).
