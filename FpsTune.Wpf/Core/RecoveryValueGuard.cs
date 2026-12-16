using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

internal sealed class SensitiveBackupException() : IOException(Str.T("Str.RecoverySensitiveValue"));

internal static class RecoveryValueGuard
{
    private const string Field = @"(?:pass(?:word|wd|phrase)|pwd|(?:access|refresh|auth|id|session|api)?[-_ ]?token|api[-_ ]?key|(?:client[-_ ]?)?secret|private[-_ ]?key|authorization|(?:set[-_ ]?)?cookie|session(?:[-_ ]?id)?)";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Key = new(@"^\s*" + Field + @"\s*$", Options);
    private static readonly Regex Embedded = new(
        @"(?:^|[^a-z0-9])" + Field + @"[""']?\s*[:=]|(?:^|\s)(?:--?|/)" + Field + @"\s+\S|(?:^|\W)(?:Bearer|Basic)\s+[a-z0-9_+./-]{4,}|-----BEGIN [A-Z ]*PRIVATE KEY-----|eyJ[a-z0-9_-]{6,}\.[a-z0-9_-]{6,}\.[a-z0-9_-]{6,}", Options);

    internal static bool ContainsCredential(string? text)
        => !string.IsNullOrEmpty(text) && Embedded.IsMatch(text);

    internal static string Check(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        Check(doc.RootElement);
        return json;
    }

    internal static void Check(JsonElement value, bool resolutionReceipt = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var field in value.EnumerateObject())
                {
                    // The display trial's top-level nonce is a local transaction ID.
                    if (resolutionReceipt && field.Name == "Token" && field.Value.ValueKind == JsonValueKind.String &&
                        Guid.TryParseExact(field.Value.GetString(), "N", out _)) continue;
                    if (Key.IsMatch(field.Name) || ContainsCredential(field.Name) ||
                        (field.Name.Equals("Name", StringComparison.OrdinalIgnoreCase) ||
                         field.Name.Equals("SecondaryName", StringComparison.OrdinalIgnoreCase)) &&
                        field.Value.ValueKind == JsonValueKind.String && Key.IsMatch(field.Value.GetString()!))
                        throw new SensitiveBackupException();
                    Check(field.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) Check(item);
                break;
            case JsonValueKind.String:
                if (ContainsCredential(value.GetString())) throw new SensitiveBackupException();
                break;
        }
    }
}
