namespace TrainerApp.Models;

public enum TrainingMethodology
{
    Polarized, Pyramidal, Threshold, HighVolume, BlockPeriodization, EasyFoundation
}

public static class TrainingMethodologyInfo
{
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
