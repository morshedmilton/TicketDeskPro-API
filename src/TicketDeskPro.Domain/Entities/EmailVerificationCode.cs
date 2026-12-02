namespace TicketDeskPro.Domain.Entities;

/// <summary>
/// One-time email verification code (registration activation or password reset).
/// Only the SHA-256 hash is persisted — the plaintext 6-digit code is never stored
/// and cannot be retrieved from the database.
/// </summary>
public class EmailVerificationCode : BaseEntity
{
    public Guid UserId { get; set; }
    public string CodeHash { get; set; } = null!;
    public DateTime ExpiresAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? VerifiedAt { get; set; }

    /// <summary>When the code was last sent — enforces the 1/minute resend limit.</summary>
    public DateTime LastSentAt { get; set; } = DateTime.UtcNow;

    public User? User { get; set; }
}
