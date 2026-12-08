using System.Security.Cryptography;
using System.Text.Json;

namespace MessageLink.App.Services;

// A service's whole conversation list, for the services that read it whole from their helper (Instagram, Messenger):
// the one place it is held, replaced, changed and saved. Until a helper's list arrives, the list saved last time stands
// in for it, so the list stays steady through a launch instead of empty. A list a helper read always wins over the
// saved one, whatever the order they arrive in: the saved one is taken only if no list was set since the holder was
// made or last forgotten, judged in the same step that takes it.
internal sealed class ChatListHolder<TChat>
{
    private readonly Lock gate = new();
    // One save at a time, each writing the list as it stands when its turn comes, so the newest list is the one kept.
    private readonly SemaphoreSlim saves = new(1, 1);
    private readonly Func<Task<byte[]?>> load;
    private readonly Func<byte[], Task> save;
    private readonly JsonSerializerOptions json;
    private readonly Func<TChat[], TChat[]> forStorage;
    private readonly Action<TChat[]>? seeded;
    private TChat[] chats = [];
    // Bumped by every write and by Forget: a saved list read across a bump is older than what the holder has.
    private long version;
    // Whether a list was set since the holder was made or forgotten. Once one was, the saved list never stands in.
    private bool set;
    private Task? seed;
    private DateTimeOffset readAt;

    // load: the saved list's bytes, or null for none. save: writes the bytes given. forStorage: what is kept of each
    // conversation. seeded: told of a saved list as it is taken.
    public ChatListHolder(Func<Task<byte[]?>> load, Func<byte[], Task> save, JsonSerializerOptions json,
        Func<TChat[], TChat[]>? forStorage = null, Action<TChat[]>? seeded = null)
    {
        this.load = load;
        this.save = save;
        this.json = json;
        this.forStorage = forStorage ?? (list => list);
        this.seeded = seeded;
    }

    public TChat[] Chats => Volatile.Read(ref chats);

    // Whether a helper's whole list was read within the window, so a caller may answer from it rather than ask again.
    public bool ReadWithin(TimeSpan window) { lock (gate) return DateTimeOffset.UtcNow - readAt <= window; }

    // Something moved that the list held may not show yet: the next reader asks the helper again.
    public void MarkStale() { lock (gate) readAt = default; }

    // Reads the saved list once, until the holder is forgotten, and takes it if nothing has set the list meanwhile.
    // Every caller waits for that one read, so none sees the empty list while it is under way. A list that cannot be
    // read is not used.
    public async Task SeedAsync()
    {
        TaskCompletionSource? mine = null;
        Task running;
        lock (gate)
        {
            if (set && seed is null) return;
            if (seed is null)
            {
                mine = new(TaskCreationOptions.RunContinuationsAsynchronously);
                seed = mine.Task;
            }
            running = seed;
        }
        if (mine is not null)
        {
            try { await SeedCoreAsync(); }
            finally { mine.SetResult(); }
        }
        await running;
    }

    private async Task SeedCoreAsync()
    {
        long before;
        lock (gate)
        {
            if (set) return;
            before = version;
        }
        byte[]? stored;
        try { stored = await load(); }
        catch (Exception) { return; }
        if (stored is null) return;
        TChat[]? taken = null;
        try
        {
            var saved = JsonSerializer.Deserialize<TChat[]>(stored, json);
            lock (gate)
            {
                if (saved is not null && version == before)
                {
                    chats = saved;
                    version++;
                    taken = saved;
                }
            }
        }
        catch (Exception) { /* A cache that cannot be read is simply not used. */ }
        finally { CryptographicOperations.ZeroMemory(stored); }
        if (taken is not null) seeded?.Invoke(taken);
    }

    // The whole list a helper has just read. It replaces what is held, and counts as read now.
    public void Take(TChat[] list)
    {
        lock (gate)
        {
            chats = list;
            set = true;
            version++;
            readAt = DateTimeOffset.UtcNow;
        }
    }

    // A change to the list held (one conversation added, replaced or removed), applied to the list as it stands, so a
    // whole list taken meanwhile is changed rather than lost. Returns the list it left.
    public TChat[] Update(Func<TChat[], TChat[]> change)
    {
        lock (gate)
        {
            chats = change(chats);
            set = true;
            version++;
            return chats;
        }
    }

    // Writes the list as it stands. A list that cannot be saved still works from memory for this run.
    public async Task SaveAsync()
    {
        await saves.WaitAsync();
        try
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(forStorage(Chats), json);
            try { await save(plain); }
            catch (Exception) { }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { saves.Release(); }
    }

    // Signed out: nothing is held, a saved list being read now is not taken, and the next account's saved list may
    // stand in again.
    public void Forget()
    {
        lock (gate)
        {
            chats = [];
            set = false;
            seed = null;
            version++;
            readAt = default;
        }
    }
}
