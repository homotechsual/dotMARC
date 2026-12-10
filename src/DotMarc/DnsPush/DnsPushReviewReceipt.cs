using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace DotMarc.DnsPush;

public sealed record DnsPushReviewReceipt(int DomainId, string Target, string Provider, string Owner, string Fingerprint, DateTimeOffset ExpiresUtc,
    bool PreserveDmarcDestinations = false, string? IntentSnapshot = null);

public sealed class DnsPushReviewReceiptProtector(IDataProtectionProvider dataProtection)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector("DotMarc.DnsPush.Review.v1");

    public string Protect(int domainId, string target, string provider, string owner, DnsChangePlan plan, DateTimeOffset now,
        bool preserveDmarcDestinations = false, string? intentSnapshot = null) =>
        _protector.Protect(JsonSerializer.Serialize(new DnsPushReviewReceipt(domainId, target, provider, owner,
            DnsPlanFingerprint.Of(plan.Changes), now.AddMinutes(15), preserveDmarcDestinations, intentSnapshot)));

    public DnsPushReviewReceipt? Unprotect(string? token, int domainId, string target, string provider, string? owner, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token) || owner is null) return null;
        try
        {
            var receipt = JsonSerializer.Deserialize<DnsPushReviewReceipt>(_protector.Unprotect(token));
            return receipt is not null && receipt.ExpiresUtc > now && receipt.DomainId == domainId
                && receipt.Target == target && string.Equals(receipt.Provider, provider, StringComparison.OrdinalIgnoreCase)
                && receipt.Owner == owner ? receipt : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
