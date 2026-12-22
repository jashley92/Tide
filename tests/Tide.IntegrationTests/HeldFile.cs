using Microsoft.AspNetCore.Components.Forms;

namespace Tide.IntegrationTests;

/// <summary>A file picked for upload whose bytes arrive only when the test says (<see cref="Arrive"/>): a big
/// screenshot on a slow connection.</summary>
internal sealed class HeldFile(string name, byte[] bytes) : IBrowserFile
{
    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Arrive() => _arrived.TrySetResult();

    /// <summary>Whether its reading has started. The browser forgets a file whose reading hasn't when others are picked.</summary>
    public bool Opened { get; private set; }

    public string Name => name;
    public DateTimeOffset LastModified => DateTimeOffset.UtcNow;
    public long Size => bytes.Length;
    public string ContentType => "image/png";

    public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
    {
        Opened = true;
        return new Held(bytes, _arrived.Task);
    }

    private sealed class Held(byte[] bytes, Task arrived) : MemoryStream(bytes)
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await arrived;
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await arrived;
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
