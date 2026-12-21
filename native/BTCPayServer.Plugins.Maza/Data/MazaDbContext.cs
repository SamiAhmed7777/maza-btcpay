using BTCPayServer.Abstractions.Contracts;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.Maza.Data;

[PluginDatabase("Maza_Migrations")]
public class MazaDbContext(DbContextOptions<MazaDbContext> options) : BasePluginDbContext<MazaDbContext>(options)
{
    public MazaDbContext() : this(new DbContextOptions<MazaDbContext>())
    {
    }

    public DbSet<MazaAddress> Addresses { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema("MazaPlugin");
        modelBuilder.Entity<MazaAddress>(b =>
        {
            b.ToTable("Addresses");
            b.HasKey(x => x.Id);
            b.Property(x => x.Address).HasMaxLength(64).IsRequired();
            b.Property(x => x.InvoiceId).HasMaxLength(100);
            b.Property(x => x.StoreId).HasMaxLength(100);
            b.HasIndex(x => x.Address).IsUnique();
            b.HasIndex(x => x.InvoiceId).IsUnique();
            b.HasIndex(x => x.StoreId);
        });
    }
}

public class MazaAddress
{
    public long Id { get; set; }
    public string? StoreId { get; set; }
    public string Address { get; set; } = string.Empty;
    public string? InvoiceId { get; set; }
    public DateTimeOffset? ReservedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
