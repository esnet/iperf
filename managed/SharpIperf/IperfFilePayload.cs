using System.Buffers;

namespace SharpIperf;

internal sealed class IperfFilePayload : IDisposable
{
    private readonly DirectoryInfo directory;

    private IperfFilePayload(DirectoryInfo directory)
    {
        this.directory = directory;
        Path = System.IO.Path.Combine(directory.FullName, "payload");
    }

    internal string Path { get; }

    internal static async Task<IperfFilePayload> CreateAsync(int length, CancellationToken token)
    {
        var payload = new IperfFilePayload(Directory.CreateTempSubdirectory("sharpiperf-"));
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Random.Shared.NextBytes(buffer.AsSpan(0, length));
            await using var file = new FileStream(payload.Path, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous);
            await file.WriteAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
            return payload;
        }
        catch
        {
            payload.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        File.Delete(Path);
        directory.Delete();
    }
}
