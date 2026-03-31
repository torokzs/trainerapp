namespace TrainerApp.Models;

public enum TrainingMethodology
{
    Polarized,
    Pyramidal,
    Threshold,
    HighVolume,
    BlockPeriodization
}

public static class TrainingMethodologyInfo
{
    public static string GetDisplayName(TrainingMethodology m) => m switch
    {
        TrainingMethodology.Polarized => "🔵 Polarized (80/20)",
        TrainingMethodology.Pyramidal => "🟢 Pyramidal",
        TrainingMethodology.Threshold => "🟡 Threshold / Sweet Spot",
        TrainingMethodology.HighVolume => "🔴 High Volume (Lydiard)",
        TrainingMethodology.BlockPeriodization => "🟣 Block Periodization",
        _ => m.ToString()
    };

    public static string GetOneLiner(TrainingMethodology m) => m switch
    {
        TrainingMethodology.Polarized =>
            "~80% easy, ~20% hard — skip the middle. Proven most effective for well-trained athletes in both running and cycling.",
        TrainingMethodology.Pyramidal =>
            "Mostly easy, moderate threshold work, less high-intensity. The tried-and-true traditional approach for all endurance sports.",
        TrainingMethodology.Threshold =>
            "Maximize time near lactate threshold. Time-efficient but less optimal for advanced athletes — best for time-crunched beginners.",
        TrainingMethodology.HighVolume =>
            "Build a massive aerobic engine through high mileage at easy pace, then sharpen for race day.",
        TrainingMethodology.BlockPeriodization =>
            "Focus on one quality (endurance, threshold, speed) per 2–4 week block. Best for experienced athletes who plateau.",
        _ => ""
    };

    public static string GetResearchCitation(TrainingMethodology m) => m switch
    {
        TrainingMethodology.Polarized =>
            "Seiler, 2010 — Scandinavian Journal of Medicine & Science in Sports; Stöggl & Sperlich, 2015",
        TrainingMethodology.Pyramidal =>
            "Stöggl & Sperlich, 2014 — Frontiers in Physiology; Kenneally et al., 2018",
        TrainingMethodology.Threshold =>
            "Coggan (cycling power zones) / Daniels (VDOT running zones); less supported by meta-analyses for advanced athletes",
        TrainingMethodology.HighVolume =>
            "Arthur Lydiard — foundational endurance methodology; Billat et al., 2001",
        TrainingMethodology.BlockPeriodization =>
            "Issurin, 2010 — Sports Medicine; García-Pallarés et al., 2010",
        _ => ""
    };

    public static string GetResearchUrl(TrainingMethodology m) => m switch
    {
        TrainingMethodology.Polarized =>
            "https://link.springer.com/article/10.1007/s40279-024-02149-3",
        TrainingMethodology.Pyramidal =>
            "https://www.trainingpeaks.com/coach-blog/polarized-pyramidal-training-which-is-better/",
        TrainingMethodology.Threshold =>
            "https://www.researchgate.net/publication/232222097_Daniels%27_Running_Formula",
        TrainingMethodology.HighVolume =>
            "https://en.wikipedia.org/wiki/Arthur_Lydiard",
        TrainingMethodology.BlockPeriodization =>
            "https://link.springer.com/article/10.2165/11539740-000000000-00000",
        _ => ""
    };

    public static string GetBestFor(TrainingMethodology m) => m switch
    {
        TrainingMethodology.Polarized =>
            "Intermediate to advanced runners and cyclists. All distances. Strong evidence across both sports.",
        TrainingMethodology.Pyramidal =>
            "All levels. Safe volume building for longer events. Works equally well for running and cycling.",
        TrainingMethodology.Threshold =>
            "Time-crunched athletes or beginners. Shorter races (5K–10K, <80 km rides). Less effective for elites.",
        TrainingMethodology.HighVolume =>
            "Marathon, ultra-distance, or century rides. Requires time commitment. Lower impact in cycling.",
        TrainingMethodology.BlockPeriodization =>
            "Experienced athletes who plateau. Can combine running and cycling blocks effectively.",
        _ => ""
    };

    public static string GetSportNotes(TrainingMethodology m) => m switch
    {
        TrainingMethodology.Polarized =>
            "Works identically for running and cycling. Cyclists can tolerate higher total volume due to lower impact.",
        TrainingMethodology.Pyramidal =>
            "Same approach for both sports. Runners should be more cautious with volume increases (~10%/week max).",
        TrainingMethodology.Threshold =>
            "Effective for both but cyclists can sustain more threshold sessions per week. Runners need more recovery between tempo efforts.",
        TrainingMethodology.HighVolume =>
            "Runners must manage injury risk at high mileage. Cyclists can handle larger volumes safely. Mixed athletes can shift volume to cycling to reduce impact.",
        TrainingMethodology.BlockPeriodization =>
            "Ideal for mixed training — dedicate blocks to running focus vs cycling focus while maintaining the other sport at lower volume.",
        _ => ""
    };

    public static string GetPromptDescription(TrainingMethodology m) => m switch
    {
        TrainingMethodology.Polarized =>
            "Polarized (80/20) training: approximately 80% of sessions at low intensity (easy/recovery pace, Zone 1-2), " +
            "approximately 20% at high intensity (intervals, VO2max, Zone 4-5). Minimize moderate-intensity (Zone 3/tempo) work. " +
            "Based on Stephen Seiler's research and meta-analyses showing this distribution optimizes endurance adaptation. " +
            "For cycling: higher total volume is acceptable. For running: respect musculoskeletal limits.",

        TrainingMethodology.Pyramidal =>
            "Pyramidal training distribution: majority of sessions at low intensity, a moderate amount of threshold/tempo work, " +
            "and less high-intensity interval work. More moderate-intensity work than polarized. " +
            "Based on Stöggl & Sperlich (2014). Traditional and effective for all levels. " +
            "For cycling: include sweet-spot work. For running: progressive long runs are key.",

        TrainingMethodology.Threshold =>
            "Threshold/Sweet Spot training: emphasize sessions at or near lactate threshold (tempo runs, sweet spot cycling). " +
            "Most time-efficient approach but meta-analyses show it's less effective for advanced athletes. " +
            "Use Coggan power zones for cycling and Daniels VDOT paces for running. " +
            "Include 3-4 threshold sessions per week across sports with adequate recovery.",

        TrainingMethodology.HighVolume =>
            "Lydiard-style high-volume training: build a massive aerobic base through high weekly mileage at easy pace, " +
            "then transition to hill resistance, anaerobic intervals, and race-specific sharpening. " +
            "Long runs/rides are the cornerstone. For mixed training: use cycling volume to supplement running base with lower injury risk.",

        TrainingMethodology.BlockPeriodization =>
            "Block periodization (Issurin, 2010): organize training into concentrated 2-4 week mesocycle blocks, " +
            "each focusing on one primary quality — accumulation (volume/endurance), transmutation (intensity/threshold), " +
            "or realization (race-specific speed/taper). For mixed running/cycling: alternate sport-focus blocks while maintaining the other at low volume.",

        _ => ""
    };
}

