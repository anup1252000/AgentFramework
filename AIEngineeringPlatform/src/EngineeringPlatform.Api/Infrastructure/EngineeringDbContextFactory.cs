using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class EngineeringDbContextFactory : IDesignTimeDbContextFactory<EngineeringDbContext>
{
    public EngineeringDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__PostgreSQL")
            ?? throw new InvalidOperationException(
                "Set ConnectionStrings__PostgreSQL before running Entity Framework design-time commands.");
        var options = new DbContextOptionsBuilder<EngineeringDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new EngineeringDbContext(options);
    }
}
