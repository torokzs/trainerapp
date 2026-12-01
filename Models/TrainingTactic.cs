namespace TrainerApp.Models;

public enum TrainingMethodology
{
    Polarized, Pyramidal, Threshold, HighVolume, BlockPeriodization, EasyFoundation
}

public static class TrainingMethodologyInfo
{
    public static int RequiredRegularWeeks(TrainingMethodology method) => method switch
    {
        TrainingMethodology.EasyFoundation => 1,
        TrainingMethodology.Pyramidal => 8,
        TrainingMethodology.Threshold or TrainingMethodology.HighVolume => 16,
        TrainingMethodology.Polarized => 24,
        TrainingMethodology.BlockPeriodization => 32,
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };

    public static string GetDisplayName(TrainingMethodology method, bool hu = false) => method switch
    {
        TrainingMethodology.EasyFoundation => hu ? "Könnyű alapozás" : "Easy endurance base",
        TrainingMethodology.Pyramidal => hu ? "Piramidális felkészülés" : "Pyramidal training",
        TrainingMethodology.Polarized => hu ? "Polarizált felkészülés" : "Polarized training",
        TrainingMethodology.Threshold => hu ? "Küszöbközpontú edzés" : "Threshold training",
        TrainingMethodology.HighVolume => hu ? "Nagy edzésmennyiség" : "High-volume training",
        TrainingMethodology.BlockPeriodization => hu ? "Blokkos felkészülés" : "Block periodization",
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };
}
