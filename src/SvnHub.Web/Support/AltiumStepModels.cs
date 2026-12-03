using System.Globalization;
using OriginalCircuit.Altium;
using OriginalCircuit.Altium.Serialization.Readers;

namespace SvnHub.Web.Support;

public static class AltiumStepModels
{
    public static MultipartFormDataContent Build(byte[] board, IReadOnlySet<int>? indices, CancellationToken ct)
    {
        using var input = new MemoryStream(board, writable: false);
        var reader = new PcbDocReader(new AltiumReaderOptions
        {
            MaxInflatedPayloadBytes = 64 * 1024 * 1024,
            MaxInflatedTotalBytes = 192 * 1024 * 1024
        });
        var parts = new MultipartFormDataContent();
        foreach (var group in reader.ReadCompressedStepModels(input, indices, ct).GroupBy(model => model.Hash))
        {
            // One binary part per distinct STEP, including all placements that share it.
            var indicesField = string.Join(",", group.Select(m => m.Index.ToString(CultureInfo.InvariantCulture)));
            parts.Add(new ByteArrayContent(group.First().Compressed), indicesField, "model.step.zlib");
        }
        return parts;
    }
}
