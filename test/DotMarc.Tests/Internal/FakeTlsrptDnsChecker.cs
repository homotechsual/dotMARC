using DotMarc.Data;
using DotMarc.Dns;

namespace DotMarc.Tests.Internal;

internal sealed class FakeTlsrptDnsChecker : ITlsrptDnsChecker
{
    public TlsrptCheckResult Result { get; set; } = new(TlsrptCheckStatus.Ok, null);
    public bool ShouldThrow { get; set; }
    public List<string> CheckedDomains { get; } = [];

    public Task<TlsrptCheckResult> CheckAsync(string domainName, string mailboxAddress, CancellationToken cancellationToken)
    {
        CheckedDomains.Add(domainName);
        if (ShouldThrow) throw new HttpRequestException("Simulated TLS reporting lookup failure.");
        return Task.FromResult(Result);
    }
}