using Microsoft.AspNetCore.Components.Forms;

namespace Tide.IntegrationTests;

/// <summary>A file picked in a file input, refused as the browser's is when it's over the size the page reads.</summary>
internal sealed class PickedFile(string name, byte[] bytes, string contentType, long? size = null) : IBrowserFile
{
    public string Name => name;
    public DateTimeOffset LastModified => DateTimeOffset.UtcNow;
    public long Size => size ?? bytes.Length;
    public string ContentType => contentType;

    public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) =>
        Size > maxAllowedSize ? throw new IOException($"Supplied file with size {Size} bytes exceeds the maximum of {maxAllowedSize} bytes.") : new MemoryStream(bytes);

    /// <summary>The input's change event for <paramref name="file"/>.</summary>
    public static InputFileChangeEventArgs Event(PickedFile file) => new([file]);

    /// <summary>The change event for a file too large for any input.</summary>
    public static InputFileChangeEventArgs TooLarge(string name) => Event(new PickedFile(name, [], "image/png", long.MaxValue));
}
