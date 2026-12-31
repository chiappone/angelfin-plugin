using System;
using System.Globalization;
using System.Text.Json.Nodes;
using AngelFin.Plugin.Generation.Pipeline;

namespace AngelFin.Plugin.Synchronization.Audio;

/// <summary>
/// Wave 5: pure combiner applying optional audio evidence to an analyzer
/// outcome (method selection/agreement/downgrade and subtitle-audio
/// validation). Runs only when <c>settings.EnableAudioAnalysis</c> is true;
/// when disabled every path returns the outcome unchanged. Never touches the
/// filter document and never raises a score above its gates (Consistent
/// validation supports approval in diagnostics only; Conflicting validation
/// sets RequiresReview and halves confidence).
/// </summary>
public static class AudioEvidenceCombiner
{
    private const int MaxReviewReasonLength = 300;

    public static SynchronizationAnalysisOutcome Apply(
        SynchronizationAnalysisRequest? request,
        SynchronizationSettings? settings,
        SynchronizationAnalysisOutcome outcome)
    {
        try
        {
            if (request is null || outcome?.Result is null || settings is null || !settings.EnableAudioAnalysis)
            {
                return outcome!;
            }

            var result = outcome.Result;
            var audio = request.AudioAlignment;
            var audioPass = audio is not null
                && audio.WindowsUsed > 0
                && double.IsFinite(audio.Confidence)
                && audio.Confidence >= settings.AudioMinConfidence;

            var hadSubtitleResult = IsSubtitleMethod(result.Method) && result.Status != SynchronizationState.Failed;
            if (audioPass && result.Status != SynchronizationState.Failed)
            {
                var subtitlePassed = hadSubtitleResult
                    && result.Status is SynchronizationState.AlreadyAligned
                        or SynchronizationState.ConstantOffset
                        or SynchronizationState.LinearDrift;

                if (subtitlePassed)
                {
                    var delta = Math.Abs(result.OffsetMs - audio!.OffsetMs);
                    if (delta <= settings.AudioValidationToleranceMs)
                    {
                        result.Method = SynchronizationMethod.AudioFingerprint;
                        result.DiagnosticsJson = AugmentDiagnostics(
                            result.DiagnosticsJson,
                            result.Status.ToString(),
                            node =>
                            {
                                node["source"] = "audio";
                                node["audioFingerprint"] = true;
                                node["agreementAcrossIndependentMethods"] = true;
                                node["audioFingerprintOffsetMs"] = audio.OffsetMs;
                                node["audioFingerprintConfidence"] = Round(audio.Confidence);
                                node["methodAgreementDeltaMs"] = delta;
                            });
                    }
                    else
                    {
                        result.Confidence = Round(result.Confidence * 0.5);
                        result.RequiresReview = true;
                        result.ReviewReason = AppendReviewReason(
                            result.ReviewReason,
                            $"audio fingerprint disagrees with subtitle alignment (Δ {delta} ms)");
                        result.DiagnosticsJson = AugmentDiagnostics(
                            result.DiagnosticsJson,
                            result.Status.ToString(),
                            node =>
                            {
                                node["audioFingerprint"] = true;
                                node["agreementAcrossIndependentMethods"] = false;
                                node["audioFingerprintOffsetMs"] = audio.OffsetMs;
                                node["audioFingerprintConfidence"] = Round(audio.Confidence);
                                node["methodAgreementDeltaMs"] = delta;
                            });
                    }
                }
                else
                {
                    ApplyAudioOnly(result, audio!, settings);
                    outcome = new SynchronizationAnalysisOutcome(result, null);
                }
            }

            if (request.AudioValidation is not null)
            {
                outcome = ApplyValidation(outcome, request.AudioValidation, settings);
            }

            return outcome;
        }
        catch
        {
            return outcome;
        }
    }

    /// <summary>
    /// Applies a subtitle-audio validation verdict to a subtitle-derived
    /// result. Consistent only annotates diagnostics; Conflicting flags review
    /// and halves confidence; Unknown only annotates.
    /// </summary>
    public static SynchronizationAnalysisOutcome ApplyValidation(
        SynchronizationAnalysisOutcome outcome,
        SubtitleAudioValidation? validation,
        SynchronizationSettings? settings)
    {
        try
        {
            if (outcome?.Result is null || validation is null || settings is null || !settings.EnableAudioAnalysis)
            {
                return outcome!;
            }

            var result = outcome.Result;
            if (result.Status == SynchronizationState.Failed || !IsSubtitleMethod(result.Method))
            {
                return outcome;
            }

            switch (validation.Outcome)
            {
                case AudioValidationOutcome.Consistent:
                    result.DiagnosticsJson = AugmentDiagnostics(
                        result.DiagnosticsJson,
                        result.Status.ToString(),
                        node =>
                        {
                            node["audioValidation"] = "Consistent";
                            node["audioValidationWindowsUsed"] = validation.WindowsUsed;
                            node["audioValidationWindowsConsistent"] = validation.WindowsConsistent;
                            node["audioValidationConfidence"] = Round(validation.Confidence);
                            node["audioValidationSupportsApproval"] = true;
                        });
                    break;
                case AudioValidationOutcome.Conflicting:
                    result.Confidence = Round(result.Confidence * 0.5);
                    result.RequiresReview = true;
                    var peak = validation.AudioPeakOffsetMs ?? 0;
                    result.ReviewReason = AppendReviewReason(
                        result.ReviewReason,
                        $"audio validation conflicts with subtitle alignment (audio peak at {peak} ms)");
                    result.DiagnosticsJson = AugmentDiagnostics(
                        result.DiagnosticsJson,
                        result.Status.ToString(),
                        node =>
                        {
                            node["audioValidation"] = "Conflicting";
                            node["audioPeakOffsetMs"] = peak;
                            node["audioValidationWindowsUsed"] = validation.WindowsUsed;
                            node["audioValidationWindowsConflicting"] = validation.WindowsConflicting;
                            node["audioValidationConfidence"] = Round(validation.Confidence);
                        });
                    break;
                default:
                    result.DiagnosticsJson = AugmentDiagnostics(
                        result.DiagnosticsJson,
                        result.Status.ToString(),
                        node =>
                        {
                            node["audioValidation"] = "Unknown";
                            node["audioValidationWindowsEvaluated"] = validation.WindowsEvaluated;
                        });
                    break;
            }

            return outcome;
        }
        catch
        {
            return outcome;
        }
    }

    private static void ApplyAudioOnly(
        SynchronizationResult result,
        AudioAlignmentObservation audio,
        SynchronizationSettings settings)
    {
        var status = Math.Abs(audio.OffsetMs) <= settings.AlreadyAlignedToleranceMs
            ? SynchronizationState.AlreadyAligned
            : SynchronizationState.ConstantOffset;
        result.Method = SynchronizationMethod.AudioFingerprint;
        result.Status = status;
        result.OffsetMs = audio.OffsetMs;
        result.ScaleFactor = 1.0;
        result.Confidence = Round(Math.Clamp(audio.Confidence, 0.0, 1.0));
        result.MatchedAnchors = audio.WindowsUsed;
        result.TotalAnchors = Math.Max(audio.WindowsTotal, audio.WindowsUsed);
        result.MedianResidualMs = 0;
        result.P95ResidualMs = 0;
        result.TemporalCoverage = Round(Math.Clamp(audio.TemporalCoverage, 0.0, 1.0));
        result.RequiresReview = audio.Confidence < settings.MinConfidence;
        result.ReviewReason = result.RequiresReview
            ? "audio fingerprint confidence below automatic threshold"
            : null;
        result.DiscontinuityReferenceMs = null;
        result.DiscontinuityLocalMs = null;
        result.DiscontinuityDeltaMs = null;
        result.DiscontinuitySegmentCount = null;
        result.DiagnosticsJson = BuildAudioDiagnostics(audio, status);
    }

    private static bool IsSubtitleMethod(SynchronizationMethod method) =>
        method is SynchronizationMethod.SubtitleAnchors
            or SynchronizationMethod.SubtitleTimingFingerprint
            or SynchronizationMethod.SubtitleTimingOnly;

    private static string? BuildAudioDiagnostics(AudioAlignmentObservation audio, SynchronizationState status)
    {
        var node = new JsonObject
        {
            ["components"] = new JsonObject
            {
                ["confidence"] = Round(audio.Confidence)
            },
            ["gates"] = new JsonObject
            {
                ["status"] = status.ToString(),
                ["method"] = "audioFingerprint",
                ["audioFingerprint"] = true,
                ["windowsUsed"] = audio.WindowsUsed,
                ["windowsTotal"] = audio.WindowsTotal,
                ["peakCorrelation"] = Round(audio.PeakCorrelation),
                ["peakRatio"] = Round(audio.PeakRatio),
                ["temporalCoverage"] = Round(audio.TemporalCoverage),
                ["failedGates"] = new JsonArray()
            },
            ["source"] = "audio"
        };
        var json = node.ToJsonString();
        return json.Length <= ConfidenceModel.MaxDiagnosticsLength
            ? json
            : json.Substring(0, ConfidenceModel.MaxDiagnosticsLength);
    }

    private static string? AugmentDiagnostics(
        string? baseJson,
        string finalStatus,
        Action<JsonObject> mutate)
    {
        try
        {
            JsonObject root;
            if (!string.IsNullOrWhiteSpace(baseJson))
            {
                root = JsonNode.Parse(baseJson) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            if (root["gates"] is JsonObject gates)
            {
                gates["status"] = finalStatus;
            }

            mutate(root);

            var json = root.ToJsonString();
            if (json.Length <= ConfidenceModel.MaxDiagnosticsLength)
            {
                return json;
            }

            // Over the cap: rebuild a minimal payload keeping only components,
            // gates and the audio keys we just added.
            var minimal = new JsonObject
            {
                ["components"] = root["components"]?.DeepClone(),
                ["gates"] = root["gates"]?.DeepClone() ?? new JsonObject { ["status"] = finalStatus }
            };
            foreach (var key in root)
            {
                if (key.Key.Contains("audio", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key.Key, "agreementAcrossIndependentMethods", StringComparison.Ordinal)
                    || string.Equals(key.Key, "methodAgreementDeltaMs", StringComparison.Ordinal)
                    || string.Equals(key.Key, "source", StringComparison.Ordinal))
                {
                    minimal[key.Key] = key.Value?.DeepClone();
                }
            }

            json = minimal.ToJsonString();
            return json.Length <= ConfidenceModel.MaxDiagnosticsLength
                ? json
                : json.Substring(0, ConfidenceModel.MaxDiagnosticsLength);
        }
        catch
        {
            return baseJson;
        }
    }

    private static string AppendReviewReason(string? existing, string addition)
    {
        var combined = string.IsNullOrWhiteSpace(existing)
            ? addition
            : existing.TrimEnd(';', ' ') + "; " + addition;
        return combined.Length <= MaxReviewReasonLength
            ? combined
            : combined.Substring(0, MaxReviewReasonLength);
    }

    private static double Round(double value) =>
        Math.Round(Math.Clamp(value, 0.0, 1.0), 4);
}
