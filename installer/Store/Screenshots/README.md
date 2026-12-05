# Store listing screenshots

Upload these in Partner Center (Store listing -> Screenshots). The owner does the upload.

| File | Shows | Source |
|---|---|---|
| `media.png` | Main window, 1400×900, light theme | CI's `wpf-renders` artifact, `command-icons-toolbar.png` |

The WPF visual test (`tests/DoViFixer.App.Tests/VisualTests.cs`) renders the real app with sample files. The frame preview is a
mountain landscape drawn in code (`tests/DoViFixer.App.Tests/SampleFrame.cs`), so the screenshot contains no third-party image.
To refresh a screenshot, download `wpf-renders` from a passing CI run on main (`gh run download <run id> --name wpf-renders`)
and copy the file here. The documentation site takes the same render from CI on every publish (`.github/workflows/docs.yml`).
