using DataLoader.Core.Notifications;

namespace DataLoader.Misc.Vaisala;

// =============================================================================
// Vaisala exception taxonomy. 🔒 Every message is fixed loader text plus, at most,
// a vendor body excerpt that went through VaisalaRedaction.Clean (configured secrets
// removed literally, then ErrorTextRedactor, then ≤ 300 chars). A 401/403 body is
// NEVER read into a message: Xweather echoes the token there (API doc §1). Headers
// are never quoted (design §7).
// =============================================================================

/// <summary>A request the vendor refused or never answered successfully (design §7). Not retried beyond Polly.</summary>
public class VaisalaRequestException : Exception
{
    public VaisalaRequestException(int? httpStatus, string message, Exception? inner = null) : base(message, inner) => HttpStatus = httpStatus;

    public int? HttpStatus { get; }
}

/// <summary>The response broke the documented shape (not JSON, a redirect, a missing envelope field).</summary>
public sealed class VaisalaContractException : VaisalaRequestException
{
    public VaisalaContractException(string message, int? httpStatus = 200) : base(httpStatus, message) { }
}

/// <summary>A response whose data failed a validation rule of design §5.2 (fails the unit, never retried).</summary>
public sealed class VaisalaDataException : Exception
{
    public VaisalaDataException(string message) : base(message) { }
}

/// <summary>A discovery rule of design §5.1 failed; it fails the whole run.</summary>
public sealed class VaisalaDiscoveryException : Exception
{
    public VaisalaDiscoveryException(string message) : base(message) { }
}

/// <summary>
/// The request that RECEIVED the 401/403 and tripped <see cref="VaisalaRunGuard"/>. Its message names the
/// status and host only; the response body is never read into it (Xweather echoes the token there).
/// </summary>
public sealed class VaisalaCredentialRejectedException : VaisalaRequestException
{
    public VaisalaCredentialRejectedException(int httpStatus, string message) : base(httpStatus, message) { }
}

/// <summary>Thrown for a request attempted AFTER <see cref="VaisalaRunGuard"/> has tripped: it is never sent.</summary>
public sealed class VaisalaRunHaltedException : Exception
{
    public VaisalaRunHaltedException(string reason) : base($"Run halted before this request: {reason}") { }
}

/// <summary>Redaction for any vendor text quoted into an exception or log (design §7).</summary>
public static class VaisalaRedaction
{
    public const int MaxExcerptLength = 300;

    /// <summary>Secrets shorter than this are not replaced literally (replacing a 1-3 char string would shred every message).</summary>
    internal const int MinLiteralSecretLength = 4;

    /// <summary>
    /// Removes every configured secret value FIRST (so truncation can never leave half a secret), then
    /// runs the platform <see cref="ErrorTextRedactor"/>, then bounds the length.
    /// </summary>
    public static string Clean(string? text, IEnumerable<string?> secrets, int maxLength = MaxExcerptLength)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var result = text;
        // Longest first: a key that contains the user name must go before the user name would split it.
        foreach (var secret in secrets.Where(s => !string.IsNullOrEmpty(s) && s!.Length >= MinLiteralSecretLength)
                                      .Distinct(StringComparer.Ordinal)
                                      .OrderByDescending(s => s!.Length))
            result = result.Replace(secret!, "***", StringComparison.Ordinal);
        return ErrorTextRedactor.Clean(result, maxLength);
    }
}
