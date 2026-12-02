using MessageLink.Protocol;

namespace MessageLink.SampleServer;

/// <summary>
/// The sample server's stand-in for a PC's Add to contacts (protocol 29): typed in its window, handed to the same queue a PC's request goes to, so the phone's
/// Save contacts from your PC can be tried on the emulator with no PC. Made-up people only; the emulator's contacts are its own.
/// </summary>
internal static class SampleContacts
{
    private static readonly List<string> Asked = [];

    public static async Task RunAsync(SampleHost host, string line, Action<string> say)
    {
        try
        {
            var queue = host.Network.PhoneContacts ?? throw new InvalidOperationException("no phone contacts here");
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var id = Guid.NewGuid().ToString("N");
            PhoneContactRequest? request = words switch
            {
                ["/contact", var first, var last, var number] => new(id, PhoneContactKinds.New, first, last, number, "mobile"),
                ["/addnumber", var contact, var number] => new(id, PhoneContactKinds.AddNumber, Phone: number, PhoneType: "work", Contact: contact),
                ["/photo", var number] => new(id, PhoneContactKinds.Photo, Phone: number, Photo: Convert.ToBase64String(Picture())),
                ["/nophoto", var number] => new(id, PhoneContactKinds.Photo, Phone: number),
                _ => null,
            };
            if (words is ["/contactsearch", .. var query])
            {
                var found = await queue.SearchAsync(string.Join(' ', query), CancellationToken.None).ConfigureAwait(false);
                say($"search {found.State}: " + string.Join(", ", (found.Matches ?? []).Select(match => $"{match.Name} [{match.Contact}, {match.Numbers} numbers]")));
                return;
            }
            if (words is ["/contactresults"])
            {
                List<string> ids;
                lock (Asked) ids = [.. Asked];
                foreach (var state in (await queue.ResultsAsync(ids).ConfigureAwait(false)).Results) say($"{state.Id[..8]} {state.State}{(state.Name is { } name ? " " + name : "")}");
                return;
            }
            if (request is null) { say("/contact <first> <last> <number> · /addnumber <contact> <number> · /photo <number> · /nophoto <number> · /contactsearch <words> · /contactresults"); return; }
            if (!PhoneContactRules.Submittable(request, out var why)) { say(why); return; }
            lock (Asked) Asked.Add(id);
            var stands = await queue.SubmitAsync(request).ConfigureAwait(false);
            say($"{id[..8]} {request.Kind} {stands.State}");
        }
        catch (Exception failure) { say("contacts " + failure.GetType().Name + ": " + failure.Message); }
    }

    // A 96 px square in two colours, made here so no file ships with the tool.
    private static byte[] Picture()
    {
        const int size = 96;
        var raw = new byte[size * (size * 3 + 1)];
        for (var y = 0; y < size; y++)
        {
            raw[y * (size * 3 + 1)] = 0;
            for (var x = 0; x < size; x++)
            {
                var at = y * (size * 3 + 1) + 1 + x * 3;
                var inner = x > 24 && x < 72 && y > 24 && y < 72;
                (raw[at], raw[at + 1], raw[at + 2]) = inner ? ((byte)250, (byte)200, (byte)60) : ((byte)40, (byte)90, (byte)200);
            }
        }
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            var length = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            png.Write(length);
            var body = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            png.Write(body);
            var crc = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc(body));
            png.Write(crc);
        }
        var header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, size);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), size);
        header[8] = 8; header[9] = 2;
        Chunk("IHDR", header);
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(raw);
            Chunk("IDAT", compressed.ToArray());
        }
        Chunk("IEND", []);
        return png.ToArray();

        static uint Crc(byte[] bytes)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in bytes)
            {
                crc ^= b;
                for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
            return ~crc;
        }
    }
}
