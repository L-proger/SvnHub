using System.Buffers;

namespace SvnHub.Infrastructure.System.Native;

internal sealed partial class SvnRepository
{
    public async Task CopyFileToAsync(string path, Stream destination)
    {
        using var scratch = new SvnPool(Pool);
        var stream = OpenFileStream(path, scratch);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int count;
            while ((count = ReadChunk(stream, buffer)) > 0)
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellation);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            CloseFileStream(stream);
        }
    }
}
