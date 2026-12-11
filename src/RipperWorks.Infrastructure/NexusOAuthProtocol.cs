using System.Security.Cryptography;
using System.Text;

namespace RipperWorks.Infrastructure;

internal static class NexusOAuthProtocol
{
    internal const string ClientId = "ripperworks";
    internal const string Redirect = "ripperworks://oauth/callback";
    internal const string Scope = "openid profile";
    internal const int MaxCallbackLength = 4096;
    internal static readonly TimeSpan AttemptLifetime = TimeSpan.FromMinutes(10);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string NewProof() => Base64Url(RandomNumberGenerator.GetBytes(32));

    internal static string Challenge(string verifier) =>
        Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64Url(byte[] bytes)
    {
        try { return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static Uri Authorize(string state, string verifier)
    {
        var fields = new (string Name, string Value)[]
        {
            ("response_type", "code"), ("client_id", ClientId), ("redirect_uri", Redirect),
            ("scope", Scope), ("state", state), ("code_challenge_method", "S256"),
            ("code_challenge", Challenge(verifier))
        };
        return new UriBuilder("https://users.nexusmods.com/oauth/authorize")
        {
            Query = string.Join('&', fields.Select(f => $"{f.Name}={Uri.EscapeDataString(f.Value)}"))
        }.Uri;
    }

    internal static bool TryParseCallback(string raw, out NexusOAuthCallback? callback)
    {
        callback = null;
        if (raw.Length > MaxCallbackLength || !raw.StartsWith(Redirect + "?", StringComparison.Ordinal) ||
            raw.Any(c => c is <= ' ' or >= '\u007f' or '#' or '"' or '\\'))
            return false;

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in raw[(Redirect.Length + 1)..].Split('&'))
        {
            var index = part.IndexOf('=');
            if (index <= 0)
                return false;
            var name = part[..index];
            if (name is not ("state" or "code" or "error" or "error_description") ||
                !TryDecode(part.AsSpan(index + 1), out var value) || !fields.TryAdd(name, value))
                return false;
        }
        if (!fields.TryGetValue("state", out var state) || state.Length != 43 ||
            state.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return false;
        var hasCode = fields.TryGetValue("code", out var code);
        var hasError = fields.ContainsKey("error");
        if (hasCode == hasError ||
            (hasCode && (code!.Any(c => c is <= ' ' or >= '\u007f') || fields.ContainsKey("error_description"))))
            return false;
        callback = new NexusOAuthCallback(state, code);
        return true;
    }

    internal static bool SameState(string expected, string presented)
    {
        if (expected.Length != 43 || presented.Length != 43)
            return false;
        Span<byte> left = stackalloc byte[43];
        Span<byte> right = stackalloc byte[43];
        Encoding.ASCII.GetBytes(expected.AsSpan(), left);
        Encoding.ASCII.GetBytes(presented.AsSpan(), right);
        var equal = CryptographicOperations.FixedTimeEquals(left, right);
        CryptographicOperations.ZeroMemory(left);
        CryptographicOperations.ZeroMemory(right);
        return equal;
    }

    private static bool TryDecode(ReadOnlySpan<char> text, out string value)
    {
        value = string.Empty;
        if (text.IsEmpty)
            return false;
        Span<byte> bytes = stackalloc byte[text.Length];
        try
        {
            var length = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '%')
                    bytes[length++] = text[i] == '+' ? (byte)' ' : (byte)text[i];
                else
                {
                    if (i + 2 >= text.Length || !Uri.IsHexDigit(text[i + 1]) || !Uri.IsHexDigit(text[i + 2]))
                        return false;
                    bytes[length++] = (byte)((Uri.FromHex(text[i + 1]) << 4) | Uri.FromHex(text[i + 2]));
                    i += 2;
                }
            }
            value = StrictUtf8.GetString(bytes[..length]);
            return value.Length > 0 && !value.Any(char.IsControl);
        }
        catch (DecoderFallbackException) { return false; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

internal sealed class NexusOAuthCallback(string state, string? code)
{
    internal string State { get; } = state;
    internal string? Code { get; } = code;
}
