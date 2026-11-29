using System.Security.Cryptography;
using MessengerDesktop.Local;

class Program
{
    static int Main()
    {
        try
        {
            TestCipher();
            TestStoreRoundTrip();
            TestStorePagination();
            TestAttachmentCacheLru();
            Console.WriteLine("PASS LocalStore: cipher, round-trip, pagination, attachment LRU");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL " + ex.Message);
            return 1;
        }
    }

    static void TestCipher()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var cipher = new LocalCipher(key);
        var original = "hello, local storage!";
        var sealedValue = cipher.Seal(original);
        var opened = cipher.Open(sealedValue);
        if (opened != original) throw new Exception("Cipher round-trip failed");

        using var other = new LocalCipher(RandomNumberGenerator.GetBytes(32));
        try { other.Open(sealedValue); throw new Exception("Wrong key opened the value"); }
        catch (CryptographicException) { }

        try { cipher.Open(sealedValue + "!"); throw new Exception("Tampered value opened"); }
        catch (CryptographicException) { }
    }

    static void TestStoreRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "messenger-localstore-" + Guid.NewGuid().ToString("N"));
        var key = new LocalStoreKey("fp1", "user1");
        try
        {
            using var store = new LocalStore(key, dir);
            var message = new MessengerDesktop.MessageDto
            {
                Id = "chat1.msg1",
                ChatId = "chat1",
                Sequence = 1,
                SenderId = "user1",
                Text = "stored"
            };
            store.PutMessages("chat1", [message]);
            var read = store.ReadMessage("chat1.msg1");
            if (read?.Text != "stored") throw new Exception("Message round-trip failed");

            var member = new MessengerDesktop.MemberDto
            {
                Id = "user1",
                DisplayName = "Alice",
                Role = "owner"
            };
            store.PutMembers("chat1", [member]);
            if (store.ReadMembers("chat1").Count != 1) throw new Exception("Member round-trip failed");

            var pin = new MessengerDesktop.PinDto
            {
                MessageId = "chat1.msg1",
                Message = message
            };
            store.PutPins("chat1", [pin]);
            if (store.ReadPins("chat1").Count != 1) throw new Exception("Pin round-trip failed");

            var activity = new MessengerDesktop.GroupActivityItem(1, "joined", "Alice", "2026-01-01T00:00:00Z", "user1");
            store.PutActivity("chat1", [activity]);
            if (store.ReadActivity("chat1", 10).Count != 1) throw new Exception("Activity round-trip failed");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    static void TestStorePagination()
    {
        var dir = Path.Combine(Path.GetTempPath(), "messenger-localstore-" + Guid.NewGuid().ToString("N"));
        var key = new LocalStoreKey("fp2", "user2");
        try
        {
            using var store = new LocalStore(key, dir);
            var messages = Enumerable.Range(1, 120).Select(i => new MessengerDesktop.MessageDto
            {
                Id = $"chat2.msg{i}",
                ChatId = "chat2",
                Sequence = i,
                SenderId = "user2",
                Text = $"msg{i}"
            }).ToList();
            store.PutMessages("chat2", messages);

            var latest = store.ReadMessages("chat2", 50);
            if (latest.Count != 50 || latest[0].Sequence != 71 || latest[^1].Sequence != 120)
                throw new Exception("Latest page pagination failed");

            var older = store.ReadMessages("chat2", 50, beforeSequence: 71);
            if (older.Count != 50 || older[0].Sequence != 21 || older[^1].Sequence != 70)
                throw new Exception("Older page pagination failed");

            var newer = store.ReadMessages("chat2", 50, afterSequence: 70);
            if (newer.Count != 50 || newer[0].Sequence != 71 || newer[^1].Sequence != 120)
                throw new Exception("After page pagination failed");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    static void TestAttachmentCacheLru()
    {
        var dir = Path.Combine(Path.GetTempPath(), "messenger-attachments-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var cache = new AttachmentCache(Path.Combine(dir, "attachments"), capacityBytes: 100);
            cache.Put(1, new byte[60]);
            cache.Put(2, new byte[60]);
            if (cache.Get(1) is not null) throw new Exception("LRU did not evict oldest file");
            if (cache.Get(2) is null) throw new Exception("LRU evicted newest file");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
