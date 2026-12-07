using Microsoft.Extensions.Caching.Memory;
using OriginalCircuit.Altium;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Serialization.Readers;
using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.Web.Support;

/// <summary>Shares the read-only PCB geometry of an authorized, resolved SVN revision between views.</summary>
public sealed class AltiumBoardCache(ISvnLookClient svn, IHostApplicationLifetime host) : IDisposable
{
    private const long Capacity = 128L * 1024 * 1024;
    private readonly MemoryCache _boards = new(new MemoryCacheOptions { SizeLimit = Capacity });
    private readonly Dictionary<Key, Load> _pending = [];
    private readonly SemaphoreSlim _readers = new(2);

    private readonly record struct Key(Guid Repository, string? SvnUuid, string Path, long Revision);
    private sealed class Load(CancellationToken stopping)
    {
        public readonly CancellationTokenSource Source = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        public Task<PcbDocument> Task = null!;
        public int Waiters;
    }

    // The caller checks access and file size before every lookup, including cache hits.
    public async Task<PcbDocument> GetAsync(Repository repository, string path, long revision,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = new Key(repository.Id, repository.SvnUuid, path, revision);
        Load load;
        lock (_pending)
        {
            if (_boards.TryGetValue(key, out PcbDocument? board) && board is not null) return board;
            if (!_pending.TryGetValue(key, out load!))
            {
                load = new Load(host.ApplicationStopping);
                _pending.Add(key, load);
                load.Task = ReadAsync(key, repository.LocalPath, load);
            }
            load.Waiters++;
        }
        try
        {
            return await load.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            lock (_pending)
            {
                if (--load.Waiters == 0 && _pending.TryGetValue(key, out var active) && active == load)
                {
                    _pending.Remove(key);
                    load.Source.Cancel();
                }
            }
        }
    }

    private async Task<PcbDocument> ReadAsync(Key key, string repositoryPath, Load load)
    {
        // Release the lookup lock before starting SVN or doing synchronous geometry work.
        await Task.Yield();
        var ct = load.Source.Token;
        try
        {
            await _readers.WaitAsync(ct);
            try
            {
                var bytes = await svn.CatBytesAsync(repositoryPath, key.Path, key.Revision, ct);
                long before = GC.GetAllocatedBytesForCurrentThread();
                var board = Read(bytes, ct);
                // Populate the document's lazy geometry before publishing it for concurrent readers.
                _ = board.GetBoardOutline();
                _ = board.LayerStack;
                _ = board.GetStackup();
                // Allocations in the synchronous parser conservatively include temporary data.
                // The source file and its embedded STEP payloads are not kept by this cache.
                var size = GC.GetAllocatedBytesForCurrentThread() - before;
                lock (_pending)
                {
                    ct.ThrowIfCancellationRequested();
                    if (size <= Capacity)
                        _boards.Set(key, board, new MemoryCacheEntryOptions()
                            .SetSize(size).SetSlidingExpiration(TimeSpan.FromMinutes(5)));
                }
                return board;
            }
            finally
            {
                _readers.Release();
            }
        }
        finally
        {
            lock (_pending)
            {
                if (_pending.TryGetValue(key, out var active) && active == load) _pending.Remove(key);
                load.Source.Dispose();
            }
        }
    }

    internal static PcbDocument Read(byte[] bytes, CancellationToken ct)
    {
        using var input = new MemoryStream(bytes, writable: false);
        return new PcbDocReader(new AltiumReaderOptions { ReadEmbeddedPayloads = false }).Read(input, ct);
    }

    public void Dispose() => _boards.Dispose();
}
