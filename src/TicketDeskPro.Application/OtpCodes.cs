using System.Security.Cryptography;

namespace TicketDeskPro.Application;

/// <summary>
/// 6-digit one-time email verification codes. Only the SHA-256 hash is ever
/// persisted — the plaintext code is generated, sent by email, verified, then
/// discarded.
/// </summary>
public static class OtpCodes
{
    /// <summary>Code length. 6 digits keeps entry friction low while remaining
    /// unguessable over 10 minutes with a 5-attempt limit.</summary>
    public const int Length = 6;

    /// <summary>10-minute expiry.</summary>
    public const int ExpiryMinutes = 10;

    /// <summary>Resend cooldown in seconds.</summary>
    public const int ResendCooldownSeconds = 60;

    /// <summary>Maximum verification attempts per code before it becomes invalid.</summary>
    public const int MaxAttempts = 5;

    /// <summary>Generates a zero-padded 6-digit code.</summary>
    public static string Generate()
    {
        // Values 0..999999; rejection sampling keeps it unbiased.
        var value = RandomNumberGenerator.GetInt32(0, 1_000_000);
        return value.ToString("D6");
    }

    /// <summary>SHA-256 hash (lowercase hex) of the plaintext code.</summary>
    public static string Hash(string code) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code))).ToLowerInvariant();
}
