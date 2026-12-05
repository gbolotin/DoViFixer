# DoViFixer solution architecture and implementation plan

Date: 2026-09-07

Updated: 2026-09-08 (automatic dependency detection and installation requirement).

Status: Console phases 1–3 implemented on 2026-09-08. WPF phase 4 implemented on 2026-09-11 using Studio v3 Media and v2 archive/settings mockups. `DoViFixer.App` uses standard WPF and Microsoft DI with the shared services, operation-scoped batch controls, plan approval, dependency setup and focused UI/composition tests. See [wpf.md](wpf.md) for implementation and verification and [upstream-parity.md](upstream-parity.md) for media integration limits. The design below remains the architecture reference; future labels in the original tree describe the original sequencing.

## Objective

Port the workflows of cryptochrome/dovi_convert to a native Windows C# console application, then add a WPF application using MVVM and standard WPF. Both executable applications call the same shared services. The WPF application does not invoke or reference the console executable.

The baseline review covered the upstream Python source, changelog, roadmap, and all 14 pages listed in the documentation index. The local source examined identifies itself as version 8.2.0, at commit `7b682ebb4505b8c4a25a018881b640f74a4b383e`. Record that baseline in future parity work and recheck upstream before implementation.

The main architectural addition to the initial project list is `DoViFixer.Application`: a home for shared use cases and workflow coordination.

## Solution structure

Start with four production projects. Add WPF projects in the later presentation phase.

```text
DoViFixer/
|-- DoViFixer.sln
|-- AGENTS.md
|-- Directory.Build.props
|-- Directory.Packages.props
|-- global.json
|-- src/
|   |-- DoViFixer.Domain/
|   |   |-- Media/
|   |   |-- DolbyVision/
|   |   |-- Analysis/
|   |   `-- Conversion/
|   |-- DoViFixer.Application/
|   |   |-- Abstractions/
|   |   |-- Dependencies/
|   |   |-- Scanning/
|   |   |-- Inspection/
|   |   |-- Conversion/
|   |   |-- Backup/
|   |   |-- Restore/
|   |   |-- Cleanup/
|   |   |-- Operations/
|   |   |-- Settings/
|   |   |-- Updates/
|   |   `-- DependencyInjection.cs
|   |-- DoViFixer.Infrastructure/
|   |   |-- Dependencies/            # Detection, package installation, downloads
|   |   |-- MediaTools/
|   |   |   |-- Processes/
|   |   |   |-- DoviTool/
|   |   |   |-- MkvToolNix/
|   |   |   |-- FFmpeg/
|   |   |   `-- MediaInfo/
|   |   |-- FileSystem/
|   |   |-- TemporaryStorage/
|   |   |-- Archives/
|   |   |-- Configuration/
|   |   |-- Updates/
|   |   `-- DependencyInjection.cs
|   |-- DoViFixer.Console/
|   |   |-- Commands/
|   |   |-- Rendering/
|   |   |-- Interaction/
|   |   |-- Composition/
|   |   `-- Program.cs
|   `-- DoViFixer.App/
|       |-- Views/
|       |-- ViewModels/
|       |-- Dialogs/
|       |-- Navigation/
|       |-- Composition/
|       |-- Resources/
|       `-- App.xaml
|-- tests/
|   |-- DoViFixer.Domain.Tests/
|   |-- DoViFixer.Application.Tests/
|   |-- DoViFixer.Infrastructure.Tests/
|   `-- DoViFixer.Console.Tests/
`-- docs/
    |-- architecture.md
    `-- upstream-parity.md            # Create during implementation
```

Folders are organizational boundaries, not additional projects. Do not create empty service classes or interfaces merely to fill the tree.

## Project responsibilities and references

| Project | Responsibilities | Direct project references |
| --- | --- | --- |
| Domain | Immutable media models, Dolby Vision information, analysis findings, and pure eligibility/classification rules | None |
| Application | Scan, inspect, plan, convert, verify, backup, restore, cleanup, settings and update use cases; requests, results, progress; required external interfaces | Domain |
| Infrastructure | Native-tool adapters, parsing, files, temporary workspaces, archive serialization, settings persistence and HTTP | Application, Domain |
| Console | Entry point, DI composition, command parsing, prompts, rendering and exit-code mapping | Application, Infrastructure; Domain when directly using its models |
| Mcp | MCP server entry point and DI composition, tool definitions, plan and background-job tracking | Application, Infrastructure; Domain when directly using its models |
| App | WPF entry point and DI composition, views, ViewModels, dialogs and WPF navigation | Application, Infrastructure; Domain when directly using its models; the WpfFoundation package (or its local project) |
| WpfFoundation (external) | Reusable WPF styles, controls, behaviors, converters, navigation, dialogs and theme service, in its own repository | No DoViFixer projects |

Each test project references the code it exercises. Infrastructure and console tests can use inner-layer contracts and fixtures without introducing references from production code to tests.

```mermaid
flowchart TD
    Console[DoViFixer.Console] --> Application[DoViFixer.Application]
    App[DoViFixer.App] --> Application
    Console --> Infrastructure[DoViFixer.Infrastructure]
    App --> Infrastructure
    Mcp[DoViFixer.Mcp] --> Application
    Mcp --> Infrastructure
    Infrastructure --> Application
    Infrastructure --> Domain[DoViFixer.Domain]
    Application --> Domain
    App --> WpfFoundation[WpfFoundation package]
```

The diagram shows the main reference direction. Executable references to Infrastructure support registration in the composition root. Commands and ViewModels use injected application services for their work.

## Dependency injection design

### Container choices

- **Console:** .NET Generic Host with the built-in `Microsoft.Extensions.DependencyInjection` container.
- **WPF:** standard WPF Application startup with one Microsoft.Extensions.DependencyInjection provider using the shared `IServiceCollection` registrations.
- **Shared code:** constructor injection and standard DI registration abstractions. No dependency on a UI framework or concrete container implementation in Application or Domain.

Both executables reuse the shared registration methods and Microsoft DI container. Console uses Generic Host; WPF owns its provider directly in App startup and exit.

### Shared registrations

Expose these registration methods:

- `AddDoViFixerApplication(IServiceCollection services)` in Application.
- `AddDoViFixerInfrastructure(IServiceCollection services, IConfiguration configuration)` in Infrastructure.

Application needs `Microsoft.Extensions.DependencyInjection.Abstractions` for its registration file. Infrastructure also needs configuration abstractions and the relevant implementation packages. Domain needs neither DI nor configuration packages.

The shared registration shape is:

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDoViFixerApplication();
builder.Services.AddDoViFixerInfrastructure(builder.Configuration);
// Register console commands and console-specific presentation services here.
```

In the console composition root, configure provider validation, build one host, resolve the command dispatcher, and manage host startup, shutdown and disposal. Parse command-specific options separately from host configuration and map application results to exit codes at the console boundary.

In WPF startup, prepare the shared and presentation service registrations, build one provider with registration and scope validation, and resolve the shell. Dispose the provider on application exit. Keep all root resolution in startup and container-specific configuration in Composition.

Pin package versions centrally. Composition tests verify service resolution, lifetimes, factory dependencies, disposal and absence of registration-time filesystem activity.

### Lifetimes and ownership

| Component | Initial lifetime and ownership |
| --- | --- |
| Application workflow services | Transient; retain operation data in method-local state or explicit operation objects |
| CLI commands and WPF ViewModels | Transient; WPF navigation may retain a view according to its presentation policy |
| Immutable configuration defaults, stateless policies, thread-safe settings store and tool-path catalog | Singleton where appropriate |
| Native-tool adapters and process runner | Transient initially; singleton only if stateless and thread-safe |
| A running process, cancellation source, temporary workspace or stream | Created and disposed by its operation; never global singleton state |
| Future scoped persistence or operation dependencies | Explicit per-operation scope, created and disposed through a narrow factory/composition boundary |

WPF does not automatically create per-job scopes. A future singleton queue must create independent operations and must not capture scoped dependencies. Avoid service locator usage in business services and ViewModels; keep any container-backed factory implementation at the composition boundary.

DI registration and validation must not launch native tools, scan media, create working folders, or initiate conversions. Dependency checks are an application operation invoked automatically before media workflows or explicitly through the dependency commands. Help and argument validation remain lightweight. Installation requires approval of a concrete dependency installation plan.

## Shared application API

Model each use case with typed requests and results. Suggested focused services include ScanService, InspectionService, ConversionPlanner, ConversionService, BatchConversionService, BackupService, RestoreService and CleanupService. Final names can follow the implemented responsibilities.

Both interfaces use the same conversion path:

```text
Console ConvertCommand ----+
                          +--> ConversionPlanner / ConversionService
WPF ConversionViewModel ---+             |
                                        +--> Infrastructure adapters
```

- Use `CancellationToken` for long-running operations. Console Ctrl+C and the WPF Cancel command cancel the same operation contract.
- Report typed `OperationProgress` through `IProgress<OperationProgress>`. Include an operation identifier, stage, file and optional measurable progress. Support indeterminate progress when a tool provides no reliable percentage.
- Return structured results with status, output paths, warnings, verification findings and failure reasons. Only the console maps these to process exit codes.
- Separate planning from execution. A plan identifies exact inputs, requested target, proposed output paths, archive/retention choices and estimated storage requirements. Each UI presents the plan and submits explicit execution choices.
- Revalidate source identity, paths, available space and collisions before executing a prepared plan.
- Keep prompts, colors, tables, dialogs, observable collections and UI dispatching in presentation. Shared services must not call Console, MessageBox, Dispatcher or WPF navigation APIs.

Define interfaces at real external boundaries, such as `IMediaProbe`, `IVideoProcessor`, `IBackupArchiveStore`, `ITemporaryWorkspaceFactory` and `IOutputPublisher`. Keep native command construction and process-runner abstractions internal to Infrastructure when the application does not need them. Use `ILogger<T>` and `TimeProvider` where suitable instead of introducing redundant wrappers.

### Logging

Application and Infrastructure services use Microsoft `ILogger<T>` with structured message templates. `Application/Operations/OperationLog` defines history/audit event conventions and wraps operations with per-call scopes, monotonic elapsed timing, terminal status, and exception capture. It does not own a logger, access files, or create shared mutable operation state. Domain has no logging dependency.

The console's composition root configures Serilog through the existing Generic Host; the host owns and disposes the provider. It keeps the static Serilog logger untouched and does not build another service provider. The WPF composition root uses the same event conventions and an owned Serilog provider in its application service provider. Presentation logs the plan actually shown and the approval method; application services log execution outcomes. Infrastructure logs native processes, retry/cleanup diagnostics, and settings changes after atomic publication while holding the settings writer lock.

Separate rolling JSON Lines sinks store operation history, audit, and diagnostics. Stable `LogKind` properties route history/audit independently of the diagnostic sink's minimum level. Session, command, batch, operation, plan, and native invocation IDs support correlation; failed batch items retain their exceptions while subsequent items continue. Logging neither authorizes execution nor changes verification rules. See the README for file locations, retention, configuration, and incident investigation.

### Activity

Logs are written for diagnosis; people read the activity feed instead. `Application/Abstractions/IActivityFeed` holds this session's `ActivityEntry` records in memory: a severity, a title, a detail, the file the entry is about and the file worth showing. `Application/Activity/ActivityText` owns all wording, so every host words outcomes the same way: file names instead of paths, readable durations, and result messages that say what happened to the original. Services report entries where they record history: `ControlledBatchService` reports each file that starts, under the batch's `ActivityOperation`, and a summary for a batch of several files; `CleanupService` reports a summary and each file it could not remove. An operation keeps one entry: reporting the same id again replaces it and makes it the newest. `BatchResult.Activity` carries the entry that sums a batch up (its summary, or its one file's entry), and WPF ends the operation with that entry's text, so the status bar and the Windows notification read the same as the activity list. `ActivityFeed` is a thread-safe singleton that keeps the last 500 entries; it neither persists nor logs.

WPF shows the feed through the singleton `ActivityViewModel`, which marshals reports to the UI thread: the status bar's Activity flyout, with a count of problems reported while it was closed, and the focused file's entries in the details pane.

## Upstream feature mapping

| Upstream capability | Application responsibility | Infrastructure responsibility |
| --- | --- | --- |
| scan, recursive discovery, candidate filtering | Coordinate discovery and classification; return media and analysis results | Enumerate files, probe streams, extract samples, parse metadata |
| inspect | Coordinate full RPU inspection and summarize evidence | Extract and parse complete RPU data |
| convert and batch conversion | Plan, validate eligibility, coordinate selected processing mode, verify and finalize | Execute native tools, manage pipes/workspaces and publish output |
| backup | Coordinate enhancement-layer archive creation and verification | Extract EL and serialize/read archive format |
| restore | Validate archive/input pairing, reconstruct and verify Profile 7 | Sanitize/extract base layer, combine layers and remux |
| cleanup | Identify exact candidates and require explicit execution choices | Revalidate and perform selected file operations |
| dependency checks and automatic installation | Check workflow requirements, prepare an installation plan, coordinate approved installation, and recheck readiness | Locate/version executables, resolve package sources, download/install selected tools and discover installed paths |
| update-check | Return release availability and diagnostic results | Retrieve release metadata |

Preserve upstream behavioral requirements in `docs/upstream-parity.md`: command options, recursive inputs, Profile 8.1 and HDR10 targets, safe extraction fallback, backup/restore, retention rules, cancellation and verification. Record deliberate deviations explicitly rather than treating every Python implementation detail as a requirement.

The C# application orchestrates native Windows executables. It does not initially reimplement HEVC or Dolby Vision bitstream processing in managed code. Keep FFmpeg/ffprobe, MKVToolNix, MediaInfo and dovi_tool behind focused adapters. Upstream documents the default streaming path and disk-extraction fallback. [Conversion guide](https://docs.doviconvert.com/essentials/conversion).

## Native dependency detection and automatic installation

Missing native dependencies must be detected and installable automatically from both the console application and the future WPF application. Installation is a shared application feature, not a manual prerequisite or duplicated UI implementation.

| Dependency | Executables to validate |
| --- | --- |
| FFmpeg | `ffmpeg.exe`, `ffprobe.exe` |
| MKVToolNix | `mkvmerge.exe`, `mkvextract.exe`, `mkvpropedit.exe` |
| MediaInfo CLI | `mediainfo.exe` with working command-line output |
| dovi_tool | `dovi_tool.exe` |

### Detection and installation flow

1. Before a media operation, check its required executables automatically. Also provide a standalone check of the complete dependency set.
2. Resolve candidates from configured executable paths, application-managed tool locations, PATH and known installed locations. Validate candidates with bounded version/capability probes. File existence or a GUI-only installation does not establish readiness. If an explicitly configured path is invalid, report it and offer a replacement rather than silently selecting a different installation.
3. Report each dependency as ready, missing, incompatible or unusable, including its resolved path, version and diagnostic reason. Reuse compatible existing installations.
4. For missing tools, prepare an installation plan with the package/release identity, selected version, download source, destination or installation scope and any elevation requirement. Display the plan and offer automatic installation. Incompatible installations require an explicit repair/upgrade choice rather than being treated as missing.
5. Execute the approved plan, report progress and per-tool outcomes, then independently re-detect executable paths and validate versions/capabilities. Installer exit status alone does not prove readiness.
6. Persist validated selected tool paths in shared user settings and refresh the current process's tool catalog immediately. Use absolute executable paths so a newly installed tool works without restarting the app or relying on inherited PATH updates.
7. If requirements are satisfied, continue the original requested operation through its normal media planning/confirmation flow. Installation approval does not authorize conversion or deletion by itself. If declined or unsuccessful, stop the dependent operation with a clear result and recovery instructions; keep successful installations available for retry.

### Windows installation providers

Prefer WinGet when a suitable package is available, using an exact package ID and explicit source. Resolve and verify package IDs, versions, CLI contents and supported installation scopes during implementation; do not execute an ambiguous display-name search result. Prefer per-user installation where supported, and request elevation only for the chosen installer when necessary. Microsoft documents exact package selection and installation options in the [WinGet install reference](https://learn.microsoft.com/en-us/windows/package-manager/winget/install).

Support a direct-download provider for approved Windows release assets when a suitable package-manager route is unavailable, including [dovi_tool releases](https://github.com/quietvoid/dovi_tool/releases). Use a maintained source catalog, choose an asset matching the supported architecture, and validate downloads against trusted published checksums/signatures where available or a curated expected digest. Extract portable tools into versioned application-managed directories under `%LOCALAPPDATA%\DoViFixer\tools`. Do not fabricate integrity guarantees for assets lacking verification data; report that installation route as unavailable until a verified asset is configured.

WinGet itself must be detected. If neither a supported package-manager route nor a verified direct-download route is available, give specific manual setup instructions. Do not automatically install a package manager, compiler or Rust toolchain to satisfy a dependency. Recheck an approved installation plan if the source, version or installation scope changes before execution.

### Shared services and user interfaces

Place dependency workflows, requirements and typed status/install-plan/result models in `Application/Dependencies`. Introduce focused `IDependencyDetector` and `IDependencyInstaller` boundaries under `Application/Abstractions`; implementations and the installation source catalog belong in `Infrastructure/Dependencies`. Reuse the process execution, settings and progress facilities already planned. Register the services through `AddDoViFixerApplication` and `AddDoViFixerInfrastructure`; no extra production project or container is needed.

Proposed console commands are `dependencies check` and `dependencies install`. The install command presents the concrete plan and asks for confirmation; an explicit installation-specific `--yes` option supports unattended setup for the requested dependency set. The conversion command's confirmation options do not implicitly approve software installation. Interactive media workflows can offer installation automatically when their preflight check finds missing tools. Unattended media workflows return an actionable missing-dependency result unless installation has been explicitly authorized.

WPF presents the same status results and installation plan in a dependency setup view/dialog with an Install action. Approval applies to the selected installation plan once, including when preparing a batch. Both interfaces support progress and cancellation. If an external installer cannot cancel safely or requires a reboot, report that state explicitly; do not claim rollback or immediate readiness.

Acceptance checks cover complete/partial installations, invalid configured paths, GUI-only MediaInfo, incompatible versions, unavailable WinGet, declined installation, partial failures, cancellation, stale PATH and successful immediate use of newly installed tools. Fast tests use fake detectors/installers and do not install software; actual installer integration checks run only in an explicitly approved environment.

## Media-specific design requirements

### Analysis evidence

Separate detected media properties, analysis findings and conversion decisions. Keep `Unknown` or `AnalysisFailed` distinct from detected complex FEL. Include sampling/full-RPU method, metadata availability and assumptions in results. A missing MaxCLL value must not silently become a confirmed measurement.

Upstream scans samples and inspects full RPU metadata. Its current inspection implementation compares metadata-derived values, including a fallback when MaxCLL is unavailable. Full base-layer frame analysis is listed separately in its roadmap. Preserve that distinction instead of describing metadata heuristics as guaranteed playback correctness. [Scanning guide](https://docs.doviconvert.com/essentials/scanning), [upstream source](https://github.com/cryptochrome/dovi_convert/blob/main/dovi_convert.py), [roadmap](https://github.com/cryptochrome/dovi_convert/blob/main/ROADMAP.md).

### Backups and compatibility

Original-file retention and enhancement-layer archives are separate concepts. Upstream uses `.bak.dovi_convert` for the complete original and `.dovi` for an uncompressed TAR containing `el.hevc`. Its repository and backup pages implement backup/restore despite the introduction's stale "coming soon" label. [Backup guide](https://docs.doviconvert.com/essentials/backup-restore).

Keep archive serialization behind its own interface. Document compatibility with upstream archives explicitly. If adding manifests, hashes or versioned metadata, distinguish the extended format from the upstream baseline and test interoperability. A legacy archive without pairing evidence must not be reported as having verified source identity. Validate restored media content rather than promising byte-identical MKV containers.

### Processes, temporary storage and publication

- Use argument lists, asynchronous process waiting, concurrent output/error draining and cancellation that terminates owned child processes. Avoid shell-composed native commands.
- Use operation-owned temporary workspaces and calculate storage requirements from the selected workflow and its fallback path.
- Write final media to a temporary output on the destination volume, verify it, then publish it with collision checks. Keep incomplete output distinguishable from completed media.
- Centralize original-retention and output-publication behavior so console and WPF perform the same file operations.
- Verify target profile, video/frame information, timing and expected retained tracks/metadata. Treat unavailable verification as an explicit result, not success.
- Keep deletion and cleanup tied to exact planned files and explicit user choices. Conversion planning does not authorize deletion by itself.

## Runtime and configuration

Use .NET 10 LTS. The machine had SDK `10.0.400` installed when reviewed; pin the chosen compatible SDK in `global.json` during scaffolding. [Microsoft support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core).

- Domain and Application: `net10.0`.
- Infrastructure and Console: `net10.0-windows` for the Windows implementation.
- App: `net10.0-windows10.0.19041.0`, with WPF enabled. The Windows SDK projection is needed by WpfFoundation.Notifications, which sends the notification when an operation finishes, and registers the Windows 11 File Explorer package. It adds about 25 MB to the App publish.
- ShellExtension: `net10.0-windows`, published with Native AOT as a native COM server (DoViFixer.ShellExtension.dll) that implements Windows 11's File Explorer commands. No project references it; CI publishes it next to DoViFixer.App.exe with the sparse package DoViFixer.FileExplorer.msix, signed with a self-signed certificate whose public part ships as DoViFixer.FileExplorer.cer (see tools/package-file-explorer.ps1 and tools/new-file-explorer-certificate.ps1).
- Setup: `installer/DoViFixer.iss` (Inno Setup 6) packs the published DoViFixer.App folder into `DoViFixer-Setup-<version>.exe` for all users. It trusts the File Explorer package certificate during installation, and its uninstaller runs `DoViFixer.App.exe --uninstall` to remove what the app registered for the user. After copying the files, setup runs the new `DoViFixer.App.exe --check-user-data` as the user who started it: the exit code lists the stored settings and library (`IStoredUserData`) the new version can read (bits 0-1) and cannot read (bits 2-3). Setup removes the unreadable parts with `--remove-user-data settings library` and asks whether to keep the others. The uninstaller asks whether to remove the library the same way. The MCP server and the console app are optional components in `Mcp` and `Console` subfolders. Setup runs `DoViFixer.Mcp.exe --register claude-desktop claude-code codex hermes` (the ticked ones) as the user who started it; `IAssistantRegistration` edits only the `dovifixer` entry in each assistant's JSON, TOML or YAML configuration. The uninstaller runs `--unregister`, which removes it from all of them. The console folder can go on the system PATH.
- Microsoft Store: `installer/Store/AppxManifest.xml` with the identity Partner Center assigned, packed by `tools/package-store.ps1` into an unsigned `DoViFixer-Store-<X.Y.Z.0>.msix` with the self-contained app, which Partner Center signs on upload. It declares the File Explorer commands itself and uses normal MSIX virtualization. By default, the Store app keeps its data in the package's LocalState folder, separate from the console and unpackaged app. Windows removes this data when the package is uninstalled. Running from it, the app (`AppPackage.IsStoreApp`) skips its own File Explorer and notification registration and hides those settings.
- Tests: target the framework required by the projects under test.

Use `Directory.Build.props` for shared compiler settings and `Directory.Packages.props` for central package versions. App uses standard WPF and Microsoft DI packages; Console uses Microsoft hosting and DI packages.

Both applications use the same persisted user settings location, proposed as `%LOCALAPPDATA%\DoViFixer\settings.json`. Infrastructure handles serialization and atomic settings writes. An operation receives a validated settings snapshot; command-line overrides apply to that operation unless an explicit settings action persists them. Serialize or detect conflicting writes if both applications update settings concurrently.

Keep service instances shared within one process only. Running the console and WPF application concurrently does not share a DI container or in-memory operation state. Cross-process coordination, if introduced later, needs a separate explicit design.

## Implementation sequence

1. **Solution foundation:** create the four initial production projects and focused test projects; configure targets and package versions; implement DI registrations and console composition. Validate references, service resolution, lifetimes and disposal with inert test doubles.
2. **Dependency setup and read-only media workflows:** dependency detection, approved automatic installation, post-install validation and current-process path refresh; then media probing, scan and inspect, pure classification rules, typed results, cancellation and console output. Test detection/installation coordination with fakes and validate media analysis against representative tool-output fixtures.
3. **Media workflows:** conversion planning/execution, verification, publication, backup, restore and cleanup. Add batch coordination and settings persistence. Compare supported commands with the upstream parity checklist and run integration checks using explicitly selected media fixtures.
4. **WPF presentation:** add standard WPF startup and Microsoft DI composition and verify shared registrations. Build dependency setup, scan, inspection, conversion, backup/restore and settings views over existing services. Test cancellation/progress and add focused ViewModel/composition tests. Reusable presentation infrastructure later moved to the WpfFoundation library.

For native-media integration checks, cover supported profile/EL cases, spaces and punctuation in paths, output collisions, cancellation, missing tools, malformed output, verification failures and archive mismatches. Keep these separate from fast unit tests.

Separate UI module assemblies, a database, watch-folder processing, a background service, remote UI and a general plugin framework are deferred until required. A DI container does not require additional production projects or an interface for every class.

## Documentation reviewed

The complete upstream documentation inventory contains these 14 pages:

1. [Introduction](https://docs.doviconvert.com/)
2. [Before You Start](https://docs.doviconvert.com/before-you-start)
3. [Terminal / Shell](https://docs.doviconvert.com/installation/terminal)
4. [Docker](https://docs.doviconvert.com/installation/docker)
5. [File Scanning & Analysis](https://docs.doviconvert.com/essentials/scanning)
6. [File Conversion](https://docs.doviconvert.com/essentials/conversion)
7. [Backup & Restore](https://docs.doviconvert.com/essentials/backup-restore)
8. [scan](https://docs.doviconvert.com/command-reference/scan)
9. [inspect](https://docs.doviconvert.com/command-reference/inspect)
10. [convert](https://docs.doviconvert.com/command-reference/convert)
11. [backup](https://docs.doviconvert.com/command-reference/backup)
12. [restore](https://docs.doviconvert.com/command-reference/restore)
13. [cleanup](https://docs.doviconvert.com/command-reference/cleanup)
14. [update-check](https://docs.doviconvert.com/command-reference/update-check)

The source review also used the [repository](https://github.com/cryptochrome/dovi_convert), [changelog](https://github.com/cryptochrome/dovi_convert/blob/main/CHANGELOG.md), and [roadmap](https://github.com/cryptochrome/dovi_convert/blob/main/ROADMAP.md).

### Console conversion progress

Conversion reports through IProgress<OperationProgress>. Extraction and remuxing read MKVToolNix GUI progress records as stdout arrives; 100 percent is reported only after a successful process exit. Verification percentages count completed checks rather than elapsed time. Metadata conversion stays indeterminate while dovi_tool runs and reports completion after success. Interactive stderr updates each stage in place, truncating long paths to the terminal width; redirected stderr prints only stage starts and completions. The singleton console renderer serializes shared terminal state and ends pending lines before results or disposal.
