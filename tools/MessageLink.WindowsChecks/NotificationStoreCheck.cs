using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

internal static class NotificationStoreCheck
{
    public static async Task<int> RunAsync()
    {
        var directory = Path.Combine(Directory.GetCurrentDirectory(), ".local", "notification-store-check", Guid.NewGuid().ToString("N"));
        var id = NotificationIdentity.Hash("fixture");
        var store = new ProtectedNotificationStore(directory);
        var record = new NotificationRecord(id, "fixture", "fixture-chat", "fixture-message", DateTimeOffset.UtcNow, true, true, ReplyText: "fixture-private-reply", IsTest: true);
        await store.UpdateAsync(id, _ => (record, true));
        var bytes = await File.ReadAllBytesAsync(Path.Combine(directory, id + ".protected"));
        if (System.Text.Encoding.UTF8.GetString(bytes).Contains("fixture-private-reply")) throw new Exception("Unprotected reply content");
        var reopened = new ProtectedNotificationStore(directory);
        if (await reopened.UpdateAsync(id, prior => (prior, prior)) != record) throw new Exception("Protection roundtrip failed");
        Console.WriteLine("PASS Windows user-bound protection roundtrip and no plaintext payload on disk");
        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => new ProtectedNotificationStore(directory).UpdateAsync(id, prior =>
            prior!.ReplyState == NotificationActionState.None ? (prior with { ReplyState = NotificationActionState.Working }, true) : (prior, false))));
        if (claims.Count(value => value) != 1) throw new Exception("Multiple action claims");
        Console.WriteLine("PASS Separate protected-store instances acquire one action claim");
        bytes[bytes.Length / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(Path.Combine(directory, id + ".protected"), bytes);
        var rejected = false;
        try { await reopened.UpdateAsync(id, prior => (prior, true)); } catch (Exception) { rejected = true; }
        if (!rejected) throw new Exception("Corrupt protected payload was accepted");
        Console.WriteLine("PASS Corrupted record fails closed without permitting a fresh send");
        return 0;
    }
}
