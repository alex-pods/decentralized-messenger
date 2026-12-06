using Dapper;
using Messenger.Api.Common.Errors;
using Messenger.Api.Database;
using Messenger.Api.Repositories;
using Messenger.Identifiers;
using Messenger.SecretChats;
using Microsoft.Data.Sqlite;

internal static class SecretRetentionCheck
{
    internal static async Task Run()
    {
        var directory = Directory.CreateTempSubdirectory("messenger-secret-retention-");
        try
        {
            var db = new DbConnectionFactory(Path.Combine(directory.FullName, "check.db"));
            MigrationRunner.Run(db);
            var clock = new TestClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var store = new SecretChatsRepository(db, clock);
            var alice = EntityIds.NewUser();
            var bob = EntityIds.NewUser();
            using (var c = db.Open())
                c.Execute("""
                    INSERT INTO users (id, tag, name, password_hash) VALUES
                       (@alice, 'alice', 'Alice', 'fixture'), (@bob, 'bob', 'Bob', 'fixture')
                    """, new { alice, bob });
            await store.Register(alice, "sender", new("fixture", "fixture", "fixture"));
            await store.Register(bob, "receiver", new("fixture", "fixture", "fixture"));
            var room = await store.Invite(alice, "sender", new(EntityIds.NewChat(), "receiver", SecretChatWire.OlmSuite));
            await store.Accept("receiver", new(room.Id, "fixture", "fixture"));
            var bootstrap = new SecretPacket(EntityIds.NewMessage(room.Id), 0, "bootstrap");
            await store.Confirm("sender", new(room.Id, bootstrap));
            await store.Confirm("receiver", new(room.Id, null));
            var delivered = new SecretPost(room.Id, new(EntityIds.NewMessage(room.Id), 1, "delivered"));
            var expected = await store.Post("sender", delivered);
            var unread = await store.Post("sender", new(room.Id, new(EntityIds.NewMessage(room.Id), 1, "unread")));

            var firstPage = await store.Read("receiver", new(room.Id, 0));
            Require(firstPage.Count == 3 && firstPage[1] == expected, "The original encrypted page was not returned.");
            await store.Read("sender", new(room.Id, unread.Sequence));
            Require(await store.PurgeDeliveredBefore(clock.UtcNow, default) == 0, "The sender acknowledged its own packets.");
            await store.Read("receiver", new(room.Id, expected.Sequence));

            clock.UtcNow = clock.UtcNow.AddDays(29);
            Require(await store.PurgeDeliveredBefore(clock.UtcNow.AddDays(-30), default) == 0, "The ciphertext expired too early.");
            await store.Read("receiver", new(room.Id, expected.Sequence));
            clock.UtcNow = clock.UtcNow.AddDays(1);
            Require(await store.PurgeDeliveredBefore(clock.UtcNow.AddDays(-30), default) == 2, "Delivered ciphertext was not removed.");
            var afterPurge = await store.Read("receiver", new(room.Id, 0));
            Require(afterPurge.SequenceEqual([unread]), "The purge erased an unacknowledged packet or returned expired ciphertext.");
            Require(await store.Post("sender", delivered) == expected, "A retry after retention lost its original receipt.");
            Require((await store.Confirm("sender", new(room.Id, bootstrap))).Active, "Retrying the bootstrap after retention failed.");
            try
            {
                await store.Post("sender", delivered with { Packet = delivered.Packet with { Ciphertext = "modified" } });
                throw new InvalidOperationException("Changed ciphertext reused an earlier receipt.");
            }
            catch (AppException ex) when (ex.Status == 409) { }
            Console.WriteLine("PASS secret retention: receiver cursor only, 30 days, offline queue and exact retries preserved");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    static void Require(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }

    sealed class TestClock(DateTimeOffset utcNow) : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
