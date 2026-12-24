using Npgsql;
using TicketFlow.Conversations.StoreContracts;
using TicketFlow.Core;
using TicketFlow.Testing;

namespace TicketFlow.Conversations.Stores.Postgres.Tests;

/// <summary>
/// A consumer receives every entry committed after its registration, whatever is in flight. Triggers park one transaction on a test
/// lock at a chosen point, and <c>pg_blocking_pids</c> shows when another waits, so every interleaving is forced rather than timed.
/// </summary>
[TestClass]
public sealed class PostgresConsumerRegistrationTests
{
    private const string Consumer = "late";
    private static readonly TicketScope Target = TestScopes.Create(workspaceId: "registration");

    public enum Writer
    {
        Append,
        DeliveryUpdate,
        Delete,
    }

    [TestMethod]
    [DataRow(Writer.Append, "read committed")]
    [DataRow(Writer.DeliveryUpdate, "read committed")]
    [DataRow(Writer.Delete, "read committed")]
    [DataRow(Writer.Append, "repeatable read")]
    [DataRow(Writer.DeliveryUpdate, "repeatable read")]
    [DataRow(Writer.Delete, "repeatable read")]
    public async Task WriteOpenAcrossARegistrationIsNotLost(Writer writer, string isolation)
    {
        await using var database = await Harness.CreateAsync(isolation);
        var stored = await database.SeedAsync();
        // The trigger fires inside the append statement: its snapshot, and so its view of the consumers, is already taken.
        await using var pause = await database.PauseAsync("tf_conversation_outbox");
        var write = database.WriteAsync(writer, stored);
        var writerProcess = await database.BlockedByAsync(pause.ProcessId, write);
        var registration = database.Store.RegisterConsumerAsync(Consumer);
        var registeredFirst = await database.CompletesBeforeBlockingOnAsync(writerProcess, registration);

        await pause.ReleaseAsync();
        var sequence = await write;
        await registration;

        // Registering first is allowed, but then the entry committed later and is owed to the consumer.
        Assert.AreEqual(registeredFirst ? sequence.ToString() : "", await database.OwedAsync());
        Assert.IsFalse(registeredFirst, "the registration waits for the open write");
    }

    [TestMethod]
    [DataRow(Writer.Append, "read committed")]
    [DataRow(Writer.DeliveryUpdate, "read committed")]
    [DataRow(Writer.Delete, "read committed")]
    [DataRow(Writer.Append, "repeatable read")]
    [DataRow(Writer.DeliveryUpdate, "repeatable read")]
    [DataRow(Writer.Delete, "repeatable read")]
    public async Task WriteThatWaitedForARegistrationReachesItsConsumer(Writer writer, string isolation)
    {
        await using var database = await Harness.CreateAsync(isolation);
        var stored = await database.SeedAsync();
        await using var pause = await database.PauseAsync("tf_conversation_outbox_consumers");
        var registration = database.Store.RegisterConsumerAsync(Consumer);
        var registrationProcess = await database.BlockedByAsync(pause.ProcessId, registration);
        var write = database.WriteAsync(writer, stored);
        var wroteFirst = await database.CompletesBeforeBlockingOnAsync(registrationProcess, write);

        await pause.ReleaseAsync();
        await registration;
        var sequence = await write;

        // Fails when the writer takes its snapshot before the lock: in the same statement, or in a stricter isolation level.
        Assert.AreEqual(wroteFirst ? "" : sequence.ToString(), await database.OwedAsync());
        Assert.IsFalse(wroteFirst, "the write waits for the open registration");
    }

    [TestMethod]
    [DataRow(Writer.Append)]
    [DataRow(Writer.DeliveryUpdate)]
    [DataRow(Writer.Delete)]
    public async Task WriterWaitingForAConversationDoesNotHoldUpARegistration(Writer waiting)
    {
        await using var database = await Harness.CreateAsync("read committed");
        var stored = await database.SeedAsync();
        // The first writer holds the conversation row but has not appended yet; the second waits for that row.
        await using var pause = await database.PauseAsync("tf_conversation_events");
        var first = database.WriteAsync(Writer.Append, stored);
        var firstProcess = await database.BlockedByAsync(pause.ProcessId, first);
        var second = database.AttemptAsync(waiting, stored);
        await database.BlockedByAsync(firstProcess, second);

        // If the second writer already held the consumer lock, this registration would queue behind it, the first writer behind the
        // registration, and all three would be deadlocked.
        await database.Store.RegisterConsumerAsync(Consumer);

        await pause.ReleaseAsync();
        var sequence = await first;
        var result = await second;
        Assert.AreEqual(waiting == Writer.DeliveryUpdate ? "applied:2" : "conflict:2", result.Description);
        Assert.AreEqual(result.Sequence is { } next ? $"{sequence},{next}" : $"{sequence}", await database.OwedAsync());
    }

    [TestMethod]
    [DataRow(Writer.Append)]
    [DataRow(Writer.DeliveryUpdate)]
    public async Task WriterWaitingForAnExternalIdDoesNotHoldUpARegistration(Writer waiting)
    {
        const string external = "ext-1";
        await using var database = await Harness.CreateAsync("read committed");
        var stored = await database.SeedAsync();
        // As above, but the second writer waits for the external id that the first is about to commit in another conversation.
        await using var pause = await database.PauseAsync("tf_conversation_messages", "AFTER");
        var first = ConversationStoreContract.CreateAsync(database.Store, Target, ConversationStoreContract.NewConversation("c2"),
            ConversationStoreContract.Incoming("m2", externalId: external));
        var firstProcess = await database.BlockedByAsync(pause.ProcessId, first);
        var second = database.AttemptAsync(waiting, stored, external);
        await database.BlockedByAsync(firstProcess, second);

        await database.Store.RegisterConsumerAsync(Consumer);

        await pause.ReleaseAsync();
        await first;
        Assert.AreEqual("duplicate:m2", (await second).Description);
        Assert.AreEqual("2", await database.OwedAsync());
    }

    [TestMethod]
    [DataRow("read committed")]
    [DataRow("repeatable read")]
    public async Task ConcurrentRegistrationsOfOneConsumerBothSucceed(string isolation)
    {
        await using var database = await Harness.CreateAsync(isolation);
        await using var pause = await database.PauseAsync("tf_conversation_outbox_consumers");
        var first = database.Store.RegisterConsumerAsync(Consumer);
        var firstProcess = await database.BlockedByAsync(pause.ProcessId, first);
        var second = database.Store.RegisterConsumerAsync(Consumer);
        await database.BlockedByAsync(firstProcess, second);

        await pause.ReleaseAsync();
        await first;
        await second;
        Assert.AreEqual(Consumer, string.Join(',', await database.Store.ListConsumersAsync()));
    }

    [TestMethod]
    public async Task KnownConsumerRegistersWithoutWaitingForWriters()
    {
        await using var database = await Harness.CreateAsync("read committed");
        await database.Store.RegisterConsumerAsync(Consumer);
        var stored = await database.SeedAsync();
        await using var pause = await database.PauseAsync("tf_conversation_outbox");
        var write = database.WriteAsync(Writer.Append, stored);
        await database.BlockedByAsync(pause.ProcessId, write);

        await database.Store.RegisterConsumerAsync(Consumer);

        Assert.IsFalse(write.IsCompleted);
        await pause.ReleaseAsync();
        await write;
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly PostgresTestDatabase storage;
        private readonly NpgsqlDataSource client;

        private Harness(PostgresTestDatabase storage, string isolation)
        {
            this.storage = storage;
            client = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(storage.ConnectionString)
            {
                Options = "-c default_transaction_isolation=" + isolation.Replace(" ", "\\ ", StringComparison.Ordinal),
            });
            Store = new(client, TestClock.Create());
        }

        public PostgresConversationStore Store { get; }

        public static Task<Harness> CreateAsync(string isolation) => PostgresTestDatabase.CreateAsync("tf_registration_test_", async storage =>
        {
            var harness = new Harness(storage, isolation);
            await harness.Store.InitializeAsync();
            Assert.AreEqual(isolation, await harness.ScalarAsync(harness.client, "SHOW default_transaction_isolation"));
            return harness;
        });

        public Task<StoredConversation> SeedAsync() => ConversationStoreContract.CreateAsync(Store, Target,
            ConversationStoreContract.NewConversation("c1"), ConversationStoreContract.Outgoing("m1"));

        /// <summary>Parks every insert into <paramref name="table"/> until the returned pause is released.</summary>
        public async Task<Pause> PauseAsync(string table, string timing = "BEFORE")
        {
            var key = BitConverter.ToInt64(Guid.NewGuid().ToByteArray());
            await ScalarAsync(storage.First, $"""
                CREATE FUNCTION test_pause() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN PERFORM pg_advisory_xact_lock_shared({key}); RETURN NEW; END $$;
                CREATE TRIGGER test_pause {timing} INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION test_pause();
                """);
            var connection = await storage.First.OpenConnectionAsync();
            var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", connection, transaction);
            await command.ExecuteNonQueryAsync();
            return new Pause(connection, transaction);
        }

        /// <summary>Waits until a client of this test is blocked by <paramref name="process"/>, and returns that client's process.</summary>
        public async Task<int> BlockedByAsync(int process, Task blocked) =>
            await FindBlockedAsync(process, blocked) ?? throw new AssertFailedException("The operation completed without waiting.");

        /// <summary>Whether <paramref name="operation"/> completes, rather than blocking on <paramref name="process"/>.</summary>
        public async Task<bool> CompletesBeforeBlockingOnAsync(int process, Task operation) => await FindBlockedAsync(process, operation) is null;

        private async Task<int?> FindBlockedAsync(int process, Task operation)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!operation.IsCompleted)
            {
                if (await ScalarAsync(storage.Second, $"""
                    SELECT pid FROM pg_stat_activity WHERE application_name = '{storage.Schema}' AND {process} = ANY(pg_blocking_pids(pid)) LIMIT 1
                    """) is int blocked)
                    return blocked;
                await Task.Delay(5, timeout.Token);
            }
            await operation;
            return null;
        }

        /// <summary>Performs a write that must apply, and returns its outbox sequence.</summary>
        public async Task<long> WriteAsync(Writer writer, StoredConversation stored)
        {
            var (description, sequence) = await AttemptAsync(writer, stored);
            return sequence ?? throw new AssertFailedException("The write was not applied: " + description);
        }

        public async Task<(string Description, long? Sequence)> AttemptAsync(Writer writer, StoredConversation stored, string? external = null)
        {
            if (writer == Writer.DeliveryUpdate)
            {
                var message = new MessageId("m1");
                var update = await Store.UpdateDeliveryAsync(Target, new MessageDeliveryWrite(stored.Id, message, 1,
                    new MessageDelivery(MessageDeliveryState.Sent, ConversationStoreContract.At), external,
                    new ConversationChange(Guid.NewGuid(), Target, stored.Id, stored.Conversation.Inbox, stored.Revision, ConversationChangeKind.DeliveryUpdated, [],
                        message, MessageDeliveryState.Sent, ConversationStoreContract.At)));
                return (ConversationStoreContract.Describe(update), (update.Value as MessageDeliveryApplied)?.Entry.Sequence);
            }
            var result = writer == Writer.Append
                ? await ConversationStoreContract.AppendAsync(Store, stored, null,
                    external is null ? new SystemEvent("test.entry") : ConversationStoreContract.Incoming("m3", externalId: external))
                : await Store.DeleteAsync(Target, stored.Id, stored.Revision,
                    ConversationStoreContract.Change(Target, stored.Conversation, stored.Revision, ConversationChangeKind.Deleted, []));
            return (ConversationStoreContract.Describe(result), (result.Value as ConversationWriteApplied)?.Entry?.Sequence);
        }

        /// <summary>The outbox sequences owed to the consumer.</summary>
        public async Task<string> OwedAsync() => (string)(await ScalarAsync(storage.First, $"""
            SELECT coalesce(string_agg(sequence::text, ',' ORDER BY sequence), '') FROM tf_conversation_outbox_deliveries WHERE consumer = '{Consumer}'
            """))!;

        private async Task<object?> ScalarAsync(NpgsqlDataSource source, string sql)
        {
            await using var command = source.CreateCommand(sql);
            return await command.ExecuteScalarAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            await storage.DisposeAsync();
        }
    }

    private sealed class Pause(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public int ProcessId => connection.ProcessID;

        public Task ReleaseAsync() => transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
