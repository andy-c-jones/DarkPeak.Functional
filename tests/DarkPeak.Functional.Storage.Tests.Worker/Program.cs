using DarkPeak.Functional;
using DarkPeak.Functional.Storage;
using DarkPeak.Functional.Storage.Local;

// Commands (arguments are positional):
//   race <root> <worker> <keys> <barrier-file> <publish>
//       Waits for the barrier file, then create-only writes race/0 .. race/<keys-1>, in that order, and prints one line
//       per key: "<index> success", "<index> conflict" or "<index> error <type> <message>". Every payload is
//       2000 + index bytes, each equal to <worker>, so the parent can tell whose write won. <publish> is "default"
//       or "hardlink", which publishes with a hard link on any system.
//   hang <root> <key> <signal-file>
//       Starts a create-only write whose source produces a few bytes, creates the signal file and then never
//       produces another byte, so the parent can kill the process in the middle of an upload.
return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    switch (args)
    {
        case ["race", var root, var worker, var keys, var barrier, var publish]:
            return await RaceAsync(root, byte.Parse(worker), int.Parse(keys), barrier, publish == "hardlink");
        case ["hang", var root, var key, var signal]:
            return await HangAsync(root, key, signal);
        default:
            await Console.Error.WriteLineAsync("Unknown command.");
            return 2;
    }
}

static async Task<int> RaceAsync(string root, byte worker, int keys, string barrier, bool hardLinkPublish)
{
    var store = hardLinkPublish ? new LocalObjectStore(root) { HardLinkPublish = true } : new LocalObjectStore(root);
    var deadline = DateTime.UtcNow.AddSeconds(60);
    while (!File.Exists(barrier))
    {
        if (DateTime.UtcNow > deadline)
        {
            await Console.Error.WriteLineAsync("The barrier file never appeared.");
            return 3;
        }

        await Task.Delay(1);
    }

    for (var index = 0; index < keys; index++)
    {
        var key = StorageKey.Parse($"race/{index}").GetValueOrThrow();
        var payload = new byte[2000 + index];
        Array.Fill(payload, worker);
        var result = await store.PutAsync(key, new MemoryStream(payload), WriteMode.CreateOnly);
        Console.WriteLine(result switch
        {
            Success<Unit, Error> => $"{index} success",
            Failure<Unit, Error>(ConflictError) => $"{index} conflict",
            Failure<Unit, Error>(var error) => $"{index} error {error.GetType().Name} {error.Message}",
            _ => $"{index} error unknown",
        });
    }

    return 0;
}

static async Task<int> HangAsync(string root, string key, string signal)
{
    var store = new LocalObjectStore(root);
    var parsed = StorageKey.Parse(key).GetValueOrThrow();
    await store.PutAsync(parsed, new HangingStream(signal), WriteMode.CreateOnly);
    return 0;
}

// Produces 100,000 bytes, announces that it has, and then waits for ever.
internal sealed class HangingStream(string signal) : Stream
{
    private bool _produced;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_produced)
        {
            _produced = true;
            var count = Math.Min(buffer.Length, 100_000);
            buffer.Span[..count].Fill(7);
            return count;
        }

        await File.WriteAllBytesAsync(signal, [1], cancellationToken);
        await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
        return 0;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
