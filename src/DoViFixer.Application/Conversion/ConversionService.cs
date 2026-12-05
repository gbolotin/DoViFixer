using DoViFixer.Application.Abstractions;
using DoViFixer.Application.Dependencies;
using DoViFixer.Application.Inspection;
using DoViFixer.Application.Operations;
using DoViFixer.Domain.Analysis;
using DoViFixer.Domain.Conversion;
using DoViFixer.Domain.Media;
using DoViFixer.Application.Settings;
using Microsoft.Extensions.Logging;

namespace DoViFixer.Application.Conversion;
public sealed record ConversionRequest(string Input, int RecursiveDepth = 0, ConversionTarget Target = ConversionTarget.Profile81, string? OutputDirectory = null, string? TemporaryDirectory = null, bool IncludeSimple = false, bool ForceComplex = false, bool CreateBackup = false, bool Safe = false, bool DeleteBackup = false, IReadOnlyList<string>? AdditionalInputs = null);
public sealed record ConversionPlan(Guid Id, MediaAnalysis Analysis, ConversionTarget Target, string Output, string? Archive, string? TemporaryDirectory, long ScratchBytes, string Decision, bool Safe = false, bool DeleteBackup = false, bool ReplaceExistingOutput = false);
public sealed record ConversionPlanningResult(IReadOnlyList<ConversionPlan> Plans, IReadOnlyList<OperationItemResult> Skipped);

public sealed record CandidateConversionRequest(
    string Path,
    ConversionTarget Target,
    string? OutputDirectory,
    string? TemporaryDirectory,
    bool ReplaceOriginal,
    bool CreateElArchive,
    bool IncludeSimple,
    bool ForceComplex,
    ISet<string>? ExistingOutputs = null)
{
    public CandidateConversionRequest(
        string Path,
        ConversionTarget Target,
        string? OutputDirectory,
        string? TemporaryDirectory,
        bool ReplaceOriginal,
        bool CreateElArchive,
        bool AllowFel,
        ISet<string>? ExistingOutputs = null)
        : this(Path, Target, OutputDirectory, TemporaryDirectory, ReplaceOriginal, CreateElArchive, AllowFel, AllowFel, ExistingOutputs)
    {
    }

    public bool Safe { get; init; }

    public bool AllowFel => IncludeSimple || ForceComplex;

    /// <summary>What to do when the output or archive already exists. Skipping is the default.</summary>
    public ExistingOutputHandling ExistingOutput { get; init; }
}

public abstract record CandidatePreparationResult
{
    public sealed record Success(ConversionPlan Plan, string? Warning) : CandidatePreparationResult;
    public sealed record Skipped(string Reason) : CandidatePreparationResult;
    public sealed record Failed(string Error) : CandidatePreparationResult;
}
public sealed class ConversionPlanner(IFileDiscovery discovery, IFileOperations files, InspectionService inspection, ISettingsStore settings, ILogger<ConversionPlanner> logger)
{
    public Task<ConversionPlanningResult> PlanAsync(ConversionRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken, Func<MediaAnalysis, CancellationToken, Task<bool>>? approveFel = null, ISet<string>? existingOutputs = null) => OperationLog.RunAsync(logger, "PlanConversion", Guid.NewGuid(), request.Input, () => PlanCoreAsync(request, progress, approveFel, existingOutputs, cancellationToken), cancellationToken, result => result.Skipped.Any(f => f.Status == OperationStatus.Failed) ? (result.Plans.Count > 0 ? OperationStatus.Partial : OperationStatus.Failed) : (result.Plans.Count > 0 ? OperationStatus.Completed : OperationStatus.Skipped));
    private async Task<ConversionPlanningResult> PlanCoreAsync(ConversionRequest request, IProgress<OperationProgress>? progress, Func<MediaAnalysis, CancellationToken, Task<bool>>? approveFel, ISet<string>? existingOutputs, CancellationToken cancellationToken)
    {
        var plans = new List<ConversionPlan>();
        var skipped = new List<OperationItemResult>();
        var outputs = existingOutputs ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var snapshot = await settings.ReadAsync(cancellationToken);
        var inputs = new[]
        {
            request.Input
        }.Concat(request.AdditionalInputs ?? []);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                paths.UnionWith(discovery.Discover(input, request.RecursiveDepth));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                skipped.Add(new(input, OperationStatus.Failed, null, ex.Message));
                OperationLog.Result(logger, skipped[^1]);
            }
        }

        foreach (string path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                progress?.Report(new(Guid.Empty, "Planning", path));
                var analysis = await inspection.InspectAsync(path, AnalysisMethod.FullRpu, request.TemporaryDirectory, cancellationToken, progress, reuseSavedResults: true);
                var decision = ConversionPolicy.Evaluate(analysis, request.IncludeSimple, request.ForceComplex);
                if (!decision.Allowed && approveFel is not null && analysis.Verdict is AnalysisVerdict.SimpleFel or AnalysisVerdict.ComplexFel or AnalysisVerdict.FelUnclassified && ConversionPolicy.Evaluate(analysis, true, true).Allowed && await approveFel(analysis, cancellationToken))
                {
                    decision = ConversionPolicy.Evaluate(analysis, true, true);
                }

                if (!decision.Allowed)
                {
                    skipped.Add(new(path, OperationStatus.Skipped, null, decision.Reason));
                    OperationLog.Result(logger, skipped[^1]);
                    continue;
                }

                string suffix = request.DeleteBackup ? Path.GetExtension(path) : request.Target == ConversionTarget.Profile81 ? " - DV P8.1.mkv" : " - HDR10.mkv";
                string output = files.PrepareOutputPath(path, request.OutputDirectory, suffix, allowInput: request.DeleteBackup);
                string? originalBackup = request.DeleteBackup ? files.PrepareOutputPath(path, null, Path.GetExtension(path) + ".bak.dovi_convert") : null;
                string? archive = request.CreateBackup ? files.PrepareOutputPath(path, request.OutputDirectory, ".dovi") : null;
                if (!outputs.Add(output) || (originalBackup is not null && !outputs.Add(originalBackup)) || (archive is not null && !outputs.Add(archive)))
                {
                    throw new IOException("Multiple inputs resolve to the same output. Use separate output directories.");
                }

                long scratch = ConversionPolicy.ConversionScratchBytes(analysis.Media.Source.Length);
                plans.Add(new(Guid.NewGuid(), analysis, request.Target, output, archive, request.TemporaryDirectory ?? snapshot.TemporaryDirectory, scratch, decision.Reason, request.Safe, request.DeleteBackup));
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation("Prepared plan {PlanId}: {Input} to {Output}; target {Target}; archive {Archive}; scratch {ScratchBytes}; force {ForceComplex}; include simple {IncludeSimple}; {Decision}", plans[^1].Id, path, output, request.Target, archive, scratch, request.ForceComplex, request.IncludeSimple, decision.Reason);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DependencyNotReadyException)
            {
                logger.LogError(ex, "Conversion planning failed for {Input}", path);
                skipped.Add(new(path, OperationStatus.Failed, null, ex.Message));
                OperationLog.Result(logger, skipped[^1]);
            }
        }

        return new(plans.AsReadOnly(), skipped.AsReadOnly());
    }
}

public sealed class ConversionService(DependencyService dependencies, IFileOperations files, ITemporaryWorkspaceFactory workspaces, IVideoProcessor processor, IMediaVerifier verifier, IOutputPublisher publisher, IBackupArchiveStore archives, ILogger<ConversionService> logger, IAnalysisCache cache, InspectionService? inspection = null, ISettingsStore? settings = null)
{
    /// <summary>The last conversion of the unchanged file at <paramref name="path"/>, while its output still exists; otherwise null.</summary>
    public async Task<OperationItemResult?> ReadPublishedResultAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var result = await cache.ReadConversionResultAsync(files.Identify(path), cancellationToken);
            if (result?.Output is not { } output)
            {
                return null;
            }

            files.Identify(output);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The existing output or archive that would stop <paramref name="request"/> from converting, or null.</summary>
    public string? FindExistingOutput(CandidateConversionRequest request)
    {
        try
        {
            PrepareOutputPaths(request, ExistingOutputHandling.Skip);
            return null;
        }
        catch (OutputExistsException ex)
        {
            return ex.Path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Preparation reports other problems for the file itself.
            return null;
        }
    }

    private (string Output, string? Archive) PrepareOutputPaths(CandidateConversionRequest request, ExistingOutputHandling existing)
    {
        string suffix = request.ReplaceOriginal
            ? Path.GetExtension(request.Path)
            : request.Target == ConversionTarget.Profile81 ? " - DV P8.1.mkv" : " - HDR10.mkv";
        string output = files.PrepareOutputPath(request.Path, request.OutputDirectory, suffix, allowInput: request.ReplaceOriginal, existing);
        string? archive = request.CreateElArchive ? files.PrepareOutputPath(request.Path, request.OutputDirectory, ".dovi", existing: existing) : null;
        return (output, archive);
    }

    public async Task<CandidatePreparationResult> PrepareCandidateAsync(CandidateConversionRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FileIdentity source;
        try
        {
            source = files.Identify(request.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new CandidatePreparationResult.Failed(ex.Message);
        }

        long scratchBytes = ConversionPolicy.ConversionScratchBytes(source.Length);
        string tempDir = Path.GetFullPath(string.IsNullOrWhiteSpace(request.TemporaryDirectory) ? Path.GetTempPath() : request.TemporaryDirectory);
        try
        {
            files.EnsureAvailableSpace(tempDir, scratchBytes);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return new CandidatePreparationResult.Skipped($"Insufficient temporary disk space: requires {scratchBytes:N0} bytes.");
        }

        string output;
        string? archive;
        try
        {
            (output, archive) = PrepareOutputPaths(request, request.ExistingOutput);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new CandidatePreparationResult.Skipped(ex.Message);
        }

        string outputDir = Path.GetDirectoryName(output)!;
        if (request.ExistingOutputs is { } knownOutputs)
        {
            lock (knownOutputs)
            {
                if (knownOutputs.Contains(output) || (archive is not null && knownOutputs.Contains(archive)))
                {
                    return new CandidatePreparationResult.Skipped("Multiple inputs resolve to the same output path.");
                }
            }
        }

        double marginPercent = settings is null ? 20 : (await settings.ReadAsync(cancellationToken)).FreeSpaceMarginPercent;
        long requiredOutputSpace = ConversionSpaceMargin.OutputBytes(source.Length, marginPercent);
        try
        {
            files.EnsureAvailableSpace(outputDir, requiredOutputSpace);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return new CandidatePreparationResult.Skipped($"Insufficient output disk space: requires {requiredOutputSpace:N0} bytes.");
        }

        if (inspection is not null)
        {
            var cached = await inspection.ReadCachedAsync(request.Path, AnalysisMethod.FullRpu, cancellationToken)
                ?? await inspection.ReadCachedAsync(request.Path, AnalysisMethod.SampledRpu, cancellationToken);
            if (cached is not null)
            {
                if (cached.Media.Profile != DolbyVisionProfile.Profile7 || !cached.Media.VideoCodec.Contains("HEVC", StringComparison.OrdinalIgnoreCase))
                {
                    return new CandidatePreparationResult.Skipped("Only HEVC Dolby Vision Profile 7 MKV inputs are supported.");
                }

                if (cached.Verdict == AnalysisVerdict.SimpleFel && !request.IncludeSimple)
                {
                    return new CandidatePreparationResult.Skipped("Simple FEL conversion requires enabling 'Include Simple FEL' in Settings.");
                }

                if ((cached.Verdict is AnalysisVerdict.ComplexFel or AnalysisVerdict.FelUnclassified) && !request.ForceComplex)
                {
                    return new CandidatePreparationResult.Skipped("Complex FEL conversion requires enabling 'Allow Complex FEL conversion' in Settings.");
                }
            }
        }

        MediaAnalysis analysis;
        if (inspection is null)
        {
            return new CandidatePreparationResult.Failed("Inspection service is not available.");
        }

        try
        {
            progress?.Report(new(Guid.Empty, "Inspecting", request.Path));
            analysis = await inspection.InspectAsync(request.Path, AnalysisMethod.FullRpu, request.TemporaryDirectory, cancellationToken, progress, reuseSavedResults: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DependencyNotReadyException)
        {
            logger.LogError(ex, "Inspection failed for {Input}", request.Path);
            return new CandidatePreparationResult.Failed(ex.Message);
        }

        var decision = ConversionPolicy.Evaluate(analysis, request.IncludeSimple, request.ForceComplex);
        if (!decision.Allowed)
        {
            return new CandidatePreparationResult.Skipped(decision.Reason);
        }

        if (request.ExistingOutputs is { } existingOutputs)
        {
            lock (existingOutputs)
            {
                if (existingOutputs.Contains(output) || (archive is not null && existingOutputs.Contains(archive)))
                {
                    return new CandidatePreparationResult.Skipped("Multiple inputs resolve to the same output path.");
                }

                existingOutputs.Add(output);
                if (archive is not null)
                {
                    existingOutputs.Add(archive);
                }
            }
        }

        string? warning = analysis.Verdict is AnalysisVerdict.SimpleFel or AnalysisVerdict.ComplexFel or AnalysisVerdict.FelUnclassified
            ? "Enhancement-layer picture data will be lost."
            : null;

        var plan = new ConversionPlan(
            Guid.NewGuid(),
            analysis,
            request.Target,
            output,
            archive,
            request.TemporaryDirectory,
            scratchBytes,
            decision.Reason,
            Safe: request.Safe,
            DeleteBackup: request.ReplaceOriginal,
            ReplaceExistingOutput: request.ExistingOutput == ExistingOutputHandling.Replace);

        return new CandidatePreparationResult.Success(plan, warning);
    }

    public Task<OperationItemResult> ExecuteAsync(ConversionPlan approvedPlan, IProgress<OperationProgress>? progress, CancellationToken cancellationToken) => OperationLog.RunAsync(logger, "Convert", approvedPlan.Id, approvedPlan.Analysis.Media.Source.Path, async () =>
    {
        var result = await ExecuteCoreAsync(approvedPlan, progress, cancellationToken);
        OperationLog.Result(logger, result);
        return result;
    }, cancellationToken, result => result.Status);
    private async Task<OperationItemResult> ExecuteCoreAsync(ConversionPlan approvedPlan, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var media = approvedPlan.Analysis.Media;
        var safety = settings is null ? new UserSettings { VerificationLevel = VerificationLevel.FullIntegrity, RecycleDeletedOriginalsAndBackups = false } : await settings.ReadAsync(cancellationToken);
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Executing plan {PlanId}: target {Target}; output {Output}; archive {Archive}; scratch {ScratchBytes}; temporary directory {TemporaryDirectory}; {Decision}", approvedPlan.Id, approvedPlan.Target, approvedPlan.Output, approvedPlan.Archive, approvedPlan.ScratchBytes, approvedPlan.TemporaryDirectory, approvedPlan.Decision);
        }
        await dependencies.RequireAsync(DependencyRequirements.All, cancellationToken);
        files.EnsureAvailableSpace(Path.GetDirectoryName(approvedPlan.Output)!, ConversionSpaceMargin.OutputBytes(media.Source.Length, safety.FreeSpaceMarginPercent));
        await using var workspace = await workspaces.CreateAsync(approvedPlan.ScratchBytes, approvedPlan.TemporaryDirectory, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!approvedPlan.DeleteBackup && string.Equals(Path.GetFullPath(approvedPlan.Output), media.Source.Path, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("Keeping the original requires a separate output path.");
        }

        var backupIdentity = media.Source;
        if (approvedPlan.DeleteBackup)
        {
            backupIdentity = files.RenameOriginal(media.Source);
            OperationLog.Audit(logger, "RenameOriginal", backupIdentity.Path, "Completed", approvedPlan.Id);
            media = media with
            {
                Source = backupIdentity
            };
        }

        string archiveNote = "";
        string? archive = null;
        string? baseLayerHash = null;
        bool published = false;
        try
        {
            await using (var lease = await files.AcquireReadLeaseAsync(media.Source, cancellationToken))
            {
                // The archive stays staged until the output is verified, so a failed conversion leaves no archive behind.
                await using var stagedArchive = approvedPlan.Archive is null ? null : publisher.Stage(approvedPlan.Archive, approvedPlan.ReplaceExistingOutput);
                if (stagedArchive is not null)
                {
                    const string backupStage = "Backing up enhancement layer";
                    progress?.Report(new(approvedPlan.Id, backupStage, media.Source.Path));
                    var manifest = await processor.ExtractBackupAsync(media, workspace, cancellationToken, progress, approvedPlan.Id, backupStage);
                    baseLayerHash = manifest.BaseLayerSha256;
                    manifest = manifest with
                    {
                        SourceName = Path.GetFileName(approvedPlan.Analysis.Media.Source.Path)
                    };
                    await archives.WriteAsync(stagedArchive.Path, manifest, workspace, cancellationToken);
                    progress?.Report(new(approvedPlan.Id, backupStage, media.Source.Path, 100));
                }

                for (int attempt = 0;; attempt++)
                {
                    await using var staged = publisher.Stage(approvedPlan.Output, approvedPlan.ReplaceExistingOutput);
                    bool safe = approvedPlan.Safe || attempt > 0;
                    bool retryInSafeMode = !safe;
                    try
                    {
                        await processor.ConvertAsync(media, approvedPlan.Target, workspace, staged.Path, progress, approvedPlan.Id, cancellationToken, safe);
                        progress?.Report(new(approvedPlan.Id, "Verifying", media.Source.Path));
                        var findings = await verifier.VerifyAsync(media, staged.Path, approvedPlan.Target == ConversionTarget.Profile81 ? DolbyVisionProfile.Profile81 : DolbyVisionProfile.None, workspace, cancellationToken, progress, approvedPlan.Id, safety.VerificationLevel);
                        if (findings.Count > 0)
                        {
                            // Safe mode only changes how the video stream is extracted, so it cannot fix container findings.
                            retryInSafeMode &= findings.Any(f => f.Area == VerificationArea.VideoStream);
                            throw new InvalidDataException("Verification failed: " + string.Join("; ", findings.Select(f => f.Message)));
                        }
                    }
                    catch (Exception ex)when (retryInSafeMode && ex is (IOException or InvalidDataException))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        logger.LogWarning(ex, "Standard conversion failed verification or processing; retrying in safe mode");
                        progress?.Report(new(approvedPlan.Id, "Retrying with safe disk extraction", media.Source.Path));
                        continue;
                    }

                    progress?.Report(new(approvedPlan.Id, "Verifying", media.Source.Path, 100));
                    var outputIdentity = baseLayerHash is null ? null : files.Identify(staged.Path) with { Path = Path.GetFullPath(approvedPlan.Output) };
                    if (stagedArchive is not null)
                    {
                        // Published before the output, so a published output always has its archive.
                        await stagedArchive.PublishAsync(cancellationToken);
                        OperationLog.Audit(logger, "PublishBackup", approvedPlan.Archive!, "Completed", approvedPlan.Id);
                        archiveNote = " Verified archive retained.";
                        archive = approvedPlan.Archive;
                    }

                    await staged.PublishAsync(cancellationToken);
                    published = true;
                    OperationLog.Audit(logger, "PublishConversion", approvedPlan.Output, "Completed", approvedPlan.Id);
                    if (outputIdentity is not null)
                    {
                        // Best-effort cache after publication; cancellation must not turn a published conversion into a partial one.
                        await cache.WriteBaseLayerHashAsync(outputIdentity, baseLayerHash!, CancellationToken.None);
                    }
                    break;
                }
            }

            if (approvedPlan.DeleteBackup)
            {
                await files.DeleteAsync(backupIdentity, cancellationToken, safety.RecycleDeletedOriginalsAndBackups);
                OperationLog.Audit(logger, "DeleteOriginalBackup", backupIdentity.Path, "Completed", approvedPlan.Id);
            }

            string verificationNote = safety.VerificationLevel switch
            {
                VerificationLevel.None => "Output published without integrity verification. ",
                VerificationLevel.FrameCount => "Output published after a frame count check. ",
                VerificationLevel.FrameCountWithRecount => "Output published after a frame count check and mismatch recount. ",
                _ => "Output published after a full integrity check. "
            };
            string originalNote = !approvedPlan.DeleteBackup ? "Original retained." : safety.RecycleDeletedOriginalsAndBackups ? "Original moved to Recycle Bin." : "Original backup deleted.";
            var completed = new OperationItemResult(approvedPlan.Analysis.Media.Source.Path, OperationStatus.Completed, approvedPlan.Output, verificationNote + originalNote + archiveNote)
            {
                Original = approvedPlan.DeleteBackup ? null : backupIdentity.Path, Archive = archive
            };
            // Retained originals keep their result; source replacement belongs to the produced content identity.
            var resultIdentity = approvedPlan.DeleteBackup ? files.Identify(approvedPlan.Output) : approvedPlan.Analysis.Media.Source;
            await cache.WriteConversionResultAsync(resultIdentity, completed, CancellationToken.None);

            return completed;
        }
        catch (Exception ex)
        {
            if (published)
            {
                logger.LogWarning(ex, "Conversion verified and published, but original backup cleanup did not complete: {BackupPath}", backupIdentity.Path);
                string publishedNote = safety.VerificationLevel == VerificationLevel.None ? "Conversion published without integrity verification." : "Conversion verified and published.";
                return new(approvedPlan.Analysis.Media.Source.Path, OperationStatus.Partial, approvedPlan.Output, $"{publishedNote} Original backup cleanup did not complete: {ex.Message} Original retained." + archiveNote)
                {
                    Original = backupIdentity.Path, Archive = archive
                };
            }

            if (archive is not null && !approvedPlan.ReplaceExistingOutput)
            {
                // The output was not published, so the archive created for it is unused. A replaced archive is kept:
                // the earlier one is already gone, and the new one comes from the same source.
                try
                {
                    await files.DeleteAsync(files.Identify(archive), CancellationToken.None);
                    OperationLog.Audit(logger, "DeleteUnusedBackup", archive, "Completed", approvedPlan.Id);
                    archive = null;
                    archiveNote = "";
                }
                catch (Exception cleanupException)
                {
                    archiveNote = $" Unused archive could not be deleted: {cleanupException.Message}";
                    logger.LogWarning(cleanupException, "Could not delete unused archive {ArchivePath}", archive);
                }
            }

            string recovery = " Original retained.";
            string? original = backupIdentity.Path;
            if (approvedPlan.DeleteBackup)
            {
                try
                {
                    files.RestoreOriginal(backupIdentity, approvedPlan.Analysis.Media.Source.Path);
                    recovery = " Original restored.";
                    original = approvedPlan.Analysis.Media.Source.Path;
                    OperationLog.Audit(logger, "RestoreOriginal", approvedPlan.Analysis.Media.Source.Path, "Completed", approvedPlan.Id);
                }
                catch (Exception recoveryException)
                {
                    recovery += $" Automatic recovery failed: {recoveryException.Message}";
                    logger.LogError(recoveryException, "Could not restore original from {BackupPath}", backupIdentity.Path);
                }
            }

            logger.LogError(ex, "Conversion failed: {Reason} Original: {OriginalPath} Archive: {ArchivePath}", ex.Message, original, archive);
            return new(approvedPlan.Analysis.Media.Source.Path, ex is OperationCanceledException ? OperationStatus.Cancelled : OperationStatus.Failed, published ? approvedPlan.Output : null, ex.Message + recovery + archiveNote)
            {
                Original = original, Archive = archive, Failure = Diagnostics.FailureDiagnosis.FromException(ex)
            };
        }
    }
}

public sealed class BatchConversionService(ConversionService conversion, ILogger<BatchConversionService> logger)
{
    public async Task<BatchResult> ExecuteAsync(IReadOnlyList<ConversionPlan> approvedPlans, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["BatchId"] = id, ["FileCount"] = approvedPlans.Count
        });
        return await OperationLog.RunAsync(logger, "BatchConversion", id, null, () => ExecuteCoreAsync(approvedPlans, progress, cancellationToken), cancellationToken, result => result.Status);
    }

    private async Task<BatchResult> ExecuteCoreAsync(IReadOnlyList<ConversionPlan> approvedPlans, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var results = new List<OperationItemResult>();
        foreach (var plan in approvedPlans)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(await conversion.ExecuteAsync(plan, progress, cancellationToken));
                if (results[^1].Status == OperationStatus.Cancelled)
                {
                    break;
                }
            }
            catch (OperationCanceledException)when (cancellationToken.IsCancellationRequested)
            {
                results.Add(new(plan.Analysis.Media.Source.Path, OperationStatus.Cancelled, null, "Cancelled; original retained."));
                OperationLog.Result(logger, results[^1]);
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Batch item {PlanId} failed for {Input}", plan.Id, plan.Analysis.Media.Source.Path);
                results.Add(new(plan.Analysis.Media.Source.Path, OperationStatus.Failed, null, ex.Message));
                OperationLog.Result(logger, results[^1]);
            }
        }

        return new(results.AsReadOnly());
    }
}
