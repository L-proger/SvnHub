using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Components;

namespace SvnHub.Web.Support;

internal static class PageImportMap
{
    private static readonly ConditionalWeakTable<ResourceAssetCollection, ImportMapDefinition> Maps = new();

    public static ImportMapDefinition? For(HttpContext context)
    {
        var assets = context.GetEndpoint()?.Metadata.GetMetadata<ResourceAssetCollection>();
        return assets is null ? null : Maps.GetValue(assets, static collection =>
        {
            // Highlight.js loads its language scripts directly by URL.
            var included = collection.Where(asset =>
                !asset.Url.StartsWith("lib/highlightjs/", StringComparison.Ordinal));
            return ImportMapDefinition.FromResourceCollection(new ResourceAssetCollection(included.ToArray()));
        });
    }
}
