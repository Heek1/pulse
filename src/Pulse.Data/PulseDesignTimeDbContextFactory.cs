using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Pulse.Data;

/// <summary>
/// Used only by <c>dotnet ef migrations add</c>, which never connects; the
/// connection string is a placeholder with no credentials.
/// </summary>
internal sealed class PulseDesignTimeDbContextFactory : IDesignTimeDbContextFactory<PulseDbContext>
{
    public PulseDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PulseDbContext>();
        PulseDbContextOptions.Configure(options, "Host=localhost;Database=pulse_design_time");
        return new PulseDbContext(options.Options);
    }
}
