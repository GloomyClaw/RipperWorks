using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using RipperWorks.Core;

namespace RipperWorks.App.Services;

internal static class LanguagePackageParser
{
    internal const int MaximumBytes = 512 * 1024;
    internal const int MaximumStrings = 2048;
    internal const int MaximumStringLength = 4096;
    internal const int CurrentFormatVersion = 1;
    internal const int CurrentKeySchema = 1;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static LanguagePackage Parse(ReadOnlyMemory<byte> data, Version? applicationVersion,
        IReadOnlyDictionary<string, string> english)
    {
        if (data.Length > MaximumBytes)
            throw new LanguagePackageException(LanguagePackageIssue.Limits);
        if (data.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            data = data[3..];

        try
        {
            _ = StrictUtf8.GetCharCount(data.Span);
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 4 });
            var root = ReadObject(json.RootElement, 9);
            if (root.Keys.Any(key => key is not ("packageFormatVersion" or "keySchemaVersion" or
                "languageId" or "nativeName" or "displayName" or "packageVersion" or "author" or
                "compatibility" or "strings")))
                throw new LanguagePackageException(LanguagePackageIssue.InvalidMetadata);
            if (Integer(root, "packageFormatVersion") != CurrentFormatVersion)
                throw new LanguagePackageException(LanguagePackageIssue.UnsupportedFormat);
            if (Integer(root, "keySchemaVersion") != CurrentKeySchema)
                throw new LanguagePackageException(LanguagePackageIssue.Incompatible);

            var id = SupportedLanguages.Normalize(Text(root, "languageId", 12))
                ?? throw new LanguagePackageException(LanguagePackageIssue.InvalidMetadata);
            if (SupportedLanguages.IsBuiltIn(id))
                throw new LanguagePackageException(LanguagePackageIssue.BuiltIn);
            var compatibility = ReadCompatibility(root.GetValueOrDefault("compatibility"));
            if (!compatibility.Accepts(applicationVersion))
                throw new LanguagePackageException(LanguagePackageIssue.Incompatible);
            var translations = ReadObject(root.GetValueOrDefault("strings"), MaximumStrings);
            var usable = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, jsonValue) in translations)
            {
                if (!english.TryGetValue(key, out var source) || jsonValue.ValueKind != JsonValueKind.String)
                    continue;
                var translated = jsonValue.GetString()!;
                if (translated.Length <= MaximumStringLength && IsDisplayText(translated, multiline: true) &&
                    TryGetParameters(source, out var expected) &&
                    TryGetParameters(translated, out var actual) && expected == actual)
                    usable.Add(key, translated);
            }

            return new LanguagePackage(id, Text(root, "nativeName", 80), Text(root, "displayName", 80),
                ReadVersion(root, "packageVersion"), Text(root, "author", 120),
                usable.ToFrozenDictionary(StringComparer.Ordinal), translations.Count - usable.Count)
                { Compatibility = compatibility };
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            throw new LanguagePackageException(LanguagePackageIssue.InvalidJson);
        }
    }

    internal static Dictionary<string, JsonElement> ReadObject(JsonElement value, int limit)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new LanguagePackageException(LanguagePackageIssue.InvalidMetadata);
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!properties.TryAdd(property.Name, property.Value))
                throw new LanguagePackageException(LanguagePackageIssue.DuplicateKey);
            if (properties.Count > limit)
                throw new LanguagePackageException(LanguagePackageIssue.Limits);
        }
        return properties;
    }

    internal static LanguagePackageCompatibility ReadCompatibility(JsonElement value)
    {
        var compatibility = ReadObject(value, 2);
        if (compatibility.Keys.Any(key => key is not ("minimumAppVersion" or "maximumAppVersionExclusive")))
            throw new LanguagePackageException(LanguagePackageIssue.InvalidMetadata);
        var minimum = ReadVersion(compatibility, "minimumAppVersion");
        var maximum = compatibility.ContainsKey("maximumAppVersionExclusive")
            ? ReadVersion(compatibility, "maximumAppVersionExclusive") : null;
        if (maximum is not null && maximum <= minimum)
            throw new LanguagePackageException(LanguagePackageIssue.Incompatible);
        return new(minimum, maximum);
    }

    internal static int Integer(Dictionary<string, JsonElement> fields, string key)
    {
        if (fields.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var number))
            return number;
        throw new LanguagePackageException(LanguagePackageIssue.InvalidMetadata);
    }

    internal static Version ReadVersion(Dictionary<string, JsonElement> fields, string key)
    {
        var value = Text(fields, key, 32);
        if (!Version.TryParse(value, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != value)
            throw new LanguagePackageException(LanguagePackageIssue.InvalidMetadata);
        return version;
    }

    internal static string Text(Dictionary<string, JsonElement> fields, string key, int limit)
    {
        if (fields.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { } text && text.Length <= limit && IsDisplayText(text, multiline: false))
            return text;
        throw new LanguagePackageException(LanguagePackageIssue.InvalidMetadata);
    }

    private static bool IsDisplayText(string value, bool multiline) =>
        !string.IsNullOrWhiteSpace(value) && value.All(ch =>
            (!char.IsControl(ch) || (multiline && ch is '\t' or '\r' or '\n')) &&
            ch is not (>= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'));

    // Schema 1 uses plain numbered placeholders only (no alignment or format specifiers).
    // Parse the composite syntax first, then compare the exact set of referenced arguments.
    private static bool TryGetParameters(string text, out uint parameters)
    {
        parameters = 0;
        try { _ = CompositeFormat.Parse(text); }
        catch (FormatException) { return false; }
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '{')
                continue;
            if (text[index + 1] == '{')
            {
                index++;
                continue;
            }
            var end = text.IndexOf('}', index + 1);
            if (end < 0 || !uint.TryParse(text.AsSpan(index + 1, end - index - 1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var parameter) || parameter >= 32)
                return false;
            parameters |= 1u << (int)parameter;
            index = end;
        }
        return true;
    }
}
