using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using DoViFixer.Application.Abstractions;
using DoViFixer.Application.Dependencies;
using DoViFixer.Application.Operations;
using DoViFixer.Application.Settings;
using DoViFixer.Domain.Analysis;
using DoViFixer.Domain.Media;
using DoViFixer.Infrastructure.Archives;
using DoViFixer.Infrastructure.Configuration;
using DoViFixer.Infrastructure.Dependencies;
using DoViFixer.Infrastructure.FileSystem;
using DoViFixer.Infrastructure.MediaTools;
using DoViFixer.Infrastructure.MediaTools.DoviTool;
using DoViFixer.Infrastructure.MediaTools.Processes;
using DoViFixer.Infrastructure.TemporaryStorage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DoViFixer.Infrastructure.Tests;
[TestClass]
public sealed class InfrastructureTests
{
    [TestMethod]
    [DataRow(16666666L, 17000000L)]
    [DataRow(41708333L, 42000000L)]
    public void VideoMetadataRejectsRoundedDefaultFrameDuration(long sourceDuration, long outputDuration)
    {
        using var source = JsonDocument.Parse($"{{\"default_duration\":{sourceDuration}}}");
        using var output = JsonDocument.Parse($"{{\"default_duration\":{outputDuration}}}");
        CollectionAssert.AreEqual(new[] { "default_duration" }, MkvVideoMetadata.Differences(source.RootElement, output.RootElement).ToArray());
        Assert.IsEmpty(MkvVideoMetadata.Differences(source.RootElement, source.RootElement));
    }

    [TestMethod]
    public void TagComparisonIgnoresOrderAndRedundantLanguageButPreservesMeaning()
    {
        var original = System.Xml.Linq.XDocument.Parse("<Tags><Tag><Targets><TrackUID>1</TrackUID><TargetType>MOVIE</TargetType></Targets><Simple><Name>SOURCE_ID</Name><TagLanguage>eng</TagLanguage><String>001011</String></Simple></Tag></Tags>");
        var remuxed = System.Xml.Linq.XDocument.Parse("<Tags><Tag><Targets><TargetType>MOVIE</TargetType><TrackUID>1</TrackUID></Targets><Simple><Name>SOURCE_ID</Name><TagLanguage>eng</TagLanguage><String>001011</String><TagLanguageIETF>en</TagLanguageIETF></Simple></Tag></Tags>");
        MediaVerifier.CanonicalizeTags(original);
        MediaVerifier.CanonicalizeTags(remuxed);
        Assert.AreEqual(original.ToString(), remuxed.ToString());
        remuxed.Descendants("String").Single().Value = "changed";
        Assert.AreNotEqual(original.ToString(), remuxed.ToString());
        remuxed.Descendants("String").Single().Value = "001011";
        remuxed.Descendants("Simple").Single().Add(new System.Xml.Linq.XElement("TagLanguageIETF", "fr"));
        MediaVerifier.CanonicalizeTags(remuxed);
        Assert.AreNotEqual(original.ToString(), remuxed.ToString());
    }

    [TestMethod]
    public void TagComparisonIgnoresUndeterminedLanguageAddedByRemux()
    {
        // mkvmerge adds TagLanguageIETF "und" when it re-applies a tag stored without a language, such as a Blu-ray SOURCE_ID statistic.
        var original = System.Xml.Linq.XDocument.Parse("<Tags><Tag><Targets><TrackUID>1</TrackUID></Targets><Simple><Name>SOURCE_ID</Name><String>001011</String></Simple></Tag></Tags>");
        var remuxed = System.Xml.Linq.XDocument.Parse("<Tags><Tag><Targets><TrackUID>1</TrackUID></Targets><Simple><Name>SOURCE_ID</Name><String>001011</String><TagLanguageIETF>und</TagLanguageIETF></Simple></Tag></Tags>");
        MediaVerifier.CanonicalizeTags(original);
        MediaVerifier.CanonicalizeTags(remuxed);
        Assert.AreEqual(original.ToString(), remuxed.ToString());
        var english = System.Xml.Linq.XDocument.Parse("<Tags><Tag><Targets><TrackUID>1</TrackUID></Targets><Simple><Name>SOURCE_ID</Name><String>001011</String><TagLanguage>eng</TagLanguage><TagLanguageIETF>und</TagLanguageIETF></Simple></Tag></Tags>");
        MediaVerifier.CanonicalizeTags(english);
        Assert.AreEqual("und", english.Descendants("TagLanguageIETF").Single().Value, "An undetermined IETF language must not be dropped when the legacy language names one.");
    }

    [TestMethod]
    public async Task RestoreOriginalRevalidatesBackupAndRefusesCollisions()
    {
        string source = Path.Combine(directory, "Recovery.mkv");
        await File.WriteAllTextAsync(source, "original");
        var backup = files.RenameOriginal(files.Identify(source));
        Assert.ThrowsExactly<IOException>(() => files.RestoreOriginal(backup with
        {
            Length = 1
        }, source));
        Assert.ThrowsExactly<InvalidOperationException>(() => files.RestoreOriginal(backup, source + ".other"));
        await File.WriteAllTextAsync(source, "unrelated");
        Assert.ThrowsExactly<System.ComponentModel.Win32Exception>(() => files.RestoreOriginal(backup, source));
        Assert.AreEqual("unrelated", await File.ReadAllTextAsync(source));
        Assert.AreEqual("original", await File.ReadAllTextAsync(backup.Path));
        File.Delete(source);
        files.RestoreOriginal(backup, source);
        Assert.AreEqual("original", await File.ReadAllTextAsync(source));
        Assert.IsFalse(File.Exists(backup.Path));
    }

    [TestMethod]
    public async Task OriginalRenameRevalidatesIdentityAndNeverOverwritesBackup()
    {
        string source = Path.Combine(directory, "Movie.mkv");
        await File.WriteAllTextAsync(source, "original");
        var identity = files.Identify(source);
        Assert.ThrowsExactly<IOException>(() => files.RenameOriginal(identity with
        {
            Length = 1
        }));
        Assert.IsTrue(File.Exists(source));
        var backup = files.RenameOriginal(identity);
        Assert.IsFalse(File.Exists(source));
        Assert.AreEqual("original", await File.ReadAllTextAsync(backup.Path));
        await File.WriteAllTextAsync(source, "new original");
        Assert.ThrowsExactly<System.ComponentModel.Win32Exception>(() => files.RenameOriginal(files.Identify(source)));
        Assert.AreEqual("original", await File.ReadAllTextAsync(backup.Path));
        Assert.AreEqual("new original", await File.ReadAllTextAsync(source));
    }

    [TestMethod]
    public async Task ConversionOutputAllowsOnlyOwnSourceAndCreatesOutputDirectory()
    {
        string source = Path.Combine(directory, "Movie.mkv");
        await File.WriteAllTextAsync(source, "original");
        Assert.AreEqual(source, files.PrepareOutputPath(source, null, ".mkv", true));
        string outputDirectory = Path.Combine(directory, "new-output");
        string output = files.PrepareOutputPath(source, outputDirectory, ".mkv", true);
        Assert.IsTrue(Directory.Exists(outputDirectory));
        await File.WriteAllTextAsync(output, "existing");
        Assert.AreEqual(output, Assert.ThrowsExactly<OutputExistsException>(() => files.PrepareOutputPath(source, outputDirectory, ".mkv", true)).Path);
    }

    [TestMethod]
    public async Task ExistingConversionOutputIsReplacedOrKeptBesideANumberedOutput()
    {
        string source = Path.Combine(directory, "title_t01.mkv");
        await File.WriteAllTextAsync(source, "original");
        string output = Path.Combine(directory, "title_t01 - DV P8.1.mkv");
        await File.WriteAllTextAsync(output, "existing");
        await File.WriteAllTextAsync(Path.Combine(directory, "title_t01 - DV P8.1 (1).mkv"), "existing too");
        Assert.AreEqual(output, files.PrepareOutputPath(source, null, " - DV P8.1.mkv", existing: ExistingOutputHandling.Replace));
        Assert.AreEqual(Path.Combine(directory, "title_t01 - DV P8.1 (2).mkv"), files.PrepareOutputPath(source, null, " - DV P8.1.mkv", existing: ExistingOutputHandling.KeepBoth));
        Assert.AreEqual(Path.Combine(directory, "title_t01.dovi"), files.PrepareOutputPath(source, null, ".dovi", existing: ExistingOutputHandling.KeepBoth), "A free path needs no number.");
        Assert.ThrowsExactly<IOException>(() => files.PrepareOutputPath(source, null, ".mkv", existing: ExistingOutputHandling.Replace), "The source is never replaced.");
    }

    [TestMethod]
    public async Task PublisherReplacesAnExistingOutputOnlyWhenAsked()
    {
        string output = Path.Combine(directory, "movie.mkv");
        await File.WriteAllTextAsync(output, "existing");
        var publisher = new OutputPublisher(NullLogger<OutputPublisher>.Instance, new DoViFixer.Infrastructure.Diagnostics.WindowsFileLockInspector());
        Assert.ThrowsExactly<DoViFixer.Application.Diagnostics.OperationFailureException>(() => publisher.Stage(output));
        await using (var staged = publisher.Stage(output, replaceExisting: true))
        {
            await File.WriteAllTextAsync(staged.Path, "verified");
            Assert.AreEqual("existing", await File.ReadAllTextAsync(output), "The existing file stays until publication.");
            await staged.PublishAsync(default);
        }

        Assert.AreEqual("verified", await File.ReadAllTextAsync(output));
    }

    [TestMethod]
    public async Task PipelineTransportsBinaryAndRejectsProducerFailure()
    {
        string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        string output = Path.Combine(directory, "binary.bin");
        ProcessRequest Request(string script) => new(shell, ["-NoProfile", "-NonInteractive", "-Command", script]);
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var producer = Request("$s=[Console]::OpenStandardOutput(); $s.Write([byte[]](0,255,128,13,10),0,5)");
        var consumer = Request("$s=[IO.File]::Create('" + output.Replace("'", "''") + "'); try { [Console]::OpenStandardInput().CopyTo($s) } finally { $s.Dispose() }");
        await runner.PipeAsync(producer, consumer, default);
        CollectionAssert.AreEqual(new byte[]
        {
            0, 255, 128, 13, 10
        }, await File.ReadAllBytesAsync(output));
        await Assert.ThrowsExactlyAsync<DoViFixer.Application.Diagnostics.OperationFailureException>(() => runner.PipeAsync(Request("exit 7"), consumer, default));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAsync<OperationCanceledException>(() => runner.PipeAsync(Request("Start-Sleep -Seconds 60"), consumer, cancellation.Token));
    }

    private string directory = null!;
    private readonly FileOperations files = new();
    [TestInitialize]
    public void Initialize()
    {
        directory = Path.Combine(Path.GetTempPath(), "DoViFixer-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        // A file a tool process just closed can stay locked for a moment, for example while antivirus scans it.
        for (int attempt = 1; Directory.Exists(directory); attempt++)
        {
            try
            {
                Directory.Delete(directory, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(250);
            }
        }
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, 2)]
    [DataRow(2, 3)]
    [DataRow(100, 3)]
    public void FolderSearchDepthLimitsNestedMediaDiscovery(int depth, int expectedCount)
    {
        string child = Directory.CreateDirectory(Path.Combine(directory, "Child")).FullName;
        string grandchild = Directory.CreateDirectory(Path.Combine(child, "Grandchild")).FullName;
        foreach (string folder in new[] { directory, child, grandchild })
        {
            File.WriteAllText(Path.Combine(folder, "Movie.mkv"), "media");
        }
        Assert.HasCount(expectedCount, files.Discover(directory, depth));
    }

    [TestMethod]
    public void SupportedDiscoveryInputsAcceptMkvAndFoldersWithoutThrowingForOtherFiles()
    {
        string movie = Path.Combine(directory, "Movie.MKV");
        string unsupported = Path.Combine(directory, "Movie.mp4");
        File.WriteAllText(movie, "media");
        File.WriteAllText(unsupported, "media");
        string folder = Directory.CreateDirectory(Path.Combine(directory, "Folder.mp4")).FullName;
        Assert.IsTrue(files.IsSupportedInput(movie));
        Assert.IsTrue(files.IsSupportedInput(folder));
        Assert.IsFalse(files.IsSupportedInput(unsupported));
        Assert.IsFalse(files.IsSupportedInput(Path.Combine(directory, "Missing")));
        Assert.IsFalse(files.IsSupportedInput(""));
        Assert.IsFalse(files.IsSupportedInput("invalid\0path"));
        CollectionAssert.AreEqual(new[] { movie }, files.Discover(directory, 100).ToArray());
    }

    [TestMethod]
    public async Task TemporaryDirectorySettingCreatesMissingParentsAndPreservesExistingContents()
    {
        var service = CreateSettingsService();
        string path = Path.Combine(directory, "missing", "scratch");
        await service.SetTemporaryDirectoryAsync(path, default);
        Assert.IsTrue(Directory.Exists(path));
        Assert.AreEqual(Path.GetFullPath(path), (await service.ReadAsync(default)).TemporaryDirectory);
        Assert.AreEqual(0, Directory.GetFileSystemEntries(path).Length);
        string existing = Path.Combine(path, "keep.txt");
        await File.WriteAllTextAsync(existing, "keep");
        await service.SetTemporaryDirectoryAsync(path, default);
        Assert.AreEqual("keep", await File.ReadAllTextAsync(existing));
        Assert.AreEqual(1, Directory.GetFileSystemEntries(path).Length);
    }

    [TestMethod]
    public async Task InvalidOrCancelledTemporaryDirectorySettingPreservesSavedValue()
    {
        var service = CreateSettingsService();
        await service.SetTemporaryDirectoryAsync(directory, default);
        string file = Path.Combine(directory, "file.txt");
        await File.WriteAllTextAsync(file, "keep");
        await Assert.ThrowsExactlyAsync<IOException>(() => service.SetTemporaryDirectoryAsync(file, default));
        Assert.AreEqual(directory, (await service.ReadAsync(default)).TemporaryDirectory);
        Assert.AreEqual("keep", await File.ReadAllTextAsync(file));
        string cancelled = Path.Combine(directory, "cancelled");
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => service.SetTemporaryDirectoryAsync(cancelled, new CancellationToken(true)));
        Assert.IsFalse(Directory.Exists(cancelled));
        Assert.AreEqual(directory, (await service.ReadAsync(default)).TemporaryDirectory);
    }

    private SettingsService CreateSettingsService()
    {
        var options = new StorageOptions(Path.Combine(directory, "settings"));
        var store = new SettingsStore(options, NullLogger<SettingsStore>.Instance);
        var processes = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var detector = new DependencyDetector(store, options, processes, NullLogger<DependencyDetector>.Instance);
        return new SettingsService(store, detector, new ToolCatalog(), files, NullLogger<SettingsService>.Instance);
    }

    [TestMethod]
    public void UserPathAppendPreservesEntriesAndAvoidsEquivalentDuplicates()
    {
        string app = Path.Combine(directory, "App Folder");
        string original = @"%SystemRoot%\System32;C:\Other";
        Assert.AreEqual(original + ";" + app, UserPathRegistration.AppendDirectory(original, app));
        Assert.AreEqual(app, UserPathRegistration.AppendDirectory(null, app));
        Assert.AreEqual(original + ";" + app, UserPathRegistration.AppendDirectory(original + ";", app));
        string duplicate = original + ";\"" + app.ToUpperInvariant() + "\\\";C:\\Keep";
        Assert.AreEqual(duplicate, UserPathRegistration.AppendDirectory(duplicate, app));
        string variable = @"%SystemRoot%\System32;C:\Keep";
        Assert.AreEqual(variable, UserPathRegistration.AppendDirectory(variable, Path.Combine(Environment.GetEnvironmentVariable("SystemRoot")!, "System32")));
    }

    [TestMethod]
    public void UserPathCancellationDoesNotChangeEnvironment()
    {
        var registration = new UserPathRegistration(NullLogger<UserPathRegistration>.Instance);
        string? saved = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User);
        string? process = Environment.GetEnvironmentVariable("Path");
        Assert.ThrowsExactly<OperationCanceledException>(() => registration.AddDirectory(directory, new CancellationToken(true)));
        Assert.AreEqual(saved, Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User));
        Assert.AreEqual(process, Environment.GetEnvironmentVariable("Path"));
    }

    [TestMethod]
    public async Task ArchiveRoundTripsAndLegacyNeedsExplicitChoice()
    {
        var factory = new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance);
        await using var writeWorkspace = await factory.CreateAsync(0, directory, default);
        await File.WriteAllTextAsync(writeWorkspace.File("el.hevc"), "test enhancement payload");
        string hash = await VideoProcessor.HashAsync(writeWorkspace.File("el.hevc"), default);
        var manifest = new ArchiveManifest(1, "movie.mkv", new string ('A', 64), hash, new FileInfo(writeWorkspace.File("el.hevc")).Length, 24, DateTimeOffset.UnixEpoch);
        var archive = new BackupArchiveStore();
        string path = Path.Combine(directory, "movie.dovi");
        await archive.WriteAsync(path, manifest, writeWorkspace, default);
        Assert.AreEqual(manifest, await archive.ReadManifestAsync(path, default));
        await using var readWorkspace = await factory.CreateAsync(0, directory, default);
        Assert.AreEqual(manifest, await archive.ReadAsync(path, readWorkspace, false, default));
        Assert.AreEqual(hash, await VideoProcessor.HashAsync(readWorkspace.File("el.hevc"), default));
        string legacy = Path.Combine(directory, "legacy.dovi");
        await WriteTarAsync(legacy, ("el.hevc", "payload"));
        Assert.IsNull(await archive.ReadManifestAsync(legacy, default));
        await using var legacyWorkspace = await factory.CreateAsync(0, directory, default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => archive.ReadAsync(legacy, legacyWorkspace, false, default));
        await using var allowedWorkspace = await factory.CreateAsync(0, directory, default);
        Assert.IsNull(await archive.ReadAsync(legacy, allowedWorkspace, true, default));
    }

    [TestMethod]
    [DataRow("../el.hevc")]
    [DataRow("C:/escape.hevc")]
    [DataRow("unexpected.txt")]
    public async Task ArchiveRejectsUnexpectedAndTraversalEntries(string name)
    {
        string archive = Path.Combine(directory, "bad.dovi");
        await WriteTarAsync(archive, (name, "payload"));
        var factory = new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance);
        await using var workspace = await factory.CreateAsync(0, directory, default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new BackupArchiveStore().ReadAsync(archive, workspace, true, default));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new BackupArchiveStore().ReadManifestAsync(archive, default));
    }

    [TestMethod]
    public async Task ArchiveRejectsHashMismatchAndDuplicatePayload()
    {
        string archive = Path.Combine(directory, "bad.dovi");
        var manifest = new ArchiveManifest(1, "source", new string ('A', 64), new string ('B', 64), 7, 1, DateTimeOffset.UnixEpoch);
        await WriteTarAsync(archive, ("el.hevc", "payload"), ("manifest.json", JsonSerializer.Serialize(manifest)));
        Assert.AreEqual(manifest, await new BackupArchiveStore().ReadManifestAsync(archive, default), "Discovery reads pairing metadata; restore must still verify payload integrity.");
        var factory = new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance);
        await using var workspace = await factory.CreateAsync(0, directory, default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new BackupArchiveStore().ReadAsync(archive, workspace, false, default));
        string duplicate = Path.Combine(directory, "duplicate.dovi");
        await WriteTarAsync(duplicate, ("el.hevc", "first"), ("el.hevc", "second"));
        await using var another = await factory.CreateAsync(0, directory, default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new BackupArchiveStore().ReadAsync(duplicate, another, true, default));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new BackupArchiveStore().ReadManifestAsync(duplicate, default));
    }

    [TestMethod]
    public async Task ArchiveReportsMalformedManifestAsInvalidData()
    {
        string archive = Path.Combine(directory, "malformed.dovi");
        await WriteTarAsync(archive, ("el.hevc", "payload"), ("manifest.json", "{"));
        var store = new BackupArchiveStore();
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.ReadManifestAsync(archive, default));
        Assert.IsInstanceOfType<JsonException>(error.InnerException);
        var factory = new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance);
        await using var workspace = await factory.CreateAsync(0, directory, default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.ReadAsync(archive, workspace, true, default));
    }

    [TestMethod]
    public async Task PublisherRejectsCollisionThatAppearsAfterStaging()
    {
        string output = Path.Combine(directory, "movie.mkv");
        var publisher = new OutputPublisher(NullLogger<OutputPublisher>.Instance, new DoViFixer.Infrastructure.Diagnostics.WindowsFileLockInspector());
        await using (var staged = publisher.Stage(output))
        {
            Assert.IsFalse(staged.Path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase));
            await File.WriteAllTextAsync(staged.Path, "new");
            await File.WriteAllTextAsync(output, "existing");
            await Assert.ThrowsExactlyAsync<DoViFixer.Application.Diagnostics.OperationFailureException>(() => staged.PublishAsync(default));
        }

        Assert.AreEqual("existing", await File.ReadAllTextAsync(output));
        Assert.AreEqual(0, Directory.GetDirectories(directory).Length);
    }

    [TestMethod]
    public async Task SuccessfulPublicationAndWorkspaceDisposalCleanUpOwnedFolders()
    {
        string output = Path.Combine(directory, "movie.mkv");
        var publisher = new OutputPublisher(NullLogger<OutputPublisher>.Instance, new DoViFixer.Infrastructure.Diagnostics.WindowsFileLockInspector());
        await using (var staged = publisher.Stage(output))
        {
            await File.WriteAllTextAsync(staged.Path, "verified");
            await staged.PublishAsync(default);
        }

        Assert.AreEqual("verified", await File.ReadAllTextAsync(output));
        var factory = new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance);
        string workspacePath;
        await using (var workspace = await factory.CreateAsync(0, directory, default))
        {
            workspacePath = workspace.DirectoryPath;
            Assert.ThrowsExactly<ArgumentException>(() => workspace.File("../escape"));
        }

        Assert.IsFalse(Directory.Exists(workspacePath));
    }

    [TestMethod]
    public async Task SourceLeaseRejectsChangesAndBlocksWriters()
    {
        string source = Path.Combine(directory, "movie.mkv");
        await File.WriteAllTextAsync(source, "original");
        var identity = files.Identify(source);
        await using (await files.AcquireReadLeaseAsync(identity, default))
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => File.WriteAllTextAsync(source, "changed"));
        }

        await File.WriteAllTextAsync(source, "changed length");
        await Assert.ThrowsExactlyAsync<IOException>(async () => await files.AcquireReadLeaseAsync(identity, default));
    }

    [TestMethod]
    public async Task CleanupRevalidatesAndDeletesOnlyTheApprovedBackupHandle()
    {
        string path = Path.Combine(directory, "movie.dovi");
        await File.WriteAllTextAsync(path, "backup");
        var identity = files.Identify(path);
        await File.WriteAllTextAsync(path, "changed backup");
        await Assert.ThrowsExactlyAsync<IOException>(() => files.DeleteAsync(identity, default));
        Assert.IsTrue(File.Exists(path));
        await files.DeleteAsync(files.Identify(path), default);
        Assert.IsFalse(File.Exists(path));
        string media = Path.Combine(directory, "movie.mkv");
        await File.WriteAllTextAsync(media, "original");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => files.DeleteAsync(files.Identify(media), default));
    }

    [TestMethod]
    public async Task ConcurrentSettingsUpdatesDoNotLoseOtherToolPaths()
    {
        var options = new StorageOptions(Path.Combine(directory, "settings"));
        var a = new SettingsStore(options, NullLogger<SettingsStore>.Instance);
        var b = new SettingsStore(options, NullLogger<SettingsStore>.Instance);
        await Task.WhenAll(a.UpdateAsync(s => s with
        {
            ToolPaths = s.ToolPaths.SetItem(NativeTool.MkvMerge, "A")
        }, default), b.UpdateAsync(s => s with
        {
            ToolPaths = s.ToolPaths.SetItem(NativeTool.DoviTool, "B")
        }, default));
        var settings = await a.ReadAsync(default);
        Assert.AreEqual(2, settings.ToolPaths.Count);
        Assert.AreEqual("A", settings.ToolPaths[NativeTool.MkvMerge]);
        Assert.AreEqual("B", settings.ToolPaths[NativeTool.DoviTool]);
    }

    [TestMethod]
    public async Task SettingsStorePersistsIncludeSimpleAndForceComplexIndependently()
    {
        var options = new StorageOptions(Path.Combine(directory, "settings-fel"));
        var store = new SettingsStore(options, NullLogger<SettingsStore>.Instance);

        // Change only IncludeSimple to true
        await store.UpdateAsync(s => s with { IncludeSimple = true, ForceComplex = false }, default);
        var loaded1 = await store.ReadAsync(default);
        Assert.IsTrue(loaded1.IncludeSimple);
        Assert.IsFalse(loaded1.ForceComplex);
        Assert.IsTrue(loaded1.AllowFel);

        // Change only ForceComplex to true and IncludeSimple to false
        await store.UpdateAsync(s => s with { IncludeSimple = false, ForceComplex = true }, default);
        var loaded2 = await store.ReadAsync(default);
        Assert.IsFalse(loaded2.IncludeSimple);
        Assert.IsTrue(loaded2.ForceComplex);
        Assert.IsTrue(loaded2.AllowFel);

        // Verify AllowFel is not serialized into settings.json
        string json = await File.ReadAllTextAsync(options.SettingsPath);
        Assert.IsFalse(json.Contains("\"AllowFel\""), "AllowFel must not be serialized into settings.json");

        // Manually inject AllowFel: true into settings.json with ForceComplex: false to test legacy tolerance
        string modifiedJson = json.Replace("\"ForceComplex\": true", "\"ForceComplex\": false,\n  \"AllowFel\": true");
        await File.WriteAllTextAsync(options.SettingsPath, modifiedJson);

        var loaded3 = await store.ReadAsync(default);
        Assert.IsFalse(loaded3.IncludeSimple);
        Assert.IsFalse(loaded3.ForceComplex);
    }

    [TestMethod]
    public async Task RpuParserUsesLevel1OnlyAndIsInsensitiveToWhitespace()
    {
        const string data = """
            [ { "el_type": "FEL", "other": { "max_pq":4095 }, "vdr_dm_data": {
               "cmv29_metadata": { "ext_metadata_blocks": [ { "Level1": { "max_pq": 2081 } } ] } } } ]
            """;
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data));
        var evidence = await RpuParser.ParseAsync(stream, AnalysisMethod.FullRpu, default);
        Assert.AreEqual(1L, evidence.Frames);
        Assert.AreEqual(EnhancementLayer.Fel, evidence.Layer);
        Assert.AreEqual(MediaClassifier.PqToNits(2081), evidence.PeakNits);
    }

    [TestMethod]
    [DataRow("fel-rpu.json", EnhancementLayer.Fel)]
    [DataRow("mel-rpu.json", EnhancementLayer.Mel)]
    public async Task PublishedDoviToolRpuFixturesParse(string name, EnhancementLayer expected)
    {
        await using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
        var result = await RpuParser.ParseAsync(stream, AnalysisMethod.FullRpu, default);
        Assert.AreEqual(expected, result.Layer);
        Assert.AreEqual(1L, result.Frames);
        Assert.IsNotNull(result.PeakNits);
    }

    [TestMethod]
    public async Task InvalidConfiguredToolDoesNotFallBackToInstalledCopy()
    {
        var storage = new StorageOptions(directory);
        var settings = new SettingsStore(storage, NullLogger<SettingsStore>.Instance);
        await settings.UpdateAsync(s => s with
        {
            ToolPaths = s.ToolPaths.SetItem(NativeTool.MkvMerge, Path.Combine(directory, "missing.exe"))
        }, default);
        var runner = new FakeProcessRunner();
        var detector = new DependencyDetector(settings, storage, runner, NullLogger<DependencyDetector>.Instance);
        var report = await detector.DetectAsync(new[]
        {
            NativeTool.MkvMerge
        }, default);
        Assert.AreEqual(DependencyState.Unusable, report.Tools[0].State);
        Assert.AreEqual(0, runner.Calls);
        string installed = Path.Combine(storage.ToolsDirectory, "mkvmerge.exe");
        Directory.CreateDirectory(storage.ToolsDirectory);
        await File.WriteAllTextAsync(installed, "fixture executable");
        runner.Output = "mkvmerge v100.0.0";
        var rediscovered = await detector.DetectAsync(new[]
        {
            NativeTool.MkvMerge
        }, default, skipConfiguredPaths: true);
        Assert.AreEqual(DependencyState.Ready, rediscovered.Tools[0].State);
        Assert.AreEqual(installed, rediscovered.Tools[0].Path);
        Assert.AreEqual(Path.Combine(directory, "missing.exe"), (await settings.ReadAsync(default)).ToolPaths[NativeTool.MkvMerge]);
    }

    [TestMethod]
    public async Task PropertyEditorIsDiscoveredBesideConfiguredMkvToolAndUsesExistingPackage()
    {
        string custom = Path.Combine(directory, "custom-mkvtoolnix");
        Directory.CreateDirectory(custom);
        string merge = Path.Combine(custom, "mkvmerge.exe");
        string editor = Path.Combine(custom, "mkvpropedit.exe");
        await File.WriteAllTextAsync(editor, "fake console executable");
        var storage = new StorageOptions(directory);
        var settings = new SettingsStore(storage, NullLogger<SettingsStore>.Instance);
        await settings.UpdateAsync(value => value with { ToolPaths = value.ToolPaths.SetItem(NativeTool.MkvMerge, merge) }, default);
        var detector = new DependencyDetector(settings, storage, new FakeProcessRunner { Output = "mkvpropedit v95.0.0" }, NullLogger<DependencyDetector>.Instance);
        var report = await detector.DetectAsync([NativeTool.MkvPropEdit], default);
        Assert.AreEqual(DependencyState.Ready, report.Tools.Single().State);
        Assert.AreEqual(editor, report.Tools.Single().Path);
        var package = InstallationCatalog.Packages.Single(package => package.Tools.Contains(NativeTool.MkvMerge));
        CollectionAssert.Contains(package.Tools.ToArray(), NativeTool.MkvPropEdit);
        Assert.IsFalse(DependencyRequirements.Analysis.Contains(NativeTool.MkvPropEdit));
    }

    [TestMethod]
    public async Task VersionValidationRejectsOldAndGuiTools()
    {
        string console = Path.Combine(directory, "tool.exe");
        await File.WriteAllTextAsync(console, "fake console executable");
        var runner = new FakeProcessRunner
        {
            Output = "mkvmerge v79.0.0"
        };
        var detector = new DependencyDetector(new SettingsStore(new(directory), NullLogger<SettingsStore>.Instance), new(directory), runner, NullLogger<DependencyDetector>.Instance);
        Assert.AreEqual(DependencyState.Incompatible, (await detector.ValidatePathAsync(NativeTool.MkvMerge, console, default)).State);
        runner.Output = "MediaInfo Graphical interface v26.05";
        Assert.AreEqual(DependencyState.Unusable, (await detector.ValidatePathAsync(NativeTool.MediaInfo, console, default)).State);
        runner.Output = "MediaInfo Command line, MediaInfoLib - v26.05";
        Assert.AreEqual(DependencyState.Ready, (await detector.ValidatePathAsync(NativeTool.MediaInfo, console, default)).State);
    }

    [TestMethod]
    public async Task TimestampMismatchAndMissingEvidenceFailVerification()
    {
        string a = Path.Combine(directory, "a.txt");
        string b = Path.Combine(directory, "b.txt");
        await File.WriteAllTextAsync(a, "# timestamp format v2\n0\n41.708333\n");
        await File.WriteAllTextAsync(b, "# timestamp format v2\n0\n41.708\n");
        Assert.IsTrue(await MediaVerifier.TimestampsMatchAsync(a, b, default));
        await File.WriteAllTextAsync(b, "# timestamp format v2\n0\n44\n");
        Assert.IsFalse(await MediaVerifier.TimestampsMatchAsync(a, b, default));
    }

    [TestMethod]
    [DataRow(DependencyState.Unusable)]
    [DataRow(DependencyState.Incompatible)]
    public async Task InstallationPlanIncludesReplacementsWithVerifiedSources(DependencyState state)
    {
        using var http = new HttpClient();
        var installer = new DependencyInstaller(new(directory), new FakeProcessRunner(), http, NullLogger<DependencyInstaller>.Instance);
        var missing = new DependencyReport(new[]
        {
            new DependencyStatus(NativeTool.DoviTool, DependencyState.Missing, null, null, "missing")
        });
        var plan = await installer.PrepareAsync(missing, default);
        Assert.AreEqual(1, plan.Items.Count);
        Assert.AreEqual(InstallationProvider.VerifiedZip, plan.Items[0].Provider);
        Assert.AreEqual(64, plan.Items[0].Sha256!.Length);
        Assert.IsFalse(plan.Items[0].RequiresElevation);
        var invalid = new DependencyReport(new[]
        {
            new DependencyStatus(NativeTool.DoviTool, state, "invalid", null, "bad path"), new DependencyStatus(NativeTool.MediaInfo, DependencyState.Missing, null, null, "missing"), new DependencyStatus(NativeTool.FFmpeg, DependencyState.Ready, "working", "9", "ready")
        });
        var repair = await installer.PrepareAsync(invalid, default);
        Assert.AreEqual(2, repair.Items.Count);
        Assert.AreEqual(0, repair.Unavailable.Count);
        Assert.AreEqual(invalid.Tools[0], repair.Replacements!.Single());
        Assert.IsFalse(repair.Items.Any(i => i.Tools.Contains(NativeTool.FFmpeg)));
        var modified = plan with
        {
            Items = new[]
            {
                plan.Items[0] with
                {
                    Source = "https://example.invalid/unapproved.zip"
                }
            }
        };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => installer.InstallAsync(modified, null, default));
    }

    [TestMethod]
    [DataRow("dvhe.07 / ", DolbyVisionProfile.Profile7)]
    [DataRow("dvhe.07.06", DolbyVisionProfile.Profile7)]
    [DataRow("dvh1.07", DolbyVisionProfile.Profile7)]
    [DataRow("dvhe.05", DolbyVisionProfile.Profile5)]
    [DataRow("dvhe.08", DolbyVisionProfile.Profile81)]
    [DataRow("dvhe.070", DolbyVisionProfile.Unknown)]
    [DataRow("dvhe.07.invalid", DolbyVisionProfile.Unknown)]
    [DataRow("", DolbyVisionProfile.Unknown)]
    public async Task MetadataParserAcceptsSeparateAndCombinedProfileLevels(string profile, DolbyVisionProfile expected)
    {
        string mkv = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mkvmerge.json"));
        string mi = JsonSerializer.Serialize(new
        {
            media = new
            {
                track = new[]
                {
                    new Dictionary<string, string>
                    {
                        ["@type"] = "Video", ["Format"] = "HEVC", ["HDR_Format"] = "Dolby Vision / SMPTE ST 2086", ["HDR_Format_Profile"] = profile, ["HDR_Format_Level"] = "06 / ", ["HDR_Format_Compatibility"] = "Blu-ray / HDR10"
                    }
                }
            }
        });
        var result = MediaMetadataParser.Parse(new("fixture.mkv", 1000, DateTime.UnixEpoch), mkv, mi);
        Assert.AreEqual(expected, result.Profile);
    }

    [TestMethod]
    public async Task MetadataParserHandlesProfilesAndRejectsMalformedInputs()
    {
        string mkv = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mkvmerge.json"));
        var identity = new FileIdentity("fixture.mkv", 1000, DateTime.UnixEpoch);
        const string mi = """
            {"media":{"track":[{"@type":"Video","Format":"HEVC","Width":"256","Height":"144",
             "HDR_Format":"Dolby Vision","HDR_Format_Profile":"dvhe.07.06"}]}}
            """;
        var original = MediaMetadataParser.Parse(identity, mkv, mi);
        Assert.AreEqual(DolbyVisionProfile.Profile7, original.Profile);
        Assert.IsNull(original.MaxCll);
        Assert.AreEqual(10.803, original.DurationSeconds);
        Assert.ThrowsExactly<InvalidDataException>(() => MediaMetadataParser.Parse(identity, mkv, "{}"));
        var p8 = mi.Replace("dvhe.07.06", "dvhe.08.06");
        Assert.AreEqual(DolbyVisionProfile.Other, MediaMetadataParser.Parse(identity, mkv, p8).Profile);
        p8 = p8.Replace("\"Format\":", "\"HDR_Format_Compatibility\":\"HDR10\",\"Format\":");
        Assert.AreEqual(DolbyVisionProfile.Profile81, MediaMetadataParser.Parse(identity, mkv, p8).Profile);
    }

    [TestMethod]
    [DataRow("", "BT.709", false)]
    [DataRow("SMPTE ST 2086", "PQ", true)]
    [DataRow("", "HLG", true)]
    public async Task MetadataParserPreservesHdrClassification(string hdrFormat, string transfer, bool expected)
    {
        string mkv = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mkvmerge.json"));
        var mi = System.Text.Json.JsonSerializer.Serialize(new
        {
            media = new { track = new[] { new Dictionary<string, string> { ["@type"] = "Video", ["Format"] = "HEVC", ["HDR_Format"] = hdrFormat, ["transfer_characteristics"] = transfer } } }
        });
        var media = MediaMetadataParser.Parse(new("fixture.mkv", 1000, DateTime.UnixEpoch), mkv, mi);
        Assert.AreEqual(DolbyVisionProfile.None, media.Profile);
        Assert.AreEqual(expected, media.IsHdr);
    }

    private static async Task WriteTarAsync(string path, params (string Name, string Content)[] entries)
    {
        await using var file = File.Create(path);
        await using var writer = new TarWriter(file);
        foreach (var entry in entries)
        {
            await using var data = new MemoryStream(Encoding.UTF8.GetBytes(entry.Content));
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, entry.Name)
            {
                DataStream = data
            });
        }
    }

    [TestMethod]
    [DataRow("eng", "en", true)]
    [DataRow("ENG", "en", true)]
    [DataRow("fre", "fr", true)]
    [DataRow("fra", "fr", true)]
    [DataRow("ger", "de", true)]
    [DataRow("eng-US", "en-us", true)]
    [DataRow("en-US", "en-GB", false)]
    [DataRow("eng", "en-US", false)]
    [DataRow("eng", "de", false)]
    [DataRow("und", "en", false)]
    [DataRow("und", "und", true)]
    [DataRow("xyz", "abc", false)]
    [DataRow("zh-Hant", "zh-Hans", false)]
    public async Task MetadataVerificationComparesEquivalentLanguageCodes(string original, string remuxed, bool equivalent)
    {
        string mkv = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mkvmerge.json"));
        const string mi = """
            {"media":{"track":[{"@type":"Video","Format":"HEVC","Width":"256","Height":"144",
             "Duration":"1","HDR_Format":"Dolby Vision","HDR_Format_Profile":"dvhe.07"}]}}
            """;
        var source = MediaMetadataParser.Parse(new("fixture.mkv", 1000, DateTime.UnixEpoch), mkv, mi);
        source = source with
        {
            Tracks = source.Tracks.Select(t => t with
            {
                Language = original
            }).ToArray()
        };
        var target = source with
        {
            Tracks = source.Tracks.Select(t => t with
            {
                Language = remuxed
            }).ToArray()
        };
        var failures = MediaVerifier.CompareMetadata(source, target, DolbyVisionProfile.Profile7);
        Assert.AreEqual(equivalent ? 0 : source.Tracks.Count, failures.Count);
        if (!equivalent)
        {
            Assert.IsTrue(failures.All(f => f.Area == VerificationArea.Container && f.Message.Contains($"'{original}' -> '{remuxed}'", StringComparison.Ordinal)));
        }

        var renamed = target with
        {
            Tracks = target.Tracks.Select(t => t with
            {
                Name = t.Name + " changed"
            }).ToArray()
        };
        Assert.IsTrue(MediaVerifier.CompareMetadata(source, renamed, DolbyVisionProfile.Profile7).Any(f => f.Message.Contains("metadata or order", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("chapters")]
    [DataRow("tags")]
    public async Task ContainerMetadataMismatchFailsVerificationBeforeFullFilePasses(string changedMode)
    {
        string mkv = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mkvmerge.json"));
        const string mi = """
            {"media":{"track":[{"@type":"Video","Format":"HEVC","Width":"256","Height":"144",
             "Duration":"1","HDR_Format":"Dolby Vision","HDR_Format_Profile":"dvhe.07"}]}}
            """;
        string sourcePath = Path.Combine(directory, "source.mkv");
        string output = Path.Combine(directory, "output.mkv");
        await File.WriteAllTextAsync(sourcePath, "source");
        await File.WriteAllTextAsync(output, "output");
        var source = MediaMetadataParser.Parse(files.Identify(sourcePath), mkv, mi);
        var tools = new ToolCatalog();
        tools.Refresh(Enum.GetValues<NativeTool>().Select(tool => new DependencyStatus(tool, DependencyState.Ready, tool.ToString(), "test", "fixture")));
        var runner = new ContainerMetadataRunner(mkv, mi, changedMode);
        var logger = new RecordingLogger<MediaVerifier>();
        var verifier = new MediaVerifier(new MediaProbe(tools, runner, files, NullLogger<MediaProbe>.Instance), new VideoProcessor(tools, runner, TimeProvider.System, NullLogger<VideoProcessor>.Instance), tools, runner, logger);
        await using var workspace = await new TemporaryWorkspaceFactory(files, NullLogger<TemporaryWorkspaceFactory>.Instance).CreateAsync(1024, directory, default);
        var progress = new RecordingProgress();
        var failures = await verifier.VerifyAsync(source, output, DolbyVisionProfile.Profile7, workspace, default, progress);
        CollectionAssert.AreEqual(new[] { new VerificationFinding(VerificationArea.Container, $"{changedMode} metadata changed.") }, failures.ToArray());
        CollectionAssert.AreEqual(new[] { "chapters", "chapters", "tags", "tags" }, runner.ExtractModes, "Only container metadata may be extracted.");
        Assert.IsFalse(runner.Executables.Contains(nameof(NativeTool.FFprobe)), "Frame counting reads the whole file.");
        Assert.IsFalse(runner.Executables.Contains(nameof(NativeTool.DoviTool)), "RPU verification reads the whole video stream.");
        double?[] percents = progress.Values.Select(value => value.Percent).ToArray();
        CollectionAssert.AreEqual(percents.Order().ToArray(), percents);
        Assert.IsTrue(percents.All(percent => percent < 100), "Completion is reserved for the caller.");
        var difference = logger.Entries.Single(entry => entry.Level == LogLevel.Warning);
        Assert.AreEqual(changedMode, difference.Properties["Mode"]);
        StringAssert.Contains(((string[])difference.Properties["SourceOnly"]!).Single(), "source.mkv");
        StringAssert.Contains(((string[])difference.Properties["OutputOnly"]!).Single(), "output.mkv");
    }

    private sealed class ContainerMetadataRunner(string mkvJson, string mediaInfoJson, string changedMode) : IProcessRunner
    {
        public List<string> Executables { get; } = [];
        public List<string> ExtractModes { get; } = [];

        public Task PipeAsync(ProcessRequest producer, ProcessRequest consumer, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Executables.Add(request.Executable);
            if (request.Executable == nameof(NativeTool.MkvMerge))
            {
                return new(0, mkvJson, "");
            }

            if (request.Executable == nameof(NativeTool.MediaInfo))
            {
                return new(0, mediaInfoJson, "");
            }

            if (request.Executable == nameof(NativeTool.MkvExtract))
            {
                string mode = request.Arguments[1];
                ExtractModes.Add(mode);
                // Absent metadata produces no file; the changed element differs between source and output.
                string name = Path.GetFileName(request.Arguments[0]);
                if (mode == changedMode && mode == "chapters")
                {
                    await File.WriteAllTextAsync(request.Arguments[2], $"<Chapters><EditionEntry><ChapterAtom><ChapterDisplay><ChapterString>{name}</ChapterString></ChapterDisplay></ChapterAtom></EditionEntry></Chapters>", cancellationToken);
                }
                else if (mode == changedMode && mode == "tags")
                {
                    await File.WriteAllTextAsync(request.Arguments[2], $"<Tags><Tag><Simple><Name>TITLE</Name><String>{name}</String></Simple></Tag></Tags>", cancellationToken);
                }
            }

            return new(0, "", "");
        }
    }

    private sealed class RecordingProgress : IProgress<OperationProgress>
    {
        public List<OperationProgress> Values { get; } = [];

        public void Report(OperationProgress value) => Values.Add(value);
    }

    private sealed record LogEntry(LogLevel Level, IReadOnlyDictionary<string, object?> Properties);
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add(new(logLevel, state is IEnumerable<KeyValuePair<string, object?>> values ? values.ToDictionary() : new Dictionary<string, object?>()));
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public Task PipeAsync(ProcessRequest producer, ProcessRequest consumer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public int Calls;
        public string Output
        {
            get;
            set;
        }
        = "";

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ProcessResult(0, Output, ""));
        }
    }
}
