namespace TrainerApp.Models;

public enum SportType
{
    Run,
    Ride
}

public class Activity
{
    public int Id { get; set; }
    public long StravaActivityId { get; set; }
    public int UserId { get; set; }
    public SportType SportType { get; set; }
    public string Name { get; set; } = string.Empty;
    public double DistanceMeters { get; set; }
    public int ElapsedTimeSeconds { get; set; }
    public int MovingTimeSeconds { get; set; }
    public double? AverageSpeed { get; set; } // m/s
    public double? MaxSpeed { get; set; }
    public double? AverageHeartRate { get; set; }
    public double? MaxHeartRate { get; set; }
    public double? TotalElevationGain { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public AppUser User { get; set; } = null!;

    // Computed helpers
    public double DistanceKm => DistanceMeters / 1000.0;
    public TimeSpan MovingTime => TimeSpan.FromSeconds(MovingTimeSeconds);
    public string PacePerKm
    {
        get
        {
            if (DistanceKm <= 0) return "--";
            var secsPerKm = MovingTimeSeconds / DistanceKm;
            var mins = (int)(secsPerKm / 60);
            var secs = (int)(secsPerKm % 60);
            return $"{mins}:{secs:D2}";
        }
    }
    public double SpeedKmh => DistanceKm / (MovingTimeSeconds / 3600.0);
}
