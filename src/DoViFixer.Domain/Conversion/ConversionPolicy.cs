using DoViFixer.Domain.Analysis;
using DoViFixer.Domain.Media;

namespace DoViFixer.Domain.Conversion;
public enum ConversionTarget
{
    Profile81,
    Hdr10
}

public sealed record ConversionDecision(bool Allowed, string Reason);
public static class ConversionPolicy
{
    public static ConversionDecision Evaluate(MediaAnalysis analysis, bool includeSimple, bool forceComplex)
    {
        if (analysis.Media.Profile != DolbyVisionProfile.Profile7 || !analysis.Media.VideoCodec.Contains("HEVC", StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "Only HEVC Dolby Vision Profile 7 MKV inputs are supported.");
        }

        return analysis.Verdict switch
        {
            AnalysisVerdict.Mel => new(true, analysis.Reason),
            AnalysisVerdict.SimpleFel when includeSimple => new(true, analysis.Reason),
            AnalysisVerdict.ComplexFel when forceComplex => new(true, "Explicit complex-FEL override: enhancement-layer picture data will be lost."),
            AnalysisVerdict.FelUnclassified when forceComplex && MediaClassifier.HasVerifiedTail(analysis.Evidence) && analysis.Evidence.Layer == EnhancementLayer.Fel => new(true, analysis.Reason),
            AnalysisVerdict.FelUnclassified => new(false, "Unclassified FEL with a verified metadata-free ending requires --force or explicit FEL approval; enhancement-layer picture data will be lost."),
            AnalysisVerdict.SimpleFel => new(false, "Simple FEL requires --include-simple."),
            AnalysisVerdict.ComplexFel => new(false, "Complex FEL requires --force."),
            _ => new(false, "Analysis is unknown or failed. Inspect the file and resolve missing evidence before converting.")
        };
    }

    /// <summary>
    /// Whether conversion could still allow the file. Conversion planning inspects every file in full first, so an
    /// unknown or failed verdict settles nothing, and a scan settles the layer type but not Simple versus Complex FEL.
    /// </summary>
    public static bool MayAllow(MediaAnalysis analysis, bool includeSimple, bool forceComplex)
    {
        if (analysis.Media.Profile != DolbyVisionProfile.Profile7 || !analysis.Media.VideoCodec.Contains("HEVC", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (analysis.Verdict is AnalysisVerdict.Unknown or AnalysisVerdict.AnalysisFailed || Evaluate(analysis, includeSimple, forceComplex).Allowed)
        {
            return true;
        }

        return analysis.Evidence.Method is AnalysisMethod.MetadataOnly or AnalysisMethod.SampledRpu && (includeSimple || forceComplex);
    }

    /// <summary>
    /// Scratch space a backup or restore needs. At most three video-sized files exist at once:
    /// the enhancement layer plus an extracted track and its processed copy. Each is bounded by the source size.
    /// </summary>
    public static long RequiredScratchBytes(long sourceLength) => checked(sourceLength * 3 + (2L << 30));

    /// <summary>
    /// Scratch space a conversion needs, in streaming or safe mode. At most two video-sized files exist at once,
    /// each bounded by the source size: while the enhancement layer is backed up (the extracted track, then its
    /// base and enhancement layers, then the base layer and its cleaned copy); during safe-mode conversion (the
    /// extracted track and its processed copy); and during verification (an extracted track and its cleaned base
    /// layer). Streaming conversion holds only the processed copy. The archive store removes the enhancement layer
    /// once it is archived, so it never coexists with a later extraction. Track verification stays below that
    /// peak: it holds one file's non-video tracks, together bounded by the source size, and the per-frame
    /// timestamp lists of both files, which are far smaller than the tracks they describe.
    /// </summary>
    public static long ConversionScratchBytes(long sourceLength) => checked(sourceLength * 2 + (2L << 30));
}
