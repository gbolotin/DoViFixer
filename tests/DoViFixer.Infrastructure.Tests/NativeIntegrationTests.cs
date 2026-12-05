using DoViFixer.Application.Conversion;
using DoViFixer.Application.Operations;
using DoViFixer.Domain.Analysis;
using System.Text.Json;
using DoViFixer.Application.Abstractions;
using DoViFixer.Application.Dependencies;
using DoViFixer.Domain.Conversion;
using DoViFixer.Domain.Media;
using DoViFixer.Infrastructure.Archives;
using DoViFixer.Infrastructure.Configuration;
using DoViFixer.Infrastructure.Dependencies;
using DoViFixer.Infrastructure.FileSystem;
using DoViFixer.Infrastructure.MediaTools;
using DoViFixer.Infrastructure.MediaTools.Processes;
using DoViFixer.Infrastructure.TemporaryStorage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DoViFixer.Infrastructure.Tests;
[TestClass]
public sealed class NativeIntegrationTests
{
    [TestMethod]
    [TestCategory("NativeIntegration")]
    public async Task ExplicitRecountAcceptsMatchingStreamsWithDifferentRecordedCounts()
    {
        string? sourcePath = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_RECOUNT_SOURCE");
        string? outputPath = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_RECOUNT_OUTPUT");
        if (sourcePath is null || outputPath is null || !File.Exists(sourcePath) || !File.Exists(outputPath))
        {
            Assert.Inconclusive("Set DOVIFIXER_TEST_RECOUNT_SOURCE and DOVIFIXER_TEST_RECOUNT_OUTPUT to existing files with different recorded counts but matching video packet counts.");
        }

        var tools = new ToolCatalog();
        var statuses = new List<DependencyStatus>();
        foreach (var tool in new[] { NativeTool.MkvMerge, NativeTool.MediaInfo, NativeTool.FFprobe })
        {
            string? path = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_" + tool.ToString().ToUpperInvariant());
            if (path is null || !File.Exists(path))
            {
                Assert.Inconclusive($"Set DOVIFIXER_TEST_{tool.ToString().ToUpperInvariant()} to an existing executable.");
            }

            statuses.Add(new(tool, DependencyState.Ready, path, "test", "explicit test tool"));
        }

        tools.Refresh(statuses);
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var files = new FileOperations();
        var probe = new MediaProbe(tools, runner, files, NullLogger<MediaProbe>.Instance);
        var processor = new VideoProcessor(tools, runner, TimeProvider.System, NullLogger<VideoProcessor>.Instance);
        var verifier = new MediaVerifier(probe, processor, tools, runner, NullLogger<MediaVerifier>.Instance);
        var source = await probe.ProbeAsync(sourcePath, default);
        var output = await probe.ProbeAsync(outputPath, default);
        Assert.AreNotEqual(source.FrameCount, output.FrameCount, "The fixture must exercise the metadata-count mismatch.");
        await using var workspace = await new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance).CreateAsync(1024 * 1024, null, default);

        var findings = await verifier.VerifyAsync(source, outputPath, DolbyVisionProfile.Profile81, workspace, default, level: DoViFixer.Application.Settings.VerificationLevel.FrameCountWithRecount);

        Assert.IsEmpty(findings, string.Join("; ", findings));
    }

    [TestMethod]
    [TestCategory("NativeIntegration")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StreamedFullRpuMatchesDiskEvidenceOnNativeFixture(bool convertToMel)
    {
        var toolPaths = new Dictionary<NativeTool, string>();
        foreach (var tool in new[] { NativeTool.MkvMerge, NativeTool.MkvExtract, NativeTool.DoviTool, NativeTool.FFprobe, NativeTool.FFmpeg })
        {
            string? path = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_" + tool.ToString().ToUpperInvariant());
            if (path is null || !File.Exists(path))
            {
                Assert.Inconclusive($"Set DOVIFIXER_TEST_{tool.ToString().ToUpperInvariant()} to opt in with an existing executable.");
            }

            toolPaths[tool] = path;
        }

        var tools = new ToolCatalog();
        tools.Refresh(toolPaths.Select(p => new DependencyStatus(p.Key, DependencyState.Ready, p.Value, "test", "explicit test tool")));
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var files = new FileOperations();
        var factory = new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance);
        await using var workspace = await factory.CreateAsync(16 * 1024 * 1024, null, default);
        string profile7 = workspace.File("profile7.hevc");
        string input = workspace.File("stream, (é שלום test).mkv");
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "regular_start_code_4_muxed_el.hevc");
        if (convertToMel)
        {
            await runner.RunAsync(new(tools.GetPath(NativeTool.DoviTool), new[]
            {
                "-m", "1", "convert", fixture, "-o", profile7
            }), default);
        }
        else
        {
            File.Copy(fixture, profile7);
        }
        await runner.RunAsync(new(tools.GetPath(NativeTool.MkvMerge), new[] { "-o", input, profile7 }, AllowWarnings: true), default);
        var identification = await runner.RunAsync(new(tools.GetPath(NativeTool.MkvMerge), new[] { "-J", input }, AllowWarnings: true), default);
        var media = new MediaInfo(files.Identify(input), DolbyVisionProfile.Profile7, "HEVC", 0, 256, 144, 259, 24000.0 / 1001, null, 0, null, [new(0, "video", "HEVC", "", "", true, false, null)], 0, 0, null, identification.Output);
        var streamingProbe = new MediaProbe(tools, runner, files, NullLogger<MediaProbe>.Instance);
        var diskProbe = new MediaProbe(tools, new FailingPipelineRunner(runner), files, NullLogger<MediaProbe>.Instance);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var streamed = await streamingProbe.AnalyzeAsync(media, AnalysisMethod.FullRpu, workspace, default);
        TimeSpan streamingElapsed = stopwatch.Elapsed;
        long streamingScratch = Directory.GetFiles(workspace.DirectoryPath).Sum(path => new FileInfo(path).Length);
        Assert.IsFalse(File.Exists(workspace.File("inspection.hevc")), "The native fixture must succeed through the streaming path.");
        File.Delete(workspace.File("inspection.rpu"));
        File.Delete(workspace.File("rpu.json"));
        stopwatch.Restart();
        var disk = await diskProbe.AnalyzeAsync(media, AnalysisMethod.FullRpu, workspace, default);
        TimeSpan diskElapsed = stopwatch.Elapsed;
        long diskScratch = Directory.GetFiles(workspace.DirectoryPath).Sum(path => new FileInfo(path).Length);
        Assert.IsNull(streamed.Error, streamed.Error);
        Assert.AreEqual(259, streamed.Frames);
        Assert.AreEqual(disk, streamed, $"Stream {streamingElapsed}; disk {diskElapsed}; scratch {streamingScratch}/{diskScratch} bytes");
        Assert.IsTrue(File.Exists(workspace.File("inspection.hevc")));
        Assert.IsTrue(streamingScratch < diskScratch);
        var scanSettings = new SettingsStore(new StorageOptions(Path.Combine(workspace.DirectoryPath, "settings")), NullLogger<SettingsStore>.Instance);
        await scanSettings.UpdateAsync(value => value with { AnalysisWorkers = 3 }, default);
        var parallelProbe = new MediaProbe(tools, runner, files, NullLogger<MediaProbe>.Instance, scanSettings);
        var sampled = await parallelProbe.AnalyzeAsync(media with { DurationSeconds = 10.803 }, AnalysisMethod.SampledRpu, workspace, default);
        Assert.IsNull(sampled.Error, sampled.Error);
        Assert.AreEqual(10, sampled.SuccessfulSamples, sampled.SampleDiagnostics);
        Assert.AreEqual(streamed.Layer, sampled.Layer);
        Assert.AreEqual(0, Directory.GetFiles(workspace.DirectoryPath, "sample-*").Length);

        await scanSettings.UpdateAsync(value => value with
        {
            ScanSampleCount = 7, ScanSampleSeconds = 0.5, MinimumScanCoveragePercent = 50, InspectionPeakPercentile = 99.9
        }, default);
        var configured = await parallelProbe.AnalyzeAsync(media with { DurationSeconds = 10.803 }, AnalysisMethod.SampledRpu, workspace, default);
        Assert.IsNull(configured.Error, configured.Error);
        Assert.AreEqual(7, configured.RequestedSamples);
        Assert.IsTrue(configured.SuccessfulSamples >= 4, configured.SampleDiagnostics);
        Assert.AreEqual(0, Directory.GetFiles(workspace.DirectoryPath, "sample-*").Length);
        var percentile = await parallelProbe.AnalyzeAsync(media, AnalysisMethod.FullRpu, workspace, default);
        Assert.IsNull(percentile.Error, percentile.Error);
        Assert.AreEqual(streamed.Frames, percentile.Frames);
        Assert.AreEqual(99.9, percentile.Options!.InspectionPeakPercentile);
        if (streamed.PeakNits is double maximum)
        {
            Assert.IsTrue(percentile.PeakNits <= maximum);
        }

        Console.WriteLine($"Native {streamed.Layer} parity: stream {streamingElapsed.TotalMilliseconds:F0} ms, disk {diskElapsed.TotalMilliseconds:F0} ms; scratch {streamingScratch}/{diskScratch} bytes (includes fixture source).");
    }

    [TestMethod]
    [TestCategory("NativeIntegration")]
    public async Task ExplicitSourceStreamedFullRpuMatchesDiskEvidence()
    {
        string? source = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_PARITY_SOURCE");
        if (source is null)
        {
            Assert.Inconclusive("Set DOVIFIXER_TEST_PARITY_SOURCE to a read-only MKV for streamed/disk inspection parity.");
        }

        var toolPaths = new Dictionary<NativeTool, string>();
        foreach (var tool in new[] { NativeTool.MkvMerge, NativeTool.MkvExtract, NativeTool.DoviTool, NativeTool.FFprobe, NativeTool.FFmpeg })
        {
            string? path = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_" + tool.ToString().ToUpperInvariant());
            if (path is null || !File.Exists(path))
            {
                Assert.Inconclusive($"Set DOVIFIXER_TEST_{tool.ToString().ToUpperInvariant()} to opt in with an existing executable.");
            }

            toolPaths[tool] = path;
        }

        var tools = new ToolCatalog();
        tools.Refresh(toolPaths.Select(p => new DependencyStatus(p.Key, DependencyState.Ready, p.Value, "test", "explicit test tool")));
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var files = new FileOperations();
        var identification = await runner.RunAsync(new(tools.GetPath(NativeTool.MkvMerge), new[] { "-J", source }, AllowWarnings: true), default);
        using var json = JsonDocument.Parse(identification.Output);
        int trackId = json.RootElement.GetProperty("tracks").EnumerateArray().Single(track => track.GetProperty("type").GetString() == "video").GetProperty("id").GetInt32();
        var media = new MediaInfo(files.Identify(source), DolbyVisionProfile.Profile7, "HEVC", trackId, 0, 0, null, null, null, 0, null, [new(trackId, "video", "HEVC", "", "", true, false, null)], 0, 0, null, identification.Output);
        var factory = new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance);
        await using var workspace = await factory.CreateAsync(media.Source.Length + (2L << 30), null, default);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var streamed = await new MediaProbe(tools, runner, files, NullLogger<MediaProbe>.Instance).AnalyzeAsync(media, AnalysisMethod.FullRpu, workspace, default);
        TimeSpan streamElapsed = stopwatch.Elapsed;
        bool streamedWithoutDisk = !File.Exists(workspace.File("inspection.hevc"));
        long streamScratch = Directory.GetFiles(workspace.DirectoryPath).Sum(path => new FileInfo(path).Length);
        stopwatch.Restart();
        var disk = await new MediaProbe(tools, new FailingPipelineRunner(runner), files, NullLogger<MediaProbe>.Instance).AnalyzeAsync(media, AnalysisMethod.FullRpu, workspace, default);
        TimeSpan diskElapsed = stopwatch.Elapsed;
        long diskScratch = Directory.GetFiles(workspace.DirectoryPath).Sum(path => new FileInfo(path).Length);
        Assert.AreEqual(disk, streamed, $"Stream {streamElapsed}; disk {diskElapsed}; scratch {streamScratch}/{diskScratch} bytes");
        Assert.IsTrue(streamedWithoutDisk, "The source used the disk fallback during streaming.");
        Assert.IsNull(streamed.Error, streamed.Error);
        Console.WriteLine($"Native source parity: {Path.GetFileName(source)}; {streamed.Layer}, {streamed.Frames} frames; stream {streamElapsed.TotalSeconds:F2} s, disk {diskElapsed.TotalSeconds:F2} s; scratch {streamScratch}/{diskScratch} bytes.");
    }

    [TestMethod]
    [TestCategory("NativeIntegration")]
    public async Task ExplicitDirectorySupportsHandleBoundBackupDeletion()
    {
        string? directory = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_DELETE_DIRECTORY");
        if (directory is null)
        {
            Assert.Inconclusive("Set DOVIFIXER_TEST_DELETE_DIRECTORY to test deletion of one newly created disposable file.");
        }

        string path = Path.Combine(directory, $".dovifixer-delete-test-{Guid.NewGuid():N}.bak.dovi_convert");
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync("DoViFixer disposable deletion test"u8.ToArray());
        }

        try
        {
            var files = new FileOperations();
            await files.DeleteAsync(files.Identify(path), default);
            Assert.IsFalse(File.Exists(path), path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    [TestCategory("NativeIntegration")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExplicitSourceConvertsAndVerifiesWithoutRenamingOriginal(bool safe)
    {
        string? source = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_SOURCE");
        if (source is null)
        {
            Assert.Inconclusive("Set DOVIFIXER_TEST_SOURCE to opt in to conversion of a read-only source into a temporary workspace.");
        }

        var tools = new ToolCatalog();
        foreach (var tool in DependencyRequirements.All)
        {
            string? path = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_" + tool.ToString().ToUpperInvariant());
            if (path is null || !File.Exists(path))
            {
                Assert.Inconclusive($"Set DOVIFIXER_TEST_{tool.ToString().ToUpperInvariant()} to an installed executable.");
            }

            tools.Refresh([new(tool, DependencyState.Ready, path, "test", "explicit test tool")]);
        }

        var files = new FileOperations();
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var probe = new MediaProbe(tools, runner, files, NullLogger<MediaProbe>.Instance);
        var processor = new VideoProcessor(tools, runner, TimeProvider.System, NullLogger<VideoProcessor>.Instance);
        var media = await probe.ProbeAsync(source, default);
        await using var lease = await files.AcquireReadLeaseAsync(media.Source, default);
        var factory = new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance);
        await using var workspace = await factory.CreateAsync(ConversionPolicy.ConversionScratchBytes(media.Source.Length), null, default);
        string input = workspace.File("copy.mkv");
        File.Copy(source, input);
        var copy = media with
        {
            Source = files.Identify(input)
        };
        var verifier = new MediaVerifier(probe, processor, tools, runner, NullLogger<MediaVerifier>.Instance);
        var dependencies = new DependencyService(new ReadyDetector(tools), null!, null!, tools, NullLogger<DependencyService>.Instance);
        var cache = new AnalysisCache(new StorageOptions(workspace.DirectoryPath), NullLogger<AnalysisCache>.Instance);
        var service = new ConversionService(dependencies, files, factory, processor, verifier, new OutputPublisher(NullLogger<OutputPublisher>.Instance, new DoViFixer.Infrastructure.Diagnostics.WindowsFileLockInspector()), new BackupArchiveStore(), NullLogger<ConversionService>.Instance, cache);
        var analysis = MediaClassifier.Classify(copy, await probe.AnalyzeAsync(copy, AnalysisMethod.FullRpu, workspace, default));
        string converted = files.PrepareOutputPath(input, null, " - DV P8.1.mkv");
        var result = await service.ExecuteAsync(new(Guid.NewGuid(), analysis, ConversionTarget.Profile81, converted, null, workspace.DirectoryPath, ConversionPolicy.ConversionScratchBytes(copy.Source.Length), "explicit native test", Safe: safe), null, default);
        Assert.AreEqual(OperationStatus.Completed, result.Status, result.Message);
        Assert.IsTrue(File.Exists(input));
        Assert.IsTrue(File.Exists(converted));
        Assert.AreEqual(copy.Source, files.Identify(input));
        Assert.IsFalse(File.Exists(input + ".bak.dovi_convert"));
        Assert.AreEqual(media.Source, files.Identify(source));
    }

    [TestMethod]
    [TestCategory("NativeIntegration")]
    public async Task NativeMetadataRecognizesProfile7Directory()
    {
        string? directory = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_PROFILE7_DIRECTORY");
        string? mediaInfo = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_MEDIAINFO");
        string? mkvMerge = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_MKVMERGE");
        if (directory is null || mediaInfo is null || mkvMerge is null)
        {
            Assert.Inconclusive("Set PROFILE7_DIRECTORY, MEDIAINFO and MKVMERGE with the DOVIFIXER_TEST_ prefix to opt in to metadata-only validation.");
        }

        var catalog = new ToolCatalog();
        catalog.Refresh(new[]
        {
            new DependencyStatus(NativeTool.MediaInfo, DependencyState.Ready, mediaInfo, "test", "explicit test tool"), new DependencyStatus(NativeTool.MkvMerge, DependencyState.Ready, mkvMerge, "test", "explicit test tool")
        });
        var probe = new MediaProbe(catalog, new ProcessRunner(NullLogger<ProcessRunner>.Instance), new FileOperations(), NullLogger<MediaProbe>.Instance);
        string[] paths = Directory.GetFiles(directory, "*.mkv");
        Assert.IsTrue(paths.Length > 0);
        foreach (string path in paths)
        {
            var media = await probe.ProbeAsync(path, default);
            Assert.AreEqual(DolbyVisionProfile.Profile7, media.Profile, path);
        }
    }

    [TestMethod]
    [TestCategory("NativeIntegration")]
    [DataRow(false, false, false, false)]
    [DataRow(true, false, false, false)]
    [DataRow(true, true, false, false)]
    [DataRow(true, false, true, false)]
    [DataRow(true, false, false, true)]
    [DataRow(true, true, false, true)]
    public async Task NativeFixtureConvertsBacksUpAndRestoresWithIdenticalBaseAndEnhancementPayloads(bool includeMetadata, bool safe, bool failStreaming, bool highFrameRate)
    {
        var toolPaths = new Dictionary<NativeTool, string>();
        foreach (var tool in new[]
        {
            NativeTool.MkvMerge,
            NativeTool.MkvExtract,
            NativeTool.MkvPropEdit,
            NativeTool.DoviTool,
            NativeTool.FFprobe,
            NativeTool.FFmpeg
        }

        )
        {
            string? path = Environment.GetEnvironmentVariable("DOVIFIXER_TEST_" + tool.ToString().ToUpperInvariant());
            if (path is null || !File.Exists(path))
            {
                Assert.Inconclusive($"Set DOVIFIXER_TEST_{tool.ToString().ToUpperInvariant()} to opt in with an existing executable.");
            }

            toolPaths[tool] = path;
        }

        var tools = new ToolCatalog();
        tools.Refresh(toolPaths.Select(p => new DependencyStatus(p.Key, DependencyState.Ready, p.Value, "test", "explicit test tool")));
        tools.Refresh(new[]
        {
            new DependencyStatus(NativeTool.MediaInfo, DependencyState.Ready, "fixture-mediainfo", "fixture", "fixture")
        });
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var files = new FileOperations();
        var factory = new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance);
        await using var workspace = await factory.CreateAsync(16 * 1024 * 1024, null, default);
        string input = workspace.File("source, (é שלום test).mkv");
        string rawFixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "regular_start_code_4_muxed_el.hevc");
        string profile7 = workspace.File("profile7.hevc");
        await runner.RunAsync(new(tools.GetPath(NativeTool.DoviTool), new[]
        {
            "-m", "1", "convert", rawFixture, "-o", profile7
        }), default);
        var muxArguments = new List<string>
        {
            "-o",
            input,
            "--language",
            "0:eng",
            "--display-dimensions",
            "0:512x144",
            "--original-flag",
            "0:1",
            "--color-primaries",
            "0:9",
            "--color-transfer-characteristics",
            "0:16",
            "--max-content-light",
            "0:1000"
        };
        if (!includeMetadata)
        {
            // Exercise legacy track language tags without altering chapter/tag XML fixtures.
            muxArguments.Insert(0, "--disable-language-ietf");
        }

        if (includeMetadata)
        {
            string tags = workspace.File("input-video-tags.xml");
            await File.WriteAllTextAsync(tags, "<Tags><Tag><Targets/><Simple><Name>COMMENT</Name><String>Video annotation</String></Simple></Tag></Tags>");
            muxArguments.AddRange(new[]
            {
                "--tags", "0:" + tags
            });
        }

        muxArguments.Add(profile7);
        if (includeMetadata)
        {
            string audio = workspace.File("audio.wav");
            using (var writer = new BinaryWriter(File.Create(audio)))
            {
                const int samples = 48000 * 11;
                writer.Write("RIFF"u8);
                writer.Write(36 + samples * 2);
                writer.Write("WAVEfmt "u8);
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(48000);
                writer.Write(96000);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write("data"u8);
                writer.Write(samples * 2);
                writer.Write(new byte[samples * 2]);
            }

            string subtitles = workspace.File("subtitles.srt");
            await File.WriteAllTextAsync(subtitles, "1\n00:00:01,000 --> 00:00:03,000\nFixture subtitle שלום\n");
            string chapters = workspace.File("input-chapters.xml");
            await File.WriteAllTextAsync(chapters, "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Chapters><EditionEntry><ChapterAtom><ChapterTimeStart>00:00:00.000</ChapterTimeStart><ChapterDisplay><ChapterString>Test chapter</ChapterString><ChapterLanguage>eng</ChapterLanguage></ChapterDisplay></ChapterAtom></EditionEntry></Chapters>");
            string attachment = workspace.File("attachment.txt");
            await File.WriteAllTextAsync(attachment, "Attachment fixture");
            muxArguments.AddRange(new[]
            {
                "--title", "Fixture title", "--chapters", chapters, "--attachment-mime-type", "text/plain", "--attach-file", attachment, "--language", "0:en", "--track-name", "0:Test audio", audio, "--language", "0:he", "--track-name", "0:Test subtitles", "--default-track-flag", "0:0", subtitles
            });
        }

        if (highFrameRate)
        {
            muxArguments.InsertRange(0, ["--default-duration", "0:60fps"]);
        }
        await runner.RunAsync(new(tools.GetPath(NativeTool.MkvMerge), muxArguments), default);
        var identification = await runner.RunAsync(new(tools.GetPath(NativeTool.MkvMerge), new[]
        {
            "-J", input
        }), default);
        // Synthetic MediaInfo schema for this fixed public fixture; this test exercises native processing, not the MediaInfo executable.
        string mi = """
            {"media":{"track":[{"@type":"Video","Format":"HEVC","Width":"256","Height":"144","FrameCount":"259",
             "FrameRate":"23.976","Duration":"10.803","HDR_Format":"Dolby Vision","HDR_Format_Profile":"dvhe.07.06","MaxCLL":"1000"}]}}
            """;
        if (highFrameRate)
        {
            mi = mi.Replace("23.976", "60.000").Replace("10.803", "4.317");
        }
        var media = MediaMetadataParser.Parse(files.Identify(input), identification.Output, mi);
        await using var sourceLease = await files.AcquireReadLeaseAsync(media.Source, default);
        var processor = new VideoProcessor(tools, failStreaming ? new FailingPipelineRunner(runner) : runner, TimeProvider.System, NullLogger<VideoProcessor>.Instance);
        var manifest = await processor.ExtractBackupAsync(media, workspace, default);
        string archive = workspace.File("fixture.dovi");
        var archiveStore = new BackupArchiveStore();
        await archiveStore.WriteAsync(archive, manifest, workspace, default);
        string output = workspace.File("converted.partial");
        var progress = new RecordingProgress();
        await processor.ConvertAsync(media, ConversionTarget.Profile81, workspace, output, progress, Guid.NewGuid(), default, safe);
        foreach (string stage in safe || failStreaming ? new[]
        {
            "Extracting video",
            "Remuxing"
        }

        : new[]
        {
            "Remuxing"
        }

        )
        {
            Assert.IsTrue(progress.Values.Any(p => p.Stage == stage && p.Percent is >= 0 and < 100), stage + " native progress");
            Assert.IsTrue(progress.Values.Any(p => p.Stage == stage && p.Percent == 100), stage + " completion");
        }

        Assert.IsTrue(new FileInfo(output).Length > 0);
        var convertedIdentification = await runner.RunAsync(new(tools.GetPath(NativeTool.MkvMerge), new[]
        {
            "-J", output
        }), default);
        using (var a = JsonDocument.Parse(identification.Output))
        using (var b = JsonDocument.Parse(convertedIdentification.Output))
        {
            if (highFrameRate)
            {
                Assert.AreEqual(16666666L, b.RootElement.GetProperty("tracks")[0].GetProperty("properties").GetProperty("default_duration").GetInt64());
            }
            var changed = MkvVideoMetadata.Differences(a.RootElement.GetProperty("tracks")[0].GetProperty("properties"), b.RootElement.GetProperty("tracks")[0].GetProperty("properties")).ToArray();
            Assert.AreEqual(0, changed.Length, string.Join(", ", changed.Select(p => p + ": " + a.RootElement.GetProperty("tracks")[0].GetProperty("properties").GetProperty(p) + " -> " + MediaMetadataParser.Text(b.RootElement.GetProperty("tracks")[0].GetProperty("properties"), p))));
        }

        await using var restorationWorkspace = await factory.CreateAsync(16 * 1024 * 1024, null, default);
        var readManifest = await archiveStore.ReadAsync(archive, restorationWorkspace, false, default);
        var convertedMedia = MediaMetadataParser.Parse(files.Identify(output), convertedIdentification.Output, mi)with
        {
            Profile = DolbyVisionProfile.Profile81
        };
        string beforeTimestamps = restorationWorkspace.File("before.txt");
        string afterTimestamps = restorationWorkspace.File("after.txt");
        await runner.RunAsync(new(tools.GetPath(NativeTool.MkvExtract), new[]
        {
            input, "timestamps_v2", "0:" + beforeTimestamps
        }), default);
        await runner.RunAsync(new(tools.GetPath(NativeTool.MkvExtract), new[]
        {
            output, "timestamps_v2", "0:" + afterTimestamps
        }), default);
        Assert.IsTrue(await MediaVerifier.TimestampsMatchAsync(beforeTimestamps, afterTimestamps, default));
        string restored = restorationWorkspace.File("restored.partial");
        await processor.RestoreAsync(convertedMedia, readManifest, restorationWorkspace, restored, default);
        Assert.IsTrue(new FileInfo(restored).Length > 0);
        var restoredMedia = media with
        {
            Source = files.Identify(restored)
        };
        await using var verificationWorkspace = await factory.CreateAsync(16 * 1024 * 1024, null, default);
        var restoredManifest = await processor.ExtractBackupAsync(restoredMedia, verificationWorkspace, default);
        Assert.AreEqual(manifest.BaseLayerSha256, restoredManifest.BaseLayerSha256);
        Assert.AreEqual(manifest.EnhancementLayerSha256, restoredManifest.EnhancementLayerSha256);
        // Verify the produced RPU bitstream independently of the requested command mode.
        string rpu = verificationWorkspace.File("converted.rpu");
        string convertedRaw = verificationWorkspace.File("converted.hevc");
        await processor.ExtractVideoAsync(convertedMedia, convertedRaw, default);
        await runner.RunAsync(new(tools.GetPath(NativeTool.DoviTool), new[]
        {
            "extract-rpu", convertedRaw, "-o", rpu
        }), default);
        await runner.RunAsync(new(tools.GetPath(NativeTool.DoviTool), new[]
        {
            "export", "-i", "converted.rpu", "-d", "all=converted.json"
        }, verificationWorkspace.DirectoryPath), default);
        await using var json = File.OpenRead(verificationWorkspace.File("converted.json"));
        using var parsed = await JsonDocument.ParseAsync(json);
        Assert.AreEqual(259, parsed.RootElement.GetArrayLength());
        Assert.IsTrue(parsed.RootElement.EnumerateArray().All(r => r.GetProperty("dovi_profile").GetInt32() == 8));
        await using var hdrWorkspace = await factory.CreateAsync(16 * 1024 * 1024, null, default);
        string hdrOutput = hdrWorkspace.File("hdr10.partial");
        await processor.ConvertAsync(media, ConversionTarget.Hdr10, hdrWorkspace, hdrOutput, null, Guid.NewGuid(), default, safe);
        string hdrRaw = hdrWorkspace.File("hdr10.hevc");
        string hdrClean = hdrWorkspace.File("hdr10-clean.hevc");
        await processor.ExtractVideoAsync(media with
        {
            Source = files.Identify(hdrOutput)
        }, hdrRaw, default);
        await processor.RunDoviAsync(new[]
        {
            "remove", hdrRaw, "-o", hdrClean
        }, default);
        Assert.AreEqual(manifest.BaseLayerSha256, await VideoProcessor.HashAsync(hdrClean, default));
        var noRpu = await runner.RunAsync(new(tools.GetPath(NativeTool.DoviTool), new[]
        {
            "extract-rpu", hdrRaw, "-o", hdrWorkspace.File("absent.rpu")
        }, AcceptedExitCodes: new[]
        {
            0, 1
        }), default);
        Assert.AreEqual(1, noRpu.ExitCode);
        Assert.AreEqual("Error: No RPU was found in input file", noRpu.Error.Trim());
        // MediaInfo is a controlled output fixture here; all processing, ffprobe counting,
        // timestamp extraction and payload verification execute real native tools.
        var mediaInfoFixtures = new Dictionary<string, string>
        {
            [input] = mi,
            [output] = mi.Replace("dvhe.07.06", "dvhe.08.06").Replace("\"MaxCLL\"", "\"HDR_Format_Compatibility\":\"HDR10\",\"MaxCLL\""),
            [restored] = mi,
            [hdrOutput] = mi.Replace("Dolby Vision", "SMPTE ST 2086").Replace("dvhe.07.06", "")
        };
        var metadataRunner = new FixtureMediaInfoRunner(runner, mediaInfoFixtures);
        var probe = new MediaProbe(tools, metadataRunner, files, NullLogger<MediaProbe>.Instance);
        var verifier = new MediaVerifier(probe, processor, tools, metadataRunner, NullLogger<MediaVerifier>.Instance);
        foreach (var(targetPath, targetProfile, sourceMedia)in new[]
        {
            (output, DolbyVisionProfile.Profile81, media),
            (restored, DolbyVisionProfile.Profile7, convertedMedia),
            (hdrOutput, DolbyVisionProfile.None, media)
        }

        )
        {
            await using var checkWorkspace = await factory.CreateAsync(16 * 1024 * 1024, null, default);
            var failures = await verifier.VerifyAsync(sourceMedia, targetPath, targetProfile, checkWorkspace, default);
            Assert.AreEqual(0, failures.Count, string.Join("; ", failures.Select(f => f.Message)));
        }

        // Exercise the complete conversion workflow, including verification fallback,
        // original naming, archive retention, and deletion after publication.
        foreach (var target in new[]
        {
            ConversionTarget.Profile81,
            ConversionTarget.Hdr10
        }

        )
        {
            string serviceInput = workspace.File("service-" + target + ".mkv");
            File.Copy(input, serviceInput);
            string targetJson = target == ConversionTarget.Profile81 ? mediaInfoFixtures[output] : mediaInfoFixtures[hdrOutput];
            var serviceRunner = new FixtureMediaInfoRunner(runner, mediaInfoFixtures, targetJson);
            var serviceProbe = new MediaProbe(tools, serviceRunner, files, NullLogger<MediaProbe>.Instance);
            var serviceProcessor = new VideoProcessor(tools, failStreaming ? new FailingPipelineRunner(runner) : runner, TimeProvider.System, NullLogger<VideoProcessor>.Instance);
            var serviceVerifier = new MediaVerifier(serviceProbe, serviceProcessor, tools, serviceRunner, NullLogger<MediaVerifier>.Instance);
            var dependencies = new DependencyService(new ReadyDetector(tools), null!, null!, tools, NullLogger<DependencyService>.Instance);
            var cache = new AnalysisCache(new StorageOptions(workspace.DirectoryPath), NullLogger<AnalysisCache>.Instance);
            var service = new ConversionService(dependencies, files, factory, serviceProcessor, serviceVerifier, new OutputPublisher(NullLogger<OutputPublisher>.Instance, new DoViFixer.Infrastructure.Diagnostics.WindowsFileLockInspector()), archiveStore, NullLogger<ConversionService>.Instance, cache);
            var sourceMedia = media with
            {
                Source = files.Identify(serviceInput)
            };
            var analysis = MediaClassifier.Classify(sourceMedia, new(AnalysisMethod.FullRpu, EnhancementLayer.Mel, 259, null, 1, 1));
            string serviceArchive = Path.ChangeExtension(serviceInput, ".dovi");
            string serviceOutput = safe ? files.PrepareOutputPath(serviceInput, null, target == ConversionTarget.Profile81 ? " - DV P8.1.mkv" : " - HDR10.mkv") : serviceInput;
            var result = await service.ExecuteAsync(new(Guid.NewGuid(), analysis, target, serviceOutput, serviceArchive, workspace.DirectoryPath, 16 * 1024 * 1024, "fixture", Safe: safe, DeleteBackup: !safe), null, default);
            Assert.AreEqual(OperationStatus.Completed, result.Status, result.Message);
            Assert.IsTrue(File.Exists(serviceInput));
            Assert.IsTrue(File.Exists(serviceArchive));
            Assert.IsTrue(File.Exists(serviceOutput));
            Assert.AreEqual(manifest.BaseLayerSha256, await cache.ReadBaseLayerHashAsync(files.Identify(serviceOutput), default));
            Assert.IsFalse(File.Exists(serviceInput + ".bak.dovi_convert"));
            if (safe)
            {
                Assert.AreEqual(sourceMedia.Source, files.Identify(serviceInput));
                CollectionAssert.AreEqual(await File.ReadAllBytesAsync(input), await File.ReadAllBytesAsync(serviceInput));
            }
        }
    }

    private sealed class ReadyDetector(IToolCatalog catalog) : IDependencyDetector
    {
        public Task<DependencyReport> DetectAsync(IReadOnlyList<NativeTool> tools, CancellationToken cancellationToken, bool skipConfiguredPaths = false) => Task.FromResult(new DependencyReport(tools.Select(t => new DependencyStatus(t, DependencyState.Ready, catalog.GetPath(t), "test", "fixture")).ToArray()));
        public Task<DependencyStatus> ValidatePathAsync(NativeTool tool, string path, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FailingPipelineRunner(IProcessRunner native) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken) => native.RunAsync(request, cancellationToken);
        public Task PipeAsync(ProcessRequest producer, ProcessRequest consumer, CancellationToken cancellationToken) => throw new IOException("Simulated streaming failure");
    }

    private sealed class FixtureMediaInfoRunner(IProcessRunner native, IReadOnlyDictionary<string, string> fixtures, string? defaultJson = null) : IProcessRunner
    {
        public Task PipeAsync(ProcessRequest producer, ProcessRequest consumer, CancellationToken cancellationToken) => native.PipeAsync(producer, consumer, cancellationToken);
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken) => request.Executable == "fixture-mediainfo" ? Task.FromResult(new ProcessResult(0, fixtures.TryGetValue(request.Arguments[^1], out var json) ? json : defaultJson ?? throw new InvalidOperationException("Missing MediaInfo fixture"), "")) : native.RunAsync(request, cancellationToken);
    }

    private sealed class RecordingProgress : IProgress<DoViFixer.Application.Operations.OperationProgress>
    {
        public List<DoViFixer.Application.Operations.OperationProgress> Values
        {
            get;
        }
        = [];

        public void Report(DoViFixer.Application.Operations.OperationProgress value) => Values.Add(value);
    }
}
