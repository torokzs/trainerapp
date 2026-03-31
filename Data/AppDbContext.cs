using Microsoft.EntityFrameworkCore;
using TrainerApp.Models;

namespace TrainerApp.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Activity> Activities => Set<Activity>();
    public DbSet<Goal> Goals => Set<Goal>();
    public DbSet<TrainingPlan> TrainingPlans => Set<TrainingPlan>();
    public DbSet<Workout> Workouts => Set<Workout>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppUser>(e =>
        {
            e.HasIndex(u => u.StravaAthleteId).IsUnique();
        });

        modelBuilder.Entity<Activity>(e =>
        {
            e.HasIndex(a => a.StravaActivityId).IsUnique();
            e.HasIndex(a => new { a.UserId, a.StartDate });
            e.HasOne(a => a.User).WithMany(u => u.Activities)
                .HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Goal>(e =>
        {
            e.HasIndex(g => new { g.UserId, g.IsActive });
            e.HasQueryFilter(g => !g.IsDeleted);
            e.HasOne(g => g.User).WithMany(u => u.Goals)
                .HasForeignKey(g => g.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TrainingPlan>(e =>
        {
            e.HasOne(p => p.User).WithMany(u => u.TrainingPlans)
                .HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(p => p.Goal).WithOne(g => g.TrainingPlan)
                .HasForeignKey<TrainingPlan>(p => p.GoalId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Workout>(e =>
        {
            e.HasIndex(w => new { w.TrainingPlanId, w.ScheduledDate });
            e.HasOne(w => w.TrainingPlan).WithMany(p => p.Workouts)
                .HasForeignKey(w => w.TrainingPlanId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
