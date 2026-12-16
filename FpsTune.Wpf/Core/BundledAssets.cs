using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

internal sealed class AssetIntegrityException() : IOException(Str.T("Str.AssetUntrusted"));

internal static class BundledAssets
{
    private const string Pin = "e8e34cb01e39cf80ed9016bb53d960a0f4ebf1c411aa2735a54bd1b742b939b3";
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Hashes = new(() =>
        ParseManifest(ReadEmbedded("FpsTune.AssetManifest")));
    private static AssetIntegrityException Rejected() => new();

    internal static IReadOnlyDictionary<string, string> ParseManifest(byte[] bytes)
    {
        Check(bytes, Pin);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(bytes) ?? throw Rejected();
    }

    private static void Check(byte[] data, string expected)
    {
        if (!Convert.ToHexString(SHA256.HashData(data)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw Rejected();
    }

    internal static string Digest(string name) =>
        Hashes.Value.TryGetValue(name, out var value) ? value : throw Rejected();

    private static byte[] ReadEmbedded(string resource)
    {
        using var source = typeof(BundledAssets).Assembly.GetManifestResourceStream(resource) ?? throw Rejected();
        using var data = new MemoryStream();
        source.CopyTo(data);
        return data.ToArray();
    }

    internal static byte[] ReadCatalog(string name)
    {
        var data = ReadEmbedded(name switch
        {
            "catalog.json" => "FpsTune.Wpf.Catalog.catalog.json",
            "games.json" => "FpsTune.GameCatalog.json",
            _ => throw Rejected()
        });
        Check(data, Digest(name));
        return data;
    }

    // All readers use verified embedded bytes. A damaged loose copy must not block recovery.
    internal static void CheckWritableCatalog() => CheckLooseCatalog(AppContext.BaseDirectory);

    internal static void CheckLooseCatalog(string directory)
    {
        var path = Path.Combine(directory, "catalog.json");
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw Rejected();
        using var stream = File.OpenRead(path);
        if (stream.Length > 2_000_000 ||
            !Convert.ToHexString(SHA256.HashData(stream)).Equals(Digest("catalog.json"), StringComparison.OrdinalIgnoreCase))
            throw Rejected();
    }
}
