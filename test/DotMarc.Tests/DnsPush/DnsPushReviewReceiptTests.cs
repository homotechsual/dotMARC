using DotMarc.DnsPush;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace DotMarc.Tests.DnsPush;

public sealed class DnsPushReviewReceiptTests
{
    [Fact]
    public void ReceiptBindsPlanAndScopeAndExpires()
    {
        var protector = new DnsPushReviewReceiptProtector(new EphemeralDataProtectionProvider());
        var now = DateTimeOffset.UtcNow;
        var plan = DnsChangePlan.Of(new DnsRecordChange(DnsRecordChangeKind.Create, "TXT", "_dmarc.example.com", "v=DMARC1; p=reject", null, "example.com"));
        var token = protector.Protect(42, "dmarc", "cloudflare", "alice", plan, now);

        var receipt = protector.Unprotect(token, 42, "dmarc", "CLOUDFLARE", "alice", now);
        Assert.Equal(DnsPlanFingerprint.Of(plan.Changes), receipt!.Fingerprint);
        Assert.Null(protector.Unprotect(token, 43, "dmarc", "cloudflare", "alice", now));
        Assert.Null(protector.Unprotect(token, 42, "dkim", "cloudflare", "alice", now));
        Assert.Null(protector.Unprotect(token, 42, "dmarc", "azure-dns", "alice", now));
        Assert.Null(protector.Unprotect(token, 42, "dmarc", "cloudflare", "bob", now));
        Assert.Null(protector.Unprotect(token + "tampered", 42, "dmarc", "cloudflare", "alice", now));
        Assert.Null(protector.Unprotect(token, 42, "dmarc", "cloudflare", "alice", now.AddMinutes(15)));
    }
}
