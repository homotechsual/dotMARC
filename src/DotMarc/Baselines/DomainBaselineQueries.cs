using DotMarc.Data;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Baselines;

public static class DomainBaselineQueries
{
    public static IQueryable<Domain> WithBaselineExpectations(this IQueryable<Domain> domains) =>
        domains.Include(domain => domain.DomainBaseline)
            .Include(domain => domain.Groups).ThenInclude(group => group.DomainBaseline);
}
