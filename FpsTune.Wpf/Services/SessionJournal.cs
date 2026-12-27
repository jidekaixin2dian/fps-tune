using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

// These checks detect incomplete or corrupted local state. Process/display identity and
// live readback still decide whether an individual operation is safe to undo.
internal static class SessionJournal
{
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    internal static string Digest<T>(T journal) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(journal)));

    internal static T? Read<T>(string path, int limit) where T : class
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > limit) throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
            return JsonSerializer.Deserialize<T>(stream, Options) ??
                throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void Write<T>(string path, T journal, int limit)
    {
        var json = JsonSerializer.Serialize(journal);
        if (Encoding.UTF8.GetByteCount(json) > limit) throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        AtomicFile.WriteAllTextDurable(path, json, new UTF8Encoding(false));
    }
}
