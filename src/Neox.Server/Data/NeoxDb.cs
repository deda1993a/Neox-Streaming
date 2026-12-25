using Microsoft.EntityFrameworkCore;

namespace Neox.Server.Data;

public class NeoxDb(DbContextOptions<NeoxDb> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Series> Series => Set<Series>();
    public DbSet<Media> Media => Set<Media>();
    public DbSet<Slot> Slots => Set<Slot>();
    public DbSet<Airing> Airings => Set<Airing>();
    public DbSet<DownloadLog> Downloads => Set<DownloadLog>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<Login> Logins => Set<Login>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>().HasIndex(u => u.Name).IsUnique();
        model.Entity<User>().HasIndex(u => u.StreamKey).IsUnique();
        model.Entity<Login>().HasOne(l => l.User).WithMany().OnDelete(DeleteBehavior.Cascade);
        model.Entity<Series>().HasIndex(s => s.Name).IsUnique();
        model.Entity<Media>(media =>
        {
            media.HasIndex(m => m.Key).IsUnique();
            media.HasOne(m => m.Series).WithMany(s => s.Episodes).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Slot>(slot =>
        {
            slot.HasOne(s => s.Series).WithMany().OnDelete(DeleteBehavior.Cascade);
            slot.HasOne(s => s.Media).WithMany().OnDelete(DeleteBehavior.Cascade);
            slot.HasOne(s => s.StartMedia).WithMany().OnDelete(DeleteBehavior.SetNull);
            slot.HasOne(s => s.RepeatOf).WithMany().OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<Airing>(airing =>
        {
            airing.HasIndex(a => a.Start);
            airing.HasOne(a => a.Slot).WithMany().OnDelete(DeleteBehavior.SetNull);
            airing.HasOne(a => a.Media).WithMany().OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<DownloadLog>().HasIndex(d => d.At);
    }
}
